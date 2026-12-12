// SAFETY MODULE: casts and reference-array element access that ILCompiler lowers to helpers, over NativeAOT's
// MethodTable layout (flags at 0, negative for types with a component size; related type at 8: the base type of a
// class, the element type of an array).
// Preconditions: objects are ILCompiler's (frozen strings and arrays, static bases), so every MethodTable pointer is
// valid; indexes are checked against the length; stores are checked against the element type.
// Tests: tools/qclr_tier0_test.py:checks-array, tools/qclr_tier0_test.py:constrained_call
// (StelemRef and LdelemaRef have no test: Tier 0 can't create a non-empty array of references, since ILCompiler
// pre-initializes only empty ones and QCLR2002 reports the rest, so they never reach an element today)
// Mitigations: what can't be verified fails fast (ReasonUnsupported, ReasonInvalidCast) instead of guessing; the
// element-type checks are defence in depth for when reference arrays become possible.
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
    // SAFETY: MethodTable reads stay within NativeAOT's fixed header (offsets 0 and 8) of types ILCompiler emitted, and
    // the base-type walk ends at Object's null base; element access is index-checked (see each helper).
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

        // Arrays of references: Tier 0 cannot create them (only empty ones are pre-initialized), but their element access
        // still compiles to these. Arrays are covariant (a string[] can be seen as object[]), so a store must check the
        // object's type against the array's element type (offset 8 of an array's MethodTable), or safe code could put
        // an array where a string belongs: unreachable today, checked anyway (task 0025).
        // SAFETY: the index is checked against the array's length before the element's address is formed, and the
        // stored object's type is checked against the element type (CheckElementType).
        public static void StelemRef(object[] array, nint index, object obj)
        {
            if ((nuint)index >= (uint)array.Length)
            {
                ThrowHelpers.ThrowIndexOutOfRangeException();
            }

            if (obj != null)
            {
                CheckElementType(array, obj.GetMethodTable());
            }

            Unsafe.Add(ref Unsafe.As<byte, object>(ref Unsafe.As<RawArrayData>(array).Data), index) = obj;
        }

        // The address of an element, for a write through it: ILCompiler passes the element type the code expects, which
        // must be the array's own, or a covariant view could store the wrong type through the reference.
        // SAFETY: index checked against the length; elementType compared with the array's element type.
        public static ref object LdelemaRef(object[] array, nint index, void* elementType)
        {
            if ((nuint)index >= (uint)array.Length)
            {
                ThrowHelpers.ThrowIndexOutOfRangeException();
            }

            if (ElementType(array) != elementType)
            {
                ThrowHelpers.ThrowArrayTypeMismatchException();
            }

            return ref Unsafe.Add(ref Unsafe.As<byte, object>(ref Unsafe.As<RawArrayData>(array).Data), index);
        }

        // An array's MethodTable keeps its element type at offset 8.
        private static void* ElementType(object[] array) => *(void**)((byte*)array.GetMethodTable() + 8);

        // The object is of the element type, or of a class derived from it (a mismatch is ReasonInvalidCast). An array or
        // a string (a type with a component size) of another type, such as one stored into an object[], isn't verifiable
        // here (an array's offset 8 is its element type, not its base), nor is an interface element type: those fail
        // fast as unsupported rather than guess.
        private static void CheckElementType(object[] array, void* objectType)
        {
            void* element = ElementType(array);
            if (objectType == element)
            {
                return;
            }

            if (*(int*)objectType < 0)
            {
                QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "array store Tier 0 can't verify (an array or string into a wider array)");
            }

            for (void* t = objectType; t != null; t = *(void**)((byte*)t + 8))
            {
                if (t == element)
                {
                    return;
                }
            }

            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonInvalidCast, "array type mismatch (or an interface element type Tier 0 can't verify)");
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
    // SAFETY: no pointer is dereferenced: each helper fails fast before using its arguments, and RhUnbox2's null
    // reference is never returned (Fail doesn't return).
    internal static unsafe class RuntimeExports
    {
        #region Methods

        public static object RhBox(void* type, ref byte data)
        {
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonAllocation, "boxing");
            return null;
        }

        // SAFETY: Fail doesn't return, so the null reference is never used.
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
