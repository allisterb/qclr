namespace QClr.Debug.NanoClr;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// A client of nanoCLR's wire-protocol debugger (task 0014) on one stream: requests wait for their replies (matched by
/// sequence number), and what the target sends unasked (breakpoint hits, <c>Monitor_Message</c> text, its own requests)
/// is raised as events, on the reader thread. Requests may come from several threads.
/// </summary>
public sealed class WireClient : IDisposable
{
    #region Constructors
    public WireClient(Stream stream, Action<string>? trace = null)
    {
        this.stream = stream;
        this.trace = trace;
        reader = new Thread(Read) { IsBackground = true, Name = "nanoclr-wire" };
        reader.Start();
    }
    #endregion

    #region Events
    /// <summary>A breakpoint, step or event stop (<c>Debugging_Execution_BreakpointHit</c>).</summary>
    public event Action<BreakpointDef>? BreakpointHit;

    /// <summary>The program's text (<c>Monitor_Message</c>).</summary>
    public event Action<string>? Message;

    /// <summary>A request of the target's own (a Ping when its CLR restarts): its header and payload.</summary>
    public event Action<Header, byte[]>? TargetRequest;

    /// <summary>
    /// The connection ended (raised once), on the reader thread or on the thread whose send failed. Requests from a handler
    /// fail: <see cref="IOException"/>, or <see cref="InvalidOperationException"/> on the reader thread.
    /// </summary>
    public event Action? Closed;
    #endregion

    #region Properties
    public bool IsClosed => closed;
    #endregion

    #region Methods
    /// <summary>A client on a TCP connection to <paramref name="address"/>:<paramref name="port"/>, or a <see cref="SocketException"/>.</summary>
    public static WireClient Connect(IPAddress address, int port, Action<string>? trace = null)
    {
        var tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
        try
        {
            tcp.Connect(address, port);
            return new WireClient(tcp.GetStream(), trace);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends a request and waits for its reply: (acknowledged, payload). <see cref="TimeoutException"/> without a reply in
    /// time; <see cref="IOException"/> once the connection has ended. Not from an event handler, which runs on the
    /// thread that reads the replies (<see cref="InvalidOperationException"/>).
    /// </summary>
    public (bool Ack, byte[] Payload) Request(uint command, ReadOnlySpan<byte> payload, TimeSpan? timeout = null)
    {
        if (Thread.CurrentThread == reader)
            throw new InvalidOperationException("a wire-protocol request from an event handler would wait for its own thread");
        var reply = new TaskCompletionSource<(Header, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        ushort seq;
        lock (pending)
        {
            if (closed) throw new IOException("the debugger connection has ended");
            seq = ++lastSeq;
            pending[seq] = reply;
        }
        try
        {
            Send(command, seq, 0, 0, payload);
            if (!reply.Task.Wait(timeout ?? DefaultTimeout))
                throw new TimeoutException($"no reply to command 0x{command:X} in {(timeout ?? DefaultTimeout).TotalSeconds:0.#} s");
            var (header, data) = reply.Task.Result;
            return (header.IsAck, data);
        }
        catch (AggregateException e) when (e.InnerException is IOException io) { throw io; }
        finally
        {
            lock (pending) pending.Remove(seq);
        }
    }

    /// <summary>Answers a request of the target's (<see cref="TargetRequest"/>).</summary>
    public void Reply(Header request, ReadOnlySpan<byte> payload, bool ack = true) =>
        Send(request.Command, 0, request.Seq, Wire.FlagReply | (ack ? Wire.FlagAck : Wire.FlagNack), payload);

    /// <summary>Monitor_Ping: the target's ping flags, or null.</summary>
    public uint? Ping(uint flags = Wire.PingStop) =>
        Request(Wire.Ping, Wire.Words(Wire.PingSourceHost, flags)) is (true, var r) ? Wire.Word(r, 4) : null;

    /// <summary>Monitor_Authenticate: <see cref="Wire.AuthOk"/>, <see cref="Wire.AuthFailed"/> or <see cref="Wire.AuthDropped"/>; null without an acknowledged reply.</summary>
    public uint? Authenticate(ReadOnlySpan<byte> token)
    {
        var payload = new byte[4 + token.Length];
        Wire.Words((uint)token.Length).CopyTo(payload, 0);
        token.CopyTo(payload.AsSpan(4));
        return Request(Wire.Authenticate, payload) is (true, var r) ? Wire.Word(r, 0) : null;
    }

    /// <summary>Debugging_Execution_ChangeConditions: the conditions after the change, or null.</summary>
    public uint? ChangeConditions(uint set, uint reset) =>
        Request(Wire.ChangeConditions, Wire.Words(set, reset)) is (true, var r) ? Wire.Word(r, 0) : null;

    /// <summary>Lets the stopped program run (clears <see cref="Wire.ConditionStopped"/>).</summary>
    public bool Resume() => ChangeConditions(0, Wire.ConditionStopped) is not null;

    /// <summary>Stops the program; the target sends no hit for it.</summary>
    public bool Pause() => ChangeConditions(Wire.ConditionStopped, 0) is not null;

    /// <summary>
    /// Debugging_Execution_Breakpoints: replaces the whole list, at most <see cref="MaxBreakpoints"/> (one packet;
    /// <see cref="ArgumentException"/> past it).
    /// </summary>
    public bool SetBreakpoints(IReadOnlyCollection<BreakpointDef> breakpoints)
    {
        if (breakpoints.Count > MaxBreakpoints)
            throw new ArgumentException($"{breakpoints.Count} breakpoints; the target takes {MaxBreakpoints} at most", nameof(breakpoints));
        var payload = new byte[4 + breakpoints.Count * BreakpointDef.ByteCount];
        var at = 4;
        foreach (var b in breakpoints)
        {
            b.Encode(payload.AsSpan(at));
            at += BreakpointDef.ByteCount;
        }
        return Request(Wire.Breakpoints, payload).Ack;
    }

    /// <summary>Debugging_Execution_BreakpointStatus: the next queued hit, or null.</summary>
    public BreakpointDef? BreakpointStatus() =>
        Request(Wire.BreakpointStatus, []) is (true, { Length: >= BreakpointDef.ByteCount } r) ? BreakpointDef.Decode(r) : null;

    /// <summary>
    /// Empties the target's queue of hits after a stop: every hit queued, oldest first, the one <see cref="BreakpointHit"/>
    /// reported included (the target sends the event for the first hit only, and leaves it queued:
    /// Execution.cpp StopOnBreakpoint/DequeueActiveBreakpoint). The last carries <see cref="BreakpointDef.FlagLast"/>,
    /// cleared here; an empty queue answers all zeros (flags 0), which ends the drain too.
    /// </summary>
    public IReadOnlyList<BreakpointDef> DrainHits(int max = 32)
    {
        var hits = new List<BreakpointDef>();
        while (hits.Count < max && BreakpointStatus() is { Flags: not 0 } s)
        {
            hits.Add(s with { Flags = (ushort)(s.Flags & ~BreakpointDef.FlagLast) });
            if ((s.Flags & BreakpointDef.FlagLast) != 0) break;
        }
        return hits;
    }

    /// <summary>Debugging_TypeSys_Assemblies: the loaded assemblies' indexes (<see cref="Wire.Index"/> form, row 0).</summary>
    public IReadOnlyList<uint> Assemblies() =>
        Request(Wire.Assemblies, []) is (true, var r) ? Enumerable.Range(0, r.Length / 4).Select(i => Wire.Word(r, i * 4)!.Value).ToList() : [];

    /// <summary>Debugging_Resolve_Assembly: the assembly's name and version, or null.</summary>
    public (string Name, Version Version)? ResolveAssembly(uint index) =>
        Request(Wire.ResolveAssembly, Wire.Words(index)) is (true, { Length: >= 12 } r)
            ? (Wire.CString(r.AsSpan(12)), new Version(U16(r, 4), U16(r, 6), U16(r, 8), U16(r, 10))) : null;

    /// <summary>Debugging_Resolve_Type: the type's full name, or null.</summary>
    public string? ResolveType(uint td) => Request(Wire.ResolveType, Wire.Words(td)) is (true, { Length: > 0 } r) ? Wire.CString(r) : null;

    /// <summary>Debugging_Resolve_Method: the declaring type and the method's name, or null.</summary>
    public (uint Td, string Name)? ResolveMethod(uint md) =>
        Request(Wire.ResolveMethod, Wire.Words(md)) is (true, { Length: >= 4 } r) ? (Wire.Word(r, 0)!.Value, Wire.CString(r.AsSpan(4))) : null;

    /// <summary>Debugging_Resolve_Field: the declaring type, the field's offset in instances, and its name; or null.</summary>
    public (uint Td, uint Offset, string Name)? ResolveField(uint fd) =>
        Request(Wire.ResolveField, Wire.Words(fd)) is (true, { Length: >= 8 } r) ? (Wire.Word(r, 0)!.Value, Wire.Word(r, 4)!.Value, Wire.CString(r.AsSpan(8))) : null;

    /// <summary>Debugging_Thread_List: the live threads' pids.</summary>
    public IReadOnlyList<uint> Threads() =>
        Request(Wire.ThreadList, []) is (true, { Length: >= 4 } r)
            ? Enumerable.Range(0, (int)Math.Min(Wire.Word(r, 0)!.Value, (uint)(r.Length - 4) / 4)).Select(i => Wire.Word(r, 4 + i * 4)!.Value).ToList() : [];

    /// <summary>Debugging_Thread_Stack: the thread's frames, outermost first (a frame's index is its depth), or null.</summary>
    public IReadOnlyList<WireFrame>? ThreadStack(uint pid)
    {
        if (Request(Wire.ThreadStack, Wire.Words(pid)) is not (true, { Length: >= 12 } r)) return null;
        var count = (int)Math.Min(Wire.Word(r, 0)!.Value, (uint)(r.Length - 12) / 8);
        return Enumerable.Range(0, count).Select(i => new WireFrame(Wire.Word(r, 12 + i * 8)!.Value, Wire.Word(r, 16 + i * 8)!.Value)).ToList();
    }

    public bool SuspendThread(uint pid) => Request(Wire.ThreadSuspend, Wire.Words(pid)).Ack;

    public bool ResumeThread(uint pid) => Request(Wire.ThreadResume, Wire.Words(pid)).Ack;

    /// <summary>Debugging_Thread_Get: the thread's System.Threading.Thread object.</summary>
    public IReadOnlyList<WireValue> ThreadObject(uint pid) => Values(Wire.ThreadGet, Wire.Words(pid));

    /// <summary>Debugging_Thread_GetException: the exception the thread is throwing (none once a handler runs).</summary>
    public IReadOnlyList<WireValue> ThreadException(uint pid) => Values(Wire.ThreadGetException, Wire.Words(pid));

    /// <summary>Debugging_Stack_Info: the frame's method, IP and counts, or null.</summary>
    public (uint Md, uint IP, uint Arguments, uint Locals, uint EvalDepth)? StackInfo(uint pid, uint depth) =>
        Request(Wire.StackInfo, Wire.Words(pid, depth)) is (true, { Length: >= 20 } r)
            ? (Wire.Word(r, 0)!.Value, Wire.Word(r, 4)!.Value, Wire.Word(r, 8)!.Value, Wire.Word(r, 12)!.Value, Wire.Word(r, 16)!.Value) : null;

    /// <summary>Debugging_Value_GetStack: a local, argument or evaluation-stack slot of a frame.</summary>
    public IReadOnlyList<WireValue> StackValue(uint pid, uint depth, uint kind, uint index) =>
        Values(Wire.ValueGetStack, Wire.Words(pid, depth, kind, index));

    /// <summary>Debugging_Value_GetField: an object's field, by its offset in instances, or by field index (offset 0).</summary>
    public IReadOnlyList<WireValue> Field(uint reference, uint offset, uint fd = 0) => Values(Wire.ValueGetField, Wire.Words(reference, offset, fd));

    /// <summary>Debugging_Value_GetArray: an array's element.</summary>
    public IReadOnlyList<WireValue> Element(uint reference, uint index) => Values(Wire.ValueGetArray, Wire.Words(reference, index));

    /// <summary>Debugging_Value_GetBlock: the value a handle refers to.</summary>
    public IReadOnlyList<WireValue> Block(uint reference) => Values(Wire.ValueGetBlock, Wire.Words(reference));

    /// <summary>
    /// A string's whole text: its preview when it fits (under 128 bytes), else read through its window
    /// (<see cref="WireValue.CharsInString"/>, <see cref="WireValue.BytesInString"/> bytes) in Monitor_ReadMemory packets.
    /// Null if the target refuses, or gave the string no window (over a window's 1 MiB, or out of windows).
    /// </summary>
    public string? StringText(WireValue value)
    {
        if (value.BytesInString < value.Builtin.Length) return Encoding.UTF8.GetString(value.Builtin, 0, (int)value.BytesInString);
        if (value.CharsInString == 0 || value.BytesInString > MaxStringBytes) return null;
        var bytes = new byte[value.BytesInString];
        for (uint at = 0; at < bytes.Length;)
        {
            var length = Math.Min((uint)bytes.Length - at, MaxReadChunk);
            if (Request(Wire.ReadMemory, Wire.Words(value.CharsInString + at, length)) is not (true, { Length: >= 4 } r) ||
                Wire.Word(r, 0) != Wire.MemoryOk || r.Length < 4 + length)
                return null;
            r.AsSpan(4, (int)length).CopyTo(bytes.AsSpan((int)at));
            at += length;
        }
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Debugging_Info_SetJMC: marks an assembly, type or method (<see cref="Wire.ReflectionAssembly"/>…) as the user's code or not.</summary>
    public bool SetJmc(uint kind, uint index, bool isJmc = true) => Request(Wire.SetJmc, Wire.Words(isJmc ? 1u : 0u, kind, index)).Ack;

    /// <summary>Monitor_Reboot: a plain reboot (0) ends the posix runner.</summary>
    public bool Reboot(uint flags = 0) => Request(Wire.Reboot, Wire.Words(flags)).Ack;

    public void Dispose()
    {
        Close();
        if (Thread.CurrentThread != reader) reader.Join(TimeSpan.FromSeconds(2));
    }

    private IReadOnlyList<WireValue> Values(uint command, byte[] payload) =>
        Request(command, payload) is (true, var r) ? Wire.Values(r) : [];

    private static int U16(byte[] b, int offset) => b[offset] | b[offset + 1] << 8;

    private void Send(uint command, ushort seq, ushort seqReply, uint flags, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > Wire.MaxPayload) throw new ArgumentException($"a payload of {payload.Length} bytes", nameof(payload));
        var packet = Wire.Encode(command, seq, seqReply, flags, payload);
        Exception? failed = null;
        lock (sendLock)
        {
            trace?.Invoke($"wire -> 0x{command:X} seq {seq} reply-to {seqReply} flags 0x{flags:X} size {payload.Length}");
            try
            {
                stream.Write(packet);
                stream.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException) { failed = e; }
        }
        // outside the lock: Closed's handlers may send
        if (failed is null) return;
        Close();
        throw new IOException("the debugger connection has ended", failed);
    }

    // Frames packets until the stream ends or breaks; a malformed packet ends the connection, since its framing is lost
    private void Read()
    {
        var header = new byte[Wire.HeaderSize];
        try
        {
            while (true)
            {
                stream.ReadExactly(header);
                var h = Wire.DecodeHeader(header);
                var payload = new byte[h.Size];
                stream.ReadExactly(payload);
                trace?.Invoke($"wire <- 0x{h.Command:X} seq {h.Seq} reply-to {h.SeqReply} flags 0x{h.Flags:X} size {h.Size}");
                Dispatch(h, payload);
            }
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or ObjectDisposedException or InvalidDataException or SocketException)
        {
            trace?.Invoke($"wire: {e.Message}");
        }
        finally { Close(); }
    }

    private void Dispatch(Header h, byte[] payload)
    {
        if (h.IsReply)
        {
            TaskCompletionSource<(Header, byte[])>? waiting;
            lock (pending) pending.TryGetValue(h.SeqReply, out waiting);
            waiting?.TrySetResult((h, payload));
            return;
        }
        try
        {
            switch (h.Command)
            {
                case Wire.BreakpointHit when payload.Length >= BreakpointDef.ByteCount: BreakpointHit?.Invoke(BreakpointDef.Decode(payload)); break;
                case Wire.BreakpointHit: trace?.Invoke($"wire: a breakpoint hit of {payload.Length} bytes, dropped"); break;
                case Wire.Message: Message?.Invoke(Encoding.UTF8.GetString(payload)); break;
                default: TargetRequest?.Invoke(h, payload); break;
            }
        }
        // a handler's failure must not end the connection
        catch (Exception e) { trace?.Invoke($"wire: a handler of 0x{h.Command:X} failed: {e}"); }
    }

    private void Close()
    {
        List<TaskCompletionSource<(Header, byte[])>> waiting;
        lock (pending)
        {
            if (closed) return;
            closed = true;
            waiting = [.. pending.Values];
        }
        try { stream.Dispose(); }
        catch (Exception e) when (e is IOException or SocketException) { }
        foreach (var w in waiting) w.TrySetException(new IOException("the debugger connection has ended"));
        Closed?.Invoke();
    }
    #endregion

    #region Fields
    /// <summary>How long a request waits for its reply unless told otherwise.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The most definitions <see cref="SetBreakpoints"/> sends: what fits a packet the target receives.</summary>
    public const int MaxBreakpoints = (Wire.MaxPayload - 4) / BreakpointDef.ByteCount;

    // Monitor_ReadMemory's data per packet: the reply holds the error code and the data within WP_PACKET_SIZE
    private const uint MaxReadChunk = Wire.MaxPayload - 4;

    // A string window's size (Debugger.cpp): no string the target shows through one is longer
    private const uint MaxStringBytes = 1024 * 1024;

    private readonly Stream stream;

    private readonly Action<string>? trace;

    private readonly Thread reader;

    private readonly Lock sendLock = new();

    private readonly Dictionary<ushort, TaskCompletionSource<(Header, byte[])>> pending = [];

    private ushort lastSeq;

    private volatile bool closed;
    #endregion
}
