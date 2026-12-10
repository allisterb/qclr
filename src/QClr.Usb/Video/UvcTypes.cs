using System.Runtime.InteropServices;

namespace QClr.Usb.Video
{
    /// <summary>
    /// A UVC call's result: 0, an errno value (the named ones are the usual), or a UVC condition. <see
    /// cref="UvcErrorExtensions.Check"/> fails fast on anything but <see cref="Ok"/>.
    /// </summary>
    public enum UvcError
    {
        Ok = 0,

        /// <summary>A closed or stale handle (any copy was disposed).</summary>
        EBADF = 9,

        /// <summary>
        /// Open couldn't allocate DMA memory or URBs (control, or the transfer reservation). A doorbell channel failure returns ChannelCreate's
        /// or ConnectAttach's own errno (EAGAIN, for one).
        /// </summary>
        ENOMEM = 12,

        /// <summary>A stream is running, or another client holds the camera's interface (the Sensor Framework service, libcapture).</summary>
        EBUSY = 16,

        /// <summary>
        /// An invalid argument; from <see cref="UvcStream.Next"/>, storage smaller than one frame.
        /// </summary>
        EINVAL = 22,

        /// <summary>The stream's transfer buffers don't fit what <see cref="UvcCamera.Open"/> reserved.</summary>
        ENOSPC = 28,

        /// <summary>A stream didn't stop within 2 s; its resources are leaked rather than freed under a late callback.</summary>
        ETIMEDOUT = 260,

        /// <summary>No UVC streaming interface appeared in time.</summary>
        NoDevice = 0x2000,

        /// <summary>No uncompressed frame of that size, or a frame size the camera can't deliver.</summary>
        NoMode,

        /// <summary>No single-transaction alternate setting carries the camera's payload size: lower the rate or size.</summary>
        NoBandwidth,

        /// <summary>The stream stopped (storm guard, failed resubmits); dispose it and start again.</summary>
        StreamFailed,

        /// <summary><see cref="UvcStream.Next"/>'s timeout passed before a frame completed; the partial frame is kept.</summary>
        Timeout,
    }

    public enum UvcFormat
    {
        Yuy2,
        Mjpeg,
    }

    /// <summary>A frame size of a format, as the camera's descriptors list it.</summary>
    public struct UvcMode
    {
        public UvcFormat Format;
        public ushort Width, Height;
        public byte FormatIndex, FrameIndex, BitsPerPixel;

        /// <summary>100 ns units.</summary>
        public uint DefaultInterval;
    }

    /// <summary>An isochronous alternate setting of the streaming interface.</summary>
    public struct UvcAlternate
    {
        #region Properties

        public readonly int PacketSize => MaxPacketSize & 0x7FF;

        public readonly bool SingleTransaction => (MaxPacketSize & 0x1800) == 0;

        #endregion

        #region Fields

        public byte Setting, Endpoint, Interval;

        /// <summary>wMaxPacketSize: bits 10-0 the size, bits 12-11 the extra transactions per microframe.</summary>
        public ushort MaxPacketSize;

        #endregion
    }

    /// <summary>What <see cref="UvcStream.Next"/> returned.</summary>
    public struct UvcFrameInfo
    {
        /// <summary>The frame's bytes (FrameSize).</summary>
        public uint Length;

        /// <summary>The device clock's presentation time, as sent (it needs SCR mapping to compare with host time).</summary>
        public uint Pts;

        /// <summary>CLOCK_MONOTONIC when the URB with the frame's last data arrived.</summary>
        public long CompletedNs;

        /// <summary>Frames returned by this stream, this one included.</summary>
        public uint Sequence;

        /// <summary>
        /// Frames dropped (short, errored, overlong, or cut by a gap) since the previous one returned. Whole frames
        /// inside a gap aren't seen, so aren't counted: see <see cref="UvcStats.Overruns"/> and <see
        /// cref="UvcStats.BusLosses"/>.
        /// </summary>
        public uint DroppedBefore;
    }

    /// <summary>A stream's counters.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct UvcStats
    {
        public ulong Urbs, Packets, ErroredPackets, Overruns, StormStops, BusLosses, SubmitErrors, ReorderLosses;

        /// <summary>The most callbacks seen running at once (1: libusbdi serializes them).</summary>
        public uint MaxCallbackDepth;

        public uint InFlight;

        /// <summary>Frames dropped by the reassembler, and frames returned.</summary>
        public uint DroppedFrames, Frames;
    }

    /// <summary>A packet's entry in a URB's frame list (libusbdi's usbd_isoch_frame_request_t).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct UvcPacketStatus
    {
        public uint Length, Status;
    }
}
