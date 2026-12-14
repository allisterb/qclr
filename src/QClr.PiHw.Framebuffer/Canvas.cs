using System;

namespace QClr.PiHw.Framebuffer
{
    /// <summary>
    /// A managed back buffer that <see cref="Display.Post"/> copies to the screen. Colours are 0xRRGGBB. Every draw is
    /// clipped to the canvas; nothing outside it is touched. Redraw what you need each frame: the canvas keeps its pixels
    /// between posts, the screen shows only what was posted.
    /// </summary>
    public sealed class Canvas
    {
        #region Constructors

        /// <param name="swapRedBlue">true when the device stores red in the low byte (the firmware's RGB order).</param>
        internal Canvas(int width, int height, bool swapRedBlue)
        {
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
                throw new ArgumentOutOfRangeException(width <= 0 || width > 8192 ? "width" : "height");
            Width = width;
            Height = height;
            this.swapRedBlue = swapRedBlue;
            Pixels = new int[width * height];
        }

        #endregion

        #region Properties

        public int Width { get; }

        public int Height { get; }

        /// <summary>The pixels in the device's order, row by row, Width a row.</summary>
        internal int[] Pixels { get; }

        #endregion

        #region Methods

        /// <summary>Width in pixels of count characters at scale (int.MaxValue if larger).</summary>
        public static int MeasureText(int count, int scale = 1) =>
            count <= 0 || scale <= 0 ? 0 : (int)Math.Min((long)count * Font8x8.Size * scale, int.MaxValue);

        public void Clear(uint rgb)
        {
            int pixel = Pack(rgb);
            for (int i = 0; i < Pixels.Length; i++)
                Pixels[i] = pixel;
        }

        public void FillRectangle(int x, int y, int width, int height, uint rgb) => Fill(x, y, width, height, Pack(rgb));

        /// <summary>A one-pixel outline of the rectangle.</summary>
        public void DrawRectangle(int x, int y, int width, int height, uint rgb)
        {
            if (width <= 0 || height <= 0)
                return;
            FillRectangle(x, y, width, 1, rgb);
            FillRectangle(x, y + height - 1, width, 1, rgb);
            FillRectangle(x, y, 1, height, rgb);
            FillRectangle(x + width - 1, y, 1, height, rgb);
        }

        /// <summary>Draws text with the 8×8 font, each pixel scale×scale; characters outside ASCII 32–126 show as '?'.</summary>
        public void DrawText(int x, int y, string text, uint rgb, int scale = 1)
        {
            if (text == null)
                return;
            DrawChars(x, y, text, null, text.Length, rgb, scale);
        }

        /// <summary>As DrawText(string), from the first count characters of text, with no allocation.</summary>
        public void DrawText(int x, int y, char[] text, int count, uint rgb, int scale = 1)
        {
            if (text == null)
                return;
            if (count < 0 || count > text.Length)
                throw new ArgumentOutOfRangeException("count");
            DrawChars(x, y, null, text, count, rgb, scale);
        }

        /// <summary>Draws value in decimal with no allocation; returns the number of characters drawn.</summary>
        public int DrawNumber(int x, int y, int value, uint rgb, int scale = 1)
        {
            // digits of |value| from the lowest, as a long so int.MinValue works
            long magnitude = value < 0 ? -(long)value : value;
            int digits = 1;
            for (long rest = magnitude / 10; rest > 0; rest /= 10)
                digits++;
            int count = digits + (value < 0 ? 1 : 0);
            long step = (long)Font8x8.Size * scale;
            if (value < 0)
                DrawChar(x, y, '-', rgb, scale);
            for (int i = count - 1; i >= count - digits; i--)
            {
                DrawChar(x + i * step, y, (char)('0' + (int)(magnitude % 10)), rgb, scale);
                magnitude /= 10;
            }
            return count;
        }

        /// <summary>
        /// Copies a width×height block of packed RGB24 (3 bytes a pixel, rows of width × 3, starting at offset) to (x, y),
        /// each source pixel drawn scale×scale.
        /// </summary>
        public void DrawRgb(int x, int y, int width, int height, byte[] rgb, int offset = 0, int scale = 1)
        {
            if (rgb == null)
                throw new ArgumentNullException("rgb");
            // width × height fits in a long (< 2^62), so this can't overflow
            if (width < 0 || height < 0 || offset < 0 || offset > rgb.Length || (long)width * height > (rgb.Length - offset) / 3)
                throw new ArgumentException("the block doesn't fit in rgb");
            if (scale <= 0)
                throw new ArgumentOutOfRangeException("scale");
            long right = (long)x + (long)width * scale, bottom = (long)y + (long)height * scale;
            int x0 = Math.Max(x, 0), y0 = Math.Max(y, 0);
            int x1 = (int)Math.Min(right, Width), y1 = (int)Math.Min(bottom, Height);
            for (int row = y0; row < y1; row++)
            {
                int sourceRow = offset + (int)(((long)row - y) / scale) * width * 3;
                int target = row * Width;
                for (int col = x0; col < x1; col++)
                {
                    int source = sourceRow + (int)(((long)col - x) / scale) * 3;
                    Pixels[target + col] = Pack(rgb[source], rgb[source + 1], rgb[source + 2]);
                }
            }
        }

        // one of text or chars; stops at the canvas's right edge, so positions stay small and never wrap
        private void DrawChars(int x, int y, string text, char[] chars, int count, uint rgb, int scale)
        {
            if (scale <= 0)
                return;
            long step = (long)Font8x8.Size * scale, at = x;
            for (int i = 0; i < count && at < Width; i++, at += step)
                DrawChar(at, y, text != null ? text[i] : chars[i], rgb, scale);
        }

        private void DrawChar(long x, long y, char c, uint rgb, int scale)
        {
            if (scale <= 0 || x >= Width || y >= Height || x + (long)Font8x8.Size * scale <= 0 || y + (long)Font8x8.Size * scale <= 0)
                return;
            int pixel = Pack(rgb);
            int code = c < Font8x8.First || c > Font8x8.Last ? '?' : c;
            int glyph = (code - Font8x8.First) * Font8x8.Size;
            for (int row = 0; row < Font8x8.Size; row++)
            {
                int bits = Font8x8.Glyphs[glyph + row];
                for (int col = 0; bits != 0; col++, bits >>= 1)
                {
                    if ((bits & 1) != 0)
                        Fill(x + (long)col * scale, y + (long)row * scale, scale, scale, pixel);
                }
            }
        }

        // fills the part of the rectangle on the canvas; positions and sizes are longs, so nothing wraps
        private void Fill(long x, long y, long width, long height, int pixel)
        {
            if (width <= 0 || height <= 0)
                return;
            int x0 = (int)Math.Max(x, 0), y0 = (int)Math.Max(y, 0);
            long right = x >= Width ? x : x + width, bottom = y >= Height ? y : y + height;
            if (x >= Width || y >= Height || right <= 0 || bottom <= 0)
                return;
            int x1 = (int)Math.Min(right, Width), y1 = (int)Math.Min(bottom, Height);
            for (int row = y0; row < y1; row++)
            {
                int start = row * Width;
                for (int col = x0; col < x1; col++)
                    Pixels[start + col] = pixel;
            }
        }

        private int Pack(uint rgb) => Pack((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

        // little-endian words: swapRedBlue puts red in the low byte (memory R, G, B, X), otherwise blue (B, G, R, X)
        private int Pack(byte r, byte g, byte b) => swapRedBlue
            ? unchecked((int)(0xFF000000u | ((uint)b << 16) | ((uint)g << 8) | r))
            : unchecked((int)(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b));

        #endregion

        #region Fields

        private readonly bool swapRedBlue;

        #endregion
    }
}
