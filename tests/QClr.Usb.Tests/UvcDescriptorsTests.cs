namespace QClr.Usb.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using QClr.Usb.Video;
using Xunit;

/// <summary>
/// <see cref="UvcDescriptors"/> on the C270's real configuration descriptor and on synthetic ones (task 0022, "Start"
/// steps 1, 2, 4 and 5).
/// </summary>
public sealed class UvcDescriptorsTests
{
    private static readonly byte[] config = TestData.Config;

    private static UvcMode Mode160x120()
    {
        Assert.True(UvcDescriptors.FindMode(config, TestData.Iface, UvcFormat.Yuy2, 160, 120, out var mode));
        return mode;
    }

    // ---- the C270 ----

    [Fact]
    public void Version_OfTheC270_IsUvc100()
    {
        Assert.Equal(0x0100, UvcDescriptors.Version(config));
    }

    [Fact]
    public void GetModes_OfTheC270_ListsYuy2ThenMjpegInDescriptorOrder()
    {
        var modes = new UvcMode[64];

        int count = UvcDescriptors.GetModes(config, TestData.Iface, modes);

        // 19 YUY2 frame descriptors (format 1), then 19 MJPEG ones (format 2), counted independently from the bytes
        Assert.Equal(38, count);
        Assert.All(modes[..19], m => Assert.Equal((UvcFormat.Yuy2, 1, 16), (m.Format, (int)m.FormatIndex, (int)m.BitsPerPixel)));
        Assert.All(modes[19..38], m => Assert.Equal((UvcFormat.Mjpeg, 2, 0), (m.Format, (int)m.FormatIndex, (int)m.BitsPerPixel)));
        Assert.Equal(Enumerable.Range(1, 19), modes[..19].Select(m => (int)m.FrameIndex));
        Assert.Equal((640, 480), (modes[0].Width, modes[0].Height));
        Assert.Equal((1280, 960), (modes[18].Width, modes[18].Height));
        Assert.Equal(2000000u, modes[18].DefaultInterval);
    }

    [Fact]
    public void GetModes_WithASmallSpan_FillsItAndCountsAll()
    {
        var modes = new UvcMode[2];

        int count = UvcDescriptors.GetModes(config, TestData.Iface, modes);

        Assert.Equal(38, count);
        Assert.Equal((160, 120), (modes[1].Width, modes[1].Height));
        Assert.Equal(38, UvcDescriptors.GetModes(config, TestData.Iface, Span<UvcMode>.Empty));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public void GetModes_OfANonStreamingInterface_IsEmpty(int iface)
    {
        Assert.Equal(0, UvcDescriptors.GetModes(config, iface, new UvcMode[4]));
    }

    [Fact]
    public void FindMode_160x120Yuy2_IsFrame2OfFormat1()
    {
        var mode = Mode160x120();

        Assert.Equal(UvcFormat.Yuy2, mode.Format);
        Assert.Equal(1, mode.FormatIndex);
        Assert.Equal(2, mode.FrameIndex);
        Assert.Equal(16, mode.BitsPerPixel);
        Assert.Equal(333333u, mode.DefaultInterval);
    }

    [Fact]
    public void FindMode_Mjpeg_FindsTheMjpegFrame()
    {
        Assert.True(UvcDescriptors.FindMode(config, TestData.Iface, UvcFormat.Mjpeg, 160, 120, out var mode));
        Assert.Equal((2, 2), ((int)mode.FormatIndex, (int)mode.FrameIndex));
    }

    [Theory]
    [InlineData(161, 120)]
    [InlineData(120, 160)]
    [InlineData(0, 0)]
    public void FindMode_UnknownSize_IsFalseAndDefault(int width, int height)
    {
        Assert.False(UvcDescriptors.FindMode(config, TestData.Iface, UvcFormat.Yuy2, width, height, out var mode));
        Assert.Equal(default, mode);
    }

    [Fact]
    public void GetIntervals_Of160x120_AreTheSixDiscreteOnes()
    {
        var intervals = new uint[8];

        int count = UvcDescriptors.GetIntervals(config, TestData.Iface, Mode160x120(), intervals, out bool continuous);

        Assert.Equal(6, count);
        Assert.False(continuous);
        Assert.Equal(new uint[] { 333333, 400000, 500000, 666666, 1000000, 2000000 }, intervals[..6]);
    }

    [Fact]
    public void GetIntervals_WithASmallSpan_FillsItAndCountsAll()
    {
        var intervals = new uint[2];

        int count = UvcDescriptors.GetIntervals(config, TestData.Iface, Mode160x120(), intervals, out _);

        Assert.Equal(6, count);
        Assert.Equal(new uint[] { 333333, 400000 }, intervals);
    }

    [Fact]
    public void GetIntervals_OfAnUnknownMode_IsZero()
    {
        var mode = new UvcMode { FormatIndex = 1, FrameIndex = 99 };

        Assert.Equal(0, UvcDescriptors.GetIntervals(config, TestData.Iface, mode, new uint[8], out bool continuous));
        Assert.False(continuous);
    }

    [Theory]
    [InlineData(5, 2000000u)]
    [InlineData(30, 333333u)]
    [InlineData(60, 333333u)]
    [InlineData(1, 2000000u)]
    [InlineData(25, 400000u)]
    [InlineData(7, 1000000u)]    // 1428571: 1000000 is 428571 away, 2000000 571429
    [InlineData(12, 666666u)]    // 833333: 666666 is 166667 away, 1000000 166667: the first on a tie
    [InlineData(0, 333333u)]     // the default
    [InlineData(-3, 333333u)]
    public void ChooseInterval_Discrete_IsTheNearest(int fps, uint expected)
    {
        Assert.Equal(expected, UvcDescriptors.ChooseInterval(config, TestData.Iface, Mode160x120(), fps));
    }

    [Fact]
    public void ChooseInterval_OfAnUnknownMode_IsZero()
    {
        Assert.Equal(0u, UvcDescriptors.ChooseInterval(config, TestData.Iface, new UvcMode { FormatIndex = 9, FrameIndex = 1 }, 5));
    }

    [Theory]
    [InlineData(384u, 2)]
    [InlineData(800u, 5)]
    [InlineData(944u, 6)]
    [InlineData(0u, 1)]
    [InlineData(192u, 1)]
    [InlineData(193u, 2)]
    [InlineData(641u, 5)]
    public void ChooseAlternate_OfTheC270_IsTheSmallestSingleTransactionAltThatFits(uint maxPayload, int expected)
    {
        Assert.True(UvcDescriptors.ChooseAlternate(config, TestData.Iface, maxPayload, out var alt));

        Assert.Equal(expected, alt.Setting);
        Assert.Equal(0x81, alt.Endpoint);
        Assert.Equal(1, alt.Interval);
        Assert.True(alt.SingleTransaction);
        Assert.True(alt.PacketSize >= maxPayload);
    }

    [Theory]
    [InlineData(945u)]     // only the multi-transaction alts 7-11 carry more
    [InlineData(1600u)]
    [InlineData(uint.MaxValue)]
    public void ChooseAlternate_BeyondTheSingleTransactionAlts_IsNone(uint maxPayload)
    {
        Assert.False(UvcDescriptors.ChooseAlternate(config, TestData.Iface, maxPayload, out var alt));
        Assert.Equal(default, alt);
    }

    [Fact]
    public void ChooseAlternate_OnTheAudioInterface_IgnoresTheVideoEndpoints()
    {
        // interface 3 is the microphone: its iso IN endpoint 0x86 has 68..196-byte alts
        Assert.True(UvcDescriptors.ChooseAlternate(config, 3, 100, out var alt));
        Assert.Equal((2, 0x86), ((int)alt.Setting, (int)alt.Endpoint));
        Assert.False(UvcDescriptors.ChooseAlternate(config, 0, 1, out _));
    }

    [Fact]
    public void Alternate_MultiTransactionPacketSize_IsTheLow11Bits()
    {
        var alt = new UvcAlternate { MaxPacketSize = 0x13FC };

        Assert.Equal(1020, alt.PacketSize);
        Assert.False(alt.SingleTransaction);
    }

    // ---- truncated and malformed descriptors ----

    [Fact]
    public void Parsers_OnEveryTruncationOfTheC270Config_NeverThrowAndNeverInvent()
    {
        var modes = new UvcMode[64];
        var intervals = new uint[8];
        var full = Mode160x120();
        for (int cut = 0; cut <= config.Length; cut++)
        {
            var part = config.AsSpan(0, cut);

            int count = UvcDescriptors.GetModes(part, TestData.Iface, modes);
            UvcDescriptors.Version(part);
            UvcDescriptors.GetIntervals(part, TestData.Iface, full, intervals, out _);
            UvcDescriptors.ChooseInterval(part, TestData.Iface, full, 5);
            bool alt = UvcDescriptors.ChooseAlternate(part, TestData.Iface, 384, out _);

            Assert.InRange(count, 0, 38);
            Assert.True(cut == config.Length || !alt || count == 38);
        }
    }

    [Fact]
    public void Parsers_OnGarbage_NeverThrow()
    {
        var random = new Random(22);
        var data = new byte[512];
        for (int i = 0; i < 200; i++)
        {
            random.NextBytes(data);
            UvcDescriptors.GetModes(data, 1, new UvcMode[8]);
            UvcDescriptors.Version(data);
            UvcDescriptors.ChooseAlternate(data, 1, 1, out _);
        }

        Assert.Equal(0, UvcDescriptors.GetModes(new byte[64], 1, new UvcMode[8]));
        Assert.Equal(0, UvcDescriptors.Version(new byte[64]));
    }

    [Fact]
    public void GetModes_FrameWhoseIntervalsDontFit_IsSkipped()
    {
        // claims 6 discrete intervals but carries room for 2
        var frame = Synth.Frame(1, 64, 48, 0x06, 100000, 200000);
        var data = Synth.Config(Synth.StreamingHeader(), Synth.Yuy2Format(), frame, Synth.Frame(2, 32, 24, 0x01, 100000));

        var modes = new UvcMode[4];
        int count = UvcDescriptors.GetModes(data, 1, modes);

        Assert.Equal(1, count);
        Assert.Equal(2, modes[0].FrameIndex);
    }

    [Fact]
    public void GetModes_NonYuy2UncompressedFormat_IsSkipped()
    {
        var data = Synth.Config(Synth.StreamingHeader(), Synth.Yuy2Format(fourcc: "NV12"), Synth.Frame(1, 64, 48, 0x01, 100000));

        Assert.Equal(0, UvcDescriptors.GetModes(data, 1, new UvcMode[4]));
    }

    [Fact]
    public void Version_ReadsTheVideoControlHeader()
    {
        Assert.Equal(0x0150, UvcDescriptors.Version(Synth.Config(Synth.StreamingHeader(), bcdUvc: 0x0150)));
    }

    [Fact]
    public void GetIntervals_Continuous_IsMinMaxStep()
    {
        var data = Synth.Continuous(333333, 2000000, 333333);
        var mode = OnlyMode(data);
        var intervals = new uint[4];

        int count = UvcDescriptors.GetIntervals(data, 1, mode, intervals, out bool continuous);

        Assert.Equal(3, count);
        Assert.True(continuous);
        Assert.Equal(new uint[] { 333333, 2000000, 333333 }, intervals[..3]);
    }

    [Theory]
    [InlineData(7, 1333332u)]      // 1428571 rounds to min + 3 steps
    [InlineData(30, 333333u)]
    [InlineData(1000, 333333u)]    // clamped to min
    [InlineData(1, 1999998u)]      // clamped to max, rounded down to the step grid
    [InlineData(0, 666666u)]       // the default
    public void ChooseInterval_Continuous_ClampsAndRoundsToTheStep(int fps, uint expected)
    {
        var data = Synth.Continuous(333333, 2000000, 333333);

        Assert.Equal(expected, UvcDescriptors.ChooseInterval(data, 1, OnlyMode(data), fps));
    }

    [Fact]
    public void ChooseInterval_Continuous_RoundingPastMaxStepsBack()
    {
        // 1e7 / 40 = 250000 = max; min + round(150000 / 100000) steps = 300000 > max, so 200000
        var data = Synth.Continuous(100000, 250000, 100000);

        Assert.Equal(200000u, UvcDescriptors.ChooseInterval(data, 1, OnlyMode(data), 40));
    }

    [Fact]
    public void ChooseInterval_Continuous_ZeroStep_IsTheClampedTarget()
    {
        var data = Synth.Continuous(100000, 2000000, 0);

        Assert.Equal(1428571u, UvcDescriptors.ChooseInterval(data, 1, OnlyMode(data), 7));
    }

    [Fact]
    public void ChooseAlternate_IgnoresOutBulkAndAltZeroEndpoints_AndPicksTheSmallestInAnyOrder()
    {
        var data = Synth.Config(
            Synth.Interface(1, 0), Synth.Endpoint(0x82, 5, 2000),     // alt 0: never
            Synth.Interface(1, 1), Synth.Endpoint(0x81, 5, 1000),
            Synth.Interface(1, 2), Synth.Endpoint(0x01, 5, 400),      // OUT
            Synth.Interface(1, 3), Synth.Endpoint(0x81, 2, 400),      // bulk
            Synth.Interface(1, 4), Synth.Endpoint(0x81, 5, 600),
            Synth.Interface(1, 5), Synth.Endpoint(0x81, 5, 0x0800 | 300), // two transactions
            Synth.Interface(2, 1), Synth.Endpoint(0x81, 5, 300));     // another interface

        Assert.True(UvcDescriptors.ChooseAlternate(data, 1, 300, out var alt));
        Assert.Equal(4, alt.Setting);
        Assert.Equal(600, alt.PacketSize);
    }

    [Theory]
    [InlineData(2147483648u)]   // 2^31
    [InlineData(3000000000u)]
    [InlineData(uint.MaxValue)]
    [InlineData(1u)]
    public async Task ChooseInterval_Continuous_MinAboveMax_ReturnsMinPromptly(uint step)
    {
        var data = Synth.Continuous(100, 50, step);
        var mode = OnlyMode(data);

        // a regression used to spin forever (uint wrap): WaitAsync throws TimeoutException instead of hanging the run
        uint interval = await Task.Run(() => UvcDescriptors.ChooseInterval(data, 1, mode, 5), TestContext.Current.CancellationToken)
            .WaitAsync(Prompt, TestContext.Current.CancellationToken);

        Assert.Equal(100u, interval);
    }

    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);

    [Fact]
    public void ChooseInterval_Continuous_RoundingUpPastMaxWithALargeStep_StepsBack()
    {
        // 1e7 clamps to 2000100; min + round(2000000 / 4000000) steps = 4000100 > max, so min
        var data = Synth.Continuous(100, 2000100, 4000000);

        Assert.Equal(100u, UvcDescriptors.ChooseInterval(data, 1, OnlyMode(data), 1));
    }

    [Fact]
    public async Task ChooseInterval_Continuous_AnyStepAndRate_StaysWithinMinAndMax()
    {
        uint[] steps = [1, 7, 333333, 1000000, 1u << 31, 3000000000, uint.MaxValue];
        (uint Min, uint Max)[] ranges = [(100, 50000), (333333, 2000000), (0, 10000000), (1, uint.MaxValue), (500, 500)];
        foreach (uint step in steps)
        {
            foreach (var (min, max) in ranges)
            {
                var data = Synth.Continuous(min, max, step);
                var mode = OnlyMode(data);
                var chosen = await Task.Run(
                        () => Enumerable.Range(1, 120).Select(fps => UvcDescriptors.ChooseInterval(data, 1, mode, fps)).ToArray(),
                        TestContext.Current.CancellationToken)
                    .WaitAsync(Prompt, TestContext.Current.CancellationToken);

                Assert.All(chosen, t => Assert.InRange(t, min, max));
            }
        }
    }

    private static UvcMode OnlyMode(byte[] data)
    {
        var modes = new UvcMode[2];
        Assert.Equal(1, UvcDescriptors.GetModes(data, 1, modes));
        return modes[0];
    }

    // ---- FrameSize ----

    [Theory]
    [InlineData(160, 120, 16, 38400u)]
    [InlineData(640, 480, 16, 614400u)]
    [InlineData(2048, 4096, 16, 16u << 20)]   // exactly 16 MiB
    [InlineData(1, 1, 8, 1u)]
    public void FrameSize_Yuy2_IsWidthTimesHeightTimesBppOver8(int width, int height, int bpp, uint expected)
    {
        var mode = new UvcMode { Format = UvcFormat.Yuy2, Width = (ushort)width, Height = (ushort)height, BitsPerPixel = (byte)bpp };

        Assert.Equal(UvcError.Ok, UvcDescriptors.FrameSize(mode, out uint size));
        Assert.Equal(expected, size);
    }

    [Theory]
    [InlineData(65535, 65535, 16)]   // 8 GiB: overflows 32 bits
    [InlineData(65535, 65535, 255)]
    [InlineData(2049, 4096, 16)]     // just past 16 MiB
    [InlineData(0, 120, 16)]
    [InlineData(160, 0, 16)]
    [InlineData(160, 120, 0)]
    [InlineData(1, 1, 4)]            // half a byte rounds to 0
    public void FrameSize_ZeroOrOver16MiB_IsNoMode(int width, int height, int bpp)
    {
        var mode = new UvcMode { Format = UvcFormat.Yuy2, Width = (ushort)width, Height = (ushort)height, BitsPerPixel = (byte)bpp };

        Assert.Equal(UvcError.NoMode, UvcDescriptors.FrameSize(mode, out uint size));
        Assert.Equal(0u, size);
    }

    [Fact]
    public void FrameSize_Mjpeg_IsNoMode()
    {
        var mode = new UvcMode { Format = UvcFormat.Mjpeg, Width = 160, Height = 120, BitsPerPixel = 16 };

        Assert.Equal(UvcError.NoMode, UvcDescriptors.FrameSize(mode, out uint size));
        Assert.Equal(0u, size);
    }

    [Fact]
    public void FrameSize_OfTheC270Mode_MatchesTheProbe()
    {
        Assert.Equal(UvcError.Ok, UvcDescriptors.FrameSize(Mode160x120(), out uint size));
        Assert.Equal(UvcProbe.Read(TestData.Probe.AsSpan(0, 26)).MaxVideoFrameSize, size);
    }
}

/// <summary>Synthetic configuration descriptors: video control on interface 0, streaming on interface 1.</summary>
internal static class Synth
{
    public static byte[] Config(params byte[][] rest) => Config(rest, 0x0110);

    public static byte[] Config(byte[] one, ushort bcdUvc) => Config([one], bcdUvc);

    private static byte[] Config(byte[][] rest, ushort bcdUvc)
    {
        byte[] head =
        [
            9, 0x04, 0, 0, 0, 0x0E, 0x01, 0, 0,                                  // VC interface
            13, 0x24, 0x01, (byte)bcdUvc, (byte)(bcdUvc >> 8), 0, 0, 0, 0, 0, 0, 0, 0,
        ];
        byte[] body = [.. head, .. rest.SelectMany(d => d)];
        int total = body.Length + 9;
        return [9, 0x02, (byte)total, (byte)(total >> 8), 2, 1, 0, 0x80, 50, .. body];
    }

    public static byte[] Interface(int iface, int alt, int subclass = 0x02) => [9, 0x04, (byte)iface, (byte)alt, 1, 0x0E, (byte)subclass, 0, 0];

    public static byte[] StreamingHeader() => Interface(1, 0);

    public static byte[] Endpoint(int address, int attributes, int maxPacket) =>
        [7, 0x05, (byte)address, (byte)attributes, (byte)maxPacket, (byte)(maxPacket >> 8), 1];

    public static byte[] Yuy2Format(string fourcc = "YUY2")
    {
        var d = new byte[27];
        d[0] = 27;
        d[1] = 0x24;
        d[2] = 0x04;
        d[3] = 1;
        d[4] = 1;
        for (int i = 0; i < 4; i++)
        {
            d[5 + i] = (byte)fourcc[i];
        }

        d[21] = 16;
        d[22] = 1;
        return d;
    }

    /// <summary>An uncompressed frame descriptor; <paramref name="type"/> is bFrameIntervalType as written.</summary>
    public static byte[] Frame(int index, int width, int height, int type, params uint[] intervals)
    {
        var d = new byte[26 + 4 * intervals.Length];
        d[0] = (byte)d.Length;
        d[1] = 0x24;
        d[2] = 0x05;
        d[3] = (byte)index;
        UsbDescriptorReader.WriteUInt16(d, 5, (ushort)width);
        UsbDescriptorReader.WriteUInt16(d, 7, (ushort)height);
        UsbDescriptorReader.WriteUInt32(d, 21, intervals.Length > 0 ? intervals[0] : 0);
        d[25] = (byte)type;
        for (int i = 0; i < intervals.Length; i++)
        {
            UsbDescriptorReader.WriteUInt32(d, 26 + 4 * i, intervals[i]);
        }

        return d;
    }

    /// <summary>One 64×48 YUY2 frame with a continuous interval range (default 666666).</summary>
    public static byte[] Continuous(uint min, uint max, uint step)
    {
        var frame = Frame(1, 64, 48, 0, min, max, step);
        UsbDescriptorReader.WriteUInt32(frame, 21, 666666);
        return Config(StreamingHeader(), Yuy2Format(), frame);
    }
}
