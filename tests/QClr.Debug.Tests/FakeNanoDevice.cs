namespace QClr.Debug.Tests;

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using QClr.Debug.NanoClr;
using Xunit;

/// <summary>
/// A scripted nanoCLR device behind a <see cref="FakeWireTarget"/>, for <see cref="NanoDebugger"/> tests: it answers the
/// commands the backend sends from its state (assemblies, threads, stacks, values, string memory), keeps the execution
/// conditions and the breakpoint list it was given, queues hits as the device does (a <c>BreakpointHit</c> event for the
/// first, every one through <c>BreakpointStatus</c>, the last flagged) and records what it handled.
/// </summary>
public sealed class FakeNanoDevice : IDisposable
{
    public FakeNanoDevice(Action<string>? record = null)
    {
        this.record = record;
        Target = new FakeWireTarget();
        Target.Serve(Answer);
    }

    public const uint Running = 0x400, Exited = 0x800;

    public FakeWireTarget Target { get; }

    public WireClient Client => Target.Client;

    // --- what the device answers

    /// <summary>Monitor_Authenticate's result; null answers with a NACK.</summary>
    public uint? AuthResult { get; set; } = Wire.AuthOk;

    /// <summary>Whether Ping is acknowledged.</summary>
    public bool PingAck { get; set; } = true;

    /// <summary>A program held before its assemblies load (no StateProgramRunning in the conditions).</summary>
    public bool Held { get; set; }

    /// <summary>Conditions OR'ed into every ChangeConditions reply.</summary>
    public uint ExtraConditions { get; set; }

    /// <summary>ChangeConditions answered with a NACK.</summary>
    public bool RefuseConditions { get; set; }

    public bool RefuseJmc { get; set; }

    /// <summary>The loaded assemblies: index (<see cref="Wire.Index"/> form, row 0) and name.</summary>
    public List<(uint Index, string Name)> Assemblies { get; } = [];

    /// <summary>Resolve_Type's names by type index.</summary>
    public ConcurrentDictionary<uint, string> Types { get; } = new();

    /// <summary>Resolve_Method's (type, name) by method index.</summary>
    public ConcurrentDictionary<uint, (uint Td, string Name)> Methods { get; } = new();

    /// <summary>Thread_List's pids.</summary>
    public uint[] Threads { get; set; } = [];

    /// <summary>Each thread's frames, outermost first (Thread_Stack); a pid without one is refused.</summary>
    public ConcurrentDictionary<uint, WireFrame[]> Stacks { get; } = new();

    /// <summary>A frame's argument and local counts (Stack_Info), by (pid, depth).</summary>
    public ConcurrentDictionary<(uint Pid, uint Depth), (uint Arguments, uint Locals)> FrameCounts { get; } = new();

    /// <summary>Value_GetStack replies by (pid, depth, kind, index); a slot without one answers no values.</summary>
    public ConcurrentDictionary<(uint Pid, uint Depth, uint Kind, uint Index), byte[]> StackValues { get; } = new();

    /// <summary>Value_GetField replies by (reference, offset, field index).</summary>
    public ConcurrentDictionary<(uint Reference, uint Offset, uint Fd), byte[]> Fields { get; } = new();

    /// <summary>Value_GetArray replies by (reference, index).</summary>
    public ConcurrentDictionary<(uint Reference, uint Index), byte[]> Elements { get; } = new();

    /// <summary>Thread_GetException replies by pid.</summary>
    public ConcurrentDictionary<uint, byte[]> Exceptions { get; } = new();

    /// <summary>String windows: bytes at an address (Monitor_ReadMemory).</summary>
    public ConcurrentDictionary<uint, byte[]> Memory { get; } = new();

    /// <summary>Hits to queue after each resume (answered first): the program ran into them.</summary>
    public Func<BreakpointDef[]?>? OnResume { get; set; }

    // --- what the device saw

    public ConcurrentQueue<byte[]> Tokens { get; } = new();

    public ConcurrentQueue<uint[]> Pings { get; } = new();

    public ConcurrentQueue<(uint Set, uint Reset)> ConditionChanges { get; } = new();

    /// <summary>Every breakpoint list the backend installed, in order.</summary>
    public ConcurrentQueue<BreakpointDef[]> BreakpointLists { get; } = new();

    public BreakpointDef[] Installed => BreakpointLists.LastOrDefault() ?? [];

    public ConcurrentQueue<(uint IsJmc, uint Kind, uint Index)> Jmc { get; } = new();

    public ConcurrentQueue<uint> Reboots { get; } = new();

    public int Resumes => Volatile.Read(ref resumes);

    public int Pauses => Volatile.Read(ref pauses);

    public int StatusRequests => Volatile.Read(ref statusRequests);

    /// <summary>Hits still queued (not yet taken by BreakpointStatus).</summary>
    public int QueuedHits
    {
        get { lock (hitGate) return hitQueue.Count; }
    }

    /// <summary>Waits until the device has been resumed <paramref name="count"/> times in all.</summary>
    public void WaitForResumes(int count) =>
        Assert.True(SpinWait.SpinUntil(() => Resumes >= count, Waits.Long), $"resumed {Resumes} times, not {count}");

    /// <summary>Waits until <see cref="BreakpointLists"/> has <paramref name="count"/> lists.</summary>
    public BreakpointDef[] WaitForBreakpointList(int count)
    {
        Assert.True(SpinWait.SpinUntil(() => BreakpointLists.Count >= count, Waits.Long), $"{BreakpointLists.Count} breakpoint lists, not {count}");
        return BreakpointLists.ElementAt(count - 1);
    }

    /// <summary>Commands the device never answers (the client's request times out).</summary>
    public ConcurrentDictionary<uint, bool> Silent { get; } = new();

    /// <summary>The program stops at <paramref name="hits"/>: all queued, the first reported by a BreakpointHit event.</summary>
    public void Hit(params BreakpointDef[] hits)
    {
        Queue(hits);
        SendHitEvent(hits[0]);
    }

    /// <summary>Queues hits without their event (it is still on its way).</summary>
    public void Queue(params BreakpointDef[] hits)
    {
        lock (hitGate)
            foreach (var h in hits) hitQueue.Enqueue(h);
    }

    /// <summary>A BreakpointHit event alone (whatever the queue holds).</summary>
    public void SendHitEvent(BreakpointDef hit)
    {
        var payload = new byte[BreakpointDef.ByteCount];
        hit.Encode(payload);
        Target.Send(Wire.BreakpointHit, (ushort)Interlocked.Increment(ref seq), 0, 0, payload);
    }

    /// <summary>A request of the device's own (a CLR restart's Ping).</summary>
    public void SendRequest(uint command, byte[] payload) =>
        Target.Send(command, (ushort)Interlocked.Increment(ref seq), 0, 0, payload);

    public void Dispose() => Target.Dispose();

    private (bool Ack, byte[] Payload)? Answer(WirePacket p)
    {
        var w = Enumerable.Range(0, p.Payload.Length / 4).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(p.Payload.AsSpan(i * 4))).ToArray();
        uint At(int i) => i < w.Length ? w[i] : 0;
        if (Silent.ContainsKey(p.Command))
        {
            Record($"silent 0x{p.Command:X}");
            return null;
        }
        switch (p.Command)
        {
            case Wire.Ping:
                Pings.Enqueue(w);
                Record("Ping");
                return PingAck ? (true, Wire.Words(Wire.PingSourceClr, 0)) : (false, []);
            case Wire.Authenticate:
                Tokens.Enqueue(p.Payload[4..]);
                Record("Authenticate");
                return AuthResult is { } a ? (true, Wire.Words(a)) : (false, []);
            case Wire.ChangeConditions:
                return ChangeConditions(p, At(0), At(1));
            case Wire.Breakpoints:
                var defs = Enumerable.Range(0, (p.Payload.Length - 4) / BreakpointDef.ByteCount)
                                     .Select(i => BreakpointDef.Decode(p.Payload.AsSpan(4 + i * BreakpointDef.ByteCount))).ToArray();
                Record($"Breakpoints {defs.Length}");
                BreakpointLists.Enqueue(defs);
                return (true, []);
            case Wire.BreakpointStatus:
                Interlocked.Increment(ref statusRequests);
                var reply = new byte[BreakpointDef.ByteCount];
                lock (hitGate)
                    if (hitQueue.TryDequeue(out var hit))
                        (hitQueue.Count == 0 ? hit with { Flags = (ushort)(hit.Flags | BreakpointDef.FlagLast) } : hit).Encode(reply);
                return (true, reply);
            case Wire.Assemblies:
                Record("Assemblies");
                return (true, Wire.Words([.. Assemblies.Select(x => x.Index)]));
            case Wire.ResolveAssembly:
                Record($"ResolveAssembly 0x{At(0):X8}");
                return Assemblies.FirstOrDefault(x => x.Index == At(0)) is { Name: { } name }
                    ? (true, [.. Wire.Words(0, 0x00020001, 0x00040003), .. Encoding.UTF8.GetBytes(name), 0]) : (false, []);
            case Wire.ResolveType:
                return Types.TryGetValue(At(0), out var type) ? (true, [.. Encoding.UTF8.GetBytes(type), 0]) : (false, []);
            case Wire.ResolveMethod:
                return Methods.TryGetValue(At(0), out var method) ? (true, [.. Wire.Words(method.Td), .. Encoding.UTF8.GetBytes(method.Name), 0]) : (false, []);
            case Wire.ThreadList:
                Record("ThreadList");
                var threads = Threads;
                return (true, Wire.Words([(uint)threads.Length, .. threads]));
            case Wire.ThreadStack:
                return Stacks.TryGetValue(At(0), out var frames)
                    ? (true, Wire.Words([(uint)frames.Length, 0, 0, .. frames.SelectMany(f => new[] { f.Md, f.IP })])) : (false, []);
            case Wire.StackInfo:
                if (!Stacks.TryGetValue(At(0), out var stack) || At(1) >= stack.Length) return (false, []);
                var counts = FrameCounts.GetValueOrDefault((At(0), At(1)));
                return (true, Wire.Words(stack[At(1)].Md, stack[At(1)].IP, counts.Arguments, counts.Locals, 0));
            case Wire.ValueGetStack:
                return (true, StackValues.GetValueOrDefault((At(0), At(1), At(2), At(3)), []));
            case Wire.ValueGetField:
                return (true, Fields.GetValueOrDefault((At(0), At(1), At(2)), []));
            case Wire.ValueGetArray:
                return (true, Elements.GetValueOrDefault((At(0), At(1)), []));
            case Wire.ThreadGetException:
                return (true, Exceptions.GetValueOrDefault(At(0), []));
            case Wire.ReadMemory:
                var (address, length) = (At(0), At(1));
                foreach (var (start, bytes) in Memory)
                    if (address >= start && address + length <= start + bytes.Length)
                        return (true, [.. Wire.Words(Wire.MemoryOk), .. bytes.AsSpan((int)(address - start), (int)length)]);
                return (true, Wire.Words(0));
            case Wire.SetJmc:
                Jmc.Enqueue((At(0), At(1), At(2)));
                Record($"SetJmc 0x{At(2):X8}");
                return (!RefuseJmc, []);
            case Wire.Reboot:
                Reboots.Enqueue(At(0));
                Record("Reboot");
                return (true, []);
            default:
                return (false, []);
        }
    }

    // Resumes are answered before the hits OnResume queues are sent, as on the device
    private (bool, byte[])? ChangeConditions(WirePacket p, uint set, uint reset)
    {
        ConditionChanges.Enqueue((set, reset));
        if (RefuseConditions) return (false, []);
        uint now;
        lock (hitGate)
        {
            conditions = (conditions | set) & ~reset;
            now = conditions | (Held ? 0 : Running) | ExtraConditions;
        }
        if ((reset & Wire.ConditionStopped) == 0)
        {
            if ((set & Wire.ConditionStopped) != 0)
            {
                Interlocked.Increment(ref pauses);
                Record("Pause");
            }
            else Record($"Conditions +0x{set:X} -0x{reset:X}");
            return (true, Wire.Words(now));
        }
        Record(reset == Wire.ConditionStopped ? "Resume" : $"Resume -0x{reset:X}");
        Target.Reply(p, Wire.Words(now));
        Interlocked.Increment(ref resumes);
        if (OnResume?.Invoke() is { Length: > 0 } hits) Hit(hits);
        return null;
    }

    private void Record(string entry) => record?.Invoke("device " + entry);

    private readonly Action<string>? record;

    private readonly Lock hitGate = new();

    private readonly Queue<BreakpointDef> hitQueue = new();

    private uint conditions;

    private int resumes, pauses, statusRequests, seq;
}

/// <summary><c>Debugging_Value</c> records (180 bytes, nanoCLR_Debugging.h) built field by field for the fake device's replies.</summary>
public static class NanoValues
{
    public static byte[] Value(uint dataType, uint reference = 0, byte[]? builtin = null, uint td = 0, uint bytesInString = 0,
                               uint charsInString = 0, uint arrayLength = 0, uint arrayDepth = 0, uint arrayTd = 0)
    {
        var b = new byte[WireValue.ByteCount];
        BinaryPrimitives.WriteUInt32LittleEndian(b, reference);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), dataType);
        builtin?.AsSpan(0, Math.Min(builtin.Length, 128)).CopyTo(b.AsSpan(16));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(144), bytesInString);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(148), charsInString);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(152), td);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(160), arrayLength);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(164), arrayDepth);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(168), arrayTd);
        return b;
    }

    public static byte[] I4(int v, uint td = 0) => Value(WireValue.I4, builtin: BitConverter.GetBytes(v), td: td);

    /// <summary>A string: its preview when under 128 bytes, else a cut preview and its window at <paramref name="window"/>.</summary>
    public static byte[] Str(string text, uint window = 0)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Value(WireValue.String, reference: 0x500, builtin: bytes, bytesInString: (uint)bytes.Length,
                     charsInString: bytes.Length < 128 ? 0 : window);
    }

    /// <summary>A null reference: only the slot.</summary>
    public static byte[] Null(uint td = 0) => Value(WireValue.Object, td: td);

    /// <summary>A reference: the slot, then the object.</summary>
    public static byte[] Ref(byte[] obj) => [.. Value(WireValue.Object), .. obj];

    public static byte[] Object(uint reference, uint td) => Ref(Value(WireValue.Class, reference, td: td));
}
