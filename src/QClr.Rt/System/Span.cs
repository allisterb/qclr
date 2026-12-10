using System.Runtime.CompilerServices;
using Internal.Runtime.CompilerHelpers;

namespace System
{
    /// <summary>A bounds-checked view of contiguous memory: stack, static data, an arena or native memory.</summary>
    public readonly ref struct Span<T>
    {
        #region Constructors

        public unsafe Span(void* pointer, int length)
        {
            if (length < 0)
            {
                ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            reference = ref Unsafe.AsRef<T>(pointer);
            this.length = length;
        }

        // internal, as in the BCL: from safe code it would make an unbounded span over a stack slot (task 0022)
        internal Span(ref T reference, int length)
        {
            // A negative length would pass every unsigned bounds check.
            if (length < 0)
            {
                ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            this.reference = ref reference;
            this.length = length;
        }

        #endregion

        #region Properties

        public int Length => length;

        public bool IsEmpty => length == 0;

        public ref T this[int index]
        {
            [Intrinsic]
            get
            {
                if ((uint)index >= (uint)length)
                {
                    ThrowHelpers.ThrowIndexOutOfRangeException();
                }

                return ref Unsafe.Add(ref reference, index);
            }
        }

        public static Span<T> Empty => default;

        #endregion

        #region Methods

        public Span<T> Slice(int start)
        {
            if ((uint)start > (uint)length)
            {
                ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            return new Span<T>(ref Unsafe.Add(ref reference, start), length - start);
        }

        public Span<T> Slice(int start, int count)
        {
            if ((ulong)(uint)start + (uint)count > (uint)length)
            {
                ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            return new Span<T>(ref Unsafe.Add(ref reference, start), count);
        }

        public void Clear()
        {
            for (int i = 0; i < length; i++)
            {
                Unsafe.Add(ref reference, i) = default;
            }
        }

        public void Fill(T value)
        {
            for (int i = 0; i < length; i++)
            {
                Unsafe.Add(ref reference, i) = value;
            }
        }

        public void CopyTo(Span<T> destination) => ((ReadOnlySpan<T>)this).CopyTo(destination);

        public ref T GetPinnableReference() => ref length != 0 ? ref reference : ref Unsafe.NullRef<T>();

        public Enumerator GetEnumerator() => new Enumerator(this);

        public static implicit operator ReadOnlySpan<T>(Span<T> span) => new ReadOnlySpan<T>(ref span.reference, span.length);

        // No covariance check (upstream fails a Span<object> over a string[]): Tier 0's only reference arrays are
        // pre-initialized, so writing a wrong type through one is the program's own error.
        public static implicit operator Span<T>(T[] array) =>
            array == null ? default : new Span<T>(ref Unsafe.As<byte, T>(ref Unsafe.As<RawArrayData>(array).Data), array.Length);

        #endregion

        #region Fields

        internal readonly ref T reference;
        private readonly int length;

        #endregion

        #region Child types

        public ref struct Enumerator
        {
            internal Enumerator(Span<T> span)
            {
                this.span = span;
                index = -1;
            }

            public bool MoveNext() => ++index < span.Length;

            public ref T Current => ref span[index];

            private readonly Span<T> span;
            private int index;
        }

        #endregion
    }

    /// <summary>A bounds-checked read-only view of contiguous memory.</summary>
    public readonly ref struct ReadOnlySpan<T>
    {
        #region Constructors

        public unsafe ReadOnlySpan(void* pointer, int length)
        {
            if (length < 0)
            {
                ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            reference = ref Unsafe.AsRef<T>(pointer);
            this.length = length;
        }

        // internal, as in the BCL (see Span's)
        internal ReadOnlySpan(ref T reference, int length)
        {
            // A negative length would pass every unsigned bounds check.
            if (length < 0)
            {
                ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            this.reference = ref reference;
            this.length = length;
        }

        #endregion

        #region Properties

        public int Length => length;

        public bool IsEmpty => length == 0;

        public ref readonly T this[int index]
        {
            [Intrinsic]
            get
            {
                if ((uint)index >= (uint)length)
                {
                    ThrowHelpers.ThrowIndexOutOfRangeException();
                }

                return ref Unsafe.Add(ref reference, index);
            }
        }

        public static ReadOnlySpan<T> Empty => default;

        #endregion

        #region Methods

        public ReadOnlySpan<T> Slice(int start)
        {
            if ((uint)start > (uint)length)
            {
                ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            return new ReadOnlySpan<T>(ref Unsafe.Add(ref reference, start), length - start);
        }

        public ReadOnlySpan<T> Slice(int start, int count)
        {
            if ((ulong)(uint)start + (uint)count > (uint)length)
            {
                ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            return new ReadOnlySpan<T>(ref Unsafe.Add(ref reference, start), count);
        }

        /// <summary>Copies into <paramref name="destination"/>; the two may overlap.</summary>
        public void CopyTo(Span<T> destination)
        {
            if ((uint)length > (uint)destination.Length)
            {
                ThrowHelpers.ThrowArgumentException();
            }

            // A destination above the source copies from the end, so an overlap doesn't overwrite what is still to copy.
            if (Unsafe.ByteOffset(ref reference, ref destination.reference) > 0)
            {
                for (int i = length - 1; i >= 0; i--)
                {
                    Unsafe.Add(ref destination.reference, i) = Unsafe.Add(ref reference, i);
                }
            }
            else
            {
                for (int i = 0; i < length; i++)
                {
                    Unsafe.Add(ref destination.reference, i) = Unsafe.Add(ref reference, i);
                }
            }
        }

        public ref readonly T GetPinnableReference() => ref length != 0 ? ref reference : ref Unsafe.NullRef<T>();

        public Enumerator GetEnumerator() => new Enumerator(this);

        // Also what lets Roslyn turn `ReadOnlySpan<T> x = new T[] { constants }` into a span over the image's data,
        // with no array allocated.
        public static implicit operator ReadOnlySpan<T>(T[] array) =>
            array == null ? default : new ReadOnlySpan<T>(ref Unsafe.As<byte, T>(ref Unsafe.As<RawArrayData>(array).Data), array.Length);

        #endregion

        #region Fields

        internal readonly ref T reference;
        private readonly int length;

        #endregion

        #region Child types

        public ref struct Enumerator
        {
            internal Enumerator(ReadOnlySpan<T> span)
            {
                this.span = span;
                index = -1;
            }

            public bool MoveNext() => ++index < span.Length;

            public ref readonly T Current => ref span[index];

            private readonly ReadOnlySpan<T> span;
            private int index;
        }

        #endregion
    }

    /// <summary>Block moves and fills: ILCompiler roots these for its memcpy, memset and zeroing helpers.</summary>
    internal static class SpanHelpers
    {
        public static unsafe void Memmove(ref byte destination, ref byte source, nuint length)
        {
            fixed (byte* d = &destination, s = &source)
            {
                QClr.Rt.Native.Memmove(d, s, length);
            }
        }

        public static unsafe void Fill(ref byte destination, byte value, nuint length)
        {
            fixed (byte* d = &destination)
            {
                QClr.Rt.Native.Memset(d, value, length);
            }
        }

        public static unsafe void ClearWithoutReferences(ref byte destination, nuint length)
        {
            fixed (byte* d = &destination)
            {
                QClr.Rt.Native.Memset(d, 0, length);
            }
        }
    }

    public static class Buffer
    {
        // A block of object references: with no GC, an ordinary move.
        internal static void BulkMoveWithWriteBarrier(ref byte destination, ref byte source, nuint byteCount) =>
            SpanHelpers.Memmove(ref destination, ref source, byteCount);
    }

    /// <summary>The checked conversions and 64-bit helpers ILCompiler binds by name.</summary>
    public static class Math
    {
        public static int Abs(int value) => value < 0 ? checked(-value) : value;

        public static long Abs(long value) => value < 0 ? checked(-value) : value;

        public static int Max(int a, int b) => a > b ? a : b;

        public static int Min(int a, int b) => a < b ? a : b;

        public static long Max(long a, long b) => a > b ? a : b;

        public static long Min(long a, long b) => a < b ? a : b;

        public static double Max(double a, double b) => a > b ? a : b;

        public static double Min(double a, double b) => a < b ? a : b;

        internal static int ConvertToInt32Checked(double value)
        {
            if (!(value > -2147483649.0 && value < 2147483648.0))
            {
                ThrowHelpers.ThrowOverflowException();
            }

            return (int)value;
        }

        internal static uint ConvertToUInt32Checked(double value)
        {
            if (!(value > -1.0 && value < 4294967296.0))
            {
                ThrowHelpers.ThrowOverflowException();
            }

            return (uint)value;
        }

        internal static long ConvertToInt64Checked(double value)
        {
            if (!(value >= -9223372036854775808.0 && value < 9223372036854775808.0))
            {
                ThrowHelpers.ThrowOverflowException();
            }

            return (long)value;
        }

        internal static ulong ConvertToUInt64Checked(double value)
        {
            if (!(value > -1.0 && value < 18446744073709551616.0))
            {
                ThrowHelpers.ThrowOverflowException();
            }

            return (ulong)value;
        }

        internal static long MultiplyChecked(long left, long right)
        {
            long result = left * right;
            if (left != 0 && (result / left != right || (left == -1 && right == long.MinValue)))
            {
                ThrowHelpers.ThrowOverflowException();
            }

            return result;
        }

        internal static ulong MultiplyChecked(ulong left, ulong right)
        {
            ulong result = left * right;
            if (left != 0 && result / left != right)
            {
                ThrowHelpers.ThrowOverflowException();
            }

            return result;
        }
    }
}
