using System;
using QClr.Rt;

namespace QClr.Usb.Video
{
    /// <summary>
    /// A UVC camera's streaming interface (task 0022), attached through libusbdi with no QNX camera stack: list its
    /// modes, then <see cref="Start"/> an uncompressed stream. A shim handle; the default value is closed.
    /// </summary>
    public struct UvcCamera : IDisposable
    {
        #region Properties

        public readonly bool IsOpen => device.IsOpen;

        /// <summary>The underlying interface, for its info and class requests.</summary>
        public readonly UsbDevice Device => device;

        #endregion

        #region Methods

        /// <summary>
        /// Attaches to the <paramref name="index"/>-th UVC streaming interface, waiting up to <paramref name="timeoutMs"/>.
        /// NoDevice if none appears; EBUSY if another client (the Sensor Framework service, libcapture) holds it.
        /// <paramref name="eventPriority"/>: libusbdi's event thread, where the URB callbacks run (default
        /// <see cref="UsbDevice.DefaultEventPriority"/>, 15). Keep it above anything that can occupy every core: compute
        /// above it lasting more than one URB (8 ms) loses data at the bus (reported as a gap), and starves Open.
        /// Open is where the camera's memory is allocated, all of it, once: libusbdi's connection, and a reservation of
        /// <paramref name="transferBytes"/> of DMA memory (≤ 16 MiB) with <paramref name="buffers"/> URBs (4-64) that
        /// every later stream's transfer buffers are carved from. Start and Stop allocate nothing; Close frees it. A
        /// stream needs buffers × packets per URB (64 at high speed) × the alternate's packet size: the default 1 MiB
        /// carries 16 buffers of any single-transaction alternate. ENOMEM: the DMA pool or URBs couldn't be had; the
        /// doorbell channel's failure returns ChannelCreate's or ConnectAttach's errno (EAGAIN); either way nothing stays
        /// open.
        /// </summary>
        [Allocates]
        public static UvcError Open(int index, int timeoutMs, out UvcCamera camera, int eventPriority = UsbDevice.DefaultEventPriority,
            uint transferBytes = DefaultTransferBytes, int buffers = DefaultBuffers)
        {
            camera = default;
            var error = (UvcError)UsbDevice.OpenClass(VideoClass, SubclassStreaming, index, timeoutMs, out var d,
                eventPriority);
            if (error == UvcError.Ok)
            {
                error = (UvcError)UsbNative.Reserve(d.Handle, transferBytes, buffers, MaxPacketsPerUrb);
                if (error != UvcError.Ok)
                {
                    d.Close();
                    return error;
                }

                camera = new UvcCamera { device = d, buffers = buffers };
            }

            return error;
        }

        /// <summary>The YUY2 and MJPEG frame sizes: the first that fit into <paramref name="modes"/>, and how many in all.</summary>
        public readonly UvcError GetModes(Span<UvcMode> modes, out int count)
        {
            count = 0;
            var error = Descriptor(out var config, out int iface);
            if (error == UvcError.Ok)
            {
                count = UvcDescriptors.GetModes(config, iface, modes);
            }

            return error;
        }

        /// <summary>A mode's frame intervals (100 ns): discrete, or { min, max, step } with <paramref name="continuous"/>.</summary>
        public readonly UvcError GetIntervals(in UvcMode mode, Span<uint> intervals, out int count, out bool continuous)
        {
            count = 0;
            continuous = false;
            var error = Descriptor(out var config, out int iface);
            if (error == UvcError.Ok)
            {
                count = UvcDescriptors.GetIntervals(config, iface, mode, intervals, out continuous);
            }

            return error;
        }

        /// <summary>
        /// Starts streaming <paramref name="width"/> × <paramref name="height"/> at the interval nearest
        /// <paramref name="fps"/>: negotiates with probe and commit, picks the smallest single-transaction alternate
        /// setting that carries the camera's payload, and carves the stream's transfer buffers, all the URBs reserved at
        /// <see cref="Open"/>, from the reservation: it allocates nothing. Frames go into storage the caller passes to
        /// <see cref="UvcStream.Next"/>. NoMode: no such YUY2 frame (MJPEG isn't supported yet) or a size the camera
        /// can't deliver; NoBandwidth: no alternate carries it (on the C270, 320×240 @ 30), and nothing is committed;
        /// ENOSPC: the buffers don't fit the reservation (open with more transferBytes).
        /// </summary>
        [Allocates]
        public readonly UvcError Start(int width, int height, int fps, out UvcStream stream, UvcFormat format = UvcFormat.Yuy2)
        {
            stream = default;
            var error = Descriptor(out var config, out int iface);
            if (error != UvcError.Ok)
            {
                return error;
            }

            // EBUSY while a stream runs, before anything reaches the camera (a commit would change the running stream)
            error = (UvcError)device.SelectInterface(iface, 0);
            if (error != UvcError.Ok)
            {
                return error;
            }

            if (format != UvcFormat.Yuy2 || !UvcDescriptors.FindMode(config, iface, format, width, height, out var mode))
            {
                return UvcError.NoMode;
            }

            error = UvcDescriptors.FrameSize(mode, out uint frameSize);
            if (error != UvcError.Ok)
            {
                return error;
            }

            Span<byte> block = stackalloc byte[48];
            block = block.Slice(0, UvcProbe.Length(UvcDescriptors.Version(config)));
            var probe = new UvcProbe
            {
                Hint = 1,
                FormatIndex = mode.FormatIndex,
                FrameIndex = mode.FrameIndex,
                FrameInterval = UvcDescriptors.ChooseInterval(config, iface, mode, fps),
            };
            probe.Write(block);
            error = (UvcError)device.ClassRequestOut(UvcProbe.SetCur, UvcProbe.ProbeControl, (ushort)iface, block);
            if (error == UvcError.Ok)
            {
                error = (UvcError)device.ClassRequestIn(UvcProbe.GetCur, UvcProbe.ProbeControl, (ushort)iface, block);
            }

            if (error != UvcError.Ok)
            {
                return error;
            }

            var agreed = UvcProbe.Read(block);
            if (agreed.FormatIndex != mode.FormatIndex || agreed.FrameIndex != mode.FrameIndex ||
                agreed.MaxVideoFrameSize < frameSize)
            {
                return UvcError.NoMode;
            }

            // 0 would pick the smallest alternate blindly: no bandwidth figure, no stream (until a computed fallback)
            if (agreed.MaxPayloadTransferSize == 0 ||
                !UvcDescriptors.ChooseAlternate(config, iface, agreed.MaxPayloadTransferSize, out var alternate))
            {
                return UvcError.NoBandwidth;
            }

            device.GetInfo(out var info);
            UrbShape(info.Speed, alternate.Interval, out uint packetsPerUrb, out long urbNs);
            // a full-speed endpoint serviced every 2^14 ms or slower: no video stream, and above the shim's 10 s bound;
            // checked before the commit, so NoBandwidth leaves nothing committed
            if (urbNs > MaxUrbNs)
            {
                return UvcError.NoBandwidth;
            }

            error = (UvcError)device.ClassRequestOut(UvcProbe.SetCur, UvcProbe.CommitControl, (ushort)iface, block);
            if (error != UvcError.Ok)
            {
                return error;
            }

            int handle, chid;
            // SAFETY: pointers are taken only of locals; the state is written into the shim's per-stream block only
            // after checking the shim's reported size holds a UvcStreamState.
            unsafe
            {
                error = (UvcError)UsbNative.StreamStart(device.Handle, iface, alternate.Setting, alternate.Endpoint,
                    (uint)alternate.PacketSize, packetsPerUrb, buffers, urbNs, &handle, &chid);
                if (error != UvcError.Ok)
                {
                    return error;
                }

                void* block256;
                int size;
                error = (UvcError)UsbNative.StreamState(handle, &block256, &size);
                if (error == UvcError.Ok && sizeof(UvcStreamState) > size)
                {
                    error = UvcError.EINVAL;
                }

                if (error != UvcError.Ok)
                {
                    UsbNative.StreamStop(handle);
                    return error;
                }

                *(UvcStreamState*)block256 = new UvcStreamState(frameSize, (uint)alternate.PacketSize, packetsPerUrb,
                    urbNs, chid, alternate.Setting);
            }

            stream = new UvcStream(handle);
            return UvcError.Ok;
        }

        /// <summary>
        /// Stops any stream and detaches. EBADF if already closed (by any copy); ETIMEDOUT if the stream didn't stop, and
        /// the device is leaked.
        /// </summary>
        [Allocates]
        public UvcError Close() => (UvcError)device.Close();

        [Allocates]
        public void Dispose() => device.Close();

        /// <summary>
        /// Packets per URB, for about 8 ms per URB, and the URB's duration. An isochronous endpoint's service interval
        /// is 2^(bInterval - 1) microframes (125 µs) at high speed and above, 2^(bInterval - 1) frames (1 ms) at full
        /// speed (USB 2.0 9.6.6). <paramref name="speed"/>: libusbdi's, 0 full, 1 low, 2 high, 3 super.
        /// </summary>
        internal static void UrbShape(byte speed, byte interval, out uint packetsPerUrb, out long urbNs)
        {
            int exponent = interval < 1 ? 0 : interval > 16 ? 15 : interval - 1;
            long serviceNs = (speed >= HighSpeed ? 125000L : 1000000L) << exponent;
            long packets = 8000000L / serviceNs;
            packetsPerUrb = (uint)(packets < 1 ? 1 : packets);
            urbNs = packetsPerUrb * serviceNs;
        }

        private readonly UvcError Descriptor(out ReadOnlySpan<byte> config, out int iface)
        {
            iface = 0;
            var error = (UvcError)device.GetConfigDescriptor(out config);
            if (error == UvcError.Ok)
            {
                error = (UvcError)device.GetInfo(out var info);
                iface = info.Interface;
            }

            return error;
        }

        #endregion

        #region Fields

        private const int VideoClass = 0x0E;
        private const int SubclassStreaming = 0x02;
        private const byte HighSpeed = 2;

        /// <summary>Open's default reservation: 16 buffers × 64 packets × 1024 bytes.</summary>
        public const uint DefaultTransferBytes = 1u << 20;
        public const int DefaultBuffers = 16;

        /// <summary>The most packets <see cref="UrbShape"/> gives a URB (8 ms of 125 µs microframes).</summary>
        internal const uint MaxPacketsPerUrb = 64;

        /// <summary>The shim's bound on a URB's duration (MAX_URB_NS).</summary>
        private const long MaxUrbNs = 10000000000L;

        private UsbDevice device;
        private int buffers;

        #endregion
    }

    public static class UvcErrorExtensions
    {
        #region Methods

        /// <summary>
        /// Fails fast unless <paramref name="error"/> is Ok: Runtime.Fail with <see cref="FailReason"/> as the exit
        /// status on Tier 0 (a program's range, below 64), an exception elsewhere.
        /// </summary>
        public static void Check(this UvcError error)
        {
            if (error == UvcError.Ok)
            {
                return;
            }

#if QCLR_TIER0
            Runtime.Fail(FailReason, Message(error));
#else
            throw new InvalidOperationException(Message(error));
#endif
        }

        /// <summary>What <paramref name="error"/> means, as a literal.</summary>
        public static string Message(UvcError error) => error switch
        {
            UvcError.Ok => "ok",
            UvcError.EBADF => "UVC: the camera or stream is closed (a copy was disposed)",
            UvcError.EBUSY => "UVC: the camera is busy: a stream is already running, or another client holds it (the Sensor Framework service, libcapture)",
            UvcError.ENOMEM => "UVC: couldn't reserve the camera's transfer memory at open",
            UvcError.EINVAL => "UVC: invalid argument (or frame storage smaller than one frame)",
            UvcError.ENOSPC => "UVC: the stream's transfer buffers don't fit the reservation; open with more transferBytes",
            UvcError.ETIMEDOUT => "UVC: the stream didn't stop in time; its resources are leaked",
            UvcError.NoDevice => "UVC: no camera found (no UVC streaming interface)",
            UvcError.NoMode => "UVC: the camera has no uncompressed mode of that size",
            UvcError.NoBandwidth => "UVC: no single-transaction alternate setting carries this mode; lower the rate or size",
            UvcError.StreamFailed => "UVC: the stream failed (storm guard or failed transfers)",
            UvcError.Timeout => "UVC: no frame within the timeout",
            _ => "UVC: error (an errno value)",
        };

        #endregion

        #region Fields

        /// <summary>Tier 0's exit status for a failed <see cref="Check"/>.</summary>
        public const int FailReason = 50;

        #endregion
    }
}
