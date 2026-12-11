namespace QClr.Vision.Tests;

using System;
using System.Buffers.Binary;
using System.Text;
using QClrExamples.Vision;
using Xunit;

/// <summary>
/// <see cref="FrameRing"/>'s protocol parts (task 0023, "Pulses", "Result validation (Tier 0)", "Shared memory"):
/// packing, reconstruction, code and result checks, the doorbell rule and the layout.
/// </summary>
public sealed class FrameRingProtocolTests
{
    private const int Scoid = 7;

    /// <summary>A Tier 0 table after publishing every frameSeq from <paramref name="first"/> to <paramref name="current"/> (uint wrap allowed).</summary>
    private static uint[] Published(uint first, uint current)
    {
        var table = new uint[FrameRing.TableSize];
        for (uint f = first; ; f++)
        {
            table[f & FrameRing.SeqMask] = f;
            if (f == current)
            {
                return table;
            }
        }
    }

    private static Reject Check(int value, uint current, uint[] table, out uint frameSeq) =>
        FrameRing.CheckResult(value, Scoid, Scoid, current, table, out frameSeq);

    // ---- Pack / unpack ----

    [Theory]
    [InlineData(0, 0, 0u)]
    [InlineData(999, 1000, 0xFFFu)]
    [InlineData(1023, 1023, 0xFFFu)]
    [InlineData(0, 1000, 0u)]
    [InlineData(999, 0, 0xFFFu)]
    [InlineData(1, 1, 1u)]
    [InlineData(512, 513, 0x800u)]
    public void Pack_RoundTrips(int classIndex, int score, uint frameSeq)
    {
        int value = FrameRing.Pack(classIndex, score, frameSeq);

        Assert.Equal(classIndex, FrameRing.ClassOf(value));
        Assert.Equal(score, FrameRing.ScoreOf(value));
        Assert.Equal(frameSeq, FrameRing.SeqLowOf(value));
    }

    [Fact]
    public void Pack_KeepsOnlyFrameSeqsLow12Bits()
    {
        int value = FrameRing.Pack(5, 6, 0x12345FFF);

        Assert.Equal(0xFFFu, FrameRing.SeqLowOf(value));
        Assert.Equal(5, FrameRing.ClassOf(value));
        Assert.Equal(6, FrameRing.ScoreOf(value));
    }

    [Fact]
    public void Pack_ClassAbove1023_IsMaskedAndDoesNotReachScore()
    {
        int value = FrameRing.Pack(1024 + 3, 0, 0);

        Assert.Equal(3, FrameRing.ClassOf(value));
        Assert.Equal(0, FrameRing.ScoreOf(value));
        Assert.Equal(0u, FrameRing.SeqLowOf(value));
    }

    [Fact]
    public void Pack_ScoreAbove1023_IsMaskedAndDoesNotReachFrameSeq()
    {
        int value = FrameRing.Pack(0, 1024 + 9, 0);

        Assert.Equal(9, FrameRing.ScoreOf(value));
        Assert.Equal(0u, FrameRing.SeqLowOf(value));
        Assert.Equal(0, FrameRing.ClassOf(value));
    }

    [Fact]
    public void Pack_HighFrameSeqBit_GivesNegativeValueThatUnpacksUnsigned()
    {
        int value = FrameRing.Pack(999, 1000, 0x800);

        Assert.True(value < 0);
        Assert.Equal(0x800u, FrameRing.SeqLowOf(value));
        Assert.Equal(999, FrameRing.ClassOf(value));
        Assert.Equal(1000, FrameRing.ScoreOf(value));
    }

    [Fact]
    public void Unpack_AllBitsSet_GivesEachFieldsMaximum()
    {
        Assert.Equal(1023, FrameRing.ClassOf(-1));
        Assert.Equal(1023, FrameRing.ScoreOf(-1));
        Assert.Equal(0xFFFu, FrameRing.SeqLowOf(-1));
    }

    [Fact]
    public void Pack_FieldsOccupyTheSpecsBits()
    {
        Assert.Equal(0x3FF, FrameRing.Pack(1023, 0, 0));
        Assert.Equal(0x3FF << 10, FrameRing.Pack(0, 1023, 0));
        Assert.Equal(unchecked((int)0xFFF00000), FrameRing.Pack(0, 0, 0xFFF));
    }

    // ---- Reconstruct ----

    [Theory]
    [InlineData(100u)]
    [InlineData(4096u)]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(1u)]
    public void Reconstruct_LowOfCurrent_GivesCurrent(uint current) =>
        Assert.Equal(current, FrameRing.Reconstruct(current, current & FrameRing.SeqMask));

    [Fact]
    public void Reconstruct_LowJustAboveCurrents_WrapsBackNearly4096()
    {
        uint current = 10000; // low 0x710

        Assert.Equal(current - 4095, FrameRing.Reconstruct(current, (current + 1) & FrameRing.SeqMask));
        Assert.Equal(current - (4096 - 50), FrameRing.Reconstruct(current, (current + 50) & FrameRing.SeqMask));
    }

    [Fact]
    public void Reconstruct_LowJustBelowCurrents_GivesRecentFrame() =>
        Assert.Equal(9970u, FrameRing.Reconstruct(10000, 9970 & FrameRing.SeqMask));

    [Fact]
    public void Reconstruct_AcrossUintWrap_GivesFrameBeforeZero()
    {
        // current 5, low 0xFFE: 5 - ((5 - 0xFFE) & 0xFFF) = 5 - 7 = 0xFFFFFFFE
        Assert.Equal(0xFFFFFFFEu, FrameRing.Reconstruct(5, 0xFFE));
        Assert.Equal(0xFFFFFFFFu, FrameRing.Reconstruct(0, 0xFFF));
    }

    [Fact]
    public void Reconstruct_DistanceIsAlwaysTheMaskedDifference()
    {
        uint[] currents = [0, 1, 5, 30, 4095, 4096, 4097, 123456, 0x7FFFFFFF, 0x80000000, 0xFFFFF000, 0xFFFFFFFF];
        foreach (uint current in currents)
        {
            for (uint low = 0; low <= FrameRing.SeqMask; low++)
            {
                uint full = FrameRing.Reconstruct(current, low);

                Assert.Equal((current - low) & FrameRing.SeqMask, current - full);
                Assert.Equal(low, full & FrameRing.SeqMask);
            }
        }
    }

    // ---- CheckCode ----

    [Theory]
    [InlineData(-1)]
    [InlineData(-128)]
    [InlineData(int.MinValue)]
    public void CheckCode_Negative_IsKernel(int code) => Assert.Equal(Reject.Kernel, FrameRing.CheckCode(code));

    [Theory]
    [InlineData(FrameRing.HelloCode)]
    [InlineData(FrameRing.ResultCode)]
    public void CheckCode_HelloOrResult_IsNone(int code) => Assert.Equal(Reject.None, FrameRing.CheckCode(code));

    [Fact]
    public void CheckCode_Ten_IsFlood() => Assert.Equal(Reject.Flood, FrameRing.CheckCode(10));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(11)]
    [InlineData(127)]
    [InlineData(int.MaxValue)]
    public void CheckCode_Unknown_IsCode(int code) => Assert.Equal(Reject.Code, FrameRing.CheckCode(code));

    [Fact]
    public void Codes_HaveTheSpecsValues()
    {
        Assert.Equal(1, FrameRing.FrameReadyCode);
        Assert.Equal(2, FrameRing.HelloCode);
        Assert.Equal(4, FrameRing.ResultCode);
        Assert.Equal(10, FrameRing.FloodCode);
    }

    // ---- CheckResult: sender ----

    [Fact]
    public void CheckResult_NoAcceptedHello_IsSender()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.Sender, FrameRing.CheckResult(FrameRing.Pack(1, 1, 1000), Scoid, -1, 1000, table, out _));
    }

    [Fact]
    public void CheckResult_NoAcceptedHelloAndScoidMinusOne_IsSender()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.Sender, FrameRing.CheckResult(FrameRing.Pack(1, 1, 1000), -1, -1, 1000, table, out _));
    }

    [Fact]
    public void CheckResult_ScoidMismatch_IsSender()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.Sender, FrameRing.CheckResult(FrameRing.Pack(1, 1, 1000), Scoid + 1, Scoid, 1000, table, out _));
    }

    [Fact]
    public void CheckResult_ScoidMismatchWithEverythingElseBad_IsSender()
    {
        // stale, wrong table length and out-of-range class and score: sender is checked first
        int value = FrameRing.Pack(1023, 1023, 1000 - 100);

        Assert.Equal(Reject.Sender, FrameRing.CheckResult(value, Scoid + 1, Scoid, 1000, new uint[3], out _));
    }

    // ---- CheckResult: window ----

    [Fact]
    public void CheckResult_StaleBy30_IsAccepted()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.None, Check(FrameRing.Pack(1, 1, 970), 1000, table, out uint frameSeq));
        Assert.Equal(970u, frameSeq);
    }

    [Fact]
    public void CheckResult_StaleBy31_IsWindow()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(1, 1, 969), 1000, table, out uint frameSeq));
        Assert.Equal(969u, frameSeq);
    }

    [Fact]
    public void CheckResult_StaleBy100_IsWindow()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(1, 1, 900), 1000, table, out _));
    }

    [Fact]
    public void CheckResult_FutureFrameSeq_IsWindow()
    {
        var table = Published(1, 10000);

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(1, 1, 10000 + 50), 10000, table, out uint frameSeq));
        Assert.Equal(10000u - (4096 - 50), frameSeq);
    }

    [Fact]
    public void CheckResult_EmptyTableEntry_IsWindow()
    {
        var table = Published(1, 1000);
        table[995] = 0;

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(1, 1, 995), 1000, table, out _));
    }

    [Fact]
    public void CheckResult_OverwrittenTableEntry_IsWindow()
    {
        var table = Published(1, 5000);
        table[4990 & FrameRing.SeqMask] = 4990 - 4096;

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(1, 1, 4990), 5000, table, out _));
    }

    [Fact]
    public void CheckResult_FrameSeqZero_IsWindow()
    {
        // entry 0 still holds 0 (empty), which would otherwise match a reconstructed 0
        var table = Published(1, 20);

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(1, 1, 0), 20, table, out uint frameSeq));
        Assert.Equal(0u, frameSeq);
    }

    [Fact]
    public void CheckResult_NothingPublishedYet_IsWindow()
    {
        var table = new uint[FrameRing.TableSize];

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(1, 1, 0), 0, table, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4095)]
    [InlineData(4097)]
    public void CheckResult_WrongTableLength_IsWindow(int length)
    {
        var table = new uint[length];
        for (uint f = 1; f <= 1000 && f < length; f++)
        {
            table[f] = f;
        }

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(1, 1, 1000), 1000, table, out _));
    }

    [Fact]
    public void CheckResult_StaleWithOutOfRangeClass_IsWindowBeforeRange()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(1000, 1001, 900), 1000, table, out _));
    }

    // ---- CheckResult: range ----

    [Fact]
    public void CheckResult_Class1000_IsRange()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.Range, Check(FrameRing.Pack(1000, 500, 1000), 1000, table, out _));
    }

    [Fact]
    public void CheckResult_Class1023_IsRange()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.Range, Check(FrameRing.Pack(1023, 500, 1000), 1000, table, out _));
    }

    [Fact]
    public void CheckResult_Score1001_IsRange()
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.Range, Check(FrameRing.Pack(5, 1001, 1000), 1000, table, out _));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(999, 1000)]
    [InlineData(500, 1)]
    public void CheckResult_RangeLimits_AreAccepted(int classIndex, int score)
    {
        var table = Published(1, 1000);

        Assert.Equal(Reject.None, Check(FrameRing.Pack(classIndex, score, 999), 1000, table, out uint frameSeq));
        Assert.Equal(999u, frameSeq);
    }

    // ---- CheckResult: valid ----

    [Fact]
    public void CheckResult_CurrentFrame_IsAccepted()
    {
        var table = Published(1, 123456);

        Assert.Equal(Reject.None, Check(FrameRing.Pack(42, 870, 123456), 123456, table, out uint frameSeq));
        Assert.Equal(123456u, frameSeq);
    }

    [Fact]
    public void CheckResult_FirstFrame_IsAccepted()
    {
        var table = Published(1, 1);

        Assert.Equal(Reject.None, Check(FrameRing.Pack(42, 870, 1), 1, table, out uint frameSeq));
        Assert.Equal(1u, frameSeq);
    }

    [Theory]
    [InlineData(0xFFFFFFFEu)]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(0xFFFFFFF0u)]
    [InlineData(3u)]
    [InlineData(5u)]
    public void CheckResult_AcrossUintWrap_IsAccepted(uint published)
    {
        const uint current = 5;
        var table = Published(0xFFFFF000, current);

        Assert.Equal(Reject.None, Check(FrameRing.Pack(7, 700, published), current, table, out uint frameSeq));
        Assert.Equal(published, frameSeq);
    }

    [Fact]
    public void CheckResult_AcrossUintWrapStaleBy31_IsWindow()
    {
        const uint current = 5;
        var table = Published(0xFFFFF000, current);

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(7, 700, 0xFFFFFFE6), current, table, out uint frameSeq));
        Assert.Equal(0xFFFFFFE6u, frameSeq);
    }

    [Fact]
    public void CheckResult_AcrossUintWrapFuture_IsWindow()
    {
        const uint current = 0xFFFFFFF0;
        var table = Published(0xFFFF0000, current);

        Assert.Equal(Reject.Window, Check(FrameRing.Pack(7, 700, unchecked(current + 50)), current, table, out _));
    }

    // ---- Answers ----

    [Fact]
    public void Answers_SameFrame_IsTrue() => Assert.True(FrameRing.Answers(500, 500));

    [Fact]
    public void Answers_NewerFrame_IsTrue() => Assert.True(FrameRing.Answers(501, 500));

    [Fact]
    public void Answers_OlderFrame_IsFalse() => Assert.False(FrameRing.Answers(499, 500));

    [Fact]
    public void Answers_NewerAcrossWrap_IsTrue() => Assert.True(FrameRing.Answers(2, 0xFFFFFFFE));

    [Fact]
    public void Answers_OlderAcrossWrap_IsFalse() => Assert.False(FrameRing.Answers(0xFFFFFFFE, 2));

    // ---- layout ----

    [Fact]
    public void SlotSize_IsCacheLineMultipleHoldingHeaderAndTensor()
    {
        Assert.Equal(0, FrameRing.SlotSize % 64);
        Assert.True(FrameRing.SlotSize >= FrameRing.DataOffset + FrameRing.TensorBytes);
        Assert.True(FrameRing.SlotSize - 64 < FrameRing.DataOffset + FrameRing.TensorBytes);
    }

    [Fact]
    public void TensorBytes_Is224Squared3()
    {
        Assert.Equal(224, FrameRing.Side);
        Assert.Equal(224 * 224 * 3, FrameRing.TensorBytes);
    }

    [Fact]
    public void TotalSize_IsHeaderAndThreeSlots()
    {
        Assert.Equal(3, FrameRing.Slots);
        Assert.Equal(64, FrameRing.HeaderSize);
        Assert.Equal(64 + 3 * FrameRing.SlotSize, FrameRing.TotalSize);
    }

    [Fact]
    public void SlotOffset_IsCacheLineAlignedAndContiguous()
    {
        for (int i = 0; i < FrameRing.Slots; i++)
        {
            Assert.Equal(0, FrameRing.SlotOffset(i) % 64);
            Assert.Equal(FrameRing.HeaderSize + i * FrameRing.SlotSize, FrameRing.SlotOffset(i));
        }

        Assert.Equal(FrameRing.TotalSize, FrameRing.SlotOffset(FrameRing.Slots - 1) + FrameRing.SlotSize);
    }

    [Fact]
    public void Header_FieldsFitTheHeaderWithoutOverlap()
    {
        int[] u32 = [FrameRing.MagicOffset, FrameRing.VersionOffset, FrameRing.SlotsOffset, FrameRing.SlotSizeOffset,
            FrameRing.WidthOffset, FrameRing.HeightOffset, FrameRing.FormatOffset, FrameRing.WriterPidOffset,
            FrameRing.ResultChidOffset, FrameRing.LatestOffset];
        for (int i = 0; i < u32.Length; i++)
        {
            Assert.Equal(i * 4, u32[i]);
        }

        Assert.Equal(40, FrameRing.NonceOffset);
        Assert.Equal(0, FrameRing.NonceOffset % 8);
        Assert.True(FrameRing.NonceOffset + 8 <= FrameRing.HeaderSize);
    }

    [Fact]
    public void SlotHeader_FieldsFitBeforeData()
    {
        Assert.Equal(0, FrameRing.SeqOffset);
        Assert.Equal(4, FrameRing.FrameSeqOffset);
        Assert.Equal(8, FrameRing.CompletedOffset);
        Assert.Equal(0, FrameRing.CompletedOffset % 8);
        Assert.True(FrameRing.CompletedOffset + 8 <= FrameRing.LengthOffset);
        Assert.True(FrameRing.LengthOffset + 4 <= FrameRing.DataOffset);
    }

    [Fact]
    public void Magic_IsQvf1LittleEndian()
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, FrameRing.Magic);

        Assert.Equal("QVF1", Encoding.ASCII.GetString(bytes));
    }

    [Fact]
    public void Window_IsTwoSecondsAt15Fps_AndTableCoversTheMask()
    {
        Assert.Equal(30u, FrameRing.Window);
        Assert.Equal(1000, FrameRing.Classes);
        Assert.Equal((int)FrameRing.SeqMask + 1, FrameRing.TableSize);
    }
}
