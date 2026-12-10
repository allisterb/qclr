namespace QClr.Usb.Tests;

using System;
using System.Linq;
using QClr.Usb.Video;
using Xunit;

/// <summary><see cref="UvcProbe"/>: the probe/commit block (task 0022, "Start" step 3) and the C270's measured blocks.</summary>
public sealed class UvcProbeTests
{
    private static ReadOnlySpan<byte> ProbeBlock => TestData.Probe.AsSpan(0, 26);
    private static ReadOnlySpan<byte> CommitBlock => TestData.Probe.AsSpan(26, 26);

    [Theory]
    [InlineData(0x0100, 26)]
    [InlineData(0x0000, 26)]
    [InlineData(0x010F, 26)]
    [InlineData(0x0110, 34)]
    [InlineData(0x014F, 34)]
    [InlineData(0x0150, 48)]
    [InlineData(0xFFFF, 48)]
    public void Length_FollowsBcdUvc(int bcd, int expected)
    {
        Assert.Equal(expected, UvcProbe.Length((ushort)bcd));
    }

    [Fact]
    public void TestData_HoldsTwo26ByteBlocks()
    {
        Assert.Equal(52, TestData.Probe.Length);
        Assert.Equal(26, UvcProbe.Length(UvcDescriptors.Version(TestData.Config)));
    }

    [Fact]
    public void Read_TheC270Probe_GivesFrameSizeAndPayload()
    {
        var probe = UvcProbe.Read(ProbeBlock);

        Assert.Equal(1, probe.Hint);
        Assert.Equal(1, probe.FormatIndex);
        Assert.Equal(2, probe.FrameIndex);
        Assert.Equal(2000000u, probe.FrameInterval);
        Assert.Equal(TestData.FrameSize, probe.MaxVideoFrameSize);
        Assert.Equal(384u, probe.MaxPayloadTransferSize);
    }

    [Fact]
    public void Read_TheC270Commit_HasZeroSizes()
    {
        var commit = UvcProbe.Read(CommitBlock);

        Assert.Equal((1, 2, 2000000u), ((int)commit.FormatIndex, (int)commit.FrameIndex, commit.FrameInterval));
        Assert.Equal(0u, commit.MaxVideoFrameSize);
        Assert.Equal(0u, commit.MaxPayloadTransferSize);
    }

    [Fact]
    public void ReadThenWrite_TheC270Probe_ReproducesItsBytes()
    {
        var block = new byte[26];

        Assert.True(UvcProbe.Read(ProbeBlock).Write(block));

        Assert.Equal(ProbeBlock.ToArray(), block);
    }

    [Fact]
    public void Write_PutsEachFieldAtItsUvcOffset()
    {
        var probe = new UvcProbe
        {
            Hint = 0x0201, FormatIndex = 3, FrameIndex = 4, FrameInterval = 0x08070605, KeyFrameRate = 0x0A09,
            PFrameRate = 0x0C0B, CompQuality = 0x0E0D, CompWindowSize = 0x100F, Delay = 0x1211,
            MaxVideoFrameSize = 0x16151413, MaxPayloadTransferSize = 0x1A191817,
        };
        var block = new byte[26];

        Assert.True(probe.Write(block));

        Assert.Equal(Enumerable.Range(1, 26).Select(i => (byte)i), block);
    }

    [Theory]
    [InlineData(34)]
    [InlineData(48)]
    public void Write_ALongerBlock_ClearsTheRest(int length)
    {
        var block = Enumerable.Repeat((byte)0xFF, length).ToArray();

        Assert.True(UvcProbe.Read(ProbeBlock).Write(block));

        Assert.Equal(ProbeBlock.ToArray(), block[..26]);
        Assert.All(block[26..], b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    public void Write_ShortBlock_IsFalseAndUntouched(int length)
    {
        var block = Enumerable.Repeat((byte)0xFF, length).ToArray();

        Assert.False(new UvcProbe { FormatIndex = 1 }.Write(block));

        Assert.All(block, b => Assert.Equal(0xFF, b));
    }

    [Fact]
    public void Read_ShortBlock_ReadsFieldsPastTheEndAsZero()
    {
        var probe = UvcProbe.Read(ProbeBlock[..20]);

        Assert.Equal(2000000u, probe.FrameInterval);
        Assert.Equal(0u, probe.MaxVideoFrameSize);
        Assert.Equal(0u, probe.MaxPayloadTransferSize);
        Assert.Equal(default, UvcProbe.Read(ReadOnlySpan<byte>.Empty));
        Assert.Equal(1, UvcProbe.Read(ProbeBlock[..3]).FormatIndex);
        Assert.Equal(0, UvcProbe.Read(ProbeBlock[..3]).FrameIndex);
    }
}
