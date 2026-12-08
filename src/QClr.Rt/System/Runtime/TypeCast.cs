using System;
using System.Runtime.CompilerServices;
using Internal.Runtime.CompilerHelpers;

namespace System.Runtime
{
    /// <summary>
    /// The cast helpers ILCompiler roots by name. Tier 0 objects are only frozen strings and arrays, so a class cast is an
    /// exact type or a base-class match on the MethodTable chain (offset 8: the base type for classes), and anything
    /// needing interface or variance information fails fast.
    /// </summary>
    internal static unsafe class TypeCast
    {
        #region Methods

        public static object IsInstanceOfClass(void* targetType, object obj)
        {
            if (obj == null || obj.GetMethodTable() == targetType)
            {
                return obj;
            }

            return IsClassOrBase(obj.GetMethodTable(), targetType) ? obj : null;
        }

        public static object CheckCastClass(void* targetType, object obj)
        {
            if (obj != null && obj.GetMethodTable() != targetType && !IsClassOrBase(obj.GetMethodTable(), targetType))
            {
                QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonInvalidCast, "invalid cast");
            }

            return obj;
        }

        public static object CheckCastClassSpecial(void* targetType, object obj) => CheckCastClass(targetType, obj);

        public static object IsInstanceOfAny(void* targetType, object obj) =>
            obj == null || obj.GetMethodTable() == targetType ? obj : Unsupported(obj);

        public static object CheckCastAny(void* targetType, object obj) =>
            obj == null || obj.GetMethodTable() == targetType ? obj : Unsupported(obj);

        public static object IsInstanceOfInterface(void* targetType, object obj) => obj == null ? null : Unsupported(obj);

        public static object CheckCastInterface(void* targetType, object obj) => obj == null ? null : Unsupported(obj);

        public static bool IsInstanceOfException(void* targetType, object obj)
        {
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "exception filter");
            return false;
        }

        // Arrays of references: Tier 0 cannot create them, but their element access still compiles to these.
        public static void StelemRef(object[] array, nint index, object obj)
        {
            if ((nuint)index >= (uint)array.Length)
            {
                ThrowHelpers.ThrowIndexOutOfRangeException();
            }

            Unsafe.Add(ref Unsafe.As<byte, object>(ref Unsafe.As<RawArrayData>(array).Data), index) = obj;
        }

        public static ref object LdelemaRef(object[] array, nint index, void* elementType)
        {
            if ((nuint)index >= (uint)array.Length)
            {
                ThrowHelpers.ThrowIndexOutOfRangeException();
            }

            return ref Unsafe.Add(ref Unsafe.As<byte, object>(ref Unsafe.As<RawArrayData>(array).Data), index);
        }

        // The base-class chain, for a type that isn't an exact match. For an array or a string (types with a component
        // size: the top bit of the flags at offset 0) offset 8 is the element type, not the base, and the base types
        // (Array, Object) aren't known here, so such a cast fails fast rather than give a wrong answer.
        private static bool IsClassOrBase(void* type, void* target)
        {
            if (*(int*)type < 0)
            {
                QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "cast of an array or string to a base type");
            }

            for (void* t = type; t != null; t = *(void**)((byte*)t + 8))
            {
                if (t == target)
                {
                    return true;
                }
            }

            return false;
        }

        private static object Unsupported(object obj)
        {
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "cast needing type information Tier 0 lacks");
            return obj;
        }

        #endregion
    }

    /// <summary>Boxing helpers ILCompiler roots by name. Boxing allocates, so reaching them at run time fails fast.</summary>
    internal static unsafe class RuntimeExports
    {
        #region Methods

        public static object RhBox(void* type, ref byte data)
        {
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonAllocation, "boxing");
            return null;
        }

        public static ref byte RhUnbox2(void* type, object obj)
        {
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "unboxing");
            return ref Unsafe.NullRef<byte>();
        }

        public static void RhUnboxNullable(ref byte data, void* type, object obj) =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "unboxing");

        public static void RhUnboxTypeTest(void* type, void* boxType) =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "unboxing");

        #endregion
    }
}

namespace Internal.Runtime.CompilerHelpers
{
    /// <summary>
    /// How ILCompiler lowers <c>ldtoken</c>, which Roslyn emits for constant data (<c>stackalloc T[] { ... }</c> and
    /// <c>ReadOnlySpan&lt;T&gt;</c> initializers, through RuntimeHelpers.CreateSpan). Handles wrap the pointer;
    /// a Type object would need reflection, which Tier 0 doesn't have.
    /// </summary>
    internal static class LdTokenHelpers
    {
        #region Methods

        private static RuntimeTypeHandle GetRuntimeTypeHandle(IntPtr type) => new RuntimeTypeHandle(type);

        private static RuntimeMethodHandle GetRuntimeMethodHandle(IntPtr signature) => new RuntimeMethodHandle(signature);

        // Opaque: ILCompiler's handle signature, not a field's address. CreateSpan and InitializeArray are expanded at
        // compile time, so nothing reads it.
        private static RuntimeFieldHandle GetRuntimeFieldHandle(IntPtr signature) => new RuntimeFieldHandle(signature);

        private static Type GetRuntimeType(IntPtr type)
        {
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "typeof needs reflection");
            return null;
        }

        #endregion
    }

    /// <summary>
    /// The targets of the compiler's implicit checks (bounds, null, overflow, divide by zero) and of a few library
    /// checks. Tier 0 does not unwind: each stops the process with a reason (Runtime.Fail).
    /// </summary>
    internal static class ThrowHelpers
    {
        #region Methods

        public static void ThrowIndexOutOfRangeException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonIndexOutOfRange, "index out of range");

        public static void ThrowNullReferenceException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonNullReference, "null reference");

        public static void ThrowOverflowException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonOverflow, "arithmetic overflow");

        public static void ThrowDivideByZeroException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonDivideByZero, "divide by zero");

        public static void ThrowArgumentOutOfRangeException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonArgument, "argument out of range");

        public static void ThrowArgumentException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonArgument, "invalid argument");

        public static void ThrowArrayTypeMismatchException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonInvalidCast, "array type mismatch");

        public static void ThrowPlatformNotSupportedException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "platform not supported");

        public static void ThrowNotImplementedException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "not implemented");

        public static void ThrowNotSupportedException() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "not supported");

        // A method body ILCompiler removed (it proved the method unreachable) was reached after all.
        public static void ThrowFeatureBodyRemoved() =>
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "removed method body reached");

        #endregion
    }
}
