namespace QClr.Debug.Tests;

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using QClr.Debug.NanoClr;

/// <summary>A packet as the fake target parsed it, with its CRC fields, independently of <see cref="Wire.DecodeHeader"/>.</summary>
public sealed record WirePacket(uint CrcHeader, uint CrcData, uint Command, ushort Seq, ushort SeqReply, uint Flags, byte[] Payload)
{
    public Header Header => new(Command, Seq, SeqReply, Flags, Payload.Length);
}

/// <summary>
/// A nanoCLR wire-protocol target for <see cref="WireClient"/> tests, over a loopback TCP pair: it parses what the
/// client sends (WireProtocol.h's 32-byte header, read field by field here rather than through <see cref="Wire"/>) and
/// answers scripted replies, either by hand (<see cref="Next"/>, <see cref="Reply"/>) or from a <see cref="Serve"/>
/// function on its reader thread.
/// </summary>
public sealed class FakeWireTarget : IDisposable
{
    public FakeWireTarget(Action<string>? trace = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            clientTcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            clientTcp.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            targetTcp = listener.AcceptTcpClient();
            targetTcp.NoDelay = true;
        }
        finally { listener.Stop(); }
        target = targetTcp.GetStream();
        reader = new Thread(Read) { IsBackground = true, Name = "fake-target" };
        reader.Start();
        Client = new WireClient(clientTcp.GetStream(), trace);
    }

    public WireClient Client { get; }

    /// <summary>Every packet the client sent, in order.</summary>
    public ConcurrentQueue<WirePacket> Seen { get; } = new();

    /// <summary>Whether the client's end of the connection has closed (the target read its end of stream).</summary>
    public ManualResetEventSlim ClientGone { get; } = new();

    /// <summary>The next packet the client sent; throws if none comes within <see cref="Waits.Long"/>.</summary>
    public WirePacket Next() =>
        incoming.TryTake(out var p, Waits.Long) ? p : throw new TimeoutException("the client sent nothing");

    /// <summary>The next packet within <paramref name="wait"/>, or null.</summary>
    public WirePacket? TryNext(TimeSpan wait) => incoming.TryTake(out var p, wait) ? p : null;

    /// <summary>Answers each request on the reader thread: (ack, payload), or null to stay silent.</summary>
    public void Serve(Func<WirePacket, (bool Ack, byte[] Payload)?> answer) => serve = answer;

    /// <summary>
    /// Answers Debugging_Execution_BreakpointStatus as the device does, from a queue of hits (Execution.cpp
    /// StopOnBreakpoint/DequeueActiveBreakpoint, Debugger.cpp Debugging_Execution_BreakpointStatus): the hit the
    /// BreakpointHit event reported stays at the front; each request dequeues the front, the one that empties the queue
    /// with c_LAST_BREAKPOINT OR'ed in; an empty queue answers 36 zero bytes, acknowledged. Other commands go unanswered.
    /// </summary>
    public void ServeHitQueue(params BreakpointDef[] queued)
    {
        var queue = new Queue<BreakpointDef>(queued);
        Serve(p =>
        {
            if (p.Command != Wire.BreakpointStatus) return null;
            var reply = new byte[BreakpointDef.ByteCount];
            if (queue.TryDequeue(out var hit))
                (queue.Count == 0 ? hit with { Flags = (ushort)(hit.Flags | BreakpointDef.FlagLast) } : hit).Encode(reply);
            return (true, reply);
        });
    }

    public void Reply(WirePacket request, byte[] payload, bool ack = true) =>
        Send(request.Command, 0, request.Seq, Wire.FlagReply | (ack ? Wire.FlagAck : Wire.FlagNack), payload);

    public void Send(uint command, ushort seq, ushort seqReply, uint flags, byte[] payload) =>
        SendRaw(Packet(command, seq, seqReply, flags, payload));

    public void SendRaw(byte[] bytes)
    {
        lock (sendLock)
        {
            target.Write(bytes);
            target.Flush();
        }
    }

    /// <summary>Closes the target's end, as a runner that exits.</summary>
    public void Close() => targetTcp.Close();

    public void Dispose()
    {
        Client.Dispose();
        targetTcp.Dispose();
        clientTcp.Dispose();
        reader.Join(Waits.Long);
    }

    /// <summary>A packet built field by field (tools/nf_debug_test.py's HEADER: "&lt;8sIIIHHII").</summary>
    public static byte[] Packet(uint command, ushort seq, ushort seqReply, uint flags, byte[] payload, uint? size = null)
    {
        var b = new byte[32 + payload.Length];
        Encoding.ASCII.GetBytes("NFPKTV1\0").CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), command);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(20), seq);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(22), seqReply);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(28), size ?? (uint)payload.Length);
        payload.CopyTo(b, 32);
        return b;
    }

    private void Read()
    {
        var header = new byte[32];
        try
        {
            while (true)
            {
                target.ReadExactly(header);
                if (Encoding.ASCII.GetString(header, 0, 8) != "NFPKTV1\0") throw new InvalidDataException("bad marker from the client");
                var payload = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28))];
                target.ReadExactly(payload);
                var p = new WirePacket(BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)), BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12)),
                                       BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16)), BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(20)),
                                       BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(22)), BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24)),
                                       payload);
                Seen.Enqueue(p);
                if (serve is { } answer && (p.Flags & Wire.FlagReply) == 0)
                {
                    if (answer(p) is { } a) Reply(p, a.Payload, a.Ack);
                }
                else incoming.Add(p);
            }
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or ObjectDisposedException or SocketException or InvalidDataException) { }
        finally { ClientGone.Set(); }
    }

    private readonly TcpClient clientTcp;

    private readonly TcpClient targetTcp;

    private readonly NetworkStream target;

    private readonly Thread reader;

    private readonly Lock sendLock = new();

    private readonly BlockingCollection<WirePacket> incoming = new();

    private volatile Func<WirePacket, (bool Ack, byte[] Payload)?>? serve;
}
