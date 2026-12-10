using System;

namespace QClr.Usb.Video
{
    /// <summary>
    /// The VS_PROBE_CONTROL / VS_COMMIT_CONTROL block (UVC 1.5 section 4.3.1.1): 26 bytes for UVC 1.0, 34 for 1.1, 48 for
    /// 1.5. Only the fields up to dwMaxPayloadTransferSize are read or written; the rest stay zero.
    /// </summary>
    public struct UvcProbe
    {
        #region Methods

        /// <summary>The block's length for <paramref name="bcdUvc"/>.</summary>
        public static int Length(ushort bcdUvc) => bcdUvc >= 0x0150 ? 48 : bcdUvc >= 0x0110 ? 34 : 26;

        /// <summary>Clears <paramref name="block"/> and writes the fields; false if it's shorter than 26 bytes.</summary>
        public readonly bool Write(Span<byte> block)
        {
            if (block.Length < 26)
            {
                return false;
            }

            block.Clear();
            UsbDescriptorReader.WriteUInt16(block, 0, Hint);
            block[2] = FormatIndex;
            block[3] = FrameIndex;
            UsbDescriptorReader.WriteUInt32(block, 4, FrameInterval);
            UsbDescriptorReader.WriteUInt16(block, 8, KeyFrameRate);
            UsbDescriptorReader.WriteUInt16(block, 10, PFrameRate);
            UsbDescriptorReader.WriteUInt16(block, 12, CompQuality);
            UsbDescriptorReader.WriteUInt16(block, 14, CompWindowSize);
            UsbDescriptorReader.WriteUInt16(block, 16, Delay);
            UsbDescriptorReader.WriteUInt32(block, 18, MaxVideoFrameSize);
            UsbDescriptorReader.WriteUInt32(block, 22, MaxPayloadTransferSize);
            return true;
        }

        /// <summary>The fields of <paramref name="block"/>; those past its end read 0.</summary>
        public static UvcProbe Read(ReadOnlySpan<byte> block) => new UvcProbe
        {
            Hint = UsbDescriptorReader.ReadUInt16(block, 0),
            FormatIndex = block.Length > 2 ? block[2] : (byte)0,
            FrameIndex = block.Length > 3 ? block[3] : (byte)0,
            FrameInterval = UsbDescriptorReader.ReadUInt32(block, 4),
            KeyFrameRate = UsbDescriptorReader.ReadUInt16(block, 8),
            PFrameRate = UsbDescriptorReader.ReadUInt16(block, 10),
            CompQuality = UsbDescriptorReader.ReadUInt16(block, 12),
            CompWindowSize = UsbDescriptorReader.ReadUInt16(block, 14),
            Delay = UsbDescriptorReader.ReadUInt16(block, 16),
            MaxVideoFrameSize = UsbDescriptorReader.ReadUInt32(block, 18),
            MaxPayloadTransferSize = UsbDescriptorReader.ReadUInt32(block, 22),
        };

        #endregion

        #region Fields

        /// <summary>bmHint: bit 0 keeps dwFrameInterval fixed.</summary>
        public ushort Hint;

        public byte FormatIndex, FrameIndex;

        /// <summary>100 ns units.</summary>
        public uint FrameInterval;

        public ushort KeyFrameRate, PFrameRate, CompQuality, CompWindowSize, Delay;
        public uint MaxVideoFrameSize, MaxPayloadTransferSize;

        public const byte SetCur = 0x01;
        public const byte GetCur = 0x81;

        /// <summary>wValue of the probe and commit controls (the selector in the high byte).</summary>
        public const ushort ProbeControl = 0x0100;

        public const ushort CommitControl = 0x0200;

        #endregion
    }
}
