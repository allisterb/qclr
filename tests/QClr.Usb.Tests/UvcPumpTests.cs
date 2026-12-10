namespace QClr.Usb.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using QClr.Usb.Video;
using Xunit;

/// <summary>
/// <see cref="UvcPump.Next"/> (task 0022, "<c>Next(timeoutMs, out frame)</c>") over a scripted <see cref="FakeSource"/>:
/// the C270 capture replayed, and synthetic URBs.
/// </summary>
public sealed class UvcPumpTests
{
    private const int StreamFailed = (int)UvcError.StreamFailed, Ebadf = 9;
    private const long Ms = 1000000;

    // synthetic streams: 8-byte frames, 16-byte packets
    private const uint Size = 8;
    private const int Stride = 16;

    private static UvcStreamState State(uint frameSize = Size, int packetSize = Stride) =>
        new(frameSize, (uint)packetSize, 64, 8 * Ms, 0, 1);

    /// <summary>Next into the replay's own storage.</summary>
    private static UvcError Next(ref UvcStreamState state, Replay replay, int timeoutMs, out int index, out UvcFrameInfo info) =>
        Next(ref state, replay, replay.Storage, timeoutMs, out index, out info);

    private static UvcError Next(ref UvcStreamState state, Replay replay, Span<byte> storage, int timeoutMs, out int index,
        out UvcFrameInfo info)
    {
        var source = replay.Source;
        return UvcPump.Next(ref state, ref source, storage, timeoutMs, out index, out info);
    }

    private static Urb U(long ns, params byte[]?[] packets) => Urb.Of(Stride, ns, packets);

    /// <summary>A whole frame of bytes start… in one URB: a toggle to <paramref name="fid"/>, then data with EOF.</summary>
    private static Urb Whole(int fid, int start, long ns = 0) =>
        U(ns, Pkt.Of(fid, Pkt.Data(4, start)), Pkt.Of(fid, Pkt.Data(4, start + 4), eof: true));

    /// <summary>A replay that starts with a header-only URB to learn FID 0.</summary>
    private static Replay Synthetic(int frames = 2) => new Replay(frames, (int)Size).Add(U(0, Pkt.Header(0)));

    // ---- the C270 capture ----

    /// <summary>Every frame of the capture, each copied out of the storage as soon as it's returned.</summary>
    private static (List<(byte[] Bytes, int Index, int Urb, UvcFrameInfo Info)> Frames, Replay Replay) RunCapture(Capture capture,
        int frames = 2)
    {
        var state = State(TestData.FrameSize, capture.PacketSize);
        var replay = new Replay(frames, (int)TestData.FrameSize).AddAll(capture.Urbs);
        var returned = new List<(byte[], int, int, UvcFrameInfo)>();
        UvcError error;
        while ((error = Next(ref state, replay, 0, out int index, out var info)) == UvcError.Ok)
        {
            returned.Add((replay.Frames[index], index, replay.LastTaken, info));
            Assert.True(returned.Count <= 10);
        }

        Assert.Equal(UvcError.Timeout, error);
        Assert.Empty(replay.Waits);
        Assert.Empty(replay.Violations);
        Assert.Equal(0, replay.TakenCount);
        return (returned, replay);
    }

    [Fact]
    public void Next_OverTheC270Capture_ReturnsTheThreeReferenceFrames()
    {
        var capture = TestData.Urbs;

        var (frames, replay) = RunCapture(capture);

        Assert.Equal(capture.ReferenceFrames().Select(f => f.Bytes), frames.Select(f => f.Bytes));
        Assert.Equal(new[] { 35, 60, 85 }, frames.Select(f => f.Urb));
        Assert.Equal(new[] { 0, 1, 0 }, frames.Select(f => f.Index));
        Assert.Equal(new[] { 35, 60, 85 }.Select(i => capture.Urbs[i].CompletedNs), frames.Select(f => f.Info.CompletedNs));
        Assert.Equal(new uint[] { 1, 2, 3 }, frames.Select(f => f.Info.Sequence));
        Assert.All(frames, f => Assert.Equal((TestData.FrameSize, 0u), (f.Info.Length, f.Info.DroppedBefore)));
        Assert.Equal(91, replay.Log.Count(l => l.StartsWith("release ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Next_OverTheC270CaptureWithoutEof_ReturnsTheSameFrames()
    {
        var (eof, _) = RunCapture(TestData.Urbs);

        var (noEof, _) = RunCapture(TestData.Urbs.WithoutEof());

        Assert.Equal(eof.Select(f => f.Bytes), noEof.Select(f => f.Bytes));
        Assert.Equal(eof.Select(f => (f.Urb, f.Index, f.Info.CompletedNs, f.Info.Sequence)),
            noEof.Select(f => (f.Urb, f.Index, f.Info.CompletedNs, f.Info.Sequence)));
    }

    [Fact]
    public void Next_C270CaptureCutMidFrame_TimesOutThenResumesIntoTheSameFrame()
    {
        var capture = TestData.Urbs;
        var state = State(TestData.FrameSize, capture.PacketSize);
        var replay = new Replay(2, (int)TestData.FrameSize).AddAll(capture.Urbs.Take(21));

        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 0, out int index, out _));
        Assert.Equal(-1, index);
        Assert.True(state.Reassembler.Filling);

        replay.AddAll(capture.Urbs.Skip(21), first: 21);
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out index, out var info));

        Assert.Equal(0, index);
        Assert.Equal(capture.ReferenceFrames()[0].Bytes, replay.Frames[0]);
        Assert.All(replay.Frames[1], b => Assert.Equal(0xEE, b));
        Assert.Equal((35, 1u, 0u), (replay.LastTaken, info.Sequence, info.DroppedBefore));
    }

    // ---- the frame ring ----

    [Fact]
    public void Next_WithTwoFrames_AlternatesAndLeavesTheReturnedFrameAlone()
    {
        var replay = Synthetic().Add(Whole(1, 10)).Add(Whole(0, 20)).Add(Whole(1, 30));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int first, out _));
        var firstBytes = replay.Frames[first].ToArray();
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int second, out _));
        var afterSecond = replay.Frames[first].ToArray();
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int third, out _));

        Assert.Equal((0, 1, 0), (first, second, third));
        Assert.Equal(Pkt.Data(8, 10), firstBytes);
        Assert.Equal(firstBytes, afterSecond);
        Assert.Equal(Pkt.Data(8, 20), replay.Frames[1]);
        Assert.Equal(Pkt.Data(8, 30), replay.Frames[0]);
    }

    [Fact]
    public void Next_WithThreeFrames_CyclesThroughAll()
    {
        var replay = Synthetic(3).Add(Whole(1, 10)).Add(Whole(0, 20)).Add(Whole(1, 30)).Add(Whole(0, 40));
        var state = State();
        var indexes = new List<int>();

        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out _));
            indexes.Add(index);
        }

        Assert.Equal(new[] { 0, 1, 2, 0 }, indexes);
        Assert.Equal(Pkt.Data(8, 20), replay.Frames[1]);
        Assert.Equal(Pkt.Data(8, 30), replay.Frames[2]);
    }

    [Fact]
    public void Next_TimeoutAfterAReturnedFrame_FillsTheNextFrameAndLeavesTheReturnedOneAlone()
    {
        var replay = Synthetic().Add(Whole(1, 10)).Add(U(0, Pkt.Of(0, Pkt.Data(4, 20))));
        var state = State();
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int first, out _));

        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 0, out _, out _));
        Assert.Equal(Pkt.Data(4, 20), replay.Frames[1][..4]);   // the partial frame is in slot 1
        Assert.Equal(Pkt.Data(8, 10), replay.Frames[0]);
        replay.Add(U(0, Pkt.Of(0, Pkt.Data(4, 24), eof: true)));
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int second, out _));

        Assert.Equal((0, 1), (first, second));
        Assert.Equal(Pkt.Data(8, 10), replay.Frames[0]);
        Assert.Equal(Pkt.Data(8, 20), replay.Frames[1]);
    }

    // ---- cursors and releases ----

    [Fact]
    public void Next_FramesEndingMidBuffer_KeepTheCursorAndTakeNothingNew()
    {
        var replay = new Replay(2, (int)Size).Add(U(5,
            Pkt.Header(0),
            Pkt.Of(1, Pkt.Data(4, 0)), Pkt.Of(1, Pkt.Data(4, 4), eof: true),
            Pkt.Of(0, Pkt.Data(4, 10)), Pkt.Of(0, Pkt.Data(4, 14), eof: true),
            Pkt.Header(1)));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int a, out _));
        Assert.Equal(new[] { "take 0" }, replay.Log);
        Assert.Equal(3, state.Cursor);
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int b, out _));
        Assert.Equal(new[] { "take 0" }, replay.Log);
        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 0, out _, out _));

        Assert.Equal(new[] { "take 0", "release 0", "take EAGAIN" }, replay.Log);
        Assert.Equal(Pkt.Data(8, 0), replay.Frames[a]);
        Assert.Equal(Pkt.Data(8, 10), replay.Frames[b]);
    }

    [Fact]
    public void Next_TogglesMidBufferWithoutEof_RefeedTheToggleAndReturnBothFrames()
    {
        var replay = new Replay(2, (int)Size).Add(U(5,
            Pkt.Header(0),
            Pkt.Of(1, Pkt.Data(4, 0)), Pkt.Of(1, Pkt.Data(4, 4)),
            Pkt.Of(0, Pkt.Data(4, 10)), Pkt.Of(0, Pkt.Data(4, 14)),
            Pkt.Header(1), Pkt.Header(1)));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int a, out var first));
        Assert.Equal(3, state.Cursor);   // the toggle packet, not consumed
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int b, out var second));
        Assert.Equal(5, state.Cursor);

        Assert.Equal(Pkt.Data(8, 0), replay.Frames[a]);
        Assert.Equal(Pkt.Data(8, 10), replay.Frames[b]);
        Assert.Equal((1u, 2u, 0u, 0u), (first.Sequence, second.Sequence, first.DroppedBefore, second.DroppedBefore));
        Assert.Equal(new[] { "take 0" }, replay.Log);
    }

    [Fact]
    public void Next_FullyConsumedBuffer_IsReleasedBeforeTheNextTake()
    {
        var replay = Synthetic()
            .Add(U(1, Pkt.Of(1, Pkt.Data(4, 0))))
            .Add(U(2, Pkt.Of(1, Pkt.Data(2, 4))))
            .Add(U(3, Pkt.Of(1, Pkt.Data(2, 6), eof: true)));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out var info));

        // a frame ending on a buffer's last packet releases that buffer before returning
        Assert.Equal(new[] { "take 0", "release 0", "take 1", "release 1", "take 2", "release 2", "take 3", "release 3" },
            replay.Log);
        Assert.Equal(0, replay.TakenCount);
        Assert.Equal(-1, state.Taken);
        Assert.Equal(Pkt.Data(8, 0), replay.Frames[index]);
        Assert.Equal(3, info.CompletedNs);
    }

    // ---- gaps, drops and errored packets ----

    [Fact]
    public void Next_AfterGapFromTheSource_DropsThePartialFrameAndRelearnsTheFid()
    {
        var replay = Synthetic()
            .Add(U(1, Pkt.Of(1, Pkt.Data(4, 0))))
            .Add(U(2, Pkt.Of(1, Pkt.Data(4, 4), eof: true)), afterGap: true)   // would have completed it
            .Add(Whole(0, 20));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out var info));

        Assert.Equal(Pkt.Data(8, 20), replay.Frames[index]);
        Assert.Equal(3, replay.LastTaken);
        Assert.Equal((1u, 1u), (info.Sequence, info.DroppedBefore));
    }

    [Fact]
    public void Next_AfterGapOnTheFirstBuffer_StillSkipsItsMidFrameFid()
    {
        // a gap right at a toggle: the new FID is only learned, its partial frame never starts
        var replay = Synthetic()
            .Add(U(1, Pkt.Of(1, Pkt.Data(4, 4), eof: true)), afterGap: true)
            .Add(Whole(0, 20));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out var info));

        Assert.Equal(Pkt.Data(8, 20), replay.Frames[index]);
        Assert.Equal(0u, info.DroppedBefore);
    }

    [Fact]
    public void Next_ErroredPacketMidFrame_DropsTheFrame()
    {
        var replay = Synthetic()
            .Add(U(1, Pkt.Of(1, Pkt.Data(4, 0)), null, Pkt.Of(1, Pkt.Data(4, 4), eof: true)))
            .Add(Whole(0, 20));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out var info));

        Assert.Equal(Pkt.Data(8, 20), replay.Frames[index]);
        Assert.Equal(1u, info.DroppedBefore);
    }

    [Fact]
    public void Next_ErroredPacketCarryingAFlippedFid_StartsNothing()
    {
        // status ≠ 0 but bytes that look like a toggle with a whole frame: the pump must not hand them over
        var urb = U(1, Pkt.Of(1, Pkt.Data(4, 0)), Pkt.Of(0, Pkt.Data(4, 50)), Pkt.Of(1, Pkt.Data(4, 4), eof: true));
        urb.Packets[1].Status = 0x3000;
        var replay = Synthetic().Add(urb).Add(Whole(0, 20));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out var info));

        Assert.Equal(Pkt.Data(8, 20), replay.Frames[index]);
        Assert.Equal((1u, 1u), (info.Sequence, info.DroppedBefore));
    }

    [Fact]
    public void Next_ZeroAndOneBytePacketsMidFrame_AreIgnored()
    {
        var urb = U(1, Pkt.Of(1, Pkt.Data(4, 0)), [], [0x0C], Pkt.Of(1, Pkt.Data(4, 4), eof: true));
        var replay = Synthetic().Add(urb);
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out var info));

        Assert.Equal(Pkt.Data(8, 0), replay.Frames[index]);
        Assert.Equal(0u, info.DroppedBefore);
    }

    [Fact]
    public void Next_FrameLengthPastThePacketSize_IsClampedToIt()
    {
        var urb = U(1, Pkt.Of(1, Pkt.Data(4, 0)), Pkt.Of(1, Pkt.Data(14, 4), eof: true));
        urb.Packets[1].Length = 5000;
        var replay = new Replay(2, 18).Add(U(0, Pkt.Header(0))).Add(urb);
        var state = State(frameSize: 18);

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out _));

        Assert.Equal(Pkt.Data(18, 0), replay.Frames[index]);
    }

    [Fact]
    public void Next_PacketListLongerThanTheData_NeverReadsPastIt()
    {
        var full = U(1, Pkt.Of(1, Pkt.Data(4, 0)), Pkt.Of(1, Pkt.Data(4, 4), eof: true));
        var truncated = full with { Data = full.Data[..(Stride + 3)] };   // the second packet: 3 of its 6 bytes
        var replay = Synthetic().Add(truncated).Add(Whole(0, 20));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out var info));

        Assert.Equal(Pkt.Data(8, 20), replay.Frames[index]);
        Assert.Equal(1u, info.DroppedBefore);
    }

    [Fact]
    public void Next_FrameInfo_CountsSequenceAndDropsSinceTheLastReturn()
    {
        var replay = Synthetic()
            .Add(Whole(1, 10))
            .Add(U(0, Pkt.Of(0, Pkt.Data(4, 0)), Pkt.Of(0, Pkt.Data(4, 0), eof: true, err: true)))
            .Add(U(0, Pkt.Of(1, Pkt.Data(4, 0)), Pkt.Of(1, Pkt.Data(1, 0), eof: true)))
            .Add(Whole(0, 30))
            .Add(Whole(1, 40));
        var state = State();
        var infos = new List<UvcFrameInfo>();

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out _, out var info));
            infos.Add(info);
        }

        Assert.Equal(new uint[] { 1, 2, 3 }, infos.Select(i => i.Sequence));
        Assert.Equal(new uint[] { 0, 2, 0 }, infos.Select(i => i.DroppedBefore));
        Assert.All(infos, i => Assert.Equal(Size, i.Length));
    }

    [Fact]
    public void Next_FrameInfo_CarriesThePts()
    {
        byte[] last = [6, 0x80 | Pkt.Fid | Pkt.PtsFlag | Pkt.Eof, 0x44, 0x33, 0x22, 0x11, .. Pkt.Data(4, 4)];
        var replay = Synthetic().Add(U(0, Pkt.Of(1, Pkt.Data(4, 0)), last));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out _, out var info));

        Assert.Equal(0x11223344u, info.Pts);
    }

    // ---- timeouts and waits ----

    [Fact]
    public void Next_TimeoutZero_DrainsWhatIsReadyThenTimesOutWithoutWaiting()
    {
        var replay = Synthetic().Add(U(1, Pkt.Of(1, Pkt.Data(4, 0)))).Add(U(2, Pkt.Header(1)));
        var state = State();

        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 0, out int index, out var info));

        Assert.Equal(-1, index);
        Assert.Equal(default, info);
        Assert.Empty(replay.Waits);
        Assert.Equal(0, replay.TakenCount);
        Assert.Equal(3, replay.Log.Count(l => l.StartsWith("release ", StringComparison.Ordinal)));
        Assert.Equal("take EAGAIN", replay.Log[^1]);
    }

    [Fact]
    public void Next_TimeoutMidFrame_KeepsDropsAndCompletionTimeForTheResumedFrame()
    {
        var replay = Synthetic()
            .Add(U(10, Pkt.Of(1, Pkt.Data(4, 0)), Pkt.Of(1, Pkt.Data(1, 0), eof: true)))   // a short frame: dropped
            .Add(U(20, Pkt.Of(0, Pkt.Data(4, 30))))
            .Add(U(30, Pkt.Of(0, Pkt.Data(4, 34))));
        var state = State();
        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 0, out _, out _));
        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 0, out _, out _));

        replay.Add(U(40, Pkt.Header(0, eof: true)));   // EOF in a header-only packet of a later URB
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out var info));

        Assert.Equal(0, index);
        Assert.Equal(Pkt.Data(8, 30), replay.Frames[0]);
        Assert.Equal((1u, 1u, 30L), (info.Sequence, info.DroppedBefore, info.CompletedNs));
    }

    [Fact]
    public void Next_WaitsForArrivalsUntilOneAbsoluteDeadline()
    {
        var replay = new Replay(2, (int)Size)
            .Add(U(0, Pkt.Header(0)), arriveNs: 2 * Ms)
            .Add(U(0, Pkt.Of(1, Pkt.Data(4, 0))), arriveNs: 4 * Ms)
            .Add(U(0, Pkt.Of(1, Pkt.Data(4, 4), eof: true)), arriveNs: 20 * Ms);
        replay.Clock = 100;
        var state = State();

        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 10, out _, out _));

        long deadline = 100 + 10 * Ms;
        Assert.Equal(new[] { deadline, deadline, deadline }, replay.Waits);
        Assert.Equal(deadline, replay.Clock);
        Assert.Equal(2, replay.Log.Count(l => l.StartsWith("release ", StringComparison.Ordinal)));

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 50, out int index, out _));
        Assert.Equal(20 * Ms, replay.Clock);
        Assert.Equal(Pkt.Data(8, 0), replay.Frames[index]);
    }

    [Fact]
    public void Next_EagainWithAnEarlierRetryTime_WaitsOnlyUntilIt()
    {
        var replay = new Replay(2, (int)Size).AddError(UvcPump.EAGAIN, retryNs: 3 * Ms).AddError(UvcPump.EAGAIN, retryNs: 99 * Ms);
        var state = State();

        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 10, out _, out _));

        // the retry time past the deadline is capped at it; then an empty source at the deadline times out
        Assert.Equal(new[] { 3 * Ms, 10 * Ms }, replay.Waits);
    }

    [Fact]
    public void Next_StreamFailed_IsReturned()
    {
        var replay = Synthetic().Add(U(1, Pkt.Of(1, Pkt.Data(4, 0)))).AddError(StreamFailed);
        var state = State();

        Assert.Equal(UvcError.StreamFailed, Next(ref state, replay, 100, out int index, out _));

        Assert.Equal(-1, index);
        Assert.Empty(replay.Waits);
        Assert.Equal(UvcError.StreamFailed, Next(ref state, replay, 0, out _, out _));
    }

    [Fact]
    public void Next_StaleHandle_GetsEbadfFromTakeBeforeAnyWait()
    {
        var replay = new Replay(2, (int)Size).AddError(Ebadf);
        var state = State();

        Assert.Equal(UvcError.EBADF, Next(ref state, replay, 1000, out _, out _));

        Assert.Empty(replay.Waits);
        Assert.Equal(new[] { "take error 9" }, replay.Log);
    }

    [Fact]
    public void Next_NegativeTimeoutOrUninitializedState_IsEinvalWithoutTouchingTheSource()
    {
        var replay = Synthetic().Add(Whole(1, 10));
        var state = State();
        var uninitialized = default(UvcStreamState);

        Assert.Equal(UvcError.EINVAL, Next(ref state, replay, -1, out _, out _));
        Assert.Equal(UvcError.EINVAL, Next(ref uninitialized, replay, 0, out _, out _));

        Assert.Empty(replay.Log);
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out _, out _));
    }

    // ---- the caller's storage ----

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData((int)Size - 1)]
    public void Next_StorageSmallerThanAFrame_IsEinvalWithNothingTaken(int length)
    {
        var replay = Synthetic().Add(Whole(1, 10));
        var state = State();

        Assert.Equal(UvcError.EINVAL, Next(ref state, replay, new byte[length], 0, out int index, out _));

        Assert.Equal(-1, index);
        Assert.Empty(replay.Log);
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out _, out _));
    }

    [Fact]
    public void Next_WithOneFrameOfStorage_OverwritesTheReturnedFrameNextCall()
    {
        var replay = Synthetic(1).Add(Whole(1, 10)).Add(Whole(0, 20));
        var state = State();

        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int first, out _));
        Assert.Equal(Pkt.Data(8, 10), replay.Frames[0]);
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int second, out _));

        Assert.Equal((0, 0), (first, second));
        Assert.Equal(Pkt.Data(8, 20), replay.Frames[0]);
    }

    [Fact]
    public void Next_OverTheC270CaptureWithOneFrameOfStorage_ReturnsTheReferenceFramesWhenCopiedOut()
    {
        var capture = TestData.Urbs;

        var (frames, replay) = RunCapture(capture, frames: 1);

        Assert.Equal(capture.ReferenceFrames().Select(f => f.Bytes), frames.Select(f => f.Bytes));
        Assert.All(frames, f => Assert.Equal(0, f.Index));
        Assert.Equal((int)TestData.FrameSize, replay.Storage.Length);
    }

    [Fact]
    public void Next_OverTheC270CaptureWithThreeFrames_ReturnsTheReferenceFramesInSlots012()
    {
        var capture = TestData.Urbs;

        var (frames, replay) = RunCapture(capture, frames: 3);

        Assert.Equal(capture.ReferenceFrames().Select(f => f.Bytes), frames.Select(f => f.Bytes));
        Assert.Equal(new[] { 0, 1, 2 }, frames.Select(f => f.Index));
        Assert.Equal(frames.Select(f => f.Bytes), replay.Frames);   // none overwritten
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(64)]
    public void Next_WithStorageForMoreThanFourFrames_UsesOnlyFour(int slots)
    {
        var replay = Synthetic(slots);
        for (int i = 0; i < 6; i++)
        {
            replay.Add(Whole((i + 1) & 1, 10 * (i + 1)));
        }

        var state = State();
        var indexes = new List<int>();

        for (int i = 0; i < 6; i++)
        {
            Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out int index, out _));
            indexes.Add(index);
        }

        Assert.Equal(new[] { 0, 1, 2, 3, 0, 1 }, indexes);
        Assert.Equal(UvcPump.MaxFrames, state.Frames);
        Assert.All(replay.Storage[(4 * (int)Size)..], b => Assert.Equal(0xEE, b));   // slot 4 on: never written
    }

    [Fact]
    public void Next_StorageNotAMultipleOfTheFrameSize_UsesTheWholeFramesOnly()
    {
        var storage = Replay.Filled(2 * (int)Size + 5);
        var replay = Synthetic().Add(Whole(1, 10)).Add(Whole(0, 20)).Add(Whole(1, 30));
        var state = State();
        var indexes = new List<int>();

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(UvcError.Ok, Next(ref state, replay, storage, 0, out int index, out _));
            indexes.Add(index);
        }

        Assert.Equal(new[] { 0, 1, 0 }, indexes);
        Assert.Equal(2u, state.Frames);
        Assert.Equal(Pkt.Data(8, 30), storage[..8]);
        Assert.Equal(Pkt.Data(8, 20), storage[8..16]);
        Assert.All(storage[16..], b => Assert.Equal(0xEE, b));
    }

    [Fact]
    public void Next_SwitchingStorageMidFrame_DropsThePartialFrameAndRestartsAtOffsetZero()
    {
        var replay = Synthetic().Add(Whole(1, 10)).Add(U(0, Pkt.Of(0, Pkt.Data(4, 20))));
        var state = State();
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out _, out _));
        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 0, out _, out _));   // half of frame 20, in slot 1
        var before = replay.Storage.ToArray();
        var other = Replay.Filled(2 * (int)Size);

        // the rest of frame 20 (its start is in the old storage), then frame 30
        replay.Add(U(0, Pkt.Of(0, Pkt.Data(4, 24), eof: true))).Add(Whole(1, 30));
        Assert.Equal(UvcError.Ok, Next(ref state, replay, other, 0, out int index, out var info));

        Assert.Equal(0, index);
        Assert.Equal(Pkt.Data(8, 30), other[..8]);
        Assert.All(other[8..], b => Assert.Equal(0xEE, b));
        Assert.Equal((2u, 1u), (info.Sequence, info.DroppedBefore));
        Assert.Equal(before, replay.Storage);   // the old storage isn't written after the switch
    }

    [Fact]
    public void Next_SwitchingStorageAtAFrameBoundary_DropsNothingAndReturnsTheNextFrame()
    {
        var replay = Synthetic().Add(Whole(1, 10)).Add(Whole(0, 20));
        var state = State();
        Assert.Equal(UvcError.Ok, Next(ref state, replay, 0, out _, out _));
        var other = Replay.Filled(2 * (int)Size);

        var error = Next(ref state, replay, other, 0, out int index, out var info);

        Assert.Equal(UvcError.Ok, error);
        Assert.Equal(0, index);
        Assert.Equal(Pkt.Data(8, 20), other[..8]);
        Assert.Equal((2u, 0u), (info.Sequence, info.DroppedBefore));
    }

    [Fact]
    public void Next_OverTheC270CaptureAlternatingTwoStorages_ReturnsEveryReferenceFrame()
    {
        // an app double-buffering in its own arrays: each call gets the other one, always at a frame boundary
        var capture = TestData.Urbs;
        var state = State(TestData.FrameSize, capture.PacketSize);
        var replay = new Replay(1, (int)TestData.FrameSize).AddAll(capture.Urbs);
        byte[][] storages = [Replay.Filled((int)TestData.FrameSize), Replay.Filled((int)TestData.FrameSize)];
        var frames = new List<byte[]>();
        uint dropped = 0;

        while (Next(ref state, replay, storages[frames.Count % 2], 0, out _, out var info) == UvcError.Ok)
        {
            frames.Add(storages[frames.Count % 2].ToArray());
            dropped += info.DroppedBefore;
            Assert.True(frames.Count <= 10);
        }

        Assert.Equal(capture.ReferenceFrames().Select(f => f.Bytes), frames);
        Assert.Equal(0u, dropped);
    }

    [Fact]
    public void Next_StorageMovedByTheGcMidFrame_BehavesAsASwitchAndCostsOneCountedFrame()
    {
        // the documented contract: storage is identified by address and must not move between calls (Tier 0 storage
        // never does); on a GC runtime an unpinned array that moves counts as a switch
        var replay = Synthetic().Add(U(0, Pkt.Of(1, Pkt.Data(4, 0))));
        var state = State();
        var garbage = Enumerable.Range(0, 64).Select(_ => new byte[256]).ToList();
        var storage = new byte[2 * Size];
        garbage.Clear();
        Assert.Equal(UvcError.Timeout, Next(ref state, replay, storage, 0, out _, out _));
        long before = Address(storage);
        for (int i = 0; i < 10 && Address(storage) == before; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        Assert.SkipWhen(Address(storage) == before, "the GC didn't move the array on this run");

        // the rest of the abandoned frame is skipped; the next one starts at offset 0 of the array where it is now
        replay.Add(U(0, Pkt.Of(1, Pkt.Data(4, 4), eof: true))).Add(Whole(0, 20));
        Assert.Equal(UvcError.Ok, Next(ref state, replay, storage, 0, out int index, out var info));

        Assert.Equal(0, index);
        Assert.Equal(Pkt.Data(8, 20), storage[..8]);
        Assert.All(storage[8..], b => Assert.Equal(0, b));
        Assert.Equal((1u, 1u), (info.Sequence, info.DroppedBefore));
        Assert.Equal(2u, state.Frames);
    }

    [Fact]
    public void Next_StorageMovedByTheGcAtAFrameBoundary_DropsNothing()
    {
        var replay = Synthetic().Add(Whole(1, 10));
        var state = State();
        var garbage = Enumerable.Range(0, 64).Select(_ => new byte[256]).ToList();
        var storage = new byte[2 * Size];
        garbage.Clear();
        Assert.Equal(UvcError.Ok, Next(ref state, replay, storage, 0, out _, out _));
        long before = Address(storage);
        for (int i = 0; i < 10 && Address(storage) == before; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        Assert.SkipWhen(Address(storage) == before, "the GC didn't move the array on this run");

        replay.Add(Whole(0, 20));
        Assert.Equal(UvcError.Ok, Next(ref state, replay, storage, 0, out int index, out var info));

        Assert.Equal(0, index);   // a switch restarts the ring
        Assert.Equal(Pkt.Data(8, 20), storage[..8]);
        Assert.Equal((2u, 0u), (info.Sequence, info.DroppedBefore));
    }

    private static long Address(byte[] array)
    {
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(array, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            return (long)handle.AddrOfPinnedObject();
        }
        finally
        {
            handle.Free();
        }
    }

    [Fact]
    public void Next_SameArrayButAnotherLength_CountsAsASwitch()
    {
        var replay = Synthetic(3).Add(U(0, Pkt.Of(1, Pkt.Data(4, 0))));
        var state = State();
        Assert.Equal(UvcError.Timeout, Next(ref state, replay, 0, out _, out _));
        Assert.Equal(3u, state.Frames);

        replay.Add(U(0, Pkt.Of(1, Pkt.Data(4, 4), eof: true))).Add(Whole(0, 20));
        Assert.Equal(UvcError.Ok, Next(ref state, replay, replay.Storage.AsSpan(0, 2 * (int)Size), 0, out int index, out var info));

        Assert.Equal(2u, state.Frames);
        Assert.Equal(0, index);
        Assert.Equal(Pkt.Data(8, 20), replay.Frames[0]);
        Assert.Equal(1u, info.DroppedBefore);
    }

    [Fact]
    public void Next_StateFitsTheShimsStateBlock()
    {
        Assert.True(System.Runtime.CompilerServices.Unsafe.SizeOf<UvcStreamState>() <= 256);
    }
}
