using System;
using System.Runtime.InteropServices;

namespace QClr.Usb.Video
{
    /// <summary>
    /// Where <see cref="UvcPump"/> gets URB buffers: the shim on the target, a replay in tests. Results
    /// are 0 or errno-style codes as the shim's.
    /// </summary>
    internal interface IUvcBufferSource
    {
        /// <summary>
        /// The next buffer in sequence order, never blocking: 0; EAGAIN with <paramref name="retryNs"/> (0, or when a
        /// buffer waiting on an unknown predecessor may be taken); or a failure (StreamFailed, EBADF).
        /// </summary>
        int Take(out int index, out long completedNs, out bool afterGap, out long retryNs);

        /// <summary>A taken buffer: its bytes (packets at a stride of the packet size) and its packet list.</summary>
        int Buffer(int index, out ReadOnlySpan<byte> data, out ReadOnlySpan<UvcPacketStatus> packets);

        int Release(int index);

        /// <summary>Waits for the doorbell until CLOCK_MONOTONIC reaches <paramref name="deadlineNs"/>.</summary>
        void Wait(long deadlineNs);

        long Now();
    }

    /// <summary>A stream's state, in the shim's 256-byte state block, so copies of a <see cref="UvcStream"/> agree.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct UvcStreamState
    {
        #region Constructors

        public UvcStreamState(uint frameSize, uint packetSize, uint packetsPerUrb, long urbNs, int chid, int altSetting)
        {
            this = default;
            Reassembler = new UvcReassembler(frameSize);
            FrameSize = frameSize;
            PacketSize = packetSize;
            PacketsPerUrb = packetsPerUrb;
            UrbNs = urbNs;
            Chid = chid;
            AltSetting = altSetting;
            Taken = -1;
            Initialized = true;
        }

        #endregion

        #region Fields

        public UvcReassembler Reassembler;
        public long UrbNs;
        public long BufferCompletedNs;

        /// <summary>
        /// The storage the last call used, as an identity only (never dereferenced: nothing keeps the caller's memory
        /// between calls), and its length; 0 before the first call.
        /// </summary>
        public nuint StorageAddress;
        public int StorageLength;

        public uint FrameSize, PacketSize, PacketsPerUrb, Frames;
        public uint Sequence, DroppedAtReturn;
        public int Taken, Cursor, Dest, Chid, AltSetting;
        public bool ReturnedLast;
        public bool Initialized;

        #endregion
    }

    /// <summary>
    /// <see cref="UvcStream.Next"/>'s loop over a buffer source: takes buffers in order, feeds their packets to the
    /// reassembler into a ring of frames in the caller's <c>storage</c> (as many whole frames as fit, up to 4), keeps
    /// the cursor of a buffer a frame ended in, and keeps a partial frame across a timeout. Pure apart from the source.
    /// </summary>
    internal static class UvcPump
    {
        #region Methods

        /// <summary>
        /// The next frame into <paramref name="storage"/>: Ok with the ring slot in <paramref name="frameIndex"/>
        /// (bytes frameIndex × FrameSize on). EINVAL for storage smaller than a frame. Storage other than the last call's
        /// (another address or length) drops a partial frame, which lives in the old storage, and restarts the ring.
        /// Identity is the address, so the storage must not move between calls: on Tier 0 nothing moves (statics,
        /// the stack); on a GC runtime, pin it, or a compaction looks like a switch and costs a frame.
        /// </summary>
        public static UvcError Next<TSource>(ref UvcStreamState state, ref TSource source, Span<byte> storage,
            int timeoutMs, out int frameIndex, out UvcFrameInfo info) where TSource : struct, IUvcBufferSource
        {
            frameIndex = -1;
            info = default;
            if (timeoutMs < 0 || !state.Initialized || state.FrameSize == 0 || (uint)storage.Length < state.FrameSize)
            {
                return UvcError.EINVAL;
            }

            nuint address;
            // SAFETY: fixed only reads the storage's address, as an identity; nothing is read or written through it.
            unsafe
            {
                fixed (byte* p = storage)
                {
                    address = (nuint)p;
                }
            }

            if (address != state.StorageAddress || storage.Length != state.StorageLength)
            {
                if (state.StorageAddress != 0)
                {
                    state.Reassembler.Abandon();
                }

                uint fit = (uint)storage.Length / state.FrameSize;
                state.Frames = fit > MaxFrames ? MaxFrames : fit;
                state.StorageAddress = address;
                state.StorageLength = storage.Length;
                state.Dest = 0;
                state.ReturnedLast = false;
            }

            long deadline = source.Now() + timeoutMs * 1000000L;
            if (state.ReturnedLast)
            {
                // the frame returned last stays untouched until this call returns: fill the next one (with one frame
                // in the storage, that is the same one)
                state.Dest = (int)((uint)(state.Dest + 1) % state.Frames);
                state.ReturnedLast = false;
            }

            var frame = storage.Slice((int)(state.Dest * state.FrameSize), (int)state.FrameSize);
            int error;
            while (true)
            {
                if (state.Taken < 0)
                {
                    // always take before waiting: a stale handle fails here, before it can wait on a reused channel
                    error = source.Take(out int index, out long completedNs, out bool afterGap, out long retryNs);
                    if (error == EAGAIN)
                    {
                        long now = source.Now();
                        if (now >= deadline)
                        {
                            return UvcError.Timeout;
                        }

                        source.Wait(retryNs != 0 && retryNs < deadline ? retryNs : deadline);
                        continue;
                    }

                    if (error != 0)
                    {
                        return (UvcError)error;
                    }

                    if (afterGap)
                    {
                        state.Reassembler.Gap();
                    }

                    state.Taken = index;
                    state.Cursor = 0;
                    state.BufferCompletedNs = completedNs;
                }

                error = source.Buffer(state.Taken, out var data, out var packets);
                if (error != 0)
                {
                    return (UvcError)error;
                }

                int stride = (int)state.PacketSize;
                while (state.Cursor < packets.Length)
                {
                    var status = packets[state.Cursor];
                    bool errored = status.Status != 0;
                    int length = errored ? 0 : (int)Math.Min((long)status.Length, (long)stride);
                    int at = state.Cursor * stride;
                    if (length > data.Length - at)
                    {
                        length = Math.Max(0, data.Length - at);
                    }

                    var packet = length > 0 ? data.Slice(at, length) : default;
                    var result = state.Reassembler.Push(packet, errored, frame, state.BufferCompletedNs);
                    if (result != UvcPushResult.CompleteUnconsumed)
                    {
                        state.Cursor++;
                    }

                    if (result != UvcPushResult.None)
                    {
                        if (state.Cursor >= packets.Length)
                        {
                            ReleaseTaken(ref state, ref source);
                        }

                        frameIndex = state.Dest;
                        state.Sequence++;
                        info = new UvcFrameInfo
                        {
                            Length = state.FrameSize,
                            Pts = state.Reassembler.Pts,
                            CompletedNs = state.Reassembler.CompletedNs,
                            Sequence = state.Sequence,
                            DroppedBefore = state.Reassembler.Dropped - state.DroppedAtReturn,
                        };
                        state.DroppedAtReturn = state.Reassembler.Dropped;
                        state.ReturnedLast = true;
                        return UvcError.Ok;
                    }
                }

                ReleaseTaken(ref state, ref source);
            }
        }

        private static void ReleaseTaken<TSource>(ref UvcStreamState state, ref TSource source)
            where TSource : struct, IUvcBufferSource
        {
            source.Release(state.Taken);
            state.Taken = -1;
            state.Cursor = 0;
        }

        #endregion

        #region Fields

        internal const int EAGAIN = 11;

        /// <summary>The most frames a ring holds, however big the storage.</summary>
        internal const uint MaxFrames = 4;

        #endregion
    }
}
