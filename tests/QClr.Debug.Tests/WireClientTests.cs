namespace QClr.Debug.Tests;

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;

/// <summary>
/// <see cref="WireClient"/> against <see cref="FakeWireTarget"/> (task 0014, "NanoDebugger's wire client"): framing,
/// sequence matching, timeouts, the connection's end, unsolicited packets, and each typed command's request bytes and
/// reply decoding (layouts from nanoCLR_Debugging.h).
/// </summary>
public sealed class WireClientTests
{
    private static async Task<(T Result, WirePacket Request)> Exchange<T>(FakeWireTarget t, Func<WireClient, T> call, byte[] reply, bool ack = true)
    {
        var task = Run(() => call(t.Client));
        var request = t.Next();
        t.Reply(request, reply, ack);
        return (await task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken), request);
    }

    private static Task<T> Run<T>(Func<T> call) => Task.Run(call, TestContext.Current.CancellationToken);

    private static byte[] Hit(BreakpointDef def)
    {
        var b = new byte[BreakpointDef.ByteCount];
        def.Encode(b);
        return b;
    }

    // A Debugging_Value: reference at 0, data type at 4, the string window at 144 (bytes) and 148 (address)
    private static byte[] Value(uint reference, uint dataType, uint bytesInString = 0, uint charsInString = 0)
    {
        var b = new byte[WireValue.ByteCount];
        BinaryPrimitives.WriteUInt32LittleEndian(b, reference);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), dataType);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(144), bytesInString);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(148), charsInString);
        return b;
    }

    private static void AssertSent(WirePacket request, uint command, byte[] payload)
    {
        Assert.Equal(command, request.Command);
        Assert.Equal(payload, request.Payload);
    }

    private static uint[] WordsOf(byte[] payload) =>
        Enumerable.Range(0, payload.Length / 4).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(i * 4))).ToArray();

    // --- framing and sequence numbers

    [Fact]
    public async Task Request_SendsAHeaderWithNewSeqAndNoFlags()
    {
        using var t = new FakeWireTarget();

        var (_, first) = await Exchange(t, c => c.Request(Wire.Ping, Wire.Words(1, 2)), []);
        var (_, second) = await Exchange(t, c => c.Request(Wire.ThreadList, []), []);

        Assert.Equal((Wire.Ping, (ushort)0, 0u, 0u, 0u), (first.Command, first.SeqReply, first.Flags, first.CrcHeader, first.CrcData));
        Assert.Equal(Wire.Words(1, 2), first.Payload);
        Assert.Equal(Wire.ThreadList, second.Command);
        Assert.Empty(second.Payload);
        Assert.NotEqual(first.Seq, second.Seq);
    }

    [Fact]
    public async Task Request_AckedReply_ReturnsAckAndPayload()
    {
        using var t = new FakeWireTarget();

        var ((ack, payload), _) = await Exchange(t, c => c.Request(Wire.Ping, []), [9, 8, 7]);

        Assert.True(ack);
        Assert.Equal([9, 8, 7], payload);
    }

    [Fact]
    public async Task Request_NackReply_ReturnsNotAckWithItsPayload()
    {
        using var t = new FakeWireTarget();

        var ((ack, payload), _) = await Exchange(t, c => c.Request(Wire.ReadMemory, []), [5], ack: false);

        Assert.False(ack);
        Assert.Equal([5], payload);
    }

    [Fact]
    public async Task Request_RepliesOutOfOrder_EachGoesToItsOwnRequest()
    {
        using var t = new FakeWireTarget();
        var a = Run(() => t.Client.Request(Wire.ResolveType, Wire.Words(1)));
        var first = t.Next();
        var b = Run(() => t.Client.Request(Wire.ResolveType, Wire.Words(2)));
        var second = t.Next();

        t.Reply(second, Wire.Words(WordsOf(second.Payload)[0] + 100));
        Assert.Equal(Wire.Words(102), (await b.WaitAsync(Waits.Long, TestContext.Current.CancellationToken)).Payload);
        Assert.False(a.IsCompleted);
        t.Reply(first, Wire.Words(WordsOf(first.Payload)[0] + 100));

        Assert.Equal(Wire.Words(101), (await a.WaitAsync(Waits.Long, TestContext.Current.CancellationToken)).Payload);
    }

    [Fact]
    public async Task Request_FromSeveralThreads_EachGetsItsOwnReply()
    {
        using var t = new FakeWireTarget();
        t.Serve(p => (true, Enumerable.Reverse(p.Payload).ToArray()));

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(thread => Run(() =>
            Enumerable.Range(0, 25).All(i =>
            {
                var payload = Wire.Words((uint)thread, (uint)i);
                return t.Client.Request(Wire.Ping, payload).Payload.SequenceEqual(Enumerable.Reverse(payload));
            })))).WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.All(results, r => Assert.True(r));
        Assert.Equal(200, t.Seen.Select(p => p.Seq).Distinct().Count());
    }

    [Fact]
    public async Task Request_NoReplyInTime_IsTimeoutAndALateReplyIsIgnored()
    {
        using var t = new FakeWireTarget();
        var late = Run(() => t.Client.Request(Wire.Ping, Wire.Words(1), TimeSpan.FromMilliseconds(200)));
        var unanswered = t.Next();

        await Assert.ThrowsAsync<TimeoutException>(() => late.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
        t.Reply(unanswered, Wire.Words(0xBAD));
        var (result, _) = await Exchange(t, c => c.Request(Wire.Ping, Wire.Words(2)), Wire.Words(0x600D));

        Assert.Equal(Wire.Words(0x600D), result.Payload);
        Assert.False(t.Client.IsClosed);
    }

    [Fact]
    public void Request_PayloadOver1024_IsRefusedAndNothingIsSent()
    {
        using var t = new FakeWireTarget();

        Assert.Throws<ArgumentException>(() => t.Client.Request(Wire.Ping, new byte[Wire.MaxPayload + 1]));

        Assert.Null(t.TryNext(Waits.Quiet));
        Assert.False(t.Client.IsClosed);
    }

    [Fact]
    public async Task Request_PayloadOf1024_IsSent()
    {
        using var t = new FakeWireTarget();

        var (_, request) = await Exchange(t, c => c.Request(Wire.Ping, new byte[Wire.MaxPayload]), []);

        Assert.Equal(Wire.MaxPayload, request.Payload.Length);
    }

    [Fact]
    public async Task Request_AfterARefusedPayload_StillWorks()
    {
        using var t = new FakeWireTarget();
        Assert.Throws<ArgumentException>(() => t.Client.Request(Wire.Ping, new byte[2000]));

        var ((ack, _), request) = await Exchange(t, c => c.Request(Wire.Ping, Wire.Words(3)), []);

        Assert.True(ack);
        Assert.Equal(Wire.Words(3), request.Payload);
    }

    // --- the connection's end

    [Fact]
    public async Task Request_ConnectionClosesWhileWaiting_IsIOExceptionAndClosedIsRaisedOnce()
    {
        using var t = new FakeWireTarget();
        var closedCount = 0;
        using var closed = new ManualResetEventSlim();
        t.Client.Closed += () => { Interlocked.Increment(ref closedCount); closed.Set(); };
        var waiting = Run(() => t.Client.Request(Wire.Ping, []));
        t.Next();

        t.Close();

        await Assert.ThrowsAsync<IOException>(() => waiting.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
        Assert.True(closed.Wait(Waits.Long, TestContext.Current.CancellationToken));
        Assert.True(t.Client.IsClosed);
        t.Client.Dispose();
        Thread.Sleep(Waits.Quiet);
        Assert.Equal(1, Volatile.Read(ref closedCount));
    }

    [Fact]
    public void Request_AfterTheConnectionClosed_IsIOException()
    {
        using var t = new FakeWireTarget();
        using var closed = new ManualResetEventSlim();
        t.Client.Closed += closed.Set;
        t.Close();
        Assert.True(closed.Wait(Waits.Long, TestContext.Current.CancellationToken));

        Assert.Throws<IOException>(() => t.Client.Request(Wire.Ping, []));
        Assert.Throws<IOException>(() => t.Client.Ping());
    }

    [Fact]
    public void Dispose_RaisesClosedOnceAndClosesTheConnection()
    {
        using var t = new FakeWireTarget();
        var closedCount = 0;
        t.Client.Closed += () => Interlocked.Increment(ref closedCount);

        t.Client.Dispose();
        t.Client.Dispose();

        Assert.True(t.Client.IsClosed);
        Assert.True(t.ClientGone.Wait(Waits.Long, TestContext.Current.CancellationToken));
        Assert.Equal(1, closedCount);
        Assert.Throws<IOException>(() => t.Client.Request(Wire.Ping, []));
    }

    [Fact]
    public async Task MalformedHeader_EndsTheConnectionAndFailsTheWaitingRequest()
    {
        using var t = new FakeWireTarget();
        using var closed = new ManualResetEventSlim();
        t.Client.Closed += closed.Set;
        var waiting = Run(() => t.Client.Request(Wire.Ping, []));
        t.Next();

        t.SendRaw(Encoding.ASCII.GetBytes("GARBAGE!".PadRight(Wire.HeaderSize, 'x')));

        Assert.True(closed.Wait(Waits.Long, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<IOException>(() => waiting.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
        Assert.True(t.ClientGone.Wait(Waits.Long, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void HeaderWithAPayloadOver1MiB_EndsTheConnection()
    {
        using var t = new FakeWireTarget();
        using var closed = new ManualResetEventSlim();
        t.Client.Closed += closed.Set;

        t.SendRaw(FakeWireTarget.Packet(Wire.Message, 1, 0, 0, [], size: Wire.MaxIncomingPayload + 1));

        Assert.True(closed.Wait(Waits.Long, TestContext.Current.CancellationToken));
        Assert.True(t.Client.IsClosed);
    }

    [Fact]
    public void MessageOver1024Bytes_IsReceived()
    {
        // the target caps what it receives, not what it sends
        using var t = new FakeWireTarget();
        var messages = new BlockingCollection<string>();
        t.Client.Message += messages.Add;
        var text = new string('m', 5000);

        t.Send(Wire.Message, 1, 0, 0, Encoding.UTF8.GetBytes(text));

        Assert.True(messages.TryTake(out var received, Waits.Long));
        Assert.Equal(text, received);
        Assert.False(t.Client.IsClosed);
    }

    [Fact]
    public void ShortBreakpointHit_IsDroppedAndRaisesNothing()
    {
        using var t = new FakeWireTarget();
        var raised = 0;
        t.Client.BreakpointHit += _ => Interlocked.Increment(ref raised);
        t.Client.TargetRequest += (_, _) => Interlocked.Increment(ref raised);
        var messages = new BlockingCollection<string>();
        t.Client.Message += messages.Add;

        t.Send(Wire.BreakpointHit, 1, 0, 0, new byte[BreakpointDef.ByteCount - 1]);
        t.Send(Wire.Message, 2, 0, 0, "after"u8.ToArray());

        Assert.True(messages.TryTake(out _, Waits.Long)); // the hit before it has been dispatched
        Assert.Equal(0, raised);
        Assert.False(t.Client.IsClosed);
    }

    [Fact]
    public void Request_FromAnEventHandler_IsInvalidOperationAndTheClientStaysUsable()
    {
        using var t = new FakeWireTarget();
        var failures = new BlockingCollection<Exception?>();
        t.Client.BreakpointHit += _ =>
        {
            try
            {
                t.Client.Ping();
                failures.Add(null);
            }
            catch (Exception e) { failures.Add(e); }
        };
        t.Serve(p => (true, Wire.Words(Wire.PingSourceClr, 0x77)));

        t.Send(Wire.BreakpointHit, 1, 0, 0, Hit(HardHit));

        Assert.True(failures.TryTake(out var failure, Waits.Long));
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Empty(t.Seen); // refused before anything was sent
        Assert.Equal(0x77u, t.Client.Ping());
        Assert.False(t.Client.IsClosed);
    }

    // --- unsolicited packets

    [Fact]
    public void BreakpointHit_IsRaisedWithTheDecodedDefOnTheReaderThread()
    {
        using var t = new FakeWireTarget();
        var hits = new BlockingCollection<(BreakpointDef Def, string? Thread)>();
        t.Client.BreakpointHit += d => hits.Add((d, Thread.CurrentThread.Name));
        var def = new BreakpointDef(3, BreakpointDef.FlagHard, 5, 1, 0, 0, Wire.Index(1, 5), 0x2A, 0, 0);

        t.Send(Wire.BreakpointHit, 40, 0, 0, Hit(def));

        Assert.True(hits.TryTake(out var hit, Waits.Long));
        Assert.Equal(def, hit.Def);
        Assert.Equal("nanoclr-wire", hit.Thread);
    }

    [Fact]
    public void Message_IsRaisedWithItsUtf8Text()
    {
        using var t = new FakeWireTarget();
        var messages = new BlockingCollection<string>();
        t.Client.Message += messages.Add;

        t.Send(Wire.Message, 41, 0, 0, Encoding.UTF8.GetBytes("[DBGT] é tick 3\n"));

        Assert.True(messages.TryTake(out var text, Waits.Long));
        Assert.Equal("[DBGT] é tick 3\n", text);
    }

    [Fact]
    public void OtherCommand_IsRaisedAsTargetRequestWithItsHeaderAndPayload()
    {
        using var t = new FakeWireTarget();
        var requests = new BlockingCollection<(Header Header, byte[] Payload)>();
        t.Client.TargetRequest += (h, p) => requests.Add((h, p));
        var hits = 0;
        t.Client.BreakpointHit += _ => Interlocked.Increment(ref hits);

        t.Send(Wire.Ping, 77, 0, 0, Wire.Words(Wire.PingSourceClr, 0));

        Assert.True(requests.TryTake(out var r, Waits.Long));
        Assert.Equal(new Header(Wire.Ping, 77, 0, 0, 8), r.Header);
        Assert.Equal(Wire.Words(Wire.PingSourceClr, 0), r.Payload);
        Assert.Equal(0, hits);
    }

    [Fact]
    public void UnmatchedReply_RaisesNothing()
    {
        using var t = new FakeWireTarget();
        var raised = 0;
        t.Client.TargetRequest += (_, _) => Interlocked.Increment(ref raised);
        t.Client.BreakpointHit += _ => Interlocked.Increment(ref raised);

        t.Send(Wire.BreakpointHit, 0, 999, Wire.FlagReply | Wire.FlagAck, new byte[BreakpointDef.ByteCount]);
        Thread.Sleep(Waits.Quiet);

        Assert.Equal(0, raised);
        Assert.False(t.Client.IsClosed);
    }

    [Fact]
    public async Task HandlerThatThrows_DoesNotEndTheReader()
    {
        using var t = new FakeWireTarget();
        var messages = new BlockingCollection<string>();
        t.Client.BreakpointHit += _ => throw new InvalidOperationException("a broken handler");
        t.Client.Message += m => { messages.Add(m); throw new IOException("another"); };

        t.Send(Wire.BreakpointHit, 1, 0, 0, new byte[BreakpointDef.ByteCount]);
        t.Send(Wire.Message, 2, 0, 0, "one"u8.ToArray());
        t.Send(Wire.Message, 3, 0, 0, "two"u8.ToArray());

        Assert.True(messages.TryTake(out var one, Waits.Long));
        Assert.True(messages.TryTake(out var two, Waits.Long));
        Assert.Equal(("one", "two"), (one, two));
        var ((ack, _), _) = await Exchange(t, c => c.Request(Wire.Ping, []), []);
        Assert.True(ack);
        Assert.False(t.Client.IsClosed);
    }

    [Theory]
    [InlineData(true, Wire.FlagReply | Wire.FlagAck)]
    [InlineData(false, Wire.FlagReply | Wire.FlagNack)]
    public void Reply_ToATargetRequest_CarriesItsSeqAndTheReplyFlags(bool ack, uint flags)
    {
        using var t = new FakeWireTarget();
        t.Client.TargetRequest += (h, _) => t.Client.Reply(h, Wire.Words(Wire.PingSourceHost, 0), ack);

        t.Send(Wire.Ping, 77, 0, 0, Wire.Words(Wire.PingSourceClr, 0));
        var reply = t.Next();

        Assert.Equal((Wire.Ping, (ushort)0, (ushort)77, flags), (reply.Command, reply.Seq, reply.SeqReply, reply.Flags));
        Assert.Equal(Wire.Words(Wire.PingSourceHost, 0), reply.Payload);
    }

    // --- typed commands

    [Fact]
    public async Task Ping_SendsSourceHostAndFlagsAndReturnsTheTargetsFlags()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.Ping(), Wire.Words(Wire.PingSourceClr, 0x1234));

        Assert.Equal(Wire.Ping, request.Command);
        Assert.Equal(Wire.Words(Wire.PingSourceHost, Wire.PingStop), request.Payload);
        Assert.Equal(0x1234u, result);
    }

    [Fact]
    public async Task Ping_ShortReply_IsNull()
    {
        using var t = new FakeWireTarget();

        var (result, _) = await Exchange(t, c => c.Ping(0), Wire.Words(Wire.PingSourceClr));

        Assert.Null(result);
    }

    [Fact]
    public async Task Authenticate_SendsTheLengthPrefixedTokenAndReturnsTheResult()
    {
        using var t = new FakeWireTarget();
        var token = Encoding.ASCII.GetBytes("0123abcd");

        var (result, request) = await Exchange(t, c => c.Authenticate(token), Wire.Words(Wire.AuthFailed));

        Assert.Equal(Wire.Authenticate, request.Command);
        Assert.Equal(Convert.FromHexString("08000000").Concat(token), request.Payload);
        Assert.Equal(Wire.AuthFailed, result);
    }

    [Fact]
    public async Task Authenticate_Nack_IsNull()
    {
        using var t = new FakeWireTarget();

        var (result, _) = await Exchange(t, c => c.Authenticate("x"u8), Wire.Words(Wire.AuthOk), ack: false);

        Assert.Null(result);
    }

    [Fact]
    public async Task ChangeConditions_SendsSetAndResetAndReturnsTheConditions()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.ChangeConditions(Wire.ConditionSourceLevelDebugging, 0), Wire.Words(0x90000000));

        Assert.Equal(Wire.ChangeConditions, request.Command);
        Assert.Equal(Wire.Words(0x10000000, 0), request.Payload);
        Assert.Equal(0x90000000u, result);
    }

    [Fact]
    public async Task ChangeConditions_Nack_IsNull()
    {
        using var t = new FakeWireTarget();

        var (result, _) = await Exchange(t, c => c.ChangeConditions(1, 0), Wire.Words(1), ack: false);

        Assert.Null(result);
    }

    [Fact]
    public async Task Resume_ResetsStopped()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.Resume(), Wire.Words(0));

        Assert.True(result);
        Assert.Equal(Wire.Words(0, 0x80000000), request.Payload);
    }

    [Fact]
    public async Task Pause_SetsStopped()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.Pause(), Wire.Words(0x80000000));

        Assert.True(result);
        Assert.Equal(Wire.Words(0x80000000, 0), request.Payload);
    }

    [Fact]
    public async Task SetBreakpoints_SendsAZeroWordThenEachDef()
    {
        using var t = new FakeWireTarget();
        BreakpointDef[] defs =
        [
            BreakpointDef.Event(1, BreakpointDef.FlagAssembliesLoaded),
            BreakpointDef.Hard(2, Wire.Index(1, 5), 0x2A),
            new(3, BreakpointDef.FlagStepOver | BreakpointDef.FlagStepOut, 7, 2, 0x10, 0x18, Wire.Index(1, 6), 0, 0, 0),
        ];

        var (result, request) = await Exchange(t, c => c.SetBreakpoints(defs), []);

        Assert.True(result);
        Assert.Equal(Wire.Breakpoints, request.Command);
        Assert.Equal(4 + 3 * 36, request.Payload.Length);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(request.Payload));
        // the second def, read field by field (Debugging_Execution_BreakpointDef)
        var second = request.Payload.AsSpan(4 + 36, 36);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(second));
        Assert.Equal(0x0008, BinaryPrimitives.ReadUInt16LittleEndian(second[2..]));
        Assert.Equal(0x7FFFFFFF, BinaryPrimitives.ReadInt32LittleEndian(second[4..]));
        Assert.Equal(0x01000005u, BinaryPrimitives.ReadUInt32LittleEndian(second[20..]));
        Assert.Equal(0x2Au, BinaryPrimitives.ReadUInt32LittleEndian(second[24..]));
        Assert.Equal(defs, Enumerable.Range(0, 3).Select(i => BreakpointDef.Decode(request.Payload.AsSpan(4 + i * 36))));
    }

    [Fact]
    public async Task SetBreakpoints_None_SendsTheZeroWordOnly()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.SetBreakpoints([]), [], ack: false);

        Assert.False(result);
        Assert.Equal(new byte[4], request.Payload);
    }

    [Fact]
    public void SetBreakpoints_OverAPacket_IsRefused()
    {
        using var t = new FakeWireTarget();
        var defs = Enumerable.Range(0, 29).Select(i => BreakpointDef.Hard((ushort)i, 1, 0)).ToList(); // 4 + 29 * 36 = 1048

        Assert.Throws<ArgumentException>(() => t.Client.SetBreakpoints(defs));
        Assert.Null(t.TryNext(Waits.Quiet));
        Assert.False(t.Client.IsClosed);
    }

    [Fact]
    public void MaxBreakpoints_IsWhatFitsAPacket() => Assert.Equal(28, WireClient.MaxBreakpoints); // (1024 - 4) / 36

    [Fact]
    public async Task SetBreakpoints_MaxBreakpoints_IsSent()
    {
        using var t = new FakeWireTarget();
        var defs = Enumerable.Range(0, WireClient.MaxBreakpoints).Select(i => BreakpointDef.Hard((ushort)i, 1, (uint)i)).ToList();

        var (result, request) = await Exchange(t, c => c.SetBreakpoints(defs), []);

        Assert.True(result);
        Assert.Equal(4 + 28 * 36, request.Payload.Length);
        Assert.Equal(defs, Enumerable.Range(0, 28).Select(i => BreakpointDef.Decode(request.Payload.AsSpan(4 + i * 36))));
    }

    [Fact]
    public async Task BreakpointStatus_ReturnsTheQueuedHit()
    {
        using var t = new FakeWireTarget();
        var def = new BreakpointDef(4, BreakpointDef.FlagStepOver, 9, 1, 0, 0, Wire.Index(1, 5), 0x30, 0, 0);

        var (result, request) = await Exchange(t, c => c.BreakpointStatus(), Hit(def));

        Assert.Equal(Wire.BreakpointStatus, request.Command);
        Assert.Empty(request.Payload);
        Assert.Equal(def, result);
    }

    [Fact]
    public async Task BreakpointStatus_ShortReply_IsNull()
    {
        using var t = new FakeWireTarget();

        var (result, _) = await Exchange(t, c => c.BreakpointStatus(), new byte[35]);

        Assert.Null(result);
    }

    // DrainHits against the device's queue (FakeWireTarget.ServeHitQueue): the event's own hit stays queued, the last
    // dequeued carries c_LAST_BREAKPOINT, an empty queue answers zeros
    private static readonly BreakpointDef HardHit = new(1, BreakpointDef.FlagHard, 5, 1, 0, 0, Wire.Index(1, 5), 0x2A, 0, 0);

    private static readonly BreakpointDef StepHit = new(2, BreakpointDef.FlagStepOver, 6, 2, 0x10, 0x18, Wire.Index(1, 6), 0x18, 0, 0);

    [Fact]
    public void DrainHits_TwoQueuedHits_ReturnsBothOldestFirstWithLastCleared()
    {
        using var t = new FakeWireTarget();
        t.ServeHitQueue(HardHit, StepHit);

        var hits = t.Client.DrainHits();

        Assert.Equal([HardHit, StepHit], hits);
        Assert.Equal(2, t.Seen.Count); // ended by the LAST flag, not by asking an empty queue
        Assert.All(t.Seen, p => Assert.Equal(Wire.BreakpointStatus, p.Command));
        Assert.All(t.Seen, p => Assert.Empty(p.Payload));
    }

    [Fact]
    public void DrainHits_LastFlagOnAHitWithOtherFlags_KeepsTheOtherFlags()
    {
        using var t = new FakeWireTarget();
        var stepOut = new BreakpointDef(3, BreakpointDef.FlagStepOut | BreakpointDef.FlagStepOver, 7, 1, 0, 0, Wire.Index(1, 4), 0x40, 0,
                                        BreakpointDef.DepthStepExceptionHandler);
        t.ServeHitQueue(stepOut);

        var hit = Assert.Single(t.Client.DrainHits());

        Assert.Equal(stepOut, hit);
        Assert.Equal(BreakpointDef.FlagStepOut | BreakpointDef.FlagStepOver, hit.Flags);
        Assert.Single(t.Seen);
    }

    [Fact]
    public void DrainHits_SingleHit_IsThatHitInOneRoundTrip()
    {
        using var t = new FakeWireTarget();
        t.ServeHitQueue(HardHit);

        Assert.Equal([HardHit], t.Client.DrainHits());
        Assert.Single(t.Seen);
    }

    [Fact]
    public void DrainHits_EmptyQueue_IsEmptyInOneRoundTrip()
    {
        using var t = new FakeWireTarget();
        t.ServeHitQueue();

        Assert.Empty(t.Client.DrainHits());
        Assert.Single(t.Seen);
    }

    [Fact]
    public void DrainHits_MoreThanMax_StopsAtMaxAndLeavesTheRestQueued()
    {
        using var t = new FakeWireTarget();
        var queued = Enumerable.Range(1, 6).Select(i => BreakpointDef.Hard((ushort)i, 1, (uint)i)).ToArray();
        t.ServeHitQueue(queued);

        var first = t.Client.DrainHits(max: 4);
        var rest = t.Client.DrainHits(max: 4);

        Assert.Equal(queued[..4], first);
        Assert.Equal(queued[4..], rest);
        Assert.Equal(6, t.Seen.Count);
    }

    [Fact]
    public void DrainHits_ZeroFlagsReplyAfterHits_Ends()
    {
        // not what the device sends (it marks the last hit), but a zero record ends the drain whatever came before
        using var t = new FakeWireTarget();
        var replies = new Queue<byte[]>([Hit(HardHit), new byte[BreakpointDef.ByteCount], Hit(StepHit)]);
        t.Serve(_ => (true, replies.Dequeue()));

        Assert.Equal([HardHit], t.Client.DrainHits());
        Assert.Equal(2, t.Seen.Count);
    }

    [Fact]
    public void DrainHits_Nack_IsEmpty()
    {
        using var t = new FakeWireTarget();
        t.Serve(_ => (false, []));

        Assert.Empty(t.Client.DrainHits());
        Assert.Single(t.Seen);
    }

    [Fact]
    public async Task Assemblies_ReturnsEachIndexWord()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.Assemblies(), [.. Wire.Words(0x01000000, 0x02000000), 0xEE]);

        Assert.Equal(Wire.Assemblies, request.Command);
        Assert.Equal([0x01000000u, 0x02000000u], result);
    }

    [Fact]
    public async Task Assemblies_Nack_IsEmpty()
    {
        using var t = new FakeWireTarget();

        var (result, _) = await Exchange(t, c => c.Assemblies(), Wire.Words(1), ack: false);

        Assert.Empty(result);
    }

    [Fact]
    public async Task ResolveAssembly_ReadsTheVersionAndTheNameAt12()
    {
        using var t = new FakeWireTarget();
        // flags u32, then major, minor, build, revision as u16, then the name
        var reply = Convert.FromHexString("FFFFFFFF" + "0100" + "0200" + "0300" + "0400").Concat("mscorlib\0\0\0"u8.ToArray()).ToArray();

        var (result, request) = await Exchange(t, c => c.ResolveAssembly(0x02000000), reply);

        Assert.Equal(Wire.ResolveAssembly, request.Command);
        Assert.Equal(Wire.Words(0x02000000), request.Payload);
        Assert.Equal(("mscorlib", new Version(1, 2, 3, 4)), result);
    }

    [Fact]
    public async Task ResolveAssembly_ShortReply_IsNull()
    {
        using var t = new FakeWireTarget();

        var (result, _) = await Exchange(t, c => c.ResolveAssembly(1), new byte[11]);

        Assert.Null(result);
    }

    [Fact]
    public async Task ResolveType_ReturnsTheName()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.ResolveType(0x01000003), "System.Object\0"u8.ToArray());

        AssertSent(request, Wire.ResolveType, Wire.Words(0x01000003));
        Assert.Equal("System.Object", result);
    }

    [Fact]
    public async Task ResolveType_EmptyReply_IsNull()
    {
        using var t = new FakeWireTarget();

        Assert.Null((await Exchange(t, c => c.ResolveType(1), [])).Result);
    }

    [Fact]
    public async Task ResolveMethod_ReadsTheTypeAndTheNameAt4()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.ResolveMethod(0x01000005), [.. Wire.Words(0x01000001), .. "Compute\0"u8]);

        AssertSent(request, Wire.ResolveMethod, Wire.Words(0x01000005));
        Assert.Equal((0x01000001u, "Compute"), result);
    }

    [Fact]
    public async Task ResolveMethod_ShortReply_IsNull()
    {
        using var t = new FakeWireTarget();

        Assert.Null((await Exchange(t, c => c.ResolveMethod(1), new byte[3])).Result);
    }

    [Fact]
    public async Task ResolveField_ReadsTheTypeTheOffsetAndTheNameAt8()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.ResolveField(0x01000001), [.. Wire.Words(0x01000000, 2), .. "B\0"u8]);

        AssertSent(request, Wire.ResolveField, Wire.Words(0x01000001));
        Assert.Equal((0x01000000u, 2u, "B"), result);
    }

    [Fact]
    public async Task ResolveField_ShortReply_IsNull()
    {
        using var t = new FakeWireTarget();

        Assert.Null((await Exchange(t, c => c.ResolveField(1), new byte[7])).Result);
    }

    [Fact]
    public async Task Threads_ReturnsTheCountedPids()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.Threads(), Wire.Words(2, 1, 5, 99));

        Assert.Equal(Wire.ThreadList, request.Command);
        Assert.Equal([1u, 5u], result);
    }

    [Fact]
    public async Task Threads_CountPastTheData_IsCut()
    {
        using var t = new FakeWireTarget();

        var (result, _) = await Exchange(t, c => c.Threads(), Wire.Words(10, 1, 5));

        Assert.Equal([1u, 5u], result);
    }

    [Fact]
    public async Task ThreadStack_ReturnsTheFramesOutermostFirstAsSent()
    {
        using var t = new FakeWireTarget();
        // num, status, flags, then (md, IP) per call; the target lists Main (depth 0) first
        var reply = Wire.Words(3, 0, 0, 0x01000004, 0x40, 0x01000005, 0x2A, 0x01000007, 0x03);

        var (result, request) = await Exchange(t, c => c.ThreadStack(7), reply);

        AssertSent(request, Wire.ThreadStack, Wire.Words(7));
        Assert.Equal([new WireFrame(0x01000004, 0x40), new WireFrame(0x01000005, 0x2A), new WireFrame(0x01000007, 0x03)], result);
    }

    [Fact]
    public async Task ThreadStack_ReplyOver1024Bytes_IsDecodedWhole()
    {
        using var t = new FakeWireTarget();
        var frames = Enumerable.Range(0, 200).Select(i => new WireFrame(Wire.Index(1, i % 9), (uint)i)).ToList();
        var reply = Wire.Words([200, 0, 0, .. frames.SelectMany(f => new[] { f.Md, f.IP })]); // 12 + 1600 bytes

        var (result, _) = await Exchange(t, c => c.ThreadStack(1), reply);

        Assert.True(reply.Length > Wire.MaxPayload);
        Assert.Equal(frames, result);
        Assert.False(t.Client.IsClosed);
    }

    [Fact]
    public async Task ThreadStack_CountPastTheData_IsCut()
    {
        using var t = new FakeWireTarget();

        var (result, _) = await Exchange(t, c => c.ThreadStack(1), Wire.Words(5, 0, 0, 0x01000004, 0x40));

        Assert.Equal([new WireFrame(0x01000004, 0x40)], result);
    }

    [Fact]
    public async Task ThreadStack_ShortReply_IsNull()
    {
        using var t = new FakeWireTarget();

        Assert.Null((await Exchange(t, c => c.ThreadStack(1), Wire.Words(0, 0))).Result);
    }

    [Fact]
    public async Task SuspendAndResumeThread_SendThePid()
    {
        using var t = new FakeWireTarget();

        var (suspended, suspend) = await Exchange(t, c => c.SuspendThread(4), []);
        var (resumed, resume) = await Exchange(t, c => c.ResumeThread(4), [], ack: false);

        Assert.True(suspended);
        Assert.False(resumed);
        AssertSent(suspend, Wire.ThreadSuspend, Wire.Words(4));
        AssertSent(resume, Wire.ThreadResume, Wire.Words(4));
    }

    [Fact]
    public async Task StackInfo_ReadsFiveWords()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.StackInfo(7, 1), Wire.Words(0x01000005, 0x2A, 1, 9, 2));

        AssertSent(request, Wire.StackInfo, Wire.Words(7, 1));
        Assert.Equal((0x01000005u, 0x2Au, 1u, 9u, 2u), result);
    }

    [Fact]
    public async Task StackInfo_ShortReply_IsNull()
    {
        using var t = new FakeWireTarget();

        Assert.Null((await Exchange(t, c => c.StackInfo(7, 1), Wire.Words(1, 2, 3, 4))).Result);
    }

    [Fact]
    public async Task StackValue_SendsPidDepthKindIndexAndReturnsTheSlotThenTheObject()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.StackValue(7, 1, Wire.StackLocal, 6),
                                               [.. Value(0x100, WireValue.Class), .. Value(0x200, WireValue.Class)]);

        AssertSent(request, Wire.ValueGetStack, Wire.Words(7, 1, 0, 6));
        Assert.Equal([0x100u, 0x200u], result.Select(v => v.Reference));
    }

    [Fact]
    public async Task StackValue_Nack_IsEmpty()
    {
        using var t = new FakeWireTarget();

        Assert.Empty((await Exchange(t, c => c.StackValue(7, 1, Wire.StackArgument, 0), Value(1, 1), ack: false)).Result);
    }

    [Fact]
    public async Task Field_SendsReferenceOffsetAndFieldIndex()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.Field(0x300, 1), Value(0x301, WireValue.I4));

        AssertSent(request, Wire.ValueGetField, Wire.Words(0x300, 1, 0));
        Assert.Equal(WireValue.I4, Assert.Single(result).DataType);
    }

    [Fact]
    public async Task Field_ByFieldIndex_SendsTheIndex()
    {
        using var t = new FakeWireTarget();

        var (_, request) = await Exchange(t, c => c.Field(0x300, 0, 0x01000001), Value(1, 1));

        Assert.Equal(Wire.Words(0x300, 0, 0x01000001), request.Payload);
    }

    [Fact]
    public async Task Element_SendsReferenceAndIndex()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.Element(0x400, 3), [.. Value(0x401, WireValue.String), .. Value(0x402, WireValue.String)]);

        AssertSent(request, Wire.ValueGetArray, Wire.Words(0x400, 3));
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task Block_SendsTheReference()
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.Block(0x500), Value(0x500, WireValue.String));

        AssertSent(request, Wire.ValueGetBlock, Wire.Words(0x500));
        Assert.Equal(0x500u, Assert.Single(result).Reference);
    }

    [Fact]
    public async Task ThreadObjectAndThreadException_SendThePid()
    {
        using var t = new FakeWireTarget();

        var (thread, get) = await Exchange(t, c => c.ThreadObject(3), Value(1, WireValue.Class));
        var (exception, getException) = await Exchange(t, c => c.ThreadException(3), []);

        Assert.Single(thread);
        Assert.Empty(exception);
        AssertSent(get, Wire.ThreadGet, Wire.Words(3));
        AssertSent(getException, Wire.ThreadGetException, Wire.Words(3));
    }

    // Serves Monitor_ReadMemory from a window at 0x40000000; fail decides a chunk's (ack, error code, short)
    private static void ServeWindow(FakeWireTarget t, byte[] text, Func<int, (bool Ack, uint Error, int Cut)>? fail = null)
    {
        var chunk = 0;
        t.Serve(p =>
        {
            var w = WordsOf(p.Payload);
            var (ack, error, cut) = fail?.Invoke(chunk++) ?? (true, Wire.MemoryOk, 0);
            var data = text.AsSpan((int)(w[0] - 0x40000000), (int)w[1] - cut).ToArray();
            return (ack, [.. Wire.Words(error), .. data]);
        });
    }

    [Fact]
    public void StringText_LongString_IsReadIn1020ByteChunks()
    {
        using var t = new FakeWireTarget();
        var text = string.Concat(Enumerable.Range(0, 2500).Select(i => (char)('a' + i % 26)));
        ServeWindow(t, Encoding.UTF8.GetBytes(text));

        var result = t.Client.StringText(WireValue.Decode(Value(1, WireValue.String, 2500, 0x40000000)));

        Assert.Equal(text, result);
        Assert.Equal([(0x40000000u, 1020u), (0x400003FCu, 1020u), (0x400007F8u, 460u)],
                     t.Seen.Select(p => (WordsOf(p.Payload)[0], WordsOf(p.Payload)[1])));
        Assert.All(t.Seen, p => Assert.Equal(Wire.ReadMemory, p.Command));
    }

    [Fact]
    public void StringText_MultibyteUtf8AcrossAChunkBoundary_IsWhole()
    {
        using var t = new FakeWireTarget();
        var text = "q" + new string('é', 700); // 1401 bytes: the first chunk ends inside an 'é'
        var bytes = Encoding.UTF8.GetBytes(text);
        ServeWindow(t, bytes);

        Assert.Equal(text, t.Client.StringText(WireValue.Decode(Value(1, WireValue.String, (uint)bytes.Length, 0x40000000))));
        Assert.Equal(2, t.Seen.Count);
    }

    [Fact]
    public void StringText_Empty_SendsNothing()
    {
        using var t = new FakeWireTarget();

        Assert.Equal("", t.Client.StringText(WireValue.Decode(Value(1, WireValue.String, 0, 0x40000000))));
        Assert.Null(t.TryNext(Waits.Quiet));
    }

    [Theory]
    [InlineData(false, Wire.MemoryOk, 0)] // NACK
    [InlineData(true, 0x10u, 0)] // refused: not MemoryOk
    [InlineData(true, Wire.MemoryOk, 1)] // a byte short
    public void StringText_SecondChunkFails_IsNullAndStops(bool ack, uint error, int cut)
    {
        using var t = new FakeWireTarget();
        var bytes = Encoding.UTF8.GetBytes(new string('z', 2500));
        ServeWindow(t, bytes, i => i == 1 ? (ack, error, cut) : (true, Wire.MemoryOk, 0));

        var result = t.Client.StringText(WireValue.Decode(Value(1, WireValue.String, 2500, 0x40000000)));

        Assert.Null(result);
        Assert.Equal(2, t.Seen.Count);
    }

    [Fact]
    public void StringText_ReplyWithoutTheErrorCode_IsNull()
    {
        using var t = new FakeWireTarget();
        t.Serve(_ => (true, [1, 0]));

        Assert.Null(t.Client.StringText(WireValue.Decode(Value(1, WireValue.String, 200, 0x40000000))));
        Assert.Single(t.Seen);
    }

    // A string value whose preview (m_builtinValue) holds text's UTF-8 bytes
    private static WireValue Preview(string text, uint bytesInString, uint charsInString)
    {
        var b = Value(1, WireValue.String, bytesInString, charsInString);
        var bytes = Encoding.UTF8.GetBytes(text);
        bytes.AsSpan(0, Math.Min(bytes.Length, 127)).CopyTo(b.AsSpan(16));
        return WireValue.Decode(b);
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("")]
    [InlineData("é€ q")]
    public void StringText_UnderThePreviewsSize_IsThePreviewWithoutARequest(string text)
    {
        using var t = new FakeWireTarget();

        var result = t.Client.StringText(Preview(text, (uint)Encoding.UTF8.GetByteCount(text), 0x40000000));

        Assert.Equal(text, result);
        Assert.Null(t.TryNext(Waits.Quiet));
    }

    [Fact]
    public void StringText_Of127Bytes_IsThePreview()
    {
        using var t = new FakeWireTarget();
        var text = new string('f', 127);

        Assert.Equal(text, t.Client.StringText(Preview(text, 127, 0x40000000)));
        Assert.Null(t.TryNext(Waits.Quiet));
    }

    [Fact]
    public void StringText_Of128Bytes_IsReadThroughTheWindow()
    {
        // DebugTarget's "over": 128 bytes don't fit the preview (127 and a NUL)
        using var t = new FakeWireTarget();
        var text = new string('o', 128);
        ServeWindow(t, Encoding.UTF8.GetBytes(text));

        Assert.Equal(text, t.Client.StringText(Preview(text, 128, 0x40000000)));
        Assert.Equal((0x40000000u, 128u), (WordsOf(Assert.Single(t.Seen).Payload)[0], WordsOf(Assert.Single(t.Seen).Payload)[1]));
    }

    [Fact]
    public void StringText_NoWindow_IsNullWithoutARequest()
    {
        using var t = new FakeWireTarget();

        Assert.Null(t.Client.StringText(Preview(new string('q', 200), 200, 0)));
        Assert.Null(t.TryNext(Waits.Quiet));
    }

    [Fact]
    public void StringText_Over1MiB_IsNullWithoutARequest()
    {
        using var t = new FakeWireTarget();

        Assert.Null(t.Client.StringText(Preview("q", 1024 * 1024 + 1, 0x40000000)));
        Assert.Null(t.TryNext(Waits.Quiet));
    }

    [Theory]
    [InlineData(true, 1u)]
    [InlineData(false, 0u)]
    public async Task SetJmc_SendsTheFlagKindAndIndex(bool isJmc, uint flag)
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.SetJmc(Wire.ReflectionAssembly, 0x01000000, isJmc), []);

        Assert.True(result);
        AssertSent(request, Wire.SetJmc, Wire.Words(flag, 1, 0x01000000));
    }

    [Fact]
    public async Task SetJmc_Nack_IsFalse()
    {
        using var t = new FakeWireTarget();

        Assert.False((await Exchange(t, c => c.SetJmc(Wire.ReflectionMethod, 0x01000005), [], ack: false)).Result);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(Wire.RebootClrOnly | Wire.RebootWaitForDebugger)]
    public async Task Reboot_SendsTheFlags(uint flags)
    {
        using var t = new FakeWireTarget();

        var (result, request) = await Exchange(t, c => c.Reboot(flags), []);

        Assert.True(result);
        AssertSent(request, Wire.Reboot, Wire.Words(flags));
    }

    [Fact]
    public void Trace_SeesBothDirections()
    {
        var lines = new ConcurrentQueue<string>();
        using var t = new FakeWireTarget(lines.Enqueue);
        t.Serve(_ => (true, []));

        t.Client.Request(Wire.Ping, []);

        Assert.Contains(lines, l => l.StartsWith("wire -> 0x0 ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("wire <- 0x0 ", StringComparison.Ordinal));
    }
}
