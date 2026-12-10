namespace QClr.Usb.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using QClr.Usb.Video;
using Xunit;

/// <summary><see cref="UvcReassembler"/> (task 0022, "UvcReassembler"): synthetic payloads and the C270 capture.</summary>
public sealed class UvcReassemblerTests
{
    private const int Size = 8;

    private UvcReassembler r = new(Size);
    private readonly byte[] frame = new byte[Size];

    private UvcPushResult Push(byte[] packet, long ns = 0, bool errored = false) => r.Push(packet, errored, frame, ns);

    /// <summary>Learns FID 0 (the start-up skip), then a toggle to FID 1 starts filling with 4 bytes.</summary>
    private void StartFilling()
    {
        Assert.Equal(UvcPushResult.None, Push(Pkt.Header(0)));
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 0))));
        Assert.True(r.Filling);
        Assert.Equal(4u, r.Fill);
    }

    // ---- the basic model ----

    [Fact]
    public void Push_EofWithEveryByte_Completes()
    {
        StartFilling();

        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true), ns: 77));

        Assert.Equal(Pkt.Data(8, 0), frame);
        Assert.Equal(0u, r.Dropped);
        Assert.Equal(77, r.CompletedNs);
        Assert.False(r.Filling);
    }

    [Fact]
    public void Push_FirstPacketAfterStart_IsOnlyLearned()
    {
        // a frame's worth of data with EOF, but its start wasn't seen: never returned, never counted
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 0))));
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));

        Assert.False(r.Filling);
        Assert.Equal(0u, r.Fill);
        Assert.Equal(0u, r.Dropped);
        Assert.All(frame, b => Assert.Equal(0, b));
    }

    [Fact]
    public void Push_EofInAHeaderOnlyPacket_Completes()
    {
        StartFilling();
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 4)), ns: 5));

        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Header(1, eof: true), ns: 9));

        Assert.Equal(Pkt.Data(8, 0), frame);
        Assert.Equal(5, r.CompletedNs);   // the last data packet's time, not the header-only one's
    }

    [Fact]
    public void Push_TrailingSameFidPacketsAfterDone_AreIgnoredAndNotCounted()
    {
        StartFilling();
        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 100))));
        Assert.Equal(UvcPushResult.None, Push(Pkt.Header(1)));
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(2, 100), eof: true)));

        Assert.Equal(0u, r.Dropped);
        Assert.False(r.Filling);
        Assert.Equal(Pkt.Data(8, 0), frame);

        // the next toggle starts the next frame
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 50))));
        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(0, Pkt.Data(4, 54), eof: true)));
        Assert.Equal(Pkt.Data(8, 50), frame);
        Assert.Equal(0u, r.Dropped);
    }

    [Fact]
    public void Push_ErrBitInTheEofPacket_DropsTheFrame()
    {
        StartFilling();

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true, err: true)));

        Assert.Equal(1u, r.Dropped);
        Assert.False(r.Filling);
    }

    [Fact]
    public void Push_ErrBitInAHeaderOnlyEofPacket_DropsTheFrame()
    {
        StartFilling();
        Push(Pkt.Of(1, Pkt.Data(4, 4)));

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, [], eof: true, err: true)));

        Assert.Equal(1u, r.Dropped);
    }

    [Fact]
    public void Push_ErrBitMidFrame_DropsTheFrameAtEof()
    {
        StartFilling();
        Push(Pkt.Of(1, Pkt.Data(2, 4), err: true));

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(2, 6), eof: true)));

        Assert.Equal(1u, r.Dropped);
    }

    [Fact]
    public void Push_ShortFrameAtEof_IsDropped()
    {
        StartFilling();

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(3, 4), eof: true)));

        Assert.Equal(1u, r.Dropped);
        Assert.False(r.Filling);
    }

    [Fact]
    public void Push_EmptyFrameAtEof_IsNotReturned()
    {
        Push(Pkt.Header(0));
        Push(Pkt.Header(1));
        Assert.True(r.Filling);

        Assert.Equal(UvcPushResult.None, Push(Pkt.Header(1, eof: true)));

        Assert.False(r.Filling);
    }

    [Fact]
    public void Push_OverlongFrame_IsDroppedWithoutWritingPastFrameSize()
    {
        var big = new byte[Size + 4];
        StartFilling();

        Assert.Equal(UvcPushResult.None, r.Push(Pkt.Of(1, Pkt.Data(6, 4)), false, big, 0));
        Assert.Equal(UvcPushResult.None, r.Push(Pkt.Of(1, Pkt.Data(2, 10), eof: true), false, big, 0));

        Assert.Equal(1u, r.Dropped);
        Assert.All(big[4..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Push_OverlongThenExactEof_IsStillDropped()
    {
        StartFilling();
        Push(Pkt.Of(1, Pkt.Data(5, 4)));   // 9 > 8: bad, nothing copied

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));

        Assert.Equal(1u, r.Dropped);
    }

    [Fact]
    public void Push_FrameSpanShorterThanFrameSize_MarksBadInsteadOfOverrunning()
    {
        var small = new byte[6];
        StartFilling();

        var result = r.Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true), false, small, 0);

        Assert.Equal(UvcPushResult.None, result);
        Assert.Equal(1u, r.Dropped);
    }

    // ---- packet screening ----

    [Fact]
    public void Push_ErroredPacketMidFrame_DropsTheFrame()
    {
        StartFilling();

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(2, 4)), errored: true));
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));

        Assert.Equal(1u, r.Dropped);
    }

    [Fact]
    public void Push_ErroredPacketWithAFlippedFid_MarksBadAndStartsNothing()
    {
        StartFilling();

        // its bytes say FID 0 with EOF and data: none of it may be believed
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 90), eof: true), errored: true));

        Assert.True(r.Filling);
        Assert.Equal(4u, r.Fill);
        Assert.Equal(0u, r.Dropped);

        // the frame carries on with FID 1, and is dropped at its EOF because of the errored packet
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));
        Assert.Equal(1u, r.Dropped);
        Assert.Equal(Pkt.Data(4, 0), frame[..4]);
    }

    [Fact]
    public void Push_ErroredPacketOutsideAFrame_StartsNothingAndCountsNothing()
    {
        Push(Pkt.Header(0));

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 0)), errored: true));

        Assert.False(r.Filling);
        Assert.Equal(0u, r.Dropped);

        // a real toggle still starts a clean frame
        Push(Pkt.Of(1, Pkt.Data(4, 0)));
        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));
    }

    [Fact]
    public void Push_ZeroLengthAndOneBytePacketsMidFrame_AreIgnored()
    {
        StartFilling();

        Assert.Equal(UvcPushResult.None, Push([]));
        Assert.Equal(UvcPushResult.None, Push([0x02]));
        Assert.Equal(UvcPushResult.None, Push([0x0C]));

        Assert.Equal(4u, r.Fill);
        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));
        Assert.Equal(Pkt.Data(8, 0), frame);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Push_HeaderLengthBelowTwo_MarksTheFrameBad(byte headerLength)
    {
        StartFilling();
        byte[] packet = [headerLength, 0x81, 4, 5, 6, 7];

        Assert.Equal(UvcPushResult.None, Push(packet));
        Assert.Equal(4u, r.Fill);
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));

        Assert.Equal(1u, r.Dropped);
    }

    [Fact]
    public void Push_HeaderLengthPastThePacket_MarksTheFrameBad()
    {
        StartFilling();
        byte[] packet = [12, 0x81, 4, 5, 6, 7];

        Assert.Equal(UvcPushResult.None, Push(packet));
        Assert.Equal(4u, r.Fill);
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));

        Assert.Equal(1u, r.Dropped);
    }

    [Fact]
    public void Push_BadHeaderLengthOutsideAFrame_IsIgnored()
    {
        Push(Pkt.Header(0));

        Assert.Equal(UvcPushResult.None, Push([12, 0x81, 1, 2]));

        Assert.False(r.Filling);
        Assert.Equal(0u, r.Dropped);
    }

    [Fact]
    public void Push_PtsFlag_ReadsThePtsFromALongHeader()
    {
        StartFilling();
        byte[] withPts = [12, 0x80 | Pkt.Fid | Pkt.PtsFlag, 0x78, 0x56, 0x34, 0x12, 0, 0, 0, 0, 0, 0, .. Pkt.Data(4, 4)];
        withPts[1] |= Pkt.Eof;

        Assert.Equal(UvcPushResult.Complete, Push(withPts));

        Assert.Equal(0x12345678u, r.Pts);
        Assert.Equal(Pkt.Data(8, 0), frame);
    }

    [Fact]
    public void Push_PtsFlagWithAShortHeader_IsNotRead()
    {
        StartFilling();
        byte[] p = [4, 0x80 | Pkt.Fid | Pkt.PtsFlag | Pkt.Eof, 0xFF, 0xFF, .. Pkt.Data(4, 4)];

        Assert.Equal(UvcPushResult.Complete, Push(p));

        Assert.Equal(0u, r.Pts);
    }

    // ---- FID toggles ----

    [Fact]
    public void Push_ToggleOnAFullFrameWithoutEof_CompletesUnconsumed_AndRefeedingStartsTheNext()
    {
        StartFilling();
        Push(Pkt.Of(1, Pkt.Data(4, 4)), ns: 31);
        var next = Pkt.Of(0, Pkt.Data(4, 200));

        Assert.Equal(UvcPushResult.CompleteUnconsumed, r.Push(next, false, frame, 40));

        Assert.Equal(Pkt.Data(8, 0), frame);   // the packet wasn't consumed: nothing of it copied
        Assert.Equal(31, r.CompletedNs);
        Assert.False(r.Filling);
        Assert.Equal(0u, r.Dropped);

        Assert.Equal(UvcPushResult.None, r.Push(next, false, frame, 40));   // fed again: starts the next frame
        Assert.True(r.Filling);
        Assert.Equal(4u, r.Fill);
        Assert.Equal(Pkt.Data(4, 200), frame[..4]);
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 204))));
        Assert.Equal(UvcPushResult.CompleteUnconsumed, Push(Pkt.Header(1)));
        Assert.Equal(Pkt.Data(8, 200), frame);
        Assert.Equal(0u, r.Dropped);
    }

    [Fact]
    public void Push_ToggleOnAShortFrame_DropsItAndStartsTheNewOne()
    {
        StartFilling();

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 40))));

        Assert.Equal(1u, r.Dropped);
        Assert.True(r.Filling);
        Assert.Equal(4u, r.Fill);
        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(0, Pkt.Data(4, 44), eof: true)));
        Assert.Equal(Pkt.Data(8, 40), frame);
    }

    [Fact]
    public void Push_ToggleOnAnEmptyFrame_IsNotCounted()
    {
        Push(Pkt.Header(0));
        Push(Pkt.Header(1));
        Assert.True(r.Filling);

        Push(Pkt.Header(0));

        Assert.Equal(0u, r.Dropped);
        Assert.True(r.Filling);
    }

    [Fact]
    public void Push_ToggleOnABadFrameWithNoBytes_CountsADrop()
    {
        Push(Pkt.Header(0));
        Push(Pkt.Header(1));
        Push(Pkt.Of(1, Pkt.Data(4, 0)), errored: true);
        Assert.Equal(0u, r.Fill);

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 0))));

        Assert.Equal(1u, r.Dropped);
        Assert.True(r.Filling);
        Assert.Equal(4u, r.Fill);
    }

    [Fact]
    public void Push_ToggleOnAFullButBadFrame_DropsIt()
    {
        StartFilling();
        Push(Pkt.Of(1, Pkt.Data(4, 4)));
        Push(Pkt.Of(1, [], err: true));
        Assert.Equal(8u, r.Fill);

        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 0))));

        Assert.Equal(1u, r.Dropped);
        Assert.True(r.Filling);
    }

    [Fact]
    public void Push_DroppedFrame_ThenNextFrameIsClean()
    {
        StartFilling();
        Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true, err: true));

        Push(Pkt.Of(0, Pkt.Data(4, 60)));

        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(0, Pkt.Data(4, 64), eof: true)));
        Assert.Equal(Pkt.Data(8, 60), frame);
        Assert.Equal(1u, r.Dropped);
    }

    // ---- Gap ----

    [Fact]
    public void Gap_DropsThePartialFrameAndCountsIt()
    {
        StartFilling();

        r.Gap();

        Assert.Equal(1u, r.Dropped);
        Assert.False(r.Filling);
        Assert.Equal(0u, r.Fill);
    }

    [Fact]
    public void Gap_OnAnEmptyFrameOrWhenNotFilling_CountsNothing()
    {
        r.Gap();
        Push(Pkt.Header(0));
        Push(Pkt.Header(1));
        r.Gap();

        Assert.Equal(0u, r.Dropped);
    }

    [Theory]
    [InlineData(0)]   // the same FID as before the gap
    [InlineData(1)]   // a toggled one
    public void Gap_ThenAMidFrameFid_IsOnlyLearned(int fidAfter)
    {
        StartFilling();
        r.Gap();

        // the rest of some frame, ending in EOF: not a frame start, so nothing is returned or counted
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(fidAfter, Pkt.Data(4, 0))));
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(fidAfter, Pkt.Data(4, 4), eof: true)));
        Assert.False(r.Filling);
        Assert.Equal(1u, r.Dropped);

        // the next toggle starts a frame that completes
        int next = fidAfter ^ 1;
        Push(Pkt.Of(next, Pkt.Data(4, 20)));
        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(next, Pkt.Data(4, 24), eof: true)));
        Assert.Equal(Pkt.Data(8, 20), frame);
        Assert.Equal(1u, r.Dropped);
    }

    [Fact]
    public void Gap_AfterAFullFrameWithoutEof_DropsIt()
    {
        StartFilling();
        Push(Pkt.Of(1, Pkt.Data(4, 4)));
        Assert.Equal(8u, r.Fill);

        r.Gap();

        Assert.Equal(1u, r.Dropped);
    }

    // ---- Abandon (the frame memory changed) ----

    [Fact]
    public void Abandon_BetweenFrames_ChangesNothingAndTheNextToggleStartsAFrame()
    {
        StartFilling();
        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(1, Pkt.Data(4, 4), eof: true)));

        r.Abandon();

        Assert.Equal(0u, r.Dropped);
        Assert.False(r.Filling);
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 90))));   // still frame 1's FID: ignored
        Assert.False(r.Filling);
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 20))));
        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(0, Pkt.Data(4, 24), eof: true)));
        Assert.Equal(Pkt.Data(8, 20), frame);
        Assert.Equal(0u, r.Dropped);
    }

    [Fact]
    public void Abandon_MidFrameWithBytes_CountsADropAndSkipsTheRestOfThatFid()
    {
        StartFilling();

        r.Abandon();

        Assert.Equal(1u, r.Dropped);
        Assert.False(r.Filling);
        Assert.Equal(0u, r.Fill);

        // the rest of the abandoned frame, EOF included: ignored, not counted again
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 4))));
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 8), eof: true)));
        Assert.False(r.Filling);
        Assert.Equal(1u, r.Dropped);

        // the next toggle starts a clean frame
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 40))));
        Assert.Equal(UvcPushResult.Complete, Push(Pkt.Of(0, Pkt.Data(4, 44), eof: true)));
        Assert.Equal(Pkt.Data(8, 40), frame);
        Assert.Equal(1u, r.Dropped);
    }

    [Fact]
    public void Abandon_MidFrameBadWithNoBytes_CountsADrop()
    {
        Push(Pkt.Header(0));
        Push(Pkt.Header(1));
        Push(Pkt.Header(1), errored: true);
        Assert.Equal(0u, r.Fill);

        r.Abandon();

        Assert.Equal(1u, r.Dropped);
        Assert.False(r.Filling);
    }

    [Fact]
    public void Abandon_MidFrameEmptyAndGood_CountsNothing()
    {
        Push(Pkt.Header(0));
        Push(Pkt.Header(1));
        Assert.True(r.Filling);

        r.Abandon();

        Assert.Equal(0u, r.Dropped);
        Assert.False(r.Filling);
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 0))));
        Assert.False(r.Filling);
    }

    [Fact]
    public void Abandon_InSync_IsANoOp()
    {
        // before anything (FID unknown): the first packet is still only learned
        r.Abandon();
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 0))));
        Assert.False(r.Filling);

        // FID known, waiting for a toggle: a same-FID packet still starts nothing, and the toggle does
        r.Abandon();
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(1, Pkt.Data(4, 0), eof: true)));
        Assert.False(r.Filling);
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 0))));
        Assert.True(r.Filling);
        Assert.Equal(0u, r.Dropped);
    }

    [Fact]
    public void Abandon_AfterGap_IsANoOpAndTheNextFidIsOnlyLearned()
    {
        StartFilling();
        r.Gap();

        r.Abandon();

        Assert.Equal(1u, r.Dropped);
        Assert.Equal(UvcPushResult.None, Push(Pkt.Of(0, Pkt.Data(4, 0))));
        Assert.False(r.Filling);
    }

    // ---- the C270 capture ----

    private static List<(byte[] Frame, int Urb, long Ns, UvcPushResult Result)> Reassemble(Capture capture)
    {
        var reassembler = new UvcReassembler(TestData.FrameSize);
        var buffer = new byte[TestData.FrameSize];
        var frames = new List<(byte[], int, long, UvcPushResult)>();
        foreach (var (urb, _, bytes, errored) in capture.AllPackets())
        {
            var result = reassembler.Push(bytes, errored, buffer, capture.Urbs[urb].CompletedNs);
            if (result != UvcPushResult.None)
            {
                frames.Add((buffer.ToArray(), urb, reassembler.CompletedNs, result));
            }

            if (result == UvcPushResult.CompleteUnconsumed)
            {
                Assert.Equal(UvcPushResult.None, reassembler.Push(bytes, errored, buffer, capture.Urbs[urb].CompletedNs));
            }
        }

        Assert.Equal(0u, reassembler.Dropped);
        return frames;
    }

    [Fact]
    public void Capture_HasTheShapeTheReadmeDescribes()
    {
        var capture = TestData.Urbs;

        Assert.Equal((384, 64, 91), (capture.PacketSize, capture.PacketsPerUrb, capture.Urbs.Count));
        Assert.Single(capture.Urbs.Select(u => u.Status).Distinct());   // every URB completed alike (usbd_urb_status)
        Assert.DoesNotContain(capture.AllPackets(), p => p.Errored || p.Bytes.Length >= 2 && (p.Bytes[1] & Pkt.Err) != 0);
        var reference = capture.ReferenceFrames();
        Assert.Equal(new[] { 35, 60, 85 }, reference.Select(f => f.EndUrb));
        Assert.All(reference, f => Assert.Equal((int)TestData.FrameSize, f.Bytes.Length));
    }

    [Fact]
    public void Reassemble_TheC270Capture_SkipsThePartialFrameAndReturnsTheThreeReferenceFrames()
    {
        var capture = TestData.Urbs;

        var frames = Reassemble(capture);

        Assert.Equal(new[] { 35, 60, 85 }, frames.Select(f => f.Urb));
        Assert.All(frames, f => Assert.Equal(UvcPushResult.Complete, f.Result));
        Assert.Equal(capture.ReferenceFrames().Select(f => f.Bytes), frames.Select(f => f.Frame));
        Assert.Equal(new[] { 35, 60, 85 }.Select(i => capture.Urbs[i].CompletedNs), frames.Select(f => f.Ns));
    }

    [Fact]
    public void Reassemble_TheC270CaptureWithoutEof_CompletesUnconsumedWithTheSameFrames()
    {
        var eof = Reassemble(TestData.Urbs);

        var noEof = Reassemble(TestData.Urbs.WithoutEof());

        Assert.Equal(3, noEof.Count);
        Assert.All(noEof, f => Assert.Equal(UvcPushResult.CompleteUnconsumed, f.Result));
        Assert.Equal(eof.Select(f => f.Urb), noEof.Select(f => f.Urb));
        Assert.Equal(eof.Select(f => f.Frame), noEof.Select(f => f.Frame));
        Assert.Equal(eof.Select(f => f.Ns), noEof.Select(f => f.Ns));
    }

    [Fact]
    public void Reassemble_TheC270Capture_FramesHaveContent()
    {
        // guards against a reference and a reassembler agreeing on all-zero frames
        Assert.All(Reassemble(TestData.Urbs), f => Assert.True(f.Frame.Distinct().Count() > 16));
    }
}
