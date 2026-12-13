namespace QClr.Vision.Tests;

using System;
using QClrExamples.Vision;
using Xunit;

/// <summary>
/// <see cref="RedFinder.Find"/>: the colour test on each YUY2 pair (v = Cr−128 ≥ threshold, u = Cb−128 with u &gt; −v and
/// 2u &lt; v), even-row sampling, the integer centroid, minSamples and the size checks.
/// </summary>
public sealed class RedFinderTests
{
    private const int Width = 320, Height = 240, Threshold = 40;
    private const byte GreyU = 128, GreyV = 128, RedU = 90, RedV = 240;

    /// <summary>A grey YUY2 frame (Y0 U Y1 V per pixel pair).</summary>
    private static byte[] Grey(int width = Width, int height = Height, int extra = 0)
    {
        var frame = new byte[width * height * 2 + extra];
        for (int i = 0; i + 3 < frame.Length; i += 4)
        {
            frame[i] = 100;
            frame[i + 1] = GreyU;
            frame[i + 2] = 100;
            frame[i + 3] = GreyV;
        }

        return frame;
    }

    private static void Paint(byte[] frame, int width, int pair, int row, byte cb, byte cr)
    {
        int o = (row * width + pair * 2) * 2;
        frame[o + 1] = cb;
        frame[o + 3] = cr;
    }

    /// <summary>A one-pair frame (2 × 1) with the given chroma.</summary>
    private static byte[] OnePair(byte cb, byte cr) => [100, cb, 100, cr];

    private static bool FindOne(byte cb, byte cr, int threshold, out int samples) =>
        RedFinder.Find(OnePair(cb, cr), 2, 1, threshold, 1, out _, out _, out samples);

    // ---- colour test ----

    [Fact]
    public void Find_PureRed_IsRed()
    {
        Assert.True(RedFinder.Find(OnePair(RedU, RedV), 2, 1, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal((1, 0, 1), (x, y, samples));
    }

    [Theory]
    [InlineData(30, 186)]   // orange/yellow: u = −98, v = 58, u ≤ −v
    [InlineData(0, 200)]    // u = −128, v = 72
    [InlineData(212, 214)]  // magenta/pink: u = 84, v = 86, 2u ≥ v
    [InlineData(255, 255)]  // u = 127, v = 127
    [InlineData(128, 128)]  // grey: v = 0
    [InlineData(90, 60)]    // green-ish: v negative
    public void Find_NonRedChroma_IsNotRed(byte cb, byte cr)
    {
        Assert.False(FindOne(cb, cr, Threshold, out int samples));
        Assert.Equal(0, samples);
    }

    [Fact]
    public void Find_VAtThreshold_IsRed()
    {
        Assert.True(FindOne(128, 128 + Threshold, Threshold, out int samples));
        Assert.Equal(1, samples);
    }

    [Fact]
    public void Find_VOneBelowThreshold_IsNotRed()
    {
        Assert.False(FindOne(128, 128 + Threshold - 1, Threshold, out int samples));
        Assert.Equal(0, samples);
    }

    [Fact]
    public void Find_UEqualsMinusV_IsNotRed() =>
        Assert.False(FindOne(128 - 60, 128 + 60, Threshold, out _));   // u = −60, v = 60: u > −v fails

    [Fact]
    public void Find_UJustAboveMinusV_IsRed() =>
        Assert.True(FindOne(128 - 59, 128 + 60, Threshold, out _));

    [Fact]
    public void Find_TwiceUEqualsV_IsNotRed() =>
        Assert.False(FindOne(128 + 30, 128 + 60, Threshold, out _));   // 2u = v: 2u < v fails

    [Fact]
    public void Find_TwiceUJustBelowV_IsRed() =>
        Assert.True(FindOne(128 + 29, 128 + 60, Threshold, out _));

    [Fact]
    public void Find_LumaIsIgnored()
    {
        byte[] frame = [0, RedU, 255, RedV];

        Assert.True(RedFinder.Find(frame, 2, 1, Threshold, 1, out _, out _, out int samples));
        Assert.Equal(1, samples);
    }

    // ---- sampling and centroid ----

    [Fact]
    public void Find_RedBlock_GivesItsCentreAndEvenRowPairCount()
    {
        var frame = Grey();
        for (int row = 100; row < 120; row++)
        {
            for (int pair = 10; pair < 20; pair++)   // pixels 20..39
            {
                Paint(frame, Width, pair, row, RedU, RedV);
            }
        }

        Assert.True(RedFinder.Find(frame, Width, Height, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal(100, samples);   // 10 even rows × 10 pairs
        Assert.Equal(30, x);          // mean of 21, 23, …, 39
        Assert.Equal(109, y);         // mean of 100, 102, …, 118
    }

    [Fact]
    public void Find_RedOnlyOnOddRows_IsNotSeen()
    {
        var frame = Grey();
        for (int row = 1; row < Height; row += 2)
        {
            for (int pair = 0; pair < Width / 2; pair++)
            {
                Paint(frame, Width, pair, row, RedU, RedV);
            }
        }

        Assert.False(RedFinder.Find(frame, Width, Height, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal((0, 0, 0), (x, y, samples));
    }

    [Fact]
    public void Find_WholeFrameRed_CountsEachEvenRowPairOnce()
    {
        var frame = new byte[Width * Height * 2];
        for (int i = 0; i < frame.Length; i += 4)
        {
            frame[i + 1] = RedU;
            frame[i + 3] = RedV;
        }

        Assert.True(RedFinder.Find(frame, Width, Height, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal(Height / 2 * (Width / 2), samples);
        Assert.Equal(160, x);   // mean of 1, 3, …, 319
        Assert.Equal(119, y);   // mean of 0, 2, …, 238
    }

    [Fact]
    public void Find_Centroid_UsesIntegerDivision()
    {
        var frame = Grey(8, 4);
        Paint(frame, 8, 0, 0, RedU, RedV);   // x 1, y 0
        Paint(frame, 8, 1, 0, RedU, RedV);   // x 3, y 0
        Paint(frame, 8, 0, 2, RedU, RedV);   // x 1, y 2

        Assert.True(RedFinder.Find(frame, 8, 4, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal(3, samples);
        Assert.Equal(1, x);   // 5 / 3
        Assert.Equal(0, y);   // 2 / 3
    }

    [Fact]
    public void Find_OddHeight_SamplesTheLastRow()
    {
        var frame = Grey(4, 3);
        Paint(frame, 4, 1, 2, RedU, RedV);

        Assert.True(RedFinder.Find(frame, 4, 3, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal((3, 2, 1), (x, y, samples));
    }

    [Fact]
    public void Find_LastPairOfARow_IsSampled()
    {
        var frame = Grey();
        Paint(frame, Width, Width / 2 - 1, 0, RedU, RedV);

        Assert.True(RedFinder.Find(frame, Width, Height, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal((Width - 1, 0, 1), (x, y, samples));
    }

    // ---- minSamples ----

    private static byte[] FiveRedPairs()
    {
        var frame = Grey();
        for (int pair = 0; pair < 5; pair++)
        {
            Paint(frame, Width, pair, 0, RedU, RedV);
        }

        return frame;
    }

    [Fact]
    public void Find_FewerRedPairsThanMinSamples_IsFalseWithTheCount()
    {
        Assert.False(RedFinder.Find(FiveRedPairs(), Width, Height, Threshold, 6, out int x, out int y, out int samples));
        Assert.Equal(5, samples);
        Assert.Equal((0, 0), (x, y));
    }

    [Fact]
    public void Find_RedPairsEqualToMinSamples_IsTrue()
    {
        Assert.True(RedFinder.Find(FiveRedPairs(), Width, Height, Threshold, 5, out int x, out int y, out int samples));
        Assert.Equal((5, 0, 5), (x, y, samples));   // mean of 1, 3, 5, 7, 9
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1)]
    public void Find_NoRedPairs_IsFalseWhateverMinSamples(int minSamples)
    {
        Assert.False(RedFinder.Find(Grey(), Width, Height, Threshold, minSamples, out int x, out int y, out int samples));
        Assert.Equal((0, 0, 0), (x, y, samples));
    }

    // ---- sizes ----

    [Theory]
    [InlineData(321, Height)]   // odd width
    [InlineData(1, Height)]
    [InlineData(0, Height)]
    [InlineData(-2, Height)]
    [InlineData(Width, 0)]
    [InlineData(Width, -1)]
    public void Find_BadSize_IsFalseWithNoSamples(int width, int height)
    {
        var frame = new byte[Width * 2 * Height * 2];
        for (int i = 0; i < frame.Length; i += 4)
        {
            frame[i + 1] = RedU;
            frame[i + 3] = RedV;
        }

        Assert.False(RedFinder.Find(frame, width, height, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal((0, 0, 0), (x, y, samples));
    }

    [Fact]
    public void Find_BufferOneByteShort_IsFalseWithNoSamples()
    {
        var frame = Grey();
        Paint(frame, Width, 0, 0, RedU, RedV);

        Assert.False(RedFinder.Find(frame.AsSpan(0, frame.Length - 1), Width, Height, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal((0, 0, 0), (x, y, samples));
    }

    [Fact]
    public void Find_HugeSizeOverSmallBuffer_IsFalseWithoutOverflow()
    {
        Assert.False(RedFinder.Find(Grey(), 65536, 65536, Threshold, 1, out _, out _, out int samples));
        Assert.Equal(0, samples);
    }

    [Fact]
    public void Find_EmptyBuffer_IsFalse() =>
        Assert.False(RedFinder.Find(ReadOnlySpan<byte>.Empty, Width, Height, Threshold, 1, out _, out _, out _));

    [Fact]
    public void Find_BufferLongerThanNeeded_IgnoresTheTail()
    {
        var frame = Grey(Width, Height, extra: 4 * 16);
        for (int i = Width * Height * 2; i < frame.Length; i += 4)
        {
            frame[i + 1] = RedU;   // red beyond the frame must not count
            frame[i + 3] = RedV;
        }

        Paint(frame, Width, 2, 4, RedU, RedV);

        Assert.True(RedFinder.Find(frame, Width, Height, Threshold, 1, out int x, out int y, out int samples));
        Assert.Equal((5, 4, 1), (x, y, samples));
    }
}
