using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// The types the C# compiler and ILCompiler require of a core library. Layouts are a contract with ILCompiler: each
// primitive is a struct with a single field of its own kind, Object's single field is the MethodTable pointer,
// String and Array put their length first. Written for QCLR; the contract follows dotnet/runtime's NativeAOT
// (MIT, ext/runtime/src/coreclr/nativeaot).
//
// SAFETY MODULE: the core types' layouts ILCompiler depends on (Object's MethodTable pointer, String's length and first
// char, arrays' length then data) and their raw accessors.
// Preconditions: objects come from ILCompiler (frozen strings and arrays, static bases), so their layouts are these.
// Tests: tools/qclr_tier0_test.py:string_literal, tools/qclr_tier0_test.py:preinit_array,
// tools/qclr_tier0_test.py:checks-nullstring,
// tools/qclr_tier0_test.py:hello-bounds
// Mitigations: String's indexer is bounds-checked; layouts are pinned by the names and order ILCompiler finds them by.
namespace System
{
    public class Object
    {
        #region Constructors

        public Object()
        {
        }

        ~Object()
        {
        }

        #endregion

        #region Methods

        public virtual bool Equals(object o) => (object)this == o;

        public virtual int GetHashCode() => 0;

        // SAFETY: returns the pointer ILCompiler (or start-up) stored in the object's first field; doesn't dereference it.
        internal unsafe void* GetMethodTable() => methodTable;

        // SAFETY: RawData's one field sits where every object's data starts, just past the MethodTable pointer.
        internal ref byte GetRawData() => ref Unsafe.As<RawData>(this).Data;

        #endregion

        #region Fields

        // SAFETY: the MethodTable pointer, the object's first field: written only by ILCompiler or start-up.
        private unsafe void* methodTable;

        #endregion

        #region Child types

        [StructLayout(LayoutKind.Sequential)]
        private class RawData
        {
            public byte Data;
        }

        #endregion
    }

    public abstract class ValueType
    {
    }

    public abstract class Enum : ValueType
    {
    }

    public struct Void
    {
    }

    public struct Boolean
    {
        private bool value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Char
    {
        private char value;

        public const char MaxValue = (char)0xFFFF;
        public const char MinValue = (char)0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SByte
    {
        private sbyte value;

        public const sbyte MaxValue = 0x7F;
        public const sbyte MinValue = unchecked((sbyte)0x80);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Byte
    {
        private byte value;

        public const byte MaxValue = 0xFF;
        public const byte MinValue = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Int16
    {
        private short value;

        public const short MaxValue = 0x7FFF;
        public const short MinValue = unchecked((short)0x8000);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UInt16
    {
        private ushort value;

        public const ushort MaxValue = 0xFFFF;
        public const ushort MinValue = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Int32
    {
        private int value;

        public const int MaxValue = 0x7FFFFFFF;
        public const int MinValue = unchecked((int)0x80000000);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UInt32
    {
        private uint value;

        public const uint MaxValue = 0xFFFFFFFF;
        public const uint MinValue = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Int64
    {
        private long value;

        public const long MaxValue = 0x7FFFFFFFFFFFFFFFL;
        public const long MinValue = unchecked((long)0x8000000000000000L);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UInt64
    {
        private ulong value;

        public const ulong MaxValue = 0xFFFFFFFFFFFFFFFFUL;
        public const ulong MinValue = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Single
    {
        private float value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Double
    {
        private double value;
    }

    // SAFETY: only stores and returns the pointer value; never dereferences it.
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct IntPtr
    {
        private void* value;

        public static readonly IntPtr Zero;

        public IntPtr(void* value) => this.value = value;

        public IntPtr(long value) => this.value = (void*)value;

        public void* ToPointer() => value;

        public static explicit operator IntPtr(void* value) => new IntPtr(value);

        public static explicit operator void*(IntPtr value) => value.value;

        public static explicit operator IntPtr(long value) => new IntPtr(value);

        public static explicit operator long(IntPtr value) => (long)value.value;
    }

    // SAFETY: only stores and returns the pointer value; never dereferences it.
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct UIntPtr
    {
        private void* value;

        public UIntPtr(void* value) => this.value = value;

        public void* ToPointer() => value;
    }

    /// <summary>
    /// String literals only: Tier 0 cannot allocate, so a string is either a literal (frozen in the image) or absent.
    /// </summary>
    // SAFETY: Unsafe.Add on _firstChar is preceded by an index check against _stringLength, which ILCompiler sets to the
    // literal's length; the span conversion covers exactly those characters.
    [StructLayout(LayoutKind.Sequential)]
    public sealed class String
    {
        #region Properties

        public int Length => _stringLength;

        public char this[int index]
        {
            get
            {
                if ((uint)index >= (uint)_stringLength)
                {
                    Internal.Runtime.CompilerHelpers.ThrowHelpers.ThrowIndexOutOfRangeException();
                }

                // SAFETY: 0 <= index < _stringLength, checked above.
                return Unsafe.Add(ref _firstChar, index);
            }
        }

        #endregion

        #region Methods

        public static implicit operator ReadOnlySpan<char>(string value) =>
            value == null ? default : new ReadOnlySpan<char>(ref value._firstChar, value._stringLength);

        #endregion

        #region Fields

        // Names are a contract with ILCompiler, whose pre-initializer finds them by name.
        private int _stringLength;
        private char _firstChar;

        #endregion
    }

    // SAFETY: Length reads the array's first field (numComponents), viewed as RawArrayData's Length at the same offset.
    public abstract class Array
    {
        #region Properties

        // SAFETY: RawArrayData's Length is the array's first field, numComponents.
        public int Length => (int)Unsafe.As<RawArrayData>(this).Length;

        #endregion

        #region Fields

        // The first field, as ILCompiler requires.
        private int numComponents;

        #endregion
    }

    // ILCompiler requires Array<T> of a core library, for arrays' generic interfaces.
    internal class Array<T> : Array
    {
    }

    [StructLayout(LayoutKind.Sequential)]
    internal class RawArrayData
    {
        public uint Length;
        public uint Padding;
        public byte Data;
    }

    public abstract class Attribute
    {
    }

    [Flags]
    public enum AttributeTargets
    {
        Assembly = 0x0001,
        Module = 0x0002,
        Class = 0x0004,
        Struct = 0x0008,
        Enum = 0x0010,
        Constructor = 0x0020,
        Method = 0x0040,
        Property = 0x0080,
        Field = 0x0100,
        Event = 0x0200,
        Interface = 0x0400,
        Parameter = 0x0800,
        Delegate = 0x1000,
        ReturnValue = 0x2000,
        GenericParameter = 0x4000,
        All = 0x7FFF,
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = true)]
    public sealed class AttributeUsageAttribute : Attribute
    {
        public AttributeUsageAttribute(AttributeTargets validOn)
        {
        }

        public bool AllowMultiple { get; set; }

        public bool Inherited { get; set; }
    }

    [AttributeUsage(AttributeTargets.Parameter)]
    public sealed class ParamArrayAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Enum)]
    public sealed class FlagsAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.All)]
    public sealed class ObsoleteAttribute : Attribute
    {
        public ObsoleteAttribute()
        {
        }

        public ObsoleteAttribute(string message)
        {
        }
    }

    /// <summary>Only for the compiler: Tier 0 has no delegates (creating one allocates).</summary>
    public abstract class Delegate
    {
    }

    public abstract class MulticastDelegate : Delegate
    {
    }

    /// <summary>
    /// Only for the compiler's <c>throw</c> typing. Tier 0 cannot throw: an exception object would need allocating, so
    /// <c>throw new X()</c> fails at link time. Use <see cref="QClr.Rt.Runtime.Fail(int, string)"/>.
    /// </summary>
    public class Exception
    {
    }

    public struct Nullable<T> where T : struct
    {
        #region Constructors

        public Nullable(T value)
        {
            this.value = value;
            hasValue = true;
        }

        #endregion

        #region Properties

        public readonly bool HasValue => hasValue;

        public readonly T Value
        {
            get
            {
                if (!hasValue)
                {
                    QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonInvalidOperation, "Nullable has no value");
                }

                return value;
            }
        }

        #endregion

        #region Methods

        public readonly T GetValueOrDefault() => value;

        public static implicit operator T?(T value) => new T?(value);

        public static explicit operator T(T? value) => value.Value;

        #endregion

        #region Fields

        // Names and order are a contract with ILCompiler.
        private readonly bool hasValue;
        internal T value;

        #endregion
    }

    public struct RuntimeTypeHandle
    {
        internal RuntimeTypeHandle(IntPtr value) => this.value = value;

        private IntPtr value;
    }

    public struct RuntimeMethodHandle
    {
        internal RuntimeMethodHandle(IntPtr value) => this.value = value;

        private IntPtr value;
    }

    public struct RuntimeFieldHandle
    {
        internal RuntimeFieldHandle(IntPtr value) => this.value = value;

        private IntPtr value;
    }

    public abstract class Type
    {
    }

    // The JIT asks for it as a built-in class; Tier 0 has no reflection, so it is never instantiated.
    internal sealed class RuntimeType : Type
    {
    }

    public interface IDisposable
    {
        void Dispose();
    }
}
