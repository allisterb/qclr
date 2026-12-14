using System;
using System.Numerics;

namespace QClr.TFLite
{
    /// <summary>TfLiteType: a tensor's element type.</summary>
    public enum TensorType
    {
        NoType = 0,
        Float32 = 1,
        Int32 = 2,
        UInt8 = 3,
        Int64 = 4,
        String = 5,
        Bool = 6,
        Int16 = 7,
        Complex64 = 8,
        Int8 = 9,
        Float16 = 10,
        Float64 = 11,
        Complex128 = 12,
        UInt64 = 13,
        Resource = 14,
        Variant = 15,
        UInt32 = 16,
        UInt16 = 17,
        Int4 = 18,
        BFloat16 = 19,
        Int2 = 20,
        UInt4 = 21,
    }

    /// <summary>A tensor's per-tensor quantization: real = Scale × (stored − ZeroPoint). Scale 0 means not quantized
    /// (per-channel parameters aren't in TFLite's C API).</summary>
    public readonly record struct Quantization(float Scale, int ZeroPoint)
    {
        /// <summary>The real value of a stored one.</summary>
        public float ToReal(int stored) => Scale * (stored - ZeroPoint);
    }

    /// <summary>A tensor's type, byte size and quantization, as read by <see cref="Native.Read"/>.</summary>
    internal readonly record struct TensorInfo(TensorType Type, long ByteSize, Quantization Quantization);

    /// <summary>Which C# element types a tensor type copies to and from.</summary>
    internal static class TensorTypes
    {
        #region Methods

        /// <summary>Whether T is the element type of type: float for Float32, byte for UInt8 (and Bool, and packed Int4, UInt4, Int2),
        /// Half for Float16, Complex for Complex128, and so on; String, Resource, Variant and Complex64 have none.</summary>
        internal static bool Matches<T>(TensorType type) where T : unmanaged => type switch
        {
            TensorType.Float32 => typeof(T) == typeof(float),
            TensorType.Float64 => typeof(T) == typeof(double),
            TensorType.Float16 => typeof(T) == typeof(Half),
            TensorType.BFloat16 => typeof(T) == typeof(ushort),
            TensorType.Int8 => typeof(T) == typeof(sbyte),
            TensorType.UInt8 => typeof(T) == typeof(byte),
            TensorType.Int4 or TensorType.UInt4 or TensorType.Int2 => typeof(T) == typeof(byte),
            TensorType.Int16 => typeof(T) == typeof(short),
            TensorType.UInt16 => typeof(T) == typeof(ushort),
            TensorType.Int32 => typeof(T) == typeof(int),
            TensorType.UInt32 => typeof(T) == typeof(uint),
            TensorType.Int64 => typeof(T) == typeof(long),
            TensorType.UInt64 => typeof(T) == typeof(ulong),
            TensorType.Bool => typeof(T) == typeof(bool) || typeof(T) == typeof(byte),
            TensorType.Complex128 => typeof(T) == typeof(Complex),
            _ => false,
        };

        #endregion
    }
}
