using System;

namespace QClr.Usb.Video
{
    /// <summary>
    /// The UVC class descriptors in a raw configuration descriptor: the version, the streaming interface's formats,
    /// frame sizes and intervals, and its isochronous alternate settings. Pure: no device, no allocation.
    /// </summary>
    public static class UvcDescriptors
    {
        #region Methods

        /// <summary>bcdUVC from the VideoControl header (0x0100 for UVC 1.0), or 0 if there's none.</summary>
        public static ushort Version(ReadOnlySpan<byte> config)
        {
            var reader = new UsbDescriptorReader(config);
            int subclass = -1;
            while (reader.Next(out var d))
            {
                if (d[1] == UsbDescriptorReader.TypeInterface && d.Length >= 9)
                {
                    subclass = d[5] == VideoClass ? d[6] : -1;
                }
                else if (subclass == SubclassControl && d[1] == UsbDescriptorReader.TypeClassInterface && d.Length >= 5 &&
                         d[2] == VcHeader)
                {
                    return UsbDescriptorReader.ReadUInt16(d, 3);
                }
            }

            return 0;
        }

        /// <summary>
        /// The YUY2 and MJPEG frame sizes of streaming interface <paramref name="iface"/>, in descriptor order: the
        /// first that fit go into <paramref name="modes"/>; the result is how many there are in all.
        /// </summary>
        public static int GetModes(ReadOnlySpan<byte> config, int iface, Span<UvcMode> modes)
        {
            var walk = new Walk(config, iface);
            int count = 0;
            while (walk.NextFrame(out var mode, out _))
            {
                if (count < modes.Length)
                {
                    modes[count] = mode;
                }

                count++;
            }

            return count;
        }

        /// <summary>The first frame of <paramref name="format"/> sized <paramref name="width"/> × <paramref name="height"/>.</summary>
        public static bool FindMode(ReadOnlySpan<byte> config, int iface, UvcFormat format, int width, int height,
            out UvcMode mode)
        {
            var walk = new Walk(config, iface);
            while (walk.NextFrame(out mode, out _))
            {
                if (mode.Format == format && mode.Width == width && mode.Height == height)
                {
                    return true;
                }
            }

            mode = default;
            return false;
        }

        /// <summary>
        /// The frame intervals (100 ns units) of <paramref name="mode"/>: discrete ones in order, or for a continuous
        /// range { min, max, step } with <paramref name="continuous"/> set. The first that fit go into
        /// <paramref name="intervals"/>; the result is how many there are (0 if the mode isn't found).
        /// </summary>
        public static int GetIntervals(ReadOnlySpan<byte> config, int iface, in UvcMode mode, Span<uint> intervals,
            out bool continuous)
        {
            continuous = false;
            if (!FindFrame(config, iface, mode, out var frame))
            {
                return 0;
            }

            int type = frame[25];
            continuous = type == 0;
            int count = continuous ? 3 : type;
            for (int i = 0; i < count && i < intervals.Length; i++)
            {
                intervals[i] = UsbDescriptorReader.ReadUInt32(frame, 26 + 4 * i);
            }

            return count;
        }

        /// <summary>
        /// The interval for <paramref name="fps"/> frames a second: discrete, the nearest to 1e7 / fps (the first on a
        /// tie); continuous, 1e7 / fps clamped to the range and rounded to its step. fps ≤ 0 gives the default; 0 if
        /// the mode isn't found.
        /// </summary>
        public static uint ChooseInterval(ReadOnlySpan<byte> config, int iface, in UvcMode mode, int fps)
        {
            if (!FindFrame(config, iface, mode, out var frame))
            {
                return 0;
            }

            if (fps <= 0)
            {
                return UsbDescriptorReader.ReadUInt32(frame, 21);
            }

            uint target = 10000000u / (uint)fps;
            int type = frame[25];
            if (type == 0)
            {
                // 64-bit, no loop: a broken descriptor (min > max, a huge step) can't wrap or spin
                ulong min = UsbDescriptorReader.ReadUInt32(frame, 26), max = UsbDescriptorReader.ReadUInt32(frame, 30);
                ulong step = UsbDescriptorReader.ReadUInt32(frame, 34);
                if (min > max)
                {
                    return (uint)min;
                }

                ulong t = target < min ? min : target > max ? max : target;
                if (step != 0)
                {
                    t = min + (t - min + step / 2) / step * step;
                    if (t > max)
                    {
                        t -= step;
                    }
                }

                return (uint)t;
            }

            uint best = 0, bestDiff = uint.MaxValue;
            for (int i = 0; i < type; i++)
            {
                uint v = UsbDescriptorReader.ReadUInt32(frame, 26 + 4 * i);
                uint diff = v > target ? v - target : target - v;
                if (diff < bestDiff)
                {
                    best = v;
                    bestDiff = diff;
                }
            }

            return best;
        }

        /// <summary>
        /// The smallest single-transaction isochronous IN alternate setting of <paramref name="iface"/> whose packet
        /// carries <paramref name="maxPayload"/> bytes. On the C270 (measured): 320×240 @ 15 needs 800 (alt 5), @ 30
        /// needs 1600 (none: <see cref="UvcError.NoBandwidth"/>), 640×480 @ 5 needs 944 (alt 6), 160×120 @ 5 needs 384
        /// (alt 2).
        /// </summary>
        public static bool ChooseAlternate(ReadOnlySpan<byte> config, int iface, uint maxPayload, out UvcAlternate alternate)
        {
            alternate = default;
            bool found = false;
            var reader = new UsbDescriptorReader(config);
            int currentIface = -1, currentAlt = 0;
            while (reader.Next(out var d))
            {
                if (d[1] == UsbDescriptorReader.TypeInterface && d.Length >= 9)
                {
                    currentIface = d[2];
                    currentAlt = d[3];
                }
                else if (d[1] == UsbDescriptorReader.TypeEndpoint && d.Length >= 7 && currentIface == iface && currentAlt > 0 &&
                         (d[3] & 3) == 1 && (d[2] & 0x80) != 0)
                {
                    var candidate = new UvcAlternate
                    {
                        Setting = (byte)currentAlt,
                        Endpoint = d[2],
                        MaxPacketSize = UsbDescriptorReader.ReadUInt16(d, 4),
                        Interval = d[6],
                    };
                    if (candidate.SingleTransaction && (uint)candidate.PacketSize >= maxPayload &&
                        (!found || candidate.PacketSize < alternate.PacketSize))
                    {
                        alternate = candidate;
                        found = true;
                    }
                }
            }

            return found;
        }

        /// <summary>
        /// An uncompressed frame's size, width × height × bits per pixel / 8, in 64-bit arithmetic:
        /// <see cref="UvcError.NoMode"/> for 0, a compressed format, or anything above 16 MiB.
        /// </summary>
        public static UvcError FrameSize(in UvcMode mode, out uint size)
        {
            ulong bytes = (ulong)mode.Width * mode.Height * mode.BitsPerPixel / 8;
            bool ok = mode.Format == UvcFormat.Yuy2 && bytes > 0 && bytes <= MaxFrameSize;
            size = ok ? (uint)bytes : 0;
            return ok ? UvcError.Ok : UvcError.NoMode;
        }

        private static bool FindFrame(ReadOnlySpan<byte> config, int iface, in UvcMode mode, out ReadOnlySpan<byte> frame)
        {
            var walk = new Walk(config, iface);
            while (walk.NextFrame(out var m, out frame))
            {
                if (m.FormatIndex == mode.FormatIndex && m.FrameIndex == mode.FrameIndex)
                {
                    return true;
                }
            }

            frame = default;
            return false;
        }

        #endregion

        #region Fields

        public const uint MaxFrameSize = 16u << 20;

        private const byte VideoClass = 0x0E;
        private const byte SubclassControl = 0x01;
        private const byte SubclassStreaming = 0x02;
        private const byte VcHeader = 0x01;
        private const byte VsFormatUncompressed = 0x04;
        private const byte VsFrameUncompressed = 0x05;
        private const byte VsFormatMjpeg = 0x06;
        private const byte VsFrameMjpeg = 0x07;

        #endregion

        #region Child types

        /// <summary>The frame descriptors of one streaming interface (alternate 0), each with its format.</summary>
        private ref struct Walk
        {
            public Walk(ReadOnlySpan<byte> config, int iface)
            {
                reader = new UsbDescriptorReader(config);
                this.iface = iface;
                inStreaming = false;
                formatIndex = 0;
                bitsPerPixel = 0;
                format = -1;
            }

            public bool NextFrame(out UvcMode mode, out ReadOnlySpan<byte> frame)
            {
                while (reader.Next(out var d))
                {
                    if (d[1] == UsbDescriptorReader.TypeInterface && d.Length >= 9)
                    {
                        inStreaming = d[2] == iface && d[3] == 0 && d[5] == VideoClass && d[6] == SubclassStreaming;
                        format = -1;
                        continue;
                    }

                    if (!inStreaming || d[1] != UsbDescriptorReader.TypeClassInterface || d.Length < 4)
                    {
                        continue;
                    }

                    byte subtype = d[2];
                    if (subtype == VsFormatUncompressed && d.Length >= 27)
                    {
                        // the GUID's first four bytes are the FourCC
                        bool yuy2 = d[5] == (byte)'Y' && d[6] == (byte)'U' && d[7] == (byte)'Y' && d[8] == (byte)'2';
                        format = yuy2 ? (int)UvcFormat.Yuy2 : -1;
                        formatIndex = d[3];
                        bitsPerPixel = d[21];
                    }
                    else if (subtype == VsFormatMjpeg && d.Length >= 11)
                    {
                        format = (int)UvcFormat.Mjpeg;
                        formatIndex = d[3];
                        bitsPerPixel = 0;
                    }
                    else if ((subtype == VsFrameUncompressed || subtype == VsFrameMjpeg) && format >= 0 && d.Length >= 26 &&
                             (subtype == VsFrameUncompressed) == (format == (int)UvcFormat.Yuy2))
                    {
                        // the intervals must fit: 3 for a continuous range, else bFrameIntervalType
                        int intervals = d[25] == 0 ? 3 : d[25];
                        if (d.Length < 26 + 4 * intervals)
                        {
                            continue;
                        }

                        mode = new UvcMode
                        {
                            Format = (UvcFormat)format,
                            FormatIndex = formatIndex,
                            FrameIndex = d[3],
                            Width = UsbDescriptorReader.ReadUInt16(d, 5),
                            Height = UsbDescriptorReader.ReadUInt16(d, 7),
                            BitsPerPixel = bitsPerPixel,
                            DefaultInterval = UsbDescriptorReader.ReadUInt32(d, 21),
                        };
                        frame = d;
                        return true;
                    }
                }

                mode = default;
                frame = default;
                return false;
            }

            private UsbDescriptorReader reader;
            private readonly int iface;
            private bool inStreaming;
            private byte formatIndex, bitsPerPixel;
            private int format;
        }

        #endregion
    }
}
