namespace QClr.Debug.Tests;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using QClr.Debug.NanoClr;
using Xunit;

/// <summary>
/// <see cref="Wire"/>, <see cref="Header"/>, <see cref="BreakpointDef"/> and <see cref="WireValue"/>: nanoCLR's packet and
/// record layouts (task 0014). Golden bytes follow ext/nf-interpreter's WireProtocol.h and nanoCLR_Debugging.h, and
/// tools/nf_debug_test.py's <c>HEADER</c> ("&lt;8sIIIHHII") and <c>BREAKPOINT</c> ("&lt;HHiIIIIIII") structs.
/// </summary>
public sealed class WireTests
{
    // HEADER.pack(b"NFPKTV1\0", 0, 0, 0x20001, 0x1234, 0x5678, 0x8002, 3) + b"\x01\x02\x03"
    private const string GoldenPacket =
        "4E46504B54563100" + "00000000" + "00000000" + "01000200" + "3412" + "7856" + "02800000" + "03000000" + "010203";

    // BREAKPOINT.pack(0x0102, 0x0408, -2, 3, 0x10, 0x20, 0x01000005, 0x2A, 0x01000001, 0xFFFFFFFF)
    private const string GoldenBreakpoint =
        "0201" + "0804" + "FEFFFFFF" + "03000000" + "10000000" + "20000000" + "05000001" + "2A000000" + "01000001" + "FFFFFFFF";

    private static readonly BreakpointDef SampleBreakpoint = new(0x0102, 0x0408, -2, 3, 0x10, 0x20, 0x01000005, 0x2A, 0x01000001, 0xFFFFFFFF);

    private static byte[] HeaderWith(uint size, string marker = "NFPKTV1\0")
    {
        var header = new byte[Wire.HeaderSize];
        Encoding.ASCII.GetBytes(marker).CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), size);
        return header;
    }

    // --- Encode / DecodeHeader

    [Fact]
    public void Encode_HeaderAndPayload_MatchesThePythonClientsLayout() =>
        Assert.Equal(Convert.FromHexString(GoldenPacket), Wire.Encode(0x20001, 0x1234, 0x5678, 0x8002, [1, 2, 3]));

    [Fact]
    public void Encode_EmptyPayload_IsTheHeaderAlone()
    {
        var packet = Wire.Encode(Wire.Ping, 1, 0, 0, []);

        Assert.Equal(Wire.HeaderSize, packet.Length);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(28)));
    }

    [Fact]
    public void Encode_Crcs_AreZero()
    {
        // the posix runner checks no CRCs (Wire's summary); the Python client sends 0 too
        var packet = Wire.Encode(Wire.Breakpoints, 9, 0, 0, new byte[40]);

        Assert.All(packet[8..16], b => Assert.Equal(0, b));
    }

    [Fact]
    public void DecodeHeader_GoldenPacket_ReturnsItsFields()
    {
        var h = Wire.DecodeHeader(Convert.FromHexString(GoldenPacket));

        Assert.Equal(new Header(0x20001, 0x1234, 0x5678, 0x8002, 3), h);
    }

    [Fact]
    public void DecodeHeader_OfEncode_RoundTrips()
    {
        var packet = Wire.Encode(Wire.ResolveMethod, 0xFFFF, 0x8001, Wire.FlagReply | Wire.FlagNack, new byte[Wire.MaxPayload]);

        Assert.Equal(new Header(Wire.ResolveMethod, 0xFFFF, 0x8001, Wire.FlagReply | Wire.FlagNack, Wire.MaxPayload), Wire.DecodeHeader(packet));
    }

    [Fact]
    public void DecodeHeader_OldMarker_IsAccepted() =>
        Assert.Equal(5, Wire.DecodeHeader(HeaderWith(5, "NFDBGV1\0")).Size);

    [Theory]
    [InlineData("NFPKTV2\0")]
    [InlineData("nfpktv1\0")]
    [InlineData("\0\0\0\0\0\0\0\0")]
    public void DecodeHeader_WrongMarker_IsInvalidData(string marker) =>
        Assert.Throws<InvalidDataException>(() => Wire.DecodeHeader(HeaderWith(0, marker)));

    [Fact]
    public void DecodeHeader_ShortHeader_IsInvalidData() =>
        Assert.Throws<InvalidDataException>(() => Wire.DecodeHeader(HeaderWith(0).AsSpan(0, Wire.HeaderSize - 1)));

    // the target caps what it receives at MaxPayload, not what it sends (a long Thread_Stack reply)
    [Theory]
    [InlineData(1024u)]
    [InlineData(1025u)]
    [InlineData(1024u * 1024u)]
    public void DecodeHeader_IncomingPayloadUpToMaxIncomingPayload_IsAccepted(uint size) =>
        Assert.Equal((int)size, Wire.DecodeHeader(HeaderWith(size)).Size);

    [Fact]
    public void MaxPayloads_AreThePacketSizeOutAndOneMiBIn()
    {
        Assert.Equal(1024, Wire.MaxPayload);
        Assert.Equal(1024 * 1024, Wire.MaxIncomingPayload);
    }

    [Theory]
    [InlineData(1024u * 1024u + 1u)]
    [InlineData(0x80000000u)]
    [InlineData(uint.MaxValue)]
    public void DecodeHeader_PayloadOverMaxIncomingPayload_IsInvalidData(uint size) =>
        Assert.Throws<InvalidDataException>(() => Wire.DecodeHeader(HeaderWith(size)));

    // --- Header

    [Theory]
    [InlineData(Wire.FlagReply | Wire.FlagAck, true, true)]
    [InlineData(Wire.FlagReply | Wire.FlagNack, true, false)]
    [InlineData(Wire.FlagReply | Wire.FlagAck | Wire.FlagNack, true, false)]
    [InlineData(Wire.FlagReply, true, false)]
    [InlineData(Wire.FlagAck, false, true)]
    [InlineData(0u, false, false)]
    public void Header_Flags_GiveIsReplyAndIsAck(uint flags, bool isReply, bool isAck)
    {
        var h = new Header(Wire.Ping, 1, 1, flags, 0);

        Assert.Equal(isReply, h.IsReply);
        Assert.Equal(isAck, h.IsAck);
    }

    // --- Words / Word / CString / Values / indexes

    [Fact]
    public void Words_AreLittleEndianInOrder() =>
        Assert.Equal(Convert.FromHexString("0100000078563412FFFFFFFF"), Wire.Words(1, 0x12345678, uint.MaxValue));

    [Fact]
    public void Words_None_IsEmpty() => Assert.Empty(Wire.Words());

    [Fact]
    public void Word_AtAnOffset_ReadsLittleEndian() =>
        Assert.Equal(0x12345678u, Wire.Word(Convert.FromHexString("AA78563412"), 1));

    [Theory]
    [InlineData(5)]
    [InlineData(2)]
    [InlineData(-1)]
    public void Word_PastTheEndOrNegative_IsNull(int offset) =>
        Assert.Null(Wire.Word(new byte[5], offset));

    [Fact]
    public void Word_EndingExactlyAtTheEnd_IsRead() => Assert.Equal(0u, Wire.Word(new byte[8], 4));

    [Fact]
    public void CString_StopsAtTheFirstNul() => Assert.Equal("Main", Wire.CString("Main\0junk\0"u8));

    [Fact]
    public void CString_WithoutNul_TakesTheWholeField() => Assert.Equal("Compute", Wire.CString("Compute"u8));

    [Fact]
    public void CString_Utf8_IsDecoded() => Assert.Equal("é€", Wire.CString(Encoding.UTF8.GetBytes("é€\0x")));

    [Fact]
    public void CString_Empty_IsEmpty() => Assert.Equal("", Wire.CString("\0abc"u8));

    [Fact]
    public void Values_TwoRecords_DecodesBothInOrder()
    {
        var payload = new byte[2 * WireValue.ByteCount + 7]; // a trailing partial record is ignored
        BinaryPrimitives.WriteUInt32LittleEndian(payload, 0x111);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(WireValue.ByteCount), 0x222);

        var values = Wire.Values(payload);

        Assert.Equal([0x111u, 0x222u], values.Select(v => v.Reference));
    }

    [Fact]
    public void Values_ShorterThanOneRecord_IsEmpty() => Assert.Empty(Wire.Values(new byte[WireValue.ByteCount - 1]));

    [Fact]
    public void Index_PutsTheAssemblyInTheTopByte() => Assert.Equal(0x03000007u, Wire.Index(3, 7));

    [Theory]
    [InlineData(0x03000007u, 3, 7)]
    [InlineData(0x0100FFFFu, 1, 0xFFFF)]
    [InlineData(0xFF000000u, 0xFF, 0)]
    public void AssemblyOfAndRowOf_SplitAnIndex(uint index, int assembly, int row)
    {
        Assert.Equal(assembly, Wire.AssemblyOf(index));
        Assert.Equal(row, Wire.RowOf(index));
        Assert.Equal(index, Wire.Index(assembly, row));
    }

    // --- BreakpointDef

    [Fact]
    public void BreakpointDef_Encode_MatchesDebuggingExecutionBreakpointDef()
    {
        var b = new byte[BreakpointDef.ByteCount];

        SampleBreakpoint.Encode(b);

        Assert.Equal(Convert.FromHexString(GoldenBreakpoint), b);
    }

    [Fact]
    public void BreakpointDef_Decode_GoldenBytes_ReturnsTheFields() =>
        Assert.Equal(SampleBreakpoint, BreakpointDef.Decode(Convert.FromHexString(GoldenBreakpoint)));

    [Fact]
    public void BreakpointDef_Decode_LongerSpan_ReadsTheFirst36Bytes() =>
        Assert.Equal(SampleBreakpoint, BreakpointDef.Decode(Convert.FromHexString(GoldenBreakpoint + "EEEE")));

    [Fact]
    public void BreakpointDef_Decode_Short_IsInvalidData() =>
        Assert.Throws<InvalidDataException>(() => BreakpointDef.Decode(new byte[BreakpointDef.ByteCount - 1]));

    [Fact]
    public void BreakpointDef_ByteCount_Is36() => Assert.Equal(36, BreakpointDef.ByteCount);

    [Fact]
    public void BreakpointDef_Hard_IsAHardBreakpointForAnyThread()
    {
        var b = BreakpointDef.Hard(7, Wire.Index(1, 5), 0x2A);

        Assert.Equal(new BreakpointDef(7, BreakpointDef.FlagHard, BreakpointDef.PidAny, 0, 0, 0, 0x01000005, 0x2A, 0, 0), b);
    }

    [Fact]
    public void BreakpointDef_Event_HasOnlyTheFlagsAndAnyThread()
    {
        var b = BreakpointDef.Event(2, BreakpointDef.FlagAssembliesLoaded);

        Assert.Equal(new BreakpointDef(2, 0x0200, 0x7FFFFFFF, 0, 0, 0, 0, 0, 0, 0), b);
    }

    [Fact]
    public void BreakpointDef_Flags_MatchNanoClrDebuggingH()
    {
        Assert.Equal(0x0001, BreakpointDef.FlagStepIn);
        Assert.Equal(0x0002, BreakpointDef.FlagStepOver);
        Assert.Equal(0x0004, BreakpointDef.FlagStepOut);
        Assert.Equal(0x0008, BreakpointDef.FlagHard);
        Assert.Equal(0x0080, BreakpointDef.FlagThreadTerminated);
        Assert.Equal(0x0200, BreakpointDef.FlagAssembliesLoaded);
        Assert.Equal(0x0400, BreakpointDef.FlagLast);
        Assert.Equal(0x0800, BreakpointDef.FlagStepJmc);
        Assert.Equal(0xFFFFFFFFu, BreakpointDef.DepthUncaught);
    }

    // --- WireValue

    [Fact]
    public void WireValue_Decode_ReadsEachFieldAtItsOffset()
    {
        var b = new byte[WireValue.ByteCount];
        int[] offsets = [0, 4, 8, 12, 144, 148, 152, 156, 160, 164, 168, 172, 176];
        foreach (var (offset, i) in offsets.Select((o, i) => (o, i)))
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(offset), 0x10000000u * (uint)(i + 1) + (uint)offset);
        for (var i = 0; i < 128; i++) b[16 + i] = (byte)(i + 1);

        var v = WireValue.Decode(b);

        uint At(int i) => 0x10000000u * (uint)(i + 1) + (uint)offsets[i];
        Assert.Equal(At(0), v.Reference);
        Assert.Equal(At(1), v.DataType);
        Assert.Equal(At(2), v.Flags);
        Assert.Equal(At(3), v.Size);
        Assert.Equal(Enumerable.Range(1, 128).Select(i => (byte)i), v.Builtin);
        Assert.Equal(At(4), v.BytesInString);
        Assert.Equal(At(5), v.CharsInString);
        Assert.Equal(At(6), v.Td);
        Assert.Equal(At(7), v.Ts);
        Assert.Equal(At(8), v.ArrayLength);
        Assert.Equal(At(9), v.ArrayDepth);
        Assert.Equal(At(10), v.ArrayTd);
        Assert.Equal(At(11), v.ArrayRef);
        Assert.Equal(At(12), v.ArrayIndex);
    }

    [Fact]
    public void WireValue_Decode_Short_IsInvalidData() =>
        Assert.Throws<InvalidDataException>(() => WireValue.Decode(new byte[WireValue.ByteCount - 1]));

    [Fact]
    public void WireValue_ByteCount_Is180() => Assert.Equal(180, WireValue.ByteCount);
}
