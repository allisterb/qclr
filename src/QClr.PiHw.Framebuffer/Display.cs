using System;
using System.Diagnostics;

namespace QClr.PiHw.Framebuffer
{
    /// <summary>
    /// The Raspberry Pi's HDMI display, drawn through the VideoCore firmware's framebuffer (task 0026): draw on
    /// <see cref="Canvas"/>, then <see cref="Post"/> it. One Display at a time, in one process; the whole screen is
    /// yours. Needs root, and can't share a boot with QNX Screen's drm-rpi5 (Open refuses while /dev/dri exists).
    /// </summary>
    public sealed class Display : IDisposable
    {
        #region Constructors

        private Display(NativeFramebuffer framebuffer)
        {
            this.framebuffer = framebuffer;
            Canvas = new Canvas(framebuffer.Width, framebuffer.Height, framebuffer.SwapRedBlue);
        }

        #endregion

        #region Properties

        public int Width => Canvas.Width;

        public int Height => Canvas.Height;

        /// <summary>The back buffer that Post shows.</summary>
        public Canvas Canvas { get; }

        /// <summary>How long the last Post took, in milliseconds.</summary>
        public double LastPostMs { get; private set; }

        /// <summary>true when the framebuffer is mapped write-combined (normal non-cacheable), false for device memory.</summary>
        public bool WriteCombined => framebuffer.WriteCombined;

        #endregion

        #region Methods

        /// <summary>
        /// Takes the display at width×height (0, 0: the size the firmware set up at boot). Throws DisplayException if
        /// the firmware refuses, InvalidOperationException if a Display is already open or drm-rpi5 owns the display.
        /// </summary>
        public static Display Open(int width = 0, int height = 0)
        {
            if (height < 0 || (height == 0 && width != 0))
                throw new ArgumentOutOfRangeException("height");
            if (width < 0 || (width == 0 && height != 0))
                throw new ArgumentOutOfRangeException("width");
            lock (gate)
            {
                if (open)
                    throw new InvalidOperationException("a Display is already open in this process");
                NativeFramebuffer framebuffer = NativeFramebuffer.Open(width, height);
                try
                {
                    var display = new Display(framebuffer);
                    open = true;
                    return display;
                }
                catch
                {
                    framebuffer.Dispose();
                    throw;
                }
            }
        }

        /// <summary>
        /// Copies the canvas to the screen; the copy isn't synchronised with the display's refresh, so a frame can tear.
        /// Safe against a Dispose on another thread (it then throws ObjectDisposedException).
        /// </summary>
        public void Post()
        {
            if (disposed)
                throw new ObjectDisposedException("Display");
            long start = Stopwatch.GetTimestamp();
            framebuffer.Copy(Canvas.Pixels);
            LastPostMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        }

        /// <summary>Unmaps the framebuffer; the screen keeps the last posted picture.</summary>
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                    return;
                disposed = true;
                framebuffer.Dispose();
                open = false;
            }
        }

        #endregion

        #region Fields

        private static readonly object gate = new object();
        private static bool open;

        private readonly NativeFramebuffer framebuffer;
        private bool disposed;

        #endregion
    }

    /// <summary>A native call behind <see cref="Display"/> failed: which one and its QNX errno (0 when it has none).</summary>
    public sealed class DisplayException : Exception
    {
        #region Constructors

        public DisplayException(string call, int errno, string message)
            : base(call + ": " + message + (errno != 0 ? " (errno " + errno + ")" : ""))
        {
            Call = call;
            Errno = errno;
        }

        #endregion

        #region Properties

        public string Call { get; }

        public int Errno { get; }

        #endregion
    }
}
