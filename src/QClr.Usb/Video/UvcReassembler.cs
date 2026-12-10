using System;
using System.Runtime.InteropServices;
#if QCLR_TIER0
using QClr.Rt.Qnx;
#endif

namespace QClr.Usb.Video
{
    public enum UvcPushResult
    {
        None,

        /// <summary>The frame is complete (EOF with every byte, no error).</summary>
        Complete,

        /// <summary>
        /// The frame is complete, found by a FID toggle on a camera that never sets EOF: the packet wasn't consumed, and
        /// feeding it again starts the next frame.
        /// </summary>
        CompleteUnconsumed,
    }

    /// <summary>
    /// Rebuilds uncompressed frames from UVC payloads (spec 0022, "UvcReassembler"). A frame ends at EOF, or at a FID
    /// toggle for cameras that never set EOF; it's returned only if it has exactly FrameSize bytes and no error. After a
    /// start or a <see cref="Gap"/> the first FID seen is only learned, so a frame is never started mid-frame. A plain
    /// struct of fixed layout: a stream keeps it in the shim's state block.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct UvcReassembler
    {
        #region Constructors

        public UvcReassembler(uint frameSize)
        {
            FrameSize = frameSize;
            fill = 0;
            dropped = 0;
            completedNs = 0;
            pts = 0;
            state = Sync;
            lastFid = Unknown;
            fid = 0;
            bad = false;
        }

        #endregion

        #region Properties

        public uint FrameSize { readonly get; private set; }

        /// <summary>Bytes in the frame being filled.</summary>
        public readonly uint Fill => fill;

        /// <summary>Frames dropped so far: short, errored, overlong, or cut by a gap.</summary>
        public readonly uint Dropped => dropped;

        /// <summary>The completion time given with the frame's last data packet.</summary>
        public readonly long CompletedNs => completedNs;

        /// <summary>The last PTS seen in the frame's headers (0 if none had one).</summary>
        public readonly uint Pts => pts;

        public readonly bool Filling => state == FillingState;

        #endregion

        #region Methods

        /// <summary>
        /// Feeds one packet (header and data) into <paramref name="frame"/> (FrameSize bytes or more).
        /// <paramref name="errored"/>: the packet's transfer status wasn't 0, so its bytes aren't read.
        /// <paramref name="completedNs"/> is recorded when the packet carries data.
        /// </summary>
        public UvcPushResult Push(ReadOnlySpan<byte> packet, bool errored, Span<byte> frame, long completedNs)
        {
            // 1. screen: an errored packet's header can't be trusted; a short one carries nothing
            if (errored)
            {
                MarkBad();
                return UvcPushResult.None;
            }

            if (packet.Length < 2)
            {
                return UvcPushResult.None;
            }

            int headerLength = packet[0];
            if (headerLength < 2 || headerLength > packet.Length)
            {
                MarkBad();
                return UvcPushResult.None;
            }

            // 2. FID
            byte flags = packet[1];
            byte packetFid = (byte)(flags & FlagFid);
            if (state == Sync && lastFid == Unknown)
            {
                lastFid = (sbyte)packetFid;
                return UvcPushResult.None;
            }

            if (state != FillingState)
            {
                if (packetFid == lastFid)
                {
                    return UvcPushResult.None;
                }

                Start(packetFid);
            }
            else if (packetFid != fid)
            {
                if (fill == FrameSize && !bad)
                {
                    state = Done;
                    lastFid = (sbyte)fid;
                    return UvcPushResult.CompleteUnconsumed;
                }

                if (fill > 0 || bad)
                {
                    dropped++;
                }

                Start(packetFid);
            }

            // 3. the error bit
            if ((flags & FlagError) != 0)
            {
                bad = true;
            }

            if ((flags & FlagPts) != 0 && headerLength >= 6)
            {
                pts = (uint)(packet[2] | packet[3] << 8 | packet[4] << 16) | (uint)packet[5] << 24;
            }

            // 4. copy
            int length = packet.Length - headerLength;
            if (length > 0)
            {
                if ((ulong)fill + (uint)length > FrameSize || (ulong)fill + (uint)length > (uint)frame.Length)
                {
                    bad = true;
                }
                else if (!bad)
                {
                    Copy(packet.Slice(headerLength), frame.Slice((int)fill, length));
                    fill += (uint)length;
                    this.completedNs = completedNs;
                }
            }

            // 5. EOF
            if ((flags & FlagEof) != 0)
            {
                state = Done;
                lastFid = (sbyte)fid;
                if (fill == FrameSize && !bad)
                {
                    return UvcPushResult.Complete;
                }

                if (fill > 0 || bad)
                {
                    dropped++;
                }
            }

            return UvcPushResult.None;
        }

        /// <summary>Data was lost: drops any partial frame (counted if it had bytes or was bad) and forgets the FID.</summary>
        public void Gap()
        {
            if (state == FillingState && (fill > 0 || bad))
            {
                dropped++;
            }

            state = Sync;
            lastFid = Unknown;
            fill = 0;
            bad = false;
        }

        /// <summary>
        /// The frame memory changed: drops a frame being filled (counted if it had bytes or was bad) and skips the rest
        /// of it, keeping the FID, so the next toggle starts a frame. Between frames, nothing changes.
        /// </summary>
        public void Abandon()
        {
            if (state != FillingState)
            {
                return;
            }

            if (fill > 0 || bad)
            {
                dropped++;
            }

            state = Done;
            lastFid = (sbyte)fid;
            fill = 0;
            bad = false;
        }

        private void Start(byte packetFid)
        {
            state = FillingState;
            fid = packetFid;
            fill = 0;
            bad = false;
            pts = 0;
        }

        private void MarkBad()
        {
            if (state == FillingState)
            {
                bad = true;
            }
        }

        // memmove on Tier 0 (QClr.Rt's Span.CopyTo is a per-element loop), the BCL's memmove elsewhere
        private static void Copy(ReadOnlySpan<byte> source, Span<byte> destination)
        {
#if QCLR_TIER0
            // SAFETY: the only caller passes a destination slice of exactly the source's length (checked against
            // FrameSize and the frame first). Push is public, so the spans may overlap: memmove allows it.
            unsafe
            {
                fixed (byte* s = source, d = destination)
                {
                    Libc.MemMove(d, s, (nuint)source.Length);
                }
            }
#else
            source.CopyTo(destination);
#endif
        }

        #endregion

        #region Fields

        private const byte Sync = 0, FillingState = 1, Done = 2;
        private const sbyte Unknown = -1;
        private const byte FlagFid = 0x01, FlagEof = 0x02, FlagPts = 0x04, FlagError = 0x40;

        private uint fill;
        private uint dropped;
        private long completedNs;
        private uint pts;
        private byte state;
        private sbyte lastFid;
        private byte fid;
        private bool bad;

        #endregion
    }
}
