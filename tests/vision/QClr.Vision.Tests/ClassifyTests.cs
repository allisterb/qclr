namespace QClr.Vision.Tests;

using System;
using QClrExamples.Vision;
using Xunit;

/// <summary>
/// <see cref="Classify"/>: label names (WordNet id and synonyms dropped), MobileNet v2's HWC→NCHW ImageNet normalization,
/// and the top-1 index with its softmax permille.
/// </summary>
public sealed class ClassifyTests
{
    private const int Plane = FrameRing.Side * FrameRing.Side;
    private const float Tolerance = 1e-5f;
    private static readonly double[] Mean = [0.485, 0.456, 0.406], Std = [0.229, 0.224, 0.225];

    // ---- Name ----

    [Theory]
    [InlineData("n03063599 coffee mug", "coffee mug")]
    [InlineData("n01440764 tench, Tinca tinca", "tench")]
    [InlineData("n01440764 tench  ", "tench")]              // trailing spaces trimmed
    [InlineData("n01440764 tench  , Tinca tinca", "tench")]  // spaces before the comma trimmed
    public void Name_WithWordNetId_GivesTheFirstName(string line, string expected) =>
        Assert.Equal(expected, Classify.Name(line));

    [Theory]
    [InlineData("night snake", "night snake")]
    [InlineData("n1234567 x", "n1234567 x")]                 // 7 digits: not an id
    [InlineData("n0144076x tench", "n0144076x tench")]       // non-digit in the id
    [InlineData("x01440764 tench", "x01440764 tench")]       // no leading 'n'
    [InlineData("n014407640tench", "n014407640tench")]       // no space after the 8 digits
    public void Name_WithoutWordNetId_KeepsTheLineWhole(string line, string expected) =>
        Assert.Equal(expected, Classify.Name(line));

    [Fact]
    public void Name_PlainNameWithSynonyms_GivesTheFirstName() =>
        Assert.Equal("great white shark", Classify.Name("great white shark, white shark"));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("   \t ")]
    public void Name_EmptyOrWhitespace_IsEmpty(string line) =>
        Assert.Equal("", Classify.Name(line));

    [Fact]
    public void Name_IdWithSpaceAndNothingElse_KeepsTheIdTrimmed() =>
        Assert.Equal("n01440764", Classify.Name("n01440764 "));   // length 10: the id is only dropped past 10

    [Fact]
    public void Name_IdAndOneCharacter_GivesTheCharacter() =>
        Assert.Equal("x", Classify.Name("n01440764 x"));

    // ---- Normalize ----

    [Theory]
    [InlineData(FrameRing.TensorBytes - 1, FrameRing.TensorBytes)]
    [InlineData(FrameRing.TensorBytes + 1, FrameRing.TensorBytes)]
    [InlineData(0, FrameRing.TensorBytes)]
    [InlineData(FrameRing.TensorBytes, FrameRing.TensorBytes - 1)]
    [InlineData(FrameRing.TensorBytes, FrameRing.TensorBytes + 1)]
    [InlineData(FrameRing.TensorBytes, 0)]
    public void Normalize_WrongLength_IsFalseAndWritesNothing(int hwcLength, int nchwLength)
    {
        var hwc = new byte[hwcLength];
        Array.Fill(hwc, (byte)200);
        var nchw = new float[nchwLength];
        Array.Fill(nchw, 42f);

        Assert.False(Classify.Normalize(hwc, nchw));
        Assert.All(nchw, v => Assert.Equal(42f, v));
    }

    [Fact]
    public void Normalize_MovesEachPixelsChannelsToTheirPlanes()
    {
        var hwc = new byte[FrameRing.TensorBytes];
        int[] pixels = [0, 1, FrameRing.Side, Plane / 2 + 7, Plane - 1];
        foreach (int p in pixels)
        {
            hwc[p * 3] = 255;       // R
            hwc[p * 3 + 1] = 0;     // G
            hwc[p * 3 + 2] = 255;   // B
        }

        var nchw = new float[FrameRing.TensorBytes];

        Assert.True(Classify.Normalize(hwc, nchw));
        foreach (int p in pixels)
        {
            Assert.Equal(High(0), nchw[p], Tolerance);
            Assert.Equal(Low(1), nchw[Plane + p], Tolerance);
            Assert.Equal(High(2), nchw[2 * Plane + p], Tolerance);
        }

        Assert.Equal(Low(0), nchw[2], Tolerance);   // an untouched pixel stays at byte 0
    }

    [Fact]
    public void Normalize_DistinctChannelBytes_LandAtCTimesPlanePlusP()
    {
        var hwc = new byte[FrameRing.TensorBytes];
        const int p = 12345;
        hwc[p * 3] = 10;
        hwc[p * 3 + 1] = 20;
        hwc[p * 3 + 2] = 30;
        var nchw = new float[FrameRing.TensorBytes];

        Assert.True(Classify.Normalize(hwc, nchw));
        for (int c = 0; c < 3; c++)
        {
            Assert.Equal(Expected((c + 1) * 10, c), nchw[c * Plane + p], Tolerance);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    [InlineData(128)]
    public void Normalize_UniformByte_GivesMeanStdValuePerChannel(int value)
    {
        var hwc = new byte[FrameRing.TensorBytes];
        Array.Fill(hwc, (byte)value);
        var nchw = new float[FrameRing.TensorBytes];

        Assert.True(Classify.Normalize(hwc, nchw));
        for (int c = 0; c < 3; c++)
        {
            float expected = Expected(value, c);
            Assert.Equal(expected, nchw[c * Plane], Tolerance);
            Assert.Equal(expected, nchw[c * Plane + Plane - 1], Tolerance);
        }
    }

    [Fact]
    public void Normalize_EndPoints_MatchImageNetConstants()
    {
        // byte 0 → −mean/std, byte 255 → (1 − mean)/std
        Assert.Equal(-2.117904f, Low(0), 1e-5f);
        Assert.Equal(2.64f, High(2), 1e-5f);

        var hwc = new byte[FrameRing.TensorBytes];
        var nchw = new float[FrameRing.TensorBytes];
        Assert.True(Classify.Normalize(hwc, nchw));
        Array.Fill(hwc, (byte)255);
        var high = new float[FrameRing.TensorBytes];
        Assert.True(Classify.Normalize(hwc, high));

        for (int c = 0; c < 3; c++)
        {
            Assert.Equal(Low(c), nchw[c * Plane + 99], Tolerance);
            Assert.Equal(High(c), high[c * Plane + 99], Tolerance);
        }
    }

    private static float Expected(int value, int c) => (float)((value / 255.0 - Mean[c]) / Std[c]);

    private static float Low(int c) => Expected(0, c);

    private static float High(int c) => Expected(255, c);

    // ---- TopOne ----

    [Fact]
    public void TopOne_Empty_IsFalse()
    {
        Assert.False(Classify.TopOne(ReadOnlySpan<float>.Empty, out int best, out int permille));
        Assert.Equal((0, 0), (best, permille));
    }

    [Fact]
    public void TopOne_MoreThanClasses_IsFalse()
    {
        var logits = new float[FrameRing.Classes + 1];
        logits[5] = 10f;

        Assert.False(Classify.TopOne(logits, out int best, out int permille));
        Assert.Equal((0, 0), (best, permille));
    }

    [Fact]
    public void TopOne_ExactlyClasses_IsTrue()
    {
        var logits = new float[FrameRing.Classes];
        logits[FrameRing.Classes - 1] = 100f;

        Assert.True(Classify.TopOne(logits, out int best, out int permille));
        Assert.Equal((FrameRing.Classes - 1, 1000), (best, permille));
    }

    [Theory]
    [InlineData(float.NaN, 0)]
    [InlineData(float.NaN, 999)]
    [InlineData(float.PositiveInfinity, 0)]
    [InlineData(float.PositiveInfinity, 500)]
    [InlineData(float.NegativeInfinity, 0)]
    [InlineData(float.NegativeInfinity, 999)]
    public void TopOne_NonFinite_IsFalseWithZeros(float bad, int at)
    {
        var logits = new float[FrameRing.Classes];
        logits[3] = 50f;
        logits[at] = bad;

        Assert.False(Classify.TopOne(logits, out int best, out int permille));
        Assert.Equal((0, 0), (best, permille));
    }

    [Fact]
    public void TopOne_AllEqual_PicksTheFirstWithOnePermille()
    {
        var logits = new float[FrameRing.Classes];
        Array.Fill(logits, 3.5f);

        Assert.True(Classify.TopOne(logits, out int best, out int permille));
        Assert.Equal((0, 1), (best, permille));
    }

    [Fact]
    public void TopOne_OneDominant_IsAThousandPermille()
    {
        var logits = new float[FrameRing.Classes];
        logits[417] = 100f;

        Assert.True(Classify.TopOne(logits, out int best, out int permille));
        Assert.Equal((417, 1000), (best, permille));
    }

    [Fact]
    public void TopOne_Tie_PicksTheFirstIndex()
    {
        float[] logits = [1f, 5f, 2f, 5f, 5f];

        Assert.True(Classify.TopOne(logits, out int best, out int permille));
        Assert.Equal(1, best);
        Assert.Equal(326, permille);   // 1000 / (3 + e^-4 + e^-3) = 325.9
    }

    [Fact]
    public void TopOne_TwoLogitsZeroAndLn3_IsSevenHundredFifty()
    {
        float[] logits = [0f, (float)Math.Log(3)];

        Assert.True(Classify.TopOne(logits, out int best, out int permille));
        Assert.Equal((1, 750), (best, permille));
    }

    [Fact]
    public void TopOne_SingleLogit_IsAThousandPermille()
    {
        Assert.True(Classify.TopOne([-7.25f], out int best, out int permille));
        Assert.Equal((0, 1000), (best, permille));
    }

    [Fact]
    public void TopOne_NegativeLogits_PicksTheLeastNegative()
    {
        float[] logits = [-5f, -1f, -3f];

        Assert.True(Classify.TopOne(logits, out int best, out _));
        Assert.Equal(1, best);
    }

    [Fact]
    public void TopOne_ExtremeFiniteRange_DoesNotOverflow()
    {
        float[] logits = [-float.MaxValue, float.MaxValue, 0f];

        Assert.True(Classify.TopOne(logits, out int best, out int permille));
        Assert.Equal((1, 1000), (best, permille));
    }

    [Theory]
    [InlineData(1, 1000)]
    [InlineData(2, 1000)]
    [InlineData(3, 7)]
    [InlineData(4, 2)]
    [InlineData(5, 500)]
    [InlineData(6, 1)]
    public void TopOne_RandomFinite_IsInRange(int seed, int length)
    {
        var random = new Random(seed);
        var logits = new float[length];
        for (int i = 0; i < length; i++)
        {
            logits[i] = (float)((random.NextDouble() - 0.5) * 40);
        }

        Assert.True(Classify.TopOne(logits, out int best, out int permille));
        Assert.InRange(best, 0, length - 1);
        Assert.InRange(permille, 0, 1000);
        Assert.All(logits, l => Assert.True(l <= logits[best]));

        double sum = 0;
        foreach (float l in logits)
        {
            sum += Math.Exp((double)l - logits[best]);
        }

        Assert.InRange(permille, (int)Math.Floor(1000 / sum) - 1, (int)Math.Ceiling(1000 / sum) + 1);
    }
}
