// Attributes and intrinsics the C# compiler and ILCompiler look for by name in the core library.
//
// SAFETY MODULE: the compiler's unsafe intrinsics (Unsafe, RuntimeHelpers) and MemoryMarshal's span constructors: the
// unchecked API the rest of QClr.Rt builds its checked one on.
// Preconditions: ILCompiler supplies the intrinsics' bodies; MemoryMarshal's callers vouch for the reference and length,
// as in the BCL (QCLR2011 makes every call outside this file carry a SAFETY comment).
// Tests: tools/qclr_tier0_test.py:span, tools/qclr_tier0_test.py:readonly_span_int_data, tools/qclr_tier0_test.py:generic_sizeof
// Mitigations: AsBytes multiplies the length checked, so an overflow fails fast instead of making an unbounded span.
namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Struct)]
    public sealed class IsByRefLikeAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.All, Inherited = false)]
    public sealed class IsReadOnlyAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.All)]
    public sealed class IsUnmanagedAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Parameter)]
    public sealed class RequiresLocationAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Field, Inherited = false)]
    public sealed class ScopedRefAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Module, Inherited = false)]
    public sealed class RefSafetyRulesAttribute : Attribute
    {
        public RefSafetyRulesAttribute(int version) => Version = version;

        public int Version { get; }
    }

    [AttributeUsage(AttributeTargets.Parameter)]
    public sealed class ParamCollectionAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.All, Inherited = true)]
    public sealed class CompilerGeneratedAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Assembly)]
    public sealed class ExtensionAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = false)]
    public sealed class InlineArrayAttribute : Attribute
    {
        public InlineArrayAttribute(int length) => Length = length;

        public int Length { get; }
    }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class FixedBufferAttribute : Attribute
    {
        public FixedBufferAttribute(Type elementType, int length)
        {
        }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Struct | AttributeTargets.Field, Inherited = false)]
    internal sealed class IntrinsicAttribute : Attribute
    {
    }

    public enum MethodImplOptions
    {
        Unmanaged = 0x0004,
        NoInlining = 0x0008,
        ForwardRef = 0x0010,
        Synchronized = 0x0020,
        NoOptimization = 0x0040,
        PreserveSig = 0x0080,
        AggressiveInlining = 0x0100,
        AggressiveOptimization = 0x0200,
        InternalCall = 0x1000,
    }

    [AttributeUsage(AttributeTargets.Constructor | AttributeTargets.Method, Inherited = false)]
    public sealed class MethodImplAttribute : Attribute
    {
        public MethodImplAttribute(MethodImplOptions methodImplOptions) => Value = methodImplOptions;

        public MethodImplOptions Value { get; }
    }

    public static class RuntimeFeature
    {
        public const string ByRefFields = nameof(ByRefFields);
        public const string ByRefLikeGenerics = nameof(ByRefLikeGenerics);
        public const string NumericIntPtr = nameof(NumericIntPtr);
        public const string UnmanagedSignatureCallingConvention = nameof(UnmanagedSignatureCallingConvention);
        public const string DefaultImplementationsOfInterfaces = nameof(DefaultImplementationsOfInterfaces);
        public const string VirtualStaticsInInterfaces = nameof(VirtualStaticsInInterfaces);
        public const string CovariantReturnsOfClasses = nameof(CovariantReturnsOfClasses);
    }

    public class CallConvCdecl
    {
    }

    public class CallConvStdcall
    {
    }

    public class CallConvSuppressGCTransition
    {
    }

    // SAFETY: ILCompiler expands the intrinsics at compile time; OffsetToStringData is a constant written here, String's
    // layout (8 bytes of MethodTable pointer and 4 of length); no body here touches memory.
    public static unsafe class RuntimeHelpers
    {
        // Roslyn: string fixed, and array initializers.
        public static int OffsetToStringData => 12;

        [Intrinsic]
        public static void InitializeArray(Array array, RuntimeFieldHandle fldHandle)
        {
            throw null;
        }

        [Intrinsic]
        public static ReadOnlySpan<T> CreateSpan<T>(RuntimeFieldHandle fldHandle)
        {
            throw null;
        }

        [Intrinsic]
        public static bool IsReferenceOrContainsReferences<T>()
        {
            throw null;
        }

        [Intrinsic]
        public static bool IsBitwiseEquatable<T>()
        {
            throw null;
        }
    }

    /// <summary>The compiler's unsafe intrinsics: ILCompiler supplies each body.</summary>
    // SAFETY: declarations only (ILCompiler's intrinsics); soundness rests with each caller, which QCLR2011 makes justify
    // every call.
    public static unsafe class Unsafe
    {
        [Intrinsic]
        public static void* AsPointer<T>(ref T value) => throw null;

        [Intrinsic]
        public static int SizeOf<T>() => throw null;

        [Intrinsic]
        public static T As<T>(object o) where T : class => throw null;

        [Intrinsic]
        public static ref TTo As<TFrom, TTo>(ref TFrom source) => throw null;

        [Intrinsic]
        public static ref T AsRef<T>(void* source) => throw null;

        [Intrinsic]
        public static ref T AsRef<T>(scoped ref readonly T source) => throw null;

        [Intrinsic]
        public static ref T Add<T>(ref T source, int elementOffset) => throw null;

        [Intrinsic]
        public static ref T Add<T>(ref T source, nint elementOffset) => throw null;

        [Intrinsic]
        public static ref T Add<T>(ref T source, nuint elementOffset) => throw null;

        [Intrinsic]
        public static void* Add<T>(void* source, int elementOffset) => throw null;

        [Intrinsic]
        public static ref T AddByteOffset<T>(ref T source, nint byteOffset) => throw null;

        [Intrinsic]
        public static ref T AddByteOffset<T>(ref T source, nuint byteOffset) => throw null;

        [Intrinsic]
        public static nint ByteOffset<T>(ref readonly T origin, ref readonly T target) => throw null;

        [Intrinsic]
        public static bool AreSame<T>(ref readonly T left, ref readonly T right) => throw null;

        [Intrinsic]
        public static bool IsNullRef<T>(ref readonly T source) => throw null;

        [Intrinsic]
        public static ref T NullRef<T>() => throw null;

        [Intrinsic]
        public static T Read<T>(void* source) => throw null;

        [Intrinsic]
        public static void Write<T>(void* destination, T value) => throw null;

        [Intrinsic]
        public static T ReadUnaligned<T>(ref readonly byte source) => throw null;

        [Intrinsic]
        public static void WriteUnaligned<T>(ref byte destination, T value) => throw null;

        [Intrinsic]
        public static void CopyBlock(void* destination, void* source, uint byteCount) => throw null;

        [Intrinsic]
        public static void CopyBlock(ref byte destination, ref readonly byte source, uint byteCount) => throw null;

        [Intrinsic]
        public static void InitBlock(void* startAddress, byte value, uint byteCount) => throw null;

        [Intrinsic]
        public static void InitBlock(ref byte startAddress, byte value, uint byteCount) => throw null;

        [Intrinsic]
        public static void SkipInit<T>(out T value) => throw null;
    }
}

namespace System.Reflection
{
    // The compiler marks types with an indexer with it.
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface)]
    public sealed class DefaultMemberAttribute : Attribute
    {
        public DefaultMemberAttribute(string memberName) => MemberName = memberName;

        public string MemberName { get; }
    }
}

namespace System.Runtime.InteropServices
{
    // The compiler encodes the unmanaged constraint with it; only its existence matters here.
    public enum UnmanagedType
    {
    }

    public enum LayoutKind
    {
        Sequential = 0,
        Explicit = 2,
        Auto = 3,
    }

    public enum CharSet
    {
        None = 1,
        Ansi = 2,
        Unicode = 3,
        Auto = 4,
    }

    public enum CallingConvention
    {
        Winapi = 1,
        Cdecl = 2,
        StdCall = 3,
        ThisCall = 4,
        FastCall = 5,
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
    public sealed class StructLayoutAttribute : Attribute
    {
        public StructLayoutAttribute(LayoutKind layoutKind) => Value = layoutKind;

        public LayoutKind Value { get; }

        public int Pack;
        public int Size;
        public CharSet CharSet;
    }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class FieldOffsetAttribute : Attribute
    {
        public FieldOffsetAttribute(int offset) => Value = offset;

        public int Value { get; }
    }

    /// <summary>
    /// A libc function or a QCLR native: use <c>"libc"</c>, which the build passes ILCompiler as a direct P/Invoke
    /// library, so the call links against the symbol (nothing is looked up at run time).
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class DllImportAttribute : Attribute
    {
        public DllImportAttribute(string dllName) => Value = dllName;

        public string Value { get; }

        public string EntryPoint;
        public CharSet CharSet;
        public bool SetLastError;
        public bool ExactSpelling;
        public CallingConvention CallingConvention;
    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class UnmanagedCallersOnlyAttribute : Attribute
    {
        public Type[] CallConvs;
        public string EntryPoint;
    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class SuppressGCTransitionAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
    public sealed class InAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
    public sealed class OutAttribute : Attribute
    {
    }

    /// <summary>ILCompiler requires this interface in the core library; Tier 0 has no such objects.</summary>
    public interface IDynamicInterfaceCastable
    {
        // Called by ILCompiler-generated code for casts to dynamic interfaces, which Tier 0 never makes.
        internal static IntPtr GetDynamicInterfaceImplementation(object instance, IntPtr interfaceType, ushort slot)
        {
            QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonUnsupported, "dynamic interface cast");
            return default;
        }
    }

    // SAFETY: the BCL's unchecked span API: GetReference returns a span's own reference; CreateSpan and
    // CreateReadOnlySpan trust the caller's reference and length (the constructor rejects a negative one); AsBytes views
    // an unmanaged span's own bytes, with the byte count multiplied checked.
    public static class MemoryMarshal
    {
        public static ref T GetReference<T>(Span<T> span) => ref span.reference;

        public static ref T GetReference<T>(ReadOnlySpan<T> span) => ref span.reference;

        public static Span<T> CreateSpan<T>(ref T reference, int length) => new Span<T>(ref reference, length);

        // SAFETY: AsRef only drops readonly for the span's constructor; the span is read-only, and the caller vouches for
        // reference and length, as in the BCL.
        public static ReadOnlySpan<T> CreateReadOnlySpan<T>(ref readonly T reference, int length) =>
            new ReadOnlySpan<T>(ref CompilerServices.Unsafe.AsRef(in reference), length);

        // checked: a wrapped length would be negative, and fail the constructor's check rather than unbound the span.
        // SAFETY: T is unmanaged, so its bytes are plain data; the byte view covers exactly the span's elements.
        public static unsafe Span<byte> AsBytes<T>(Span<T> span) where T : unmanaged =>
            new Span<byte>(ref CompilerServices.Unsafe.As<T, byte>(ref span.reference), checked(span.Length * sizeof(T)));

        // SAFETY: as the Span overload.
        public static unsafe ReadOnlySpan<byte> AsBytes<T>(ReadOnlySpan<T> span) where T : unmanaged =>
            new ReadOnlySpan<byte>(ref CompilerServices.Unsafe.As<T, byte>(ref span.reference), checked(span.Length * sizeof(T)));
    }
}
