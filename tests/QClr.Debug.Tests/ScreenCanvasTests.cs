namespace QClr.Debug.Tests;

using System;
using System.Globalization;
using System.Linq;
using QClr.PiHw.Framebuffer;
using Xunit;

/// <summary>
/// QClr.PiHw.Framebuffer's shared, pure drawing code (task 0026): <see cref="Canvas"/> clipping, colour packing, text,
/// numbers and RGB blocks, the <see cref="Font8x8"/> table, and <see cref="Display.Open"/>'s argument checks (which throw before any
/// native call; nothing here touches a framebuffer). Expected pixels come from the spec's rules (clip to the canvas,
/// 0xFF in the top byte, bit n of a glyph row = pixel n from the left), not from the implementation.
/// </summary>
public sealed class ScreenCanvasTests
{
    private const uint Background = 0x102030;
    private const uint Ink = 0xA1B2C3;
    private const int W = 10, H = 8;

    private static Canvas NewCanvas(int width = W, int height = H, bool swapRedBlue = false)
    {
        var canvas = new Canvas(width, height, swapRedBlue);
        canvas.Clear(Background);
        return canvas;
    }

    // the spec's word: 0xFF_RR_GG_BB, or 0xFF_BB_GG_RR when the device stores red in the low byte
    private static int Word(uint rgb, bool swapRedBlue = false)
    {
        uint r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        return unchecked((int)(0xFF000000u | (swapRedBlue ? (b << 16) | (g << 8) | r : (r << 16) | (g << 8) | b)));
    }

    private static int Word(byte r, byte g, byte b, bool swapRedBlue = false) => Word(((uint)r << 16) | ((uint)g << 8) | b, swapRedBlue);

    // every pixel equals expected(x, y)
    private static void AssertPixels(Canvas canvas, Func<int, int, int> expected)
    {
        for (int y = 0; y < canvas.Height; y++)
            for (int x = 0; x < canvas.Width; x++)
                Assert.True(expected(x, y) == canvas.Pixels[y * canvas.Width + x],
                    $"pixel ({x}, {y}): expected 0x{expected(x, y):X8}, got 0x{canvas.Pixels[y * canvas.Width + x]:X8}");
    }

    private static void AssertUntouched(Canvas canvas) => AssertPixels(canvas, (_, _) => Word(Background));

    private static bool Inside(long px, long py, long x, long y, long width, long height) =>
        px >= x && px < x + width && py >= y && py < y + height;

    // a block of distinct colours: pixel i is (10i+1, 10i+2, 10i+3), after offset bytes of 0xEE
    private static byte[] Block(int width, int height, int offset = 0) =>
        Enumerable.Repeat((byte)0xEE, offset)
            .Concat(Enumerable.Range(0, width * height).SelectMany(i => new[] { (byte)(10 * i + 1), (byte)(10 * i + 2), (byte)(10 * i + 3) }))
            .ToArray();

    private static int BlockWord(int width, int sx, int sy, bool swapRedBlue = false)
    {
        int i = sy * width + sx;
        return Word((byte)(10 * i + 1), (byte)(10 * i + 2), (byte)(10 * i + 3), swapRedBlue);
    }

    private static bool GlyphBit(char c, int row, int col) => ((Font8x8.Glyphs[(c - Font8x8.First) * Font8x8.Size + row] >> col) & 1) != 0;

    // --- Constructor

    [Theory]
    [InlineData(0, 1, "width")]
    [InlineData(-1, 1, "width")]
    [InlineData(8193, 1, "width")]
    [InlineData(int.MaxValue, 1, "width")]
    [InlineData(1, 0, "height")]
    [InlineData(1, -5, "height")]
    [InlineData(1, 8193, "height")]
    public void Constructor_WhenSizeIsOutOfRange_ThrowsNamingTheParameter(int width, int height, string parameter) =>
        Assert.Equal(parameter, Assert.Throws<ArgumentOutOfRangeException>(() => new Canvas(width, height, false)).ParamName);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(8192, 1)]
    [InlineData(1, 8192)]
    [InlineData(800, 480)]
    public void Constructor_WhenSizeIsInRange_AllocatesWidthTimesHeightPixels(int width, int height)
    {
        var canvas = new Canvas(width, height, false);

        Assert.Equal(width, canvas.Width);
        Assert.Equal(height, canvas.Height);
        Assert.Equal(width * height, canvas.Pixels.Length);
    }

    // --- Clear and packing

    [Fact]
    public void Clear_WithoutSwap_StoresFFRRGGBB()
    {
        var canvas = new Canvas(3, 2, false);

        canvas.Clear(0x123456);

        Assert.All(canvas.Pixels, p => Assert.Equal(unchecked((int)0xFF123456), p));
    }

    [Fact]
    public void Clear_WithSwap_StoresRedInTheLowByte()
    {
        var canvas = new Canvas(3, 2, true);

        canvas.Clear(0x123456);

        Assert.All(canvas.Pixels, p => Assert.Equal(unchecked((int)0xFF563412), p));
    }

    [Fact]
    public void Clear_IgnoresTheTopByteOfTheColour()
    {
        var canvas = new Canvas(2, 2, false);

        canvas.Clear(0x7F000000 | 0xABCDEF);

        Assert.All(canvas.Pixels, p => Assert.Equal(unchecked((int)0xFFABCDEF), p));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FillRectangle_PacksTheColourInTheCanvasOrder(bool swapRedBlue)
    {
        var canvas = NewCanvas(swapRedBlue: swapRedBlue);

        canvas.FillRectangle(0, 0, 1, 1, 0xFF0080);

        Assert.Equal(swapRedBlue ? unchecked((int)0xFF8000FF) : unchecked((int)0xFFFF0080), canvas.Pixels[0]);
    }

    // --- FillRectangle clipping

    [Theory]
    [InlineData(2, 3, 4, 2)]                                    // inside
    [InlineData(-3, 1, 5, 2)]                                   // past the left edge
    [InlineData(1, -2, 2, 4)]                                   // past the top edge
    [InlineData(7, 2, 10, 2)]                                   // past the right edge
    [InlineData(2, 6, 3, 10)]                                   // past the bottom edge
    [InlineData(-5, -5, int.MaxValue, int.MaxValue)]            // covers everything
    [InlineData(3, 4, int.MaxValue, int.MaxValue)]              // overflowing size from inside
    [InlineData(0, 0, W, H)]                                    // exactly the canvas
    [InlineData(int.MinValue, int.MinValue, int.MaxValue, int.MaxValue)]
    [InlineData(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue)]
    [InlineData(int.MinValue, 0, int.MaxValue, H)]
    [InlineData(-1, 0, 1, H)]                                   // just left of the canvas
    [InlineData(0, -1, W, 1)]                                   // just above
    [InlineData(W, 0, 5, H)]                                    // just right
    [InlineData(0, H, W, 5)]                                    // just below
    [InlineData(2, 2, 0, 3)]                                    // zero width
    [InlineData(2, 2, 3, 0)]                                    // zero height
    [InlineData(5, 5, -3, 2)]                                   // negative width
    [InlineData(5, 5, 2, -3)]                                   // negative height
    public void FillRectangle_TouchesExactlyTheClippedRectangle(int x, int y, int width, int height)
    {
        var canvas = NewCanvas();

        canvas.FillRectangle(x, y, width, height, Ink);

        AssertPixels(canvas, (px, py) => Word(Inside(px, py, x, y, width, height) ? Ink : Background));
    }

    // --- DrawRectangle

    [Theory]
    [InlineData(1, 1, 5, 4)]
    [InlineData(2, 2, 2, 2)]
    [InlineData(0, 0, W, H)]
    [InlineData(-2, -2, 6, 6)]                                  // left and top edges are clipped away
    [InlineData(6, 5, 10, 10)]                                  // right and bottom edges are clipped away
    [InlineData(-1, -1, W + 2, H + 2)]                          // every edge just outside
    [InlineData(3, 3, 1, 1)]                                    // a single pixel
    [InlineData(3, 1, 1, 5)]                                    // a vertical line
    [InlineData(1, 3, 6, 1)]                                    // a horizontal line
    [InlineData(4, 2, int.MaxValue, int.MaxValue)]              // far edges overflow int
    [InlineData(int.MinValue, int.MinValue, int.MaxValue, int.MaxValue)]
    public void DrawRectangle_DrawsOnlyTheOnePixelOutline(int x, int y, int width, int height)
    {
        var canvas = NewCanvas();

        canvas.DrawRectangle(x, y, width, height, Ink);

        long right = (long)x + width - 1, bottom = (long)y + height - 1;
        AssertPixels(canvas, (px, py) =>
            Word(Inside(px, py, x, y, width, height) && (px == x || px == right || py == y || py == bottom) ? Ink : Background));
    }

    [Fact]
    public void DrawRectangle_LeavesTheInteriorUntouched()
    {
        var canvas = NewCanvas();
        canvas.FillRectangle(2, 2, 5, 4, 0x00FF00);

        canvas.DrawRectangle(1, 1, 7, 6, Ink);

        AssertPixels(canvas, (px, py) =>
            Word(Inside(px, py, 2, 2, 5, 4) ? 0x00FF00 : Inside(px, py, 1, 1, 7, 6) ? Ink : Background));
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(3, 0)]
    [InlineData(-1, 3)]
    [InlineData(3, -1)]
    [InlineData(int.MinValue, int.MinValue)]
    public void DrawRectangle_WhenWidthOrHeightIsNotPositive_DrawsNothing(int width, int height)
    {
        var canvas = NewCanvas();

        canvas.DrawRectangle(2, 2, width, height, Ink);

        AssertUntouched(canvas);
    }

    // --- Font8x8

    [Fact]
    public void Font_HasEightRowsForEachOfThe95PrintableCharacters()
    {
        Assert.Equal(32, Font8x8.First);
        Assert.Equal(126, Font8x8.Last);
        Assert.Equal(8, Font8x8.Size);
        Assert.Equal(95 * 8, Font8x8.Glyphs.Length);
    }

    [Theory]
    [InlineData(' ', new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 })]
    [InlineData('A', new byte[] { 0x0C, 0x1E, 0x33, 0x33, 0x3F, 0x33, 0x33, 0x00 })]
    [InlineData('0', new byte[] { 0x3E, 0x63, 0x73, 0x7B, 0x6F, 0x67, 0x3E, 0x00 })]
    [InlineData('?', new byte[] { 0x1E, 0x33, 0x30, 0x18, 0x0C, 0x00, 0x0C, 0x00 })]
    [InlineData('~', new byte[] { 0x6E, 0x3B, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 })]
    public void Font_KnownGlyphs_MatchFont8x8Basic(char c, byte[] rows) =>
        Assert.Equal(rows, Font8x8.Glyphs.Skip((c - 32) * 8).Take(8).ToArray());

    // --- DrawText

    [Fact]
    public void DrawText_LetterA_AtScale1_SetsExactlyTheGlyphsBits()
    {
        var canvas = NewCanvas(16, 16);

        canvas.DrawText(2, 3, "A", Ink);

        AssertPixels(canvas, (px, py) =>
            Word(Inside(px, py, 2, 3, 8, 8) && GlyphBit('A', py - 3, px - 2) ? Ink : Background));
    }

    [Fact]
    public void DrawText_LetterA_IsBitPatternOfTheFontTable()
    {
        // 'A' = 0C 1E 33 33 3F 33 33 00, bit 0 leftmost
        string[] expected =
        {
            "..##....",
            ".####...",
            "##..##..",
            "##..##..",
            "######..",
            "##..##..",
            "##..##..",
            "........",
        };
        var canvas = NewCanvas(8, 8);

        canvas.DrawText(0, 0, "A", Ink);

        AssertPixels(canvas, (px, py) => Word(expected[py][px] == '#' ? Ink : Background));
    }

    [Fact]
    public void DrawText_LetterA_AtScale2_DrawsEachBitAsTwoByTwo()
    {
        var canvas = NewCanvas(20, 20);

        canvas.DrawText(1, 2, "A", Ink, 2);

        AssertPixels(canvas, (px, py) =>
            Word(Inside(px, py, 1, 2, 16, 16) && GlyphBit('A', (py - 2) / 2, (px - 1) / 2) ? Ink : Background));
    }

    [Fact]
    public void DrawText_AdvancesEightPixelsTimesScaleACharacter()
    {
        var text = NewCanvas(40, 20);
        var separate = NewCanvas(40, 20);

        text.DrawText(1, 1, "AB", Ink, 2);
        separate.DrawText(1, 1, "A", Ink, 2);
        separate.DrawText(17, 1, "B", Ink, 2);

        Assert.Equal(separate.Pixels, text.Pixels);
    }

    [Theory]
    [InlineData('é')]   // é
    [InlineData('€')]   // €
    [InlineData('\n')]
    [InlineData('\0')]
    [InlineData('\u001F')]
    [InlineData('\u007F')]   // DEL, just past the table
    [InlineData('￿')]
    public void DrawText_CharacterOutsidePrintableAscii_DrawsQuestionMark(char c)
    {
        var drawn = NewCanvas(16, 16);
        var question = NewCanvas(16, 16);

        drawn.DrawText(3, 4, c.ToString(), Ink);
        question.DrawText(3, 4, "?", Ink);

        Assert.Equal(question.Pixels, drawn.Pixels);
    }

    [Theory]
    [InlineData(' ')]
    [InlineData('~')]
    public void DrawText_PrintableEdgesOfTheTable_AreNotReplaced(char c)
    {
        var drawn = NewCanvas(16, 16);

        drawn.DrawText(0, 0, c.ToString(), Ink);

        AssertPixels(drawn, (px, py) => Word(Inside(px, py, 0, 0, 8, 8) && GlyphBit(c, py, px) ? Ink : Background));
    }

    [Fact]
    public void DrawText_NullString_DrawsNothing()
    {
        var canvas = NewCanvas();

        canvas.DrawText(0, 0, (string?)null!, Ink);

        AssertUntouched(canvas);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void DrawText_WhenScaleIsNotPositive_DrawsNothing(int scale)
    {
        var canvas = NewCanvas();

        canvas.DrawText(0, 0, "HW", Ink, scale);

        AssertUntouched(canvas);
    }

    [Theory]
    [InlineData(-3, -2)]
    [InlineData(5, 4)]
    [InlineData(-7, 0)]
    public void DrawText_PartlyOffTheCanvas_DrawsTheVisibleGlyphPixelsOnly(int x, int y)
    {
        var canvas = NewCanvas();

        canvas.DrawText(x, y, "W", Ink);

        AssertPixels(canvas, (px, py) =>
            Word(Inside(px, py, x, y, 8, 8) && GlyphBit('W', py - y, px - x) ? Ink : Background));
    }

    [Theory]
    [InlineData(-8, 0)]
    [InlineData(W, 0)]
    [InlineData(0, -8)]
    [InlineData(0, H)]
    [InlineData(int.MinValue, int.MinValue)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void DrawText_FullyOffTheCanvas_DrawsNothing(int x, int y)
    {
        var canvas = NewCanvas();

        canvas.DrawText(x, y, "W", Ink);

        AssertUntouched(canvas);
    }

    // The canvas sits inside glyph pixel (0, 0) of 'A' (off) at this scale; 4 × 2^30 wraps to 0 in int arithmetic,
    // which would put glyph pixel (4, 4) (on) at the origin.
    [Fact]
    public void DrawText_HugeScale_DrawsOnlyWhatReallyCoversTheCanvas()
    {
        var canvas = NewCanvas();

        canvas.DrawText(0, 0, "A", Ink, 1 << 30);

        AssertUntouched(canvas);
    }

    // At scale 2^28 a character is 2^31 pixels wide: the third starts at 2^32, far off the canvas, and must not wrap to 0.
    [Fact]
    public void DrawText_HugeScale_LaterCharactersDoNotWrapOntoTheCanvas()
    {
        var canvas = NewCanvas();

        canvas.DrawText(0, 0, "  H", Ink, 1 << 28);

        AssertUntouched(canvas);
    }

    // --- DrawText(char[], count)

    [Fact]
    public void DrawTextChars_DrawsTheFirstCountCharacters()
    {
        var chars = NewCanvas(40, 10);
        var text = NewCanvas(40, 10);

        chars.DrawText(1, 1, new[] { 'H', 'i', '!', 'X', 'Y' }, 3, Ink);
        text.DrawText(1, 1, "Hi!", Ink);

        Assert.Equal(text.Pixels, chars.Pixels);
    }

    [Fact]
    public void DrawTextChars_AtScale_MatchesTheString()
    {
        var chars = NewCanvas(40, 20);
        var text = NewCanvas(40, 20);

        chars.DrawText(-3, 2, "Wé!".ToCharArray(), 3, Ink, 2);
        text.DrawText(-3, 2, "Wé!", Ink, 2);

        Assert.Equal(text.Pixels, chars.Pixels);
    }

    [Fact]
    public void DrawTextChars_CountZero_DrawsNothing()
    {
        var canvas = NewCanvas();

        canvas.DrawText(0, 0, new[] { 'H' }, 0, Ink);

        AssertUntouched(canvas);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public void DrawTextChars_CountOutOfBounds_Throws(int count)
    {
        var canvas = NewCanvas();

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => canvas.DrawText(0, 0, new[] { 'a', 'b', 'c' }, count, Ink));

        Assert.Equal("count", error.ParamName);
        AssertUntouched(canvas);
    }

    [Fact]
    public void DrawTextChars_NullArray_DrawsNothing()
    {
        var canvas = NewCanvas();

        canvas.DrawText(0, 0, (char[]?)null!, 0, Ink);

        AssertUntouched(canvas);
    }

    // --- DrawNumber

    [Theory]
    [InlineData(0, 1)]
    [InlineData(7, 1)]
    [InlineData(10, 1)]
    [InlineData(12345, 1)]
    [InlineData(-1, 1)]
    [InlineData(-42, 1)]
    [InlineData(int.MinValue, 1)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(-42, 2)]
    [InlineData(907, 3)]
    public void DrawNumber_DrawsTheSameAsTheDecimalString(int value, int scale)
    {
        string text = value.ToString(CultureInfo.InvariantCulture);
        int width = Math.Min(8192, text.Length * 8 * scale + 4);
        var number = NewCanvas(width, 8 * scale + 2);
        var expected = NewCanvas(width, 8 * scale + 2);

        int drawn = number.DrawNumber(2, 1, value, Ink, scale);
        expected.DrawText(2, 1, text, Ink, scale);

        Assert.Equal(text.Length, drawn);
        Assert.Equal(expected.Pixels, number.Pixels);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(9, 1)]
    [InlineData(-9, 2)]
    [InlineData(100, 3)]
    [InlineData(-2147483648, 11)]
    [InlineData(2147483647, 10)]
    public void DrawNumber_ReturnsTheCharacterCountEvenWhenClipped(int value, int count)
    {
        var canvas = NewCanvas();

        Assert.Equal(count, canvas.DrawNumber(-1000, -1000, value, Ink));
        AssertUntouched(canvas);
    }

    [Fact]
    public void DrawNumber_PartlyOffTheLeftEdge_MatchesTheString()
    {
        var number = NewCanvas(30, 10);
        var text = NewCanvas(30, 10);

        number.DrawNumber(-5, 1, -305, Ink);
        text.DrawText(-5, 1, "-305", Ink);

        Assert.Equal(text.Pixels, number.Pixels);
    }

    // As DrawText_HugeScale_LaterCharactersDoNotWrapOntoTheCanvas: the third digit ('7', whose top-left pixel is on)
    // starts at 2^32, not 0.
    [Fact]
    public void DrawNumber_HugeScale_LaterDigitsDoNotWrapOntoTheCanvas()
    {
        var canvas = NewCanvas();

        canvas.DrawNumber(0, 0, 117, Ink, 1 << 28);

        AssertUntouched(canvas);
    }

    // --- MeasureText

    [Theory]
    [InlineData(1, 1, 8)]
    [InlineData(5, 1, 40)]
    [InlineData(5, 2, 80)]
    [InlineData(3, 3, 72)]
    [InlineData(0, 1, 0)]
    [InlineData(-1, 1, 0)]
    [InlineData(3, 0, 0)]
    [InlineData(3, -2, 0)]
    public void MeasureText_IsCountTimesEightTimesScale(int count, int scale, int expected) =>
        Assert.Equal(expected, Canvas.MeasureText(count, scale));

    [Fact]
    public void MeasureText_DefaultScaleIsOne() => Assert.Equal(24, Canvas.MeasureText(3));

    [Fact]
    public void MeasureText_MatchesTheWidthDrawTextCovers()
    {
        var canvas = NewCanvas(64, 10);

        canvas.DrawText(0, 0, "____", Ink);   // '_' fills its whole bottom row

        int width = Canvas.MeasureText(4);
        AssertPixels(canvas, (px, py) => Word(py == 7 && px < width ? Ink : Background));
    }

    // --- DrawRgb

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DrawRgb_CopiesTheBlockExactly(bool swapRedBlue)
    {
        var canvas = NewCanvas(swapRedBlue: swapRedBlue);

        canvas.DrawRgb(3, 2, 3, 2, Block(3, 2));

        AssertPixels(canvas, (px, py) =>
            Inside(px, py, 3, 2, 3, 2) ? BlockWord(3, px - 3, py - 2, swapRedBlue) : Word(Background, swapRedBlue));
    }

    [Fact]
    public void DrawRgb_PacksRedGreenBlueBytes()
    {
        var plain = NewCanvas(2, 1);
        var swapped = NewCanvas(2, 1, swapRedBlue: true);
        byte[] rgb = { 0x11, 0x22, 0x33, 0xFF, 0x00, 0x80 };

        plain.DrawRgb(0, 0, 2, 1, rgb);
        swapped.DrawRgb(0, 0, 2, 1, rgb);

        Assert.Equal(new[] { unchecked((int)0xFF112233), unchecked((int)0xFFFF0080) }, plain.Pixels);
        Assert.Equal(new[] { unchecked((int)0xFF332211), unchecked((int)0xFF8000FF) }, swapped.Pixels);
    }

    [Fact]
    public void DrawRgb_StartsAtOffset()
    {
        var canvas = NewCanvas();

        canvas.DrawRgb(1, 1, 2, 2, Block(2, 2, offset: 7), 7);

        AssertPixels(canvas, (px, py) => Inside(px, py, 1, 1, 2, 2) ? BlockWord(2, px - 1, py - 1) : Word(Background));
    }

    [Theory]
    [InlineData(-2, 1)]       // left
    [InlineData(1, -3)]       // top
    [InlineData(-2, -3)]      // both: a partial block from the bottom right of the source
    [InlineData(8, 5)]        // right and bottom
    [InlineData(-3, -3)]      // only the source's last pixel is left, at (0, 0)
    [InlineData(-3, 6)]       // left and bottom
    public void DrawRgb_PartlyOffTheCanvas_CopiesTheMatchingSourcePixels(int x, int y)
    {
        const int width = 4, height = 4;
        var canvas = NewCanvas();

        canvas.DrawRgb(x, y, width, height, Block(width, height, offset: 5), 5);

        AssertPixels(canvas, (px, py) =>
            Inside(px, py, x, y, width, height) ? BlockWord(width, px - x, py - y) : Word(Background));
    }

    [Theory]
    [InlineData(-4, 0)]
    [InlineData(0, -4)]
    [InlineData(W, 0)]
    [InlineData(0, H)]
    [InlineData(int.MinValue, int.MinValue)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void DrawRgb_FullyOffTheCanvas_DrawsNothing(int x, int y)
    {
        var canvas = NewCanvas();

        canvas.DrawRgb(x, y, 4, 4, Block(4, 4));

        AssertUntouched(canvas);
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(3, 0)]
    [InlineData(0, 0)]
    public void DrawRgb_EmptyBlock_DrawsNothing(int width, int height)
    {
        var canvas = NewCanvas();

        canvas.DrawRgb(1, 1, width, height, Array.Empty<byte>());

        AssertUntouched(canvas);
    }

    [Fact]
    public void DrawRgb_NullBuffer_ThrowsArgumentNull()
    {
        var canvas = NewCanvas();

        Assert.Equal("rgb", Assert.Throws<ArgumentNullException>(() => canvas.DrawRgb(0, 0, 1, 1, null!)).ParamName);
    }

    [Theory]
    [InlineData(2, 2, 0, 11)]               // one byte short
    [InlineData(2, 2, 1, 12)]               // fits only without the offset
    [InlineData(2, 2, 13, 12)]              // offset past the end
    [InlineData(-1, 2, 0, 12)]              // negative width
    [InlineData(2, -1, 0, 12)]              // negative height
    [InlineData(2, 2, -1, 12)]              // negative offset
    [InlineData(int.MaxValue, int.MaxValue, 0, 12)]   // size overflows int
    [InlineData(1, 1, int.MaxValue, 12)]    // offset + size overflows int
    public void DrawRgb_WhenTheBlockDoesNotFit_ThrowsArgumentException(int width, int height, int offset, int length)
    {
        var canvas = NewCanvas();

        Assert.Throws<ArgumentException>(() => canvas.DrawRgb(0, 0, width, height, new byte[length], offset));
        AssertUntouched(canvas);
    }

    [Fact]
    public void DrawRgb_BlockEndingExactlyAtTheBufferEnd_Fits()
    {
        var canvas = NewCanvas();

        canvas.DrawRgb(0, 0, 2, 2, Block(2, 2, offset: 3), 3);

        Assert.Equal(BlockWord(2, 1, 1), canvas.Pixels[1 * W + 1]);
    }

    // --- DrawRgb with scale

    [Fact]
    public void DrawRgb_Scale2_DrawsATwoByTwoBlockAsFourByFour()
    {
        var canvas = NewCanvas();
        int p00 = BlockWord(2, 0, 0), p10 = BlockWord(2, 1, 0), p01 = BlockWord(2, 0, 1), p11 = BlockWord(2, 1, 1);
        int bg = Word(Background);
        int[,] expected =
        {
            // rows 0..7 of a 10×8 canvas, block at (1, 2)
            { bg, bg, bg, bg, bg, bg, bg, bg, bg, bg },
            { bg, bg, bg, bg, bg, bg, bg, bg, bg, bg },
            { bg, p00, p00, p10, p10, bg, bg, bg, bg, bg },
            { bg, p00, p00, p10, p10, bg, bg, bg, bg, bg },
            { bg, p01, p01, p11, p11, bg, bg, bg, bg, bg },
            { bg, p01, p01, p11, p11, bg, bg, bg, bg, bg },
            { bg, bg, bg, bg, bg, bg, bg, bg, bg, bg },
            { bg, bg, bg, bg, bg, bg, bg, bg, bg, bg },
        };

        canvas.DrawRgb(1, 2, 2, 2, Block(2, 2), 0, 2);

        AssertPixels(canvas, (px, py) => expected[py, px]);
    }

    [Theory]
    [InlineData(-3, -1, 2)]       // left and top: source column 1 at canvas column 0, partial rows
    [InlineData(-1, -3, 3)]
    [InlineData(7, 5, 2)]         // right and bottom: the last source pixel half visible
    [InlineData(8, 6, 3)]
    [InlineData(-5, 4, 2)]        // left and bottom
    [InlineData(2, 1, 1)]         // scale 1 is the plain copy
    [InlineData(0, 0, 4)]         // larger than the canvas
    public void DrawRgb_Scaled_EachCanvasPixelShowsTheSourcePixelUnderIt(int x, int y, int scale)
    {
        const int width = 3, height = 2;
        var canvas = NewCanvas();

        canvas.DrawRgb(x, y, width, height, Block(width, height, offset: 2), 2, scale);

        AssertPixels(canvas, (px, py) =>
            Inside(px, py, x, y, (long)width * scale, (long)height * scale)
                ? BlockWord(width, (px - x) / scale, (py - y) / scale)
                : Word(Background));
    }

    [Theory]
    [InlineData(-6, 0)]
    [InlineData(0, -4)]
    [InlineData(W, 0)]
    [InlineData(0, H)]
    public void DrawRgb_ScaledFullyOffTheCanvas_DrawsNothing(int x, int y)
    {
        var canvas = NewCanvas();

        canvas.DrawRgb(x, y, 3, 2, Block(3, 2), 0, 2);

        AssertUntouched(canvas);
    }

    [Fact]
    public void DrawRgb_HugeScale_FillsTheCanvasWithTheSourcePixelUnderIt()
    {
        var canvas = NewCanvas();

        canvas.DrawRgb(-5, -5, 2, 2, Block(2, 2), 0, int.MaxValue);

        AssertPixels(canvas, (_, _) => BlockWord(2, 0, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void DrawRgb_WhenScaleIsNotPositive_Throws(int scale)
    {
        var canvas = NewCanvas();

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => canvas.DrawRgb(0, 0, 2, 2, Block(2, 2), 0, scale));

        Assert.Equal("scale", error.ParamName);
        AssertUntouched(canvas);
    }

    // --- Display.Open argument checks (thrown before any native call). Height is checked first: height < 0, or 0 while
    // width isn't, names "height"; then width < 0, or 0 while height isn't, names "width".

    [Theory]
    [InlineData(-1, 0, "height")]
    [InlineData(-1, -1, "height")]
    [InlineData(5, 0, "height")]
    [InlineData(640, -1, "height")]
    [InlineData(int.MinValue, int.MinValue, "height")]
    [InlineData(-1, 480, "width")]
    [InlineData(0, 5, "width")]
    [InlineData(int.MinValue, 1, "width")]
    public void DisplayOpen_WhenSizeIsInvalid_ThrowsBeforeTouchingTheDevice(int width, int height, string parameter) =>
        Assert.Equal(parameter, Assert.Throws<ArgumentOutOfRangeException>(() => Display.Open(width, height)).ParamName);

    [Fact]
    public void DisplayOpen_WhenOnlyHeightIsNegative_Throws() =>
        Assert.Equal("height", Assert.Throws<ArgumentOutOfRangeException>(() => Display.Open(0, -1)).ParamName);

    // --- NativeFramebuffer.Validate: the firmware's answer to Request, checked before anything is mapped

    // word indexes in the 35-word request/answer
    private const int ResponseCode = 1;
    private static readonly int[] TagStatusWords = { 4, 9, 14, 19, 23, 27, 32 };
    private static readonly int[] TagValueSizes = { 8, 8, 8, 4, 4, 8, 4 };

    // the Pi 4's real answer to Request(800, 480) (2026-12-13), with pixel order as given
    private static int[] FirmwareAnswer(int order = 1)
    {
        int[] answer = NativeFramebuffer.Request(800, 480);
        answer[ResponseCode] = unchecked((int)0x80000000);
        for (int i = 0; i < TagStatusWords.Length; i++)
            answer[TagStatusWords[i]] = unchecked((int)(0x80000000u | (uint)TagValueSizes[i]));
        answer[10] = 800;
        answer[11] = 480;
        answer[20] = 32;
        answer[24] = order;
        answer[28] = unchecked((int)0xfe94c000u);
        answer[29] = 1536000;
        answer[33] = 3200;
        return answer;
    }

    [Fact]
    public void FramebufferValidate_AcceptsTheFirmwaresAnswer()
    {
        int[] request = NativeFramebuffer.Request(800, 480);
        Assert.Equal(NativeFramebuffer.RequestWords, request.Length);
        Assert.Equal(35, NativeFramebuffer.RequestWords);
        Assert.Equal(8192, NativeFramebuffer.MaxSide);
        Assert.Equal((800, 480, 800, 480, 32, 1), (request[5], request[6], request[10], request[11], request[20], request[24]));

        var rgb = NativeFramebuffer.Validate(FirmwareAnswer(order: 1));
        var bgr = NativeFramebuffer.Validate(FirmwareAnswer(order: 0));

        Assert.Equal(800, rgb.Width);
        Assert.Equal(480, rgb.Height);
        Assert.Equal(3200, rgb.Pitch);
        Assert.Equal(0x3e94c000u, rgb.Bus);
        Assert.Equal(1536000u, rgb.Bytes);
        Assert.True(rgb.SwapRedBlue);
        Assert.False(bgr.SwapRedBlue);
        Assert.Equal((rgb.Width, rgb.Height, rgb.Pitch, rgb.Bus, rgb.Bytes), (bgr.Width, bgr.Height, bgr.Pitch, bgr.Bus, bgr.Bytes));
    }

    // Each case edits the firmware answer: "null", "length=N", or "index=value;..." (hex with 0x). Every case must be
    // refused with a DisplayException.
    [Theory]
    [InlineData("null")]
    [InlineData("length=0")]
    [InlineData("length=34")]
    [InlineData("length=36")]
    [InlineData("length=35")]                    // right length, nothing answered
    // a tag without its response bit
    [InlineData("4=8")]
    [InlineData("9=8")]
    [InlineData("14=8")]
    [InlineData("19=4")]
    [InlineData("23=4")]
    [InlineData("27=8")]
    [InlineData("32=4")]
    [InlineData("32=0")]
    // a tag that answered fewer bytes than its value
    [InlineData("4=0x80000007")]
    [InlineData("9=0x80000007")]
    [InlineData("14=0x80000007")]
    [InlineData("19=0x80000003")]
    [InlineData("23=0x80000003")]
    [InlineData("27=0x80000004")]
    [InlineData("32=0x80000000")]
    // depth
    [InlineData("20=16")]
    [InlineData("20=24")]
    [InlineData("20=0")]
    // width and height
    [InlineData("10=0")]
    [InlineData("10=-1")]
    [InlineData("10=8193")]
    [InlineData("11=0")]
    [InlineData("11=-800")]
    [InlineData("11=8193")]
    [InlineData("10=0x80000000")]
    // the reviewer's overflow: width × 4 wraps to 4 in int, so pitch 4 and bytes 20 would pass unchecked
    [InlineData("10=0x40000001;11=5;33=4;29=20")]
    // pitch
    [InlineData("33=0")]
    [InlineData("33=-3200")]
    [InlineData("33=3201")]
    [InlineData("33=3196")]                      // below width × 4
    [InlineData("33=3202")]                      // not a multiple of 4
    // pitch × height one byte more than the buffer
    [InlineData("29=1535999")]
    // pitch × height = 2^43 > 0xFFFFFFFF bytes (it wraps to 0 in int)
    [InlineData("10=8192;11=8192;33=0x40000000;29=0xFFFFFFFF")]
    // bytes too small for the width × 4 rows even at the minimum pitch
    [InlineData("29=0")]
    // a bus address of 0 once the VideoCore cache-alias bits are masked off
    [InlineData("28=0xC0000000")]
    [InlineData("28=0x40000000")]
    [InlineData("28=0")]
    // a buffer that would run past the first 1 GB (ARM RAM above it isn't the firmware's to hand out)
    [InlineData("28=0xFFFFF000")]
    public void FramebufferValidate_RejectsHostileAnswers(string edits)
    {
        int[]? answer;
        if (edits == "null")
            answer = null;
        else if (edits.StartsWith("length=", StringComparison.Ordinal))
            answer = new int[int.Parse(edits["length=".Length..], CultureInfo.InvariantCulture)];
        else
        {
            answer = FirmwareAnswer();
            foreach (string edit in edits.Split(';'))
            {
                string[] parts = edit.Split('=');
                string value = parts[1];
                answer[int.Parse(parts[0], CultureInfo.InvariantCulture)] = value.StartsWith("0x", StringComparison.Ordinal)
                    ? unchecked((int)uint.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                    : int.Parse(value, CultureInfo.InvariantCulture);
            }
        }

        Assert.Throws<DisplayException>(() => NativeFramebuffer.Validate(answer!));
    }
}
