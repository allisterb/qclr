using System;

namespace QClr.Usb
{
    /// <summary>
    /// Walks the descriptors of a raw configuration descriptor in order. Stops at the end or at a malformed
    /// descriptor (bLength below 2 or past the end), so a bad device can't make a parser read out of bounds.
    /// </summary>
    public ref struct UsbDescriptorReader
    {
        #region Constructors

        public UsbDescriptorReader(ReadOnlySpan<byte> data)
        {
            this.data = data;
            offset = 0;
        }

        #endregion

        #region Methods

        /// <summary>The next descriptor (its bLength bytes); false at the end or at a malformed one.</summary>
        public bool Next(out ReadOnlySpan<byte> descriptor)
        {
            if (offset + 2 > data.Length)
            {
                descriptor = default;
                return false;
            }

            int length = data[offset];
            if (length < 2 || length > data.Length - offset)
            {
                offset = data.Length;
                descriptor = default;
                return false;
            }

            descriptor = data.Slice(offset, length);
            offset += length;
            return true;
        }

        /// <summary>A little-endian 16-bit field at <paramref name="at"/>; 0 if it doesn't fit.</summary>
        public static ushort ReadUInt16(ReadOnlySpan<byte> data, int at) =>
            at < 0 || at > data.Length - 2 ? (ushort)0 : (ushort)(data[at] | data[at + 1] << 8);

        /// <summary>A little-endian 32-bit field at <paramref name="at"/>; 0 if it doesn't fit.</summary>
        public static uint ReadUInt32(ReadOnlySpan<byte> data, int at) =>
            at < 0 || at > data.Length - 4
                ? 0u
                : (uint)(data[at] | data[at + 1] << 8 | data[at + 2] << 16) | (uint)data[at + 3] << 24;

        public static void WriteUInt16(Span<byte> data, int at, ushort value)
        {
            data[at] = (byte)value;
            data[at + 1] = (byte)(value >> 8);
        }

        public static void WriteUInt32(Span<byte> data, int at, uint value)
        {
            data[at] = (byte)value;
            data[at + 1] = (byte)(value >> 8);
            data[at + 2] = (byte)(value >> 16);
            data[at + 3] = (byte)(value >> 24);
        }

        #endregion

        #region Fields

        public const byte TypeInterface = 0x04;
        public const byte TypeEndpoint = 0x05;
        public const byte TypeClassInterface = 0x24;

        private readonly ReadOnlySpan<byte> data;
        private int offset;

        #endregion
    }
}
