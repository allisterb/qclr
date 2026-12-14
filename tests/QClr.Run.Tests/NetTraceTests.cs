namespace QClr.Run.Tests;

using System;
using System.IO;
using System.Linq;
using Xunit;
using Row = NetTraceBuilder.Row;
using Meta = NetTraceBuilder.Meta;

/// <summary>
/// <see cref="NetTrace"/> (task 0027 phase 1): NetTrace version 4 files, from synthetic streams built by
/// <see cref="NetTraceBuilder"/> and from a real Mono trace recorded on the Pi (Fixtures/nettrace).
/// </summary>
public sealed class NetTraceTests
{
    private static readonly Meta other = new(2, "Other-Provider", 7, "Other", [(9, "Value")]);

    private static byte[] Payload(int n) => Enumerable.Range(0, n).Select(i => (byte)(0xA0 + i)).ToArray();

    // One metadata block (GC event as 1, another as 2) and one event block
    private static NetTraceBuilder Simple(bool compressed, params Row[] rows) =>
        new NetTraceBuilder().Trace().MetadataBlock(compressed, NetTraceBuilder.GcMeta(), other).EventBlock(compressed, rows);

    private static FormatException Rejected(byte[] data) => Assert.Throws<FormatException>(() => NetTrace.Read(data));

    private static string Hex(byte[] b) => Convert.ToHexString(b);

    // The Trace object

    [Fact]
    public void Read_TraceObject_GivesItsFields()
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace(syncTicks: 5_000, frequency: 19_200_000, processId: 53362708,
                                                               utc: [2026, 12, 1, 14, 15, 13, 16, 223]).ToArray());

        Assert.Equal(new DateTime(2026, 12, 14, 15, 13, 16, 223, DateTimeKind.Utc), trace.SyncTimeUtc);
        Assert.Equal(DateTimeKind.Utc, trace.SyncTimeUtc.Kind);
        Assert.Equal(5_000, trace.SyncTicks);
        Assert.Equal(19_200_000, trace.TicksPerSecond);
        Assert.Equal(53362708, trace.ProcessId);
        Assert.Empty(trace.Events);
        Assert.Equal(0, trace.LostEvents);
        Assert.False(trace.Truncated);
    }

    [Fact]
    public void Read_ImpossibleSyncTime_IsTheUnixEpoch() =>
        Assert.Equal(DateTime.UnixEpoch, NetTrace.Read(new NetTraceBuilder().Trace(utc: [2026, 13, 0, 40, 0, 0, 0, 0]).ToArray()).SyncTimeUtc);

    [Fact]
    public void Microseconds_IsFromTheSyncTimestampAtTheTickRate()
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace(syncTicks: 1_000, frequency: 19_200_000).ToArray());

        Assert.Equal(0, trace.Microseconds(1_000));
        Assert.Equal(1_000_000, trace.Microseconds(1_000 + 19_200_000), 6);
        Assert.Equal(2.5, trace.Microseconds(1_048), 6);
        Assert.Equal(-2.5, trace.Microseconds(952), 6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Read_TickRateNotPositive_IsRejected(long frequency) =>
        Assert.Contains("tick frequency", Rejected(new NetTraceBuilder().Trace(frequency: frequency).ToArray()).Message);

    [Fact]
    public void Read_NoTraceObject_IsRejected() =>
        Assert.Contains("no Trace object", Rejected(new NetTraceBuilder().ToArray()).Message);

    [Fact]
    public void Read_BlockBeforeTheTraceObject_IsRejected() =>
        Assert.Contains("before the Trace object", Rejected(new NetTraceBuilder().MetadataBlock(true, NetTraceBuilder.GcMeta()).Trace().ToArray()).Message);

    [Fact]
    public void Read_TraceObjectNeedingANewerReader_IsRejected() =>
        Assert.Contains("needs a newer reader", Rejected(new NetTraceBuilder().Trace(version: 5, minimum: 5).ToArray()).Message);

    [Fact]
    public void Read_NewerTraceVersionThatVersion4CanRead_IsAccepted() =>
        Assert.Equal(4242, NetTrace.Read(new NetTraceBuilder().Trace(version: 5, minimum: 4).ToArray()).ProcessId);

    [Fact]
    public void Read_BlockNeedingANewerReader_IsRejected() =>
        Assert.Contains("EventBlock version 2 needs a newer reader",
                        Rejected(new NetTraceBuilder().Trace().EventBlock(true, [], minimum: 3).ToArray()).Message);

    // The stream header

    [Fact]
    public void Read_WrongMagic_IsRejected() =>
        Assert.Contains("no 'Nettrace' magic", Rejected(new NetTraceBuilder(magic: "Nettracf").Trace().ToArray()).Message);

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void Read_ShorterThanTheMagic_IsRejected(int length) =>
        Rejected(new NetTraceBuilder().Trace().ToArray()[..length]);

    [Fact]
    public void Read_WrongSerializationName_IsRejected() =>
        Assert.Contains("unsupported NetTrace layout", Rejected(new NetTraceBuilder(serialization: "!FastSerialization.2").Trace().ToArray()).Message);

    [Fact]
    public void Read_Version6Header_IsRejected()
    {
        // NetTrace 6: the magic, then uint32 Reserved = 0, MajorVersion = 6, MinorVersion, then blocks
        byte[] v6 = [.. "Nettrace"u8, .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(6), .. BitConverter.GetBytes(0), .. new byte[64]];

        Assert.Contains("format version 6 isn't supported", Rejected(v6).Message);
    }

    [Fact]
    public void Read_RandomBytes_IsAFormatException() =>
        Rejected([.. "Nettrace"u8, .. Enumerable.Repeat((byte)0xFF, 64)]);

    // Objects

    [Fact]
    public void Read_UnknownObject_IsRejected() =>
        Assert.Contains("unknown NetTrace object 'Gizmo'", Rejected(new NetTraceBuilder().Trace().Object("Gizmo", [1, 2, 3, 4]).ToArray()).Message);

    [Fact]
    public void Read_UnexpectedTag_IsRejected() =>
        Assert.Contains("unexpected tag 9", Rejected(new NetTraceBuilder().Trace().Raw(9).ToArray()).Message);

    [Fact]
    public void Read_ObjectNotClosed_IsRejected()
    {
        var data = new NetTraceBuilder().Trace().ToArray();
        data[^2] = 7; // the Trace object's EndObject

        Assert.Contains("Trace object not closed", Rejected(data).Message);
    }

    [Fact]
    public void Read_StackAndSequencePointBlocks_AreSkipped()
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace()
            .MetadataBlock(true, NetTraceBuilder.GcMeta())
            .StackBlock([0x7F00_0000_1000, 0x7F00_0000_2000], [0x1234])
            .EventBlock(true, [new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6))])
            .SequencePointBlock(2_000, (77, 1), (78, 9))
            .EventBlock(true, [new Row(1, 2, 77, 3_000, NetTraceBuilder.GcPayload(11))])
            .ToArray());

        Assert.Equal([6, 11], trace.Events.Select(e => (int)e.Payload[0]));
        Assert.Equal(0, trace.LostEvents);
        Assert.False(trace.Truncated);
    }

    [Fact]
    public void Read_SequencePointWithNoThreads_IsSkipped() =>
        Assert.False(NetTrace.Read(new NetTraceBuilder().Trace().SequencePointBlock(1_000).ToArray()).Truncated);

    // Metadata

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_Metadata_GivesProviderEventIdNameAndFieldTypes(bool compressed)
    {
        var trace = NetTrace.Read(Simple(compressed, new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6)), new Row(2, 2, 77, 2_001, Payload(4))).ToArray());

        var gc = trace.Events[0].Metadata;
        Assert.Equal(new NetTrace.Metadata(1, GcTrace.Provider, 38, "MonoProfilerGCEvent", gc.FieldTypes), gc);
        Assert.Equal([6, 10], gc.FieldTypes!);
        var o = trace.Events[1].Metadata;
        Assert.Equal(("Other-Provider", 7, "Other"), (o.Provider, o.EventId, o.Name));
        Assert.Equal([9], o.FieldTypes!);
    }

    [Fact]
    public void Read_MetadataWithNestedObjectField_HasNoFieldTypes()
    {
        var nested = new Meta(3, "P", 1, "Nested", [(9, "A"), (1, "Obj"), (9, "B")]);
        var trace = NetTrace.Read(new NetTraceBuilder().Trace().MetadataBlock(true, nested).EventBlock(true, [new Row(3, 1, 1, 10, Payload(8))]).ToArray());

        Assert.Null(Assert.Single(trace.Events).Metadata.FieldTypes);
    }

    [Fact]
    public void Read_MetadataWithoutAFieldList_HasNoFields()
    {
        var bare = new Meta(3, "P", 1, "Bare", null);
        var trace = NetTrace.Read(new NetTraceBuilder().Trace().MetadataBlock(false, bare).EventBlock(false, [new Row(3, 1, 1, 10, [])]).ToArray());

        Assert.Empty(Assert.Single(trace.Events).Metadata.FieldTypes!);
    }

    [Fact]
    public void Read_EventsWithUnknownMetadata_AreLeftOutButCountForSequences()
    {
        var trace = NetTrace.Read(Simple(true,
            new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6)),
            new Row(99, 2, 77, 2_001, Payload(3)),
            new Row(1, 3, 77, 2_002, NetTraceBuilder.GcPayload(11))).ToArray());

        Assert.Equal([1u, 3u], trace.Events.Select(e => e.Sequence));
        Assert.Equal(0, trace.LostEvents);
    }

    [Fact]
    public void Read_MetadataInALaterBlock_AppliesToLaterEvents()
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace()
            .MetadataBlock(true, NetTraceBuilder.GcMeta())
            .EventBlock(true, [new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6))])
            .MetadataBlock(true, other)
            .EventBlock(true, [new Row(2, 2, 77, 2_001, Payload(2))])
            .ToArray());

        Assert.Equal(["MonoProfilerGCEvent", "Other"], trace.Events.Select(e => e.Metadata.Name));
    }

    [Fact]
    public void Read_Keep_KeepsOnlyTheAcceptedEventsButStillCountsGapsInTheOthers()
    {
        var trace = NetTrace.Read(Simple(true,
            new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6)),
            new Row(2, 2, 77, 2_001, Payload(3)),
            new Row(2, 5, 77, 2_002, Payload(3)),
            new Row(1, 6, 77, 2_003, NetTraceBuilder.GcPayload(11))).ToArray(), GcTrace.Keep);

        Assert.Equal([1u, 6u], trace.Events.Select(e => e.Sequence));
        Assert.All(trace.Events, e => Assert.Equal(GcTrace.GcEventId, e.Metadata.EventId));
        Assert.Equal(2, trace.LostEvents);
    }

    [Fact]
    public void Read_KeepNull_KeepsEverything() =>
        Assert.Equal(2, NetTrace.Read(Simple(true, new Row(1, 1, 77, 1, NetTraceBuilder.GcPayload(6)), new Row(2, 2, 77, 2, [])).ToArray(), null).Events.Count);

    [Fact]
    public void Keep_IsMonoProfilerEvent38Only()
    {
        Assert.True(GcTrace.Keep(new NetTrace.Metadata(9, GcTrace.Provider, 38, "x", null)));
        Assert.False(GcTrace.Keep(new NetTrace.Metadata(9, GcTrace.Provider, 37, "x", null)));
        Assert.False(GcTrace.Keep(new NetTrace.Metadata(9, "Microsoft-Windows-DotNETRuntime", 38, "x", null)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_MetadataWithId0_IsIgnoredAndEventsWithId0AreNeverKept(bool compressed)
    {
        var zero = new Meta(0, GcTrace.Provider, 38, "Zero", []);
        var trace = NetTrace.Read(new NetTraceBuilder().Trace().MetadataBlock(compressed, zero, other)
            .EventBlock(compressed, [new Row(0, 0, 77, 10, NetTraceBuilder.GcPayload(6)), new Row(2, 1, 77, 11, Payload(2))]).ToArray());

        Assert.Equal("Other", Assert.Single(trace.Events).Metadata.Name);
    }

    // Uncompressed rows

    [Fact]
    public void Read_UncompressedRowWithTrailingBytes_SkipsToItsStatedEnd()
    {
        var trace = NetTrace.Read(Simple(false,
            new Row(2, 1, 77, 10, Payload(3)) { Trailing = 6 },
            new Row(2, 2, 77, 11, Payload(5)) { Trailing = 1 },
            new Row(1, 3, 77, 12, NetTraceBuilder.GcPayload(6))).ToArray());

        Assert.Equal([(1u, Hex(Payload(3))), (2u, Hex(Payload(5))), (3u, Hex(NetTraceBuilder.GcPayload(6)))],
                     trace.Events.Select(e => (e.Sequence, Hex(e.Payload))));
        Assert.Equal(0, trace.LostEvents);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1_000)]
    [InlineData(int.MaxValue)]
    public void Read_UncompressedRowSizeNegativeOrPastTheBlock_IsRejected(int rowSize) =>
        Assert.Contains("overruns its block", Rejected(Simple(false, new Row(2, 1, 77, 10, Payload(4)) { RowSize = rowSize }).ToArray()).Message);

    [Fact]
    public void Read_UncompressedRowSizeTooSmallForThePayload_IsRejected() =>
        Assert.Contains("overruns its row", Rejected(Simple(false, new Row(2, 1, 77, 10, Payload(40)) { RowSize = 80 }).ToArray()).Message);

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(19)]
    public void Read_BlockShorterThanItsHeader_IsRejected(int size)
    {
        var data = new NetTraceBuilder().Trace().EventBlock(true, [new Row(1, 1, 1, 10, [])]).ToArray();
        BitConverter.GetBytes(size).CopyTo(data, EventBlockOffsets(data).SizeAt);

        Assert.Contains("shorter than its header", Rejected(data).Message);
    }

    [Fact]
    public void Read_StackBlockShorterThan20Bytes_IsStillSkipped() =>
        Assert.False(NetTrace.Read(new NetTraceBuilder().Trace().StackBlock([]).ToArray()).Truncated);

    [Fact]
    public void Read_UncompressedRowsWithAlignmentPadding_GiveEveryField()
    {
        var builder = Simple(false,
            new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6, 0)) { Thread = 5, Processor = 3, Stack = 9, Activity = Guid.NewGuid() },
            new Row(2, 2, 77, 2_010, Payload(1)) { Sorted = true },
            new Row(2, 3, 78, 2_020, Payload(6)),
            new Row(1, 4, 77, 2_030, NetTraceBuilder.GcPayload(11, 0)));

        var trace = NetTrace.Read(builder.ToArray());

        Assert.True(builder.PaddingBytes > 0, "the stream should need alignment padding");
        Assert.Equal([(1, 1u, 77L, 2_000L), (2, 2u, 77L, 2_010L), (2, 3u, 78L, 2_020L), (1, 4u, 77L, 2_030L)],
                     trace.Events.Select(e => (e.Metadata.Id, e.Sequence, e.CaptureThread, e.Ticks)));
        Assert.Equal([Hex(NetTraceBuilder.GcPayload(6, 0)), Hex(Payload(1)), Hex(Payload(6)), Hex(NetTraceBuilder.GcPayload(11, 0))],
                     trace.Events.Select(e => Hex(e.Payload)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Read_UncompressedPayloadOfAnySize_IsRealigned(int size)
    {
        var trace = NetTrace.Read(Simple(false, new Row(2, 1, 1, 10, Payload(size)), new Row(2, 2, 1, 11, Payload(size + 1))).ToArray());

        Assert.Equal([Hex(Payload(size)), Hex(Payload(size + 1))], trace.Events.Select(e => Hex(e.Payload)));
    }

    [Fact]
    public void Read_UncompressedSortedBit_IsNotPartOfTheMetadataId() =>
        Assert.Equal(1, Assert.Single(NetTrace.Read(Simple(false, new Row(1, 1, 1, 10, NetTraceBuilder.GcPayload(6)) { Sorted = true }).ToArray()).Events).Metadata.Id);

    [Fact]
    public void Read_LargerBlockHeader_IsSkippedToItsSize()
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace().MetadataBlock(true, NetTraceBuilder.GcMeta())
                                                       .EventBlock(true, [new Row(1, 1, 1, 10, NetTraceBuilder.GcPayload(6))], headerSize: 28).ToArray());

        Assert.Equal(NetTraceBuilder.GcPayload(6), Assert.Single(trace.Events).Payload);
    }

    [Theory]
    [InlineData((short)0)]
    [InlineData((short)19)]
    public void Read_BlockHeaderTooSmall_IsRejected(short headerSize)
    {
        var data = new NetTraceBuilder().Trace().EventBlock(true, [new Row(1, 1, 1, 10, [])]).ToArray();
        BitConverter.GetBytes(headerSize).CopyTo(data, EventBlockOffsets(data).HeaderAt);

        Assert.Contains("block header of", Rejected(data).Message);
    }

    [Fact]
    public void Read_UncompressedPayloadOverrunningItsRow_IsRejected()
    {
        var data = Simple(false, new Row(2, 1, 1, 10, Payload(4))).ToArray();
        // the last row's PayloadSize: 4 payload bytes and the EndObject and end tags after it
        var at = data.Length - 2 - 4 - 4;
        BitConverter.GetBytes(40).CopyTo(data, at);

        Assert.Contains("overruns", Rejected(data).Message);
    }

    [Fact]
    public void Read_CompressedPayloadOverrunningItsBlock_IsRejected()
    {
        var data = Simple(true, new Row(2, 1, 1, 10, Payload(4))).ToArray();
        // the compressed row ends: ... size varint (4), 4 payload bytes, EndObject, end tag
        Assert.Equal(4, data[^7]);
        data[^7] = 100;

        Assert.Contains("overruns its block", Rejected(data).Message);
    }

    [Fact]
    public void Read_NegativeBlockSize_IsRejected()
    {
        var data = new NetTraceBuilder().Trace().EventBlock(true, []).ToArray();
        var (sizeAt, _) = EventBlockOffsets(data);
        Assert.Equal(20, BitConverter.ToInt32(data, sizeAt));
        BitConverter.GetBytes(-1).CopyTo(data, sizeAt);

        Assert.Contains("negative size", Rejected(data).Message);
    }

    [Fact]
    public void Read_BlockSizeBeyondTheFile_IsTruncation()
    {
        var data = new NetTraceBuilder().Trace().MetadataBlock(true, other).EventBlock(true, [new Row(2, 1, 1, 10, [])]).ToArray();
        BitConverter.GetBytes(1_000_000).CopyTo(data, EventBlockOffsets(data).SizeAt);

        var trace = NetTrace.Read(data);

        Assert.True(trace.Truncated);
        Assert.Empty(trace.Events);
    }

    // The last event block's size field (after its type object) and its header (after 4-byte file alignment)
    private static (int SizeAt, int HeaderAt) EventBlockOffsets(byte[] data)
    {
        var sizeAt = data.AsSpan().LastIndexOf("EventBlock"u8) + "EventBlock".Length + 1;
        return (sizeAt, (sizeAt + 4 + 3) / 4 * 4);
    }

    // Header compression

    [Fact]
    public void Read_CompressedRows_DecodeDeltasAndRepeats()
    {
        var trace = NetTrace.Read(Simple(true,
            new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6)),
            new Row(1, 2, 77, 2_000, NetTraceBuilder.GcPayload(10)), // same thread, next sequence, same time: only the flags byte and a zero delta
            new Row(2, 3, 77, 2_500, Payload(9)),
            new Row(2, 1, 78, 2_501, Payload(9)), // another capture thread
            new Row(1, 4, 77, 3_000, NetTraceBuilder.GcPayload(11))).ToArray());

        Assert.Equal([(1, 1u, 77L, 2_000L), (1, 2u, 77L, 2_000L), (2, 3u, 77L, 2_500L), (2, 1u, 78L, 2_501L), (1, 4u, 77L, 3_000L)],
                     trace.Events.Select(e => (e.Metadata.Id, e.Sequence, e.CaptureThread, e.Ticks)));
        Assert.Equal(0, trace.LostEvents);
    }

    public static TheoryData<int> FlagBits => [1, 2, 4, 8, 16, 32, 64, 128];

    [Theory]
    [MemberData(nameof(FlagBits))]
    public void Read_EachCompressedHeaderFlag_IsDecoded(int bit)
    {
        // the first row sets every field; the second changes only the field group of this bit (or forces it unchanged)
        var first = new Row(2, 1, 77, 2_000, Payload(3)) { Thread = 300, Processor = 2, Stack = 4, Activity = Guid.NewGuid(), RelatedActivity = Guid.NewGuid() };
        var second = bit switch
        {
            1 => first with { MetadataId = 1, Sequence = 2, Ticks = 2_100, Payload = NetTraceBuilder.GcPayload(6) },
            2 => first with { Sequence = 9, CaptureThread = 1 << 20, Processor = 200, Ticks = 2_100 },
            4 => first with { Sequence = 2, Thread = 1L << 40, Ticks = 2_100 },
            8 => first with { Sequence = 2, Stack = 100_000, Ticks = 2_100 },
            16 => first with { Sequence = 2, Activity = Guid.NewGuid(), Ticks = 2_100 },
            32 => first with { Sequence = 2, RelatedActivity = Guid.NewGuid(), Ticks = 2_100 },
            64 => first with { Sequence = 2, Sorted = true, Ticks = 2_100 },
            _ => first with { Sequence = 2, Payload = Payload(200), Ticks = 2_100 },
        };
        var third = second with { Sequence = second.Sequence + 1, Ticks = 2_200, Sorted = false, Force = bit };

        var trace = NetTrace.Read(Simple(true, first, second, third).ToArray());

        Assert.Equal([Expected(first), Expected(second), Expected(third)],
                     trace.Events.Select(e => (e.Metadata.Id, e.Sequence, e.CaptureThread, e.Ticks, Hex(e.Payload))));
    }

    private static (int, uint, long, long, string) Expected(Row r) => (r.MetadataId, r.Sequence, r.CaptureThread, r.Ticks, Hex(r.Payload));

    [Fact]
    public void Read_EveryCompressedFlagAtOnce_IsDecoded()
    {
        var row = new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6)) { Force = 0xFF, Thread = 1, Stack = 2, Activity = Guid.NewGuid(), RelatedActivity = Guid.NewGuid() };
        var next = row with { Sequence = 2, Ticks = 2_001, Payload = NetTraceBuilder.GcPayload(11) };

        var trace = NetTrace.Read(Simple(true, row, next).ToArray());

        Assert.Equal([Expected(row), Expected(next)], trace.Events.Select(e => (e.Metadata.Id, e.Sequence, e.CaptureThread, e.Ticks, Hex(e.Payload))));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(127L)]
    [InlineData(128L)]
    [InlineData(16_383L)]
    [InlineData(16_384L)]
    [InlineData(4_294_967_295L)]
    [InlineData(1L << 40)]
    [InlineData(long.MaxValue)]
    public void Read_VarintTimestampsAndThreads_RoundTrip(long value)
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace(syncTicks: 0).MetadataBlock(true, other)
                                                       .EventBlock(true, [new Row(2, 1, value, value, Payload(1))]).ToArray());

        var e = Assert.Single(trace.Events);
        Assert.Equal((value, value), (e.CaptureThread, e.Ticks));
    }

    [Fact]
    public void Read_VarintLongerThan64Bits_IsRejected()
    {
        // a compressed row whose timestamp varint doesn't end within 10 bytes
        var block = new NetTraceBuilder().Trace().MetadataBlock(true, other).ToArray(endTag: false);
        var rows = new MemoryStream();
        rows.WriteByte(1 | 2);
        rows.WriteByte(2);           // metadata id
        rows.WriteByte(0);           // sequence delta
        rows.WriteByte(1);           // capture thread
        rows.WriteByte(0);           // processor
        rows.Write(Enumerable.Repeat((byte)0x80, 11).ToArray()); // timestamp: 11 continuation bytes
        rows.WriteByte(0);
        var withBlock = WithEventBlockBody(block, rows.ToArray());

        Assert.Contains("variable-length integer too long", Rejected(withBlock).Message);
    }

    [Fact]
    public void Read_HandcraftedBlock_MatchesTheBuilder()
    {
        // guards WithEventBlockBody itself: a well-formed row through it reads back
        var block = new NetTraceBuilder().Trace().MetadataBlock(true, other).ToArray(endTag: false);
        byte[] row = [1 | 2 | 128, 2, 0, 1, 0, 10, 2, 0xAB, 0xCD];

        var e = Assert.Single(NetTrace.Read(WithEventBlockBody(block, row)).Events);

        Assert.Equal((1u, 1L, 10L, "ABCD"), (e.Sequence, e.CaptureThread, e.Ticks, Hex(e.Payload)));
    }

    // Appends an EventBlock with a 20-byte compressed header and the given raw rows, then the end tag
    private static byte[] WithEventBlockBody(byte[] prefix, byte[] rows)
    {
        var s = new MemoryStream();
        s.Write(prefix);
        s.Write([5, 5, 1]);
        s.Write(BitConverter.GetBytes(2));
        s.Write(BitConverter.GetBytes(2));
        s.Write(BitConverter.GetBytes(10));
        s.Write("EventBlock"u8);
        s.WriteByte(6);
        s.Write(BitConverter.GetBytes(20 + rows.Length));
        while (s.Position % 4 != 0) s.WriteByte(0);
        s.Write(BitConverter.GetBytes((short)20));
        s.Write(BitConverter.GetBytes((short)1));
        s.Write(new byte[16]);
        s.Write(rows);
        s.WriteByte(6);
        s.WriteByte(1);
        return s.ToArray();
    }

    [Fact]
    public void Read_CompressionState_ResetsAtEachBlock()
    {
        // the second block's first row repeats the first block's last header exactly; a reader that carried state over
        // would decode it from the old values (a 0 timestamp delta, no metadata ID, the old sequence)
        var last = new Row(1, 5, 77, 9_000, NetTraceBuilder.GcPayload(6)) { Thread = 3 };
        var trace = NetTrace.Read(new NetTraceBuilder().Trace()
            .MetadataBlock(true, NetTraceBuilder.GcMeta())
            .EventBlock(true, [last with { Sequence = 4, Ticks = 8_000 }, last])
            .EventBlock(true, [last with { Sequence = 6, Ticks = 9_500, Payload = NetTraceBuilder.GcPayload(11) }])
            .ToArray());

        Assert.Equal([(4u, 8_000L), (5u, 9_000L), (6u, 9_500L)], trace.Events.Select(e => (e.Sequence, e.Ticks)));
        Assert.Equal(0, trace.LostEvents);
    }

    [Fact]
    public void Read_CompressedAndUncompressedBlocks_Mix()
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace()
            .MetadataBlock(false, NetTraceBuilder.GcMeta())
            .EventBlock(true, [new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6))])
            .EventBlock(false, [new Row(1, 2, 77, 2_100, NetTraceBuilder.GcPayload(11))])
            .ToArray());

        Assert.Equal([(1u, 2_000L), (2u, 2_100L)], trace.Events.Select(e => (e.Sequence, e.Ticks)));
    }

    [Fact]
    public void Read_LastTicks_IsTheLatestBlockMaximum()
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace(syncTicks: 1_000)
            .MetadataBlock(true, other)
            .EventBlock(true, [new Row(2, 1, 1, 5_000, [])], maxTicks: 7_000)
            .EventBlock(true, [new Row(2, 2, 1, 4_000, [])], maxTicks: 6_000)
            .ToArray());

        Assert.Equal(7_000, trace.LastTicks);
    }

    [Fact]
    public void Read_NoEventBlocks_LastTicksIsTheSyncTimestamp() =>
        Assert.Equal(1_234, NetTrace.Read(new NetTraceBuilder().Trace(syncTicks: 1_234).MetadataBlock(true, other).ToArray()).LastTicks);

    [Fact]
    public void Read_EventsAcrossThreads_StayInFileOrder()
    {
        var trace = NetTrace.Read(Simple(true, new Row(2, 1, 78, 5_000, []), new Row(2, 1, 77, 1_000, []), new Row(2, 2, 78, 6_000, [])).ToArray());

        Assert.Equal([5_000L, 1_000L, 6_000L], trace.Events.Select(e => e.Ticks));
    }

    // Lost events

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_SequenceGap_CountsTheMissingEvents(bool compressed)
    {
        var trace = NetTrace.Read(Simple(compressed, new Row(2, 1, 77, 10, []), new Row(2, 2, 77, 11, []), new Row(2, 5, 77, 12, []), new Row(2, 9, 77, 13, [])).ToArray());

        Assert.Equal(2 + 3, trace.LostEvents);
        Assert.Equal(4, trace.Events.Count);
    }

    [Fact]
    public void Read_SequenceGaps_AreCountedPerCaptureThread()
    {
        var trace = NetTrace.Read(Simple(true,
            new Row(2, 1, 77, 10, []), new Row(2, 1, 78, 11, []), new Row(2, 2, 77, 12, []),
            new Row(2, 4, 78, 13, []), new Row(2, 3, 77, 14, []), new Row(2, 5, 78, 15, [])).ToArray());

        // 77: 1, 2, 3; 78: 1, then 4 (2 and 3 lost), 5
        Assert.Equal(2, trace.LostEvents);
    }

    [Fact]
    public void Read_SequenceGapAcrossBlocks_IsCounted()
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace().MetadataBlock(true, other)
            .EventBlock(true, [new Row(2, 1, 77, 10, []), new Row(2, 2, 77, 11, [])])
            .EventBlock(false, [new Row(2, 6, 77, 12, [])])
            .ToArray());

        Assert.Equal(3, trace.LostEvents);
    }

    [Fact]
    public void Read_FirstEventOfAThread_IsNoGapWhateverItsSequence() =>
        Assert.Equal(0, NetTrace.Read(Simple(true, new Row(2, 50, 77, 10, []), new Row(2, 51, 77, 11, [])).ToArray()).LostEvents);

    [Fact]
    public void Read_SequenceRestartingAt1_IsANewThreadNotALoss() =>
        Assert.Equal(0, NetTrace.Read(Simple(false, new Row(2, 7, 77, 10, []), new Row(2, 8, 77, 11, []), new Row(2, 1, 77, 12, []), new Row(2, 2, 77, 13, [])).ToArray()).LostEvents);

    [Fact]
    public void Read_SequenceGoingBack_AddsNothing() =>
        Assert.Equal(0, NetTrace.Read(Simple(false, new Row(2, 5, 77, 10, []), new Row(2, 6, 77, 11, []), new Row(2, 3, 77, 12, []), new Row(2, 4, 77, 13, [])).ToArray()).LostEvents);

    [Fact]
    public void Read_SequenceWrappingToZero_IsNoLoss() =>
        Assert.Equal(0, NetTrace.Read(Simple(false, new Row(2, uint.MaxValue - 1, 77, 10, []), new Row(2, uint.MaxValue, 77, 11, []), new Row(2, 0, 77, 12, [])).ToArray()).LostEvents);

    // Truncation

    [Fact]
    public void Read_CutMidBlock_KeepsTheCompleteBlocks()
    {
        var whole = new NetTraceBuilder().Trace(syncTicks: 1_000)
            .MetadataBlock(true, NetTraceBuilder.GcMeta())
            .EventBlock(true, [new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6)), new Row(1, 2, 77, 3_000, NetTraceBuilder.GcPayload(11))]);
        var complete = (int)whole.Length;
        var data = whole.EventBlock(true, [new Row(1, 3, 77, 9_000, NetTraceBuilder.GcPayload(6)), new Row(1, 4, 77, 9_500, NetTraceBuilder.GcPayload(11))]).ToArray();

        for (var cut = complete + 1; cut < data.Length - 2; cut++)
        {
            var trace = NetTrace.Read(data[..cut]);

            Assert.True(trace.Truncated, $"cut at {cut}");
            Assert.Equal([1u, 2u], trace.Events.Select(e => e.Sequence));
            Assert.Equal(3_000, trace.LastTicks);
        }
    }

    [Fact]
    public void Read_CutBeforeTheEndTag_KeepsEverythingAndIsTruncated()
    {
        var data = Simple(true, new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6))).ToArray(endTag: false);

        var trace = NetTrace.Read(data);

        Assert.True(trace.Truncated);
        Assert.Single(trace.Events);
    }

    [Fact]
    public void Read_CutJustAfterTheTraceObject_HasNoEvents()
    {
        var trace = NetTrace.Read(new NetTraceBuilder().Trace().ToArray(endTag: false));

        Assert.True(trace.Truncated);
        Assert.Empty(trace.Events);
        Assert.Equal(4242, trace.ProcessId);
    }

    [Fact]
    public void Read_CutInsideTheTraceObject_IsAFormatException()
    {
        var data = new NetTraceBuilder().Trace().ToArray(endTag: false);

        // from the end of the stream header (8 + 4 + 20 bytes) to the Trace object's last field
        for (var cut = 32; cut < data.Length - 1; cut++)
            Assert.Contains("no Trace object", Rejected(data[..cut]).Message);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(20)]
    [InlineData(31)]
    public void Read_CutInsideTheStreamHeader_IsAFormatException(int cut)
    {
        // a program killed as EventPipe opened its file leaves only part of the header; qclr-run's callers catch
        // FormatException (gc-trace's error, CollectGcTrace's warning), so nothing else may escape
        var data = new NetTraceBuilder().Trace().ToArray();

        Rejected(data[..cut]);
    }

    [Fact]
    public void Read_CompleteFile_IsNotTruncated() =>
        Assert.False(NetTrace.Read(Simple(true, new Row(2, 1, 1, 1, [])).ToArray()).Truncated);

    // A real trace: TfliteBench --alloc 1 on the Pi in runtime file mode (Fixtures/README.md)

    public static byte[] FileModeFixture() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "nettrace", "tflite-alloc-filemode.nettrace"));

    [Fact]
    public void Read_RealFileModeTrace_Has208GcEventsAndNothingLost()
    {
        var trace = NetTrace.Read(FileModeFixture());

        Assert.False(trace.Truncated);
        Assert.Equal(0, trace.LostEvents);
        Assert.Equal(53362708, trace.ProcessId);
        Assert.Equal(new DateTime(2026, 12, 14, 15, 13, 16, 223, DateTimeKind.Utc), trace.SyncTimeUtc);
        // 26 pauses, each with eight phases (6, 10, 7, 0, 5, 8, 9, 11)
        Assert.Equal(208, trace.Events.Count(e => e.Metadata.Provider == GcTrace.Provider && e.Metadata.EventId == GcTrace.GcEventId));
    }

    [Fact]
    public void Read_RealTraceCutAnywhere_NeverThrowsAndNeverGains()
    {
        var data = FileModeFixture();
        var whole = NetTrace.Read(data).Events.Count;

        for (var cut = 200; cut < data.Length; cut += 7)
        {
            var trace = NetTrace.Read(data[..cut]);
            Assert.True(trace.Truncated);
            Assert.InRange(trace.Events.Count, 0, whole);
        }
    }

    // Limits against crafted files, reached through the internal overload with small values

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_MoreKeptEventsThanTheLimit_IsAFormatException(bool compressed)
    {
        var rows = Enumerable.Range(1, 4).Select(i => new Row(1, (uint)i, 1, i * 10, Payload(5))).ToArray();
        var data = Simple(compressed, rows).ToArray();

        Assert.Equal(4, NetTrace.Read(data, null, maxEvents: 4, maxMetadata: 10).Events.Count);
        var e = Assert.Throws<FormatException>(() => NetTrace.Read(data, null, maxEvents: 3, maxMetadata: 10));
        Assert.Contains("more than 3 events kept", e.Message);
    }

    [Fact]
    public void Read_EventsTheFilterDrops_DontCountTowardsTheLimit()
    {
        var rows = Enumerable.Range(1, 6).Select(i => new Row(i % 2 == 0 ? 2 : 1, (uint)i, 1, i * 10, Payload(5))).ToArray();

        var trace = NetTrace.Read(Simple(true, rows).ToArray(), GcTrace.Keep, maxEvents: 3, maxMetadata: 10);

        Assert.Equal(3, trace.Events.Count);
        Assert.All(trace.Events, ev => Assert.Equal(1, ev.Metadata.Id));
    }

    [Fact]
    public void Read_MoreEventTypesThanTheLimit_IsAFormatException()
    {
        var metas = Enumerable.Range(1, 3).Select(i => new Meta(i, "P", i, "E" + i, [])).ToArray();
        var data = new NetTraceBuilder().Trace().MetadataBlock(true, metas).ToArray();

        Assert.NotNull(NetTrace.Read(data, null, maxEvents: 10, maxMetadata: 3));
        var e = Assert.Throws<FormatException>(() => NetTrace.Read(data, null, maxEvents: 10, maxMetadata: 2));
        Assert.Contains("more than 2 event types", e.Message);
    }

    [Fact]
    public void Read_RedefiningAKnownEventTypeAtTheLimit_IsAllowed()
    {
        var data = new NetTraceBuilder().Trace()
            .MetadataBlock(true, new Meta(1, "P", 1, "A", []), new Meta(2, "P", 2, "B", []))
            .MetadataBlock(true, new Meta(2, "P", 2, "B2", [])).ToArray();

        Assert.NotNull(NetTrace.Read(data, null, maxEvents: 10, maxMetadata: 2));
    }

    [Fact]
    public void Read_CompressedMetadataRowsWithTheSequenceGroup_DecodeAsTheRuntimeWritesThem()
    {
        // the runtime's writer stores sequence - previous - 1 for the group (ep-block.c), so its metadata rows, which it
        // writes with sequence 0 and the group present, carry 0xFFFFFFFF; events after them still count from their own
        var trace = NetTrace.Read(FileModeFixture());

        Assert.Equal(0, trace.LostEvents);
        Assert.All(trace.Events.GroupBy(e => e.CaptureThread), g => Assert.Equal(1u, g.First().Sequence));
    }
}
