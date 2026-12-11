namespace QClr.Vision.Tests;

using System;
using System.Linq;
using QClrExamples.Vision;
using Xunit;

/// <summary>
/// <see cref="FrameRing.CropScale"/> (task 0023, "Shared memory"): YUY2 → center crop → nearest-neighbour
/// 224 × 224 RGB24 with BT.601's integer formulas, against an expectation computed here.
/// </summary>
public sealed class FrameRingCropScaleTests
{
    private const int Width = 320, Height = 240, Side = FrameRing.Side;
    private const byte Sentinel = 0xAA;

    private readonly byte[] rgb = Enumerable.Repeat(Sentinel, FrameRing.TensorBytes).ToArray();
    private readonly int[] columns = new int[Side];

    /// <summary>A YUY2 frame (Y0 U Y1 V per pixel pair) from per-pixel Y and per-pair U and V functions.</summary>
    private static byte[] Frame(int width, int height, Func<int, int, byte> y, Func<int, int, byte> u, Func<int, int, byte> v)
    {
        var frame = new byte[width * height * 2];
        for (int row = 0; row < height; row++)
        {
            for (int pair = 0; pair < width / 2; pair++)
            {
                int o = (row * width + pair * 2) * 2;
                frame[o] = y(pair * 2, row);
                frame[o + 1] = u(pair, row);
                frame[o + 2] = y(pair * 2 + 1, row);
                frame[o + 3] = v(pair, row);
            }
        }

        return frame;
    }

    private static byte[] Uniform(byte y, byte u, byte v, int width = Width, int height = Height) =>
        Frame(width, height, (_, _) => y, (_, _) => u, (_, _) => v);

    /// <summary>BT.601 as the spec writes it: c = 298(Y−16)+128; R = (c+409v)>>8; G = (c−100u−208v)>>8; B = (c+516u)>>8.</summary>
    private static (byte R, byte G, byte B) Bt601(int y, int u, int v)
    {
        static byte Clamp(int x) => (byte)Math.Clamp(x, 0, 255);
        int c = 298 * (y - 16) + 128, du = u - 128, dv = v - 128;
        return (Clamp((c + 409 * dv) >> 8), Clamp((c - 100 * du - 208 * dv) >> 8), Clamp((c + 516 * du) >> 8));
    }

    private (byte R, byte G, byte B) At(int x, int y)
    {
        int o = (y * Side + x) * 3;
        return (rgb[o], rgb[o + 1], rgb[o + 2]);
    }

    private void AssertUntouched()
    {
        Assert.All(rgb, b => Assert.Equal(Sentinel, b));
        Assert.All(columns, c => Assert.Equal(0, c));
    }

    // ---- size checks ----

    [Fact]
    public void CropScale_OddWidth_IsFalseAndWritesNothing()
    {
        var frame = Uniform(235, 128, 128, 322, Height);

        Assert.False(FrameRing.CropScale(frame, 321, Height, rgb, columns));
        AssertUntouched();
    }

    [Theory]
    [InlineData(0, 240)]
    [InlineData(320, 0)]
    [InlineData(320, 1)]
    [InlineData(-2, 240)]
    public void CropScale_DegenerateSize_IsFalseAndWritesNothing(int width, int height)
    {
        var frame = Uniform(235, 128, 128);

        Assert.False(FrameRing.CropScale(frame, width, height, rgb, columns));
        AssertUntouched();
    }

    [Fact]
    public void CropScale_ShortInput_IsFalseAndWritesNothing()
    {
        var frame = Uniform(235, 128, 128);

        Assert.False(FrameRing.CropScale(frame.AsSpan(0, frame.Length - 1), Width, Height, rgb, columns));
        AssertUntouched();
    }

    [Fact]
    public void CropScale_ShortOutput_IsFalseAndWritesNothing()
    {
        var frame = Uniform(235, 128, 128);

        Assert.False(FrameRing.CropScale(frame, Width, Height, rgb.AsSpan(0, rgb.Length - 1), columns));
        AssertUntouched();
    }

    [Fact]
    public void CropScale_ShortColumns_IsFalseAndWritesNothing()
    {
        var frame = Uniform(235, 128, 128);

        Assert.False(FrameRing.CropScale(frame, Width, Height, rgb, columns.AsSpan(0, Side - 1)));
        AssertUntouched();
    }

    [Fact]
    public void CropScale_LongerBuffers_AreAcceptedAndOnlyTheTensorIsWritten()
    {
        var frame = Uniform(235, 128, 128).Concat(new byte[10]).ToArray();
        var big = Enumerable.Repeat(Sentinel, FrameRing.TensorBytes + 6).ToArray();

        Assert.True(FrameRing.CropScale(frame, Width, Height, big, new int[Side + 4]));

        Assert.All(big.Take(FrameRing.TensorBytes), b => Assert.Equal(255, b));
        Assert.All(big.Skip(FrameRing.TensorBytes), b => Assert.Equal(Sentinel, b));
    }

    // ---- BT.601 ----

    [Theory]
    [InlineData(16, 128, 128, 0, 0, 0)]       // black
    [InlineData(235, 128, 128, 255, 255, 255)] // white
    [InlineData(81, 90, 240, 255, 0, 0)]       // red
    [InlineData(0, 128, 128, 0, 0, 0)]         // below black: clamps to 0
    [InlineData(255, 128, 128, 255, 255, 255)] // above white: clamps to 255
    public void CropScale_KnownColours_HaveBt601Values(int y, int u, int v, int r, int g, int b)
    {
        Assert.Equal(((byte)r, (byte)g, (byte)b), Bt601(y, u, v)); // the reference itself

        Assert.True(FrameRing.CropScale(Uniform((byte)y, (byte)u, (byte)v), Width, Height, rgb, columns));

        for (int i = 0; i < rgb.Length; i += 3)
        {
            Assert.Equal((byte)r, rgb[i]);
            Assert.Equal((byte)g, rgb[i + 1]);
            Assert.Equal((byte)b, rgb[i + 2]);
        }
    }

    [Theory]
    [InlineData(255, 255, 255)]
    [InlineData(0, 0, 0)]
    [InlineData(128, 0, 255)]
    [InlineData(128, 255, 0)]
    [InlineData(200, 50, 60)]
    [InlineData(30, 200, 210)]
    public void CropScale_ExtremeYuv_MatchesTheClampedFormula(int y, int u, int v)
    {
        Assert.True(FrameRing.CropScale(Uniform((byte)y, (byte)u, (byte)v), Width, Height, rgb, columns));

        Assert.Equal(Bt601(y, u, v), At(0, 0));
        Assert.Equal(Bt601(y, u, v), At(Side - 1, Side - 1));
    }

    [Fact]
    public void CropScale_AllYuvTriplesOnAGrid_MatchTheFormula()
    {
        for (int y = 0; y < 256; y += 17)
        {
            for (int u = 0; u < 256; u += 51)
            {
                for (int v = 0; v < 256; v += 51)
                {
                    Assert.True(FrameRing.CropScale(Uniform((byte)y, (byte)u, (byte)v), Width, Height, rgb, columns));
                    Assert.Equal(Bt601(y, u, v), At(100, 100));
                }
            }
        }
    }

    // ---- crop and scale ----

    [Fact]
    public void CropScale_FirstOutputPixel_ComesFromSourceX40Y0()
    {
        var frame = Frame(Width, Height, (x, y) => (byte)(x == 40 && y == 0 ? 235 : 16), (_, _) => 128, (_, _) => 128);

        Assert.True(FrameRing.CropScale(frame, Width, Height, rgb, columns));

        Assert.Equal(((byte)255, (byte)255, (byte)255), At(0, 0));
        Assert.Equal(((byte)0, (byte)0, (byte)0), At(1, 0));
        Assert.Equal(((byte)0, (byte)0, (byte)0), At(0, 1));
        Assert.Equal(1, Enumerable.Range(0, Side * Side).Count(i => rgb[i * 3] != 0));
    }

    [Fact]
    public void CropScale_LastOutputPixel_ComesFromTheScaledCorner()
    {
        int sx = 40 + 223 * 240 / 224, sy = 223 * 240 / 224; // 278, 238
        var frame = Frame(Width, Height, (x, y) => (byte)(x == sx && y == sy ? 235 : 16), (_, _) => 128, (_, _) => 128);

        Assert.True(FrameRing.CropScale(frame, Width, Height, rgb, columns));

        Assert.Equal(((byte)255, (byte)255, (byte)255), At(Side - 1, Side - 1));
        Assert.Equal(1, Enumerable.Range(0, Side * Side).Count(i => rgb[i * 3] != 0));
    }

    [Fact]
    public void CropScale_PixelsOutsideTheCrop_AreNeverSampled()
    {
        // white outside the centre 240 columns, black inside
        var frame = Frame(Width, Height, (x, _) => (byte)(x < 40 || x >= 280 ? 235 : 16), (_, _) => 128, (_, _) => 128);

        Assert.True(FrameRing.CropScale(frame, Width, Height, rgb, columns));

        Assert.All(rgb, b => Assert.Equal(0, b));
    }

    [Fact]
    public void CropScale_PixelParity_PicksY0OrY1FromThePair()
    {
        // even source x: Y0 = 16 (black); odd: Y1 = 235 (white); output x 0 → source 40 (even), x 1 → 41 (odd)
        var frame = Frame(Width, Height, (x, _) => (byte)((x & 1) == 0 ? 16 : 235), (_, _) => 128, (_, _) => 128);

        Assert.True(FrameRing.CropScale(frame, Width, Height, rgb, columns));

        Assert.Equal(((byte)0, (byte)0, (byte)0), At(0, 0));
        Assert.Equal(((byte)255, (byte)255, (byte)255), At(1, 0));
        for (int x = 0; x < Side; x++)
        {
            int sx = 40 + x * 240 / 224;
            Assert.Equal((sx & 1) == 0 ? (byte)0 : (byte)255, At(x, 5).R);
        }
    }

    [Fact]
    public void CropScale_BothPixelsOfAPair_ShareItsChroma()
    {
        // U and V vary by pair; output x 0 and 1 (source 40 and 41) both use pair 20's chroma
        var frame = Frame(Width, Height, (_, _) => 128, (p, _) => (byte)(p * 3), (p, _) => (byte)(255 - p * 3));

        Assert.True(FrameRing.CropScale(frame, Width, Height, rgb, columns));

        Assert.Equal(Bt601(128, 60, 195), At(0, 0));
        Assert.Equal(Bt601(128, 60, 195), At(1, 0));
    }

    [Fact]
    public void CropScale_SyntheticFrame_MatchesTheNearestNeighbourMappingEverywhere()
    {
        static byte Y(int x, int y) => (byte)(x * 7 + y * 13);
        static byte U(int p, int y) => (byte)(p * 5 + y * 3);
        static byte V(int p, int y) => (byte)(p * 11 + y * 29 + 77);
        var frame = Frame(Width, Height, Y, U, V);

        Assert.True(FrameRing.CropScale(frame, Width, Height, rgb, columns));

        for (int oy = 0; oy < Side; oy++)
        {
            int sy = oy * 240 / 224;
            for (int ox = 0; ox < Side; ox++)
            {
                int sx = 40 + ox * 240 / 224;
                Assert.Equal(Bt601(Y(sx, sy), U(sx / 2, sy), V(sx / 2, sy)), At(ox, oy));
            }
        }
    }

    [Fact]
    public void CropScale_PortraitFrame_CropsTopAndBottom()
    {
        const int w = 240, h = 320;
        static byte Y(int x, int y) => (byte)(x * 7 + y * 13);
        var frame = Frame(w, h, Y, (_, _) => 128, (_, _) => 128);

        Assert.True(FrameRing.CropScale(frame, w, h, rgb, columns));

        for (int oy = 0; oy < Side; oy++)
        {
            int sy = 40 + oy * 240 / 224;
            for (int ox = 0; ox < Side; ox++)
            {
                Assert.Equal(Bt601(Y(ox * 240 / 224, sy), 128, 128), At(ox, oy));
            }
        }
    }

    [Fact]
    public void CropScale_SquareFrameAtSide_IsOneToOne()
    {
        static byte Y(int x, int y) => (byte)(x * 7 + y * 13);
        var frame = Frame(Side, Side, Y, (_, _) => 128, (_, _) => 128);

        Assert.True(FrameRing.CropScale(frame, Side, Side, rgb, columns));

        for (int oy = 0; oy < Side; oy++)
        {
            for (int ox = 0; ox < Side; ox++)
            {
                Assert.Equal(Bt601(Y(ox, oy), 128, 128), At(ox, oy));
            }
        }
    }

    [Fact]
    public void CropScale_SmallFrame_UpscalesFromTheCentre()
    {
        // 4 × 2: the 2 × 2 centre square (x 1..2); output left half from x 1, right half from x 2
        var frame = Frame(4, 2, (x, _) => (byte)(x == 1 ? 16 : x == 2 ? 235 : 128), (_, _) => 128, (_, _) => 128);

        Assert.True(FrameRing.CropScale(frame, 4, 2, rgb, columns));

        Assert.Equal(((byte)0, (byte)0, (byte)0), At(0, 0));
        Assert.Equal(((byte)0, (byte)0, (byte)0), At(Side / 2 - 1, Side - 1));
        Assert.Equal(((byte)255, (byte)255, (byte)255), At(Side / 2, 0));
        Assert.Equal(((byte)255, (byte)255, (byte)255), At(Side - 1, Side - 1));
    }
}
