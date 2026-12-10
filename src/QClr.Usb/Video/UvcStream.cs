using QClr.Rt;
using System;
#if QCLR_TIER0
using QClr.Rt.Qnx;
#endif

namespace QClr.Usb.Video
{
    /// <summary>
    /// A running uncompressed stream (task 0022): a shim handle. All its state, the reassembly included, lives in the
    /// shim's per-stream block, so copies agree, and a copy used after <see cref="Dispose"/> gets EBADF. Single-threaded,
    /// as Tier 0 is.
    /// </summary>
    // SAFETY: the state pointer comes from the shim for a live handle (stale is EBADF) and is used within the call, never
    // stored; UvcCamera.Start checked the block's size. Buffer spans take both lengths from the shim, and UvcPump reads
    // them only between Take and Release. Frames handed out are slices of the caller's storage, not native memory.
    public unsafe struct UvcStream : IDisposable
    {
        #region Constructors

        internal UvcStream(int handle) => this.handle = handle;

        #endregion

        #region Properties

        /// <summary>Bytes in a frame: width × height × bits per pixel / 8. 0 once closed.</summary>
        public readonly uint FrameSize => State(out var s) == UvcError.Ok ? s->FrameSize : 0;

        public readonly int AltSetting => State(out var s) == UvcError.Ok ? s->AltSetting : 0;

        public readonly uint PacketSize => State(out var s) == UvcError.Ok ? s->PacketSize : 0;

        public readonly bool IsOpen => State(out _) == UvcError.Ok;

        #endregion

        #region Methods

        /// <summary>
        /// The next complete frame, waiting up to <paramref name="timeoutMs"/> (0 polls), reassembled into
        /// <paramref name="storage"/>: the caller's memory, typically a static fixed-size buffer, holding a ring of as
        /// many whole frames as fit (up to 4; EINVAL if not one). <paramref name="frame"/> is FrameSize bytes of it, so
        /// the compiler keeps it from outliving the storage; empty unless Ok. With two or more frames of storage, the
        /// frame stays untouched until the call after next. Pass the same storage every call: other storage drops a
        /// partial frame and restarts the ring at its first frame, so "untouched until the call after next" holds only
        /// within one storage (memory that moves, an unpinned array under a GC, counts as other). Nothing
        /// keeps the storage between calls. Timeout keeps the partial
        /// frame: the next call resumes it. StreamFailed is final.
        /// </summary>
        public readonly UvcError Next(int timeoutMs, Span<byte> storage, out ReadOnlySpan<byte> frame, out UvcFrameInfo info)
        {
            frame = default;
            info = default;
            var error = State(out var s);
            if (error != UvcError.Ok)
            {
                return error;
            }

            var source = new NativeSource(handle, s->Chid);
            error = UvcPump.Next(ref *s, ref source, storage, timeoutMs, out int index, out info);
            if (error == UvcError.Ok)
            {
                frame = storage.Slice((int)(index * s->FrameSize), (int)s->FrameSize);
            }

            return error;
        }

        /// <summary>Storage bytes for <paramref name="frames"/> frames of <paramref name="width"/> × <paramref name="height"/> YUY2.</summary>
        /// <remarks>Overflow is checked: it fails fast on Tier 0 and throws OverflowException elsewhere.</remarks>
        public static int StorageSize(int width, int height, int frames = 2) => checked(width * height * 2 * frames);

        public readonly UvcError GetStats(out UvcStats stats)
        {
            stats = default;
            UsbNative.Stats native = default;
            var error = State(out var s);
            if (error == UvcError.Ok)
            {
                error = (UvcError)UsbNative.StreamStats(handle, &native);
            }

            if (error == UvcError.Ok)
            {
                stats = new UvcStats
                {
                    Urbs = native.Urbs, Packets = native.Packets, ErroredPackets = native.ErroredPackets,
                    Overruns = native.Overruns, StormStops = native.StormStops, BusLosses = native.BusLosses,
                    SubmitErrors = native.SubmitErrors, ReorderLosses = native.ReorderLosses, MaxCallbackDepth = native.MaxDepth,
                    InFlight = native.InFlight, DroppedFrames = s->Reassembler.Dropped, Frames = s->Sequence,
                };
            }

            return error;
        }

        /// <summary>
        /// Stops the stream: aborts the URBs, waits for them, and returns the transfer buffers to the camera's
        /// reservation (nothing is freed until the camera closes). EBADF if already stopped (by any copy); ETIMEDOUT if
        /// the URBs didn't finish in 2 s (the stream and camera are leaked, never reused).
        /// </summary>
        [Allocates]
        public UvcError Stop()
        {
            var error = handle > 0 ? (UvcError)UsbNative.StreamStop(handle) : UvcError.EBADF;
            handle = 0;
            return error;
        }

        [Allocates]
        public void Dispose() => Stop();

        private readonly UvcError State(out UvcStreamState* state)
        {
            void* block = null;
            int size;
            var error = handle > 0 ? (UvcError)UsbNative.StreamState(handle, &block, &size) : UvcError.EBADF;
            state = error == UvcError.Ok ? (UvcStreamState*)block : null;
            return error;
        }

        #endregion

        #region Fields

        private int handle;

        #endregion

        #region Child types

        /// <summary>The shim as <see cref="UvcPump"/>'s buffer source.</summary>
        private readonly struct NativeSource : IUvcBufferSource
        {
            #region Constructors

            public NativeSource(int handle, int chid)
            {
                this.handle = handle;
                this.chid = chid;
            }

            #endregion

            #region Methods

            public int Take(out int index, out long completedNs, out bool afterGap, out long retryNs)
            {
                int i, gap;
                ulong sequence;
                long completed, retry;
                int error = UsbNative.StreamTake(handle, &i, &sequence, &completed, &gap, &retry);
                index = i;
                completedNs = completed;
                afterGap = gap != 0;
                retryNs = retry;
                return error;
            }

            public int Buffer(int index, out ReadOnlySpan<byte> data, out ReadOnlySpan<UvcPacketStatus> packets)
            {
                // both lengths from the shim, which allocated the buffer, not from the C#-written state block
                byte* bytes;
                void* list;
                uint length, count;
                int error = UsbNative.StreamBuffer(handle, index, &bytes, &length, &list, &count);
                data = error == 0 ? new ReadOnlySpan<byte>(bytes, (int)length) : default;
                packets = error == 0 ? new ReadOnlySpan<UvcPacketStatus>(list, (int)count) : default;
                return error;
            }

            public int Release(int index) => UsbNative.StreamRelease(handle, index);

            public void Wait(long deadlineNs)
            {
#if QCLR_TIER0
                Pulses.ReceiveUntil(chid, DoorbellCode, deadlineNs, out _);
#endif
            }

            public long Now()
            {
#if QCLR_TIER0
                return Clock.MonotonicNanoseconds;
#else
                return (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (1e9 / System.Diagnostics.Stopwatch.Frequency));
#endif
            }

            #endregion

            #region Fields

            private const int DoorbellCode = 1;
            private readonly int handle;
            private readonly int chid;

            #endregion
        }

        #endregion
    }
}
