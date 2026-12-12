using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace QClr.Analyzers
{
    /// <summary>
    /// The Tier 0 rules (spec 0020). Messages are built per case, so each format is "{0}". Fields, created inline with
    /// literal arguments: release tracking (RS2002) recognizes no other shape.
    /// </summary>
    public static class Tier0Descriptors
    {
        #region Properties
        // computed on use: a static initializer here would run before the fields below are set
        public static ImmutableArray<DiagnosticDescriptor> All => ImmutableArray.Create(heapObject, heapArray, boxing, @delegate, @throw, @catch, stringWork, unsupported, dllImport, allocation, undocumentedUnsafe);
        #endregion

        #region Fields
        public const string Category = "QClr.Tier0";

        /// <summary>QCLR2001: a class instance, anonymous type or <c>new T()</c>. A warning in static initialization.</summary>
        public static readonly DiagnosticDescriptor heapObject = new DiagnosticDescriptor("QCLR2001",
            "Tier 0 has no heap: object allocation", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "Creating a class instance or an anonymous type allocates on the heap, which Tier 0 (netrt1.0) doesn't have. Static initialization may still link when ILCompiler pre-initializes it.");

        /// <summary>QCLR2002: an array created at run time. A warning in static initialization when its elements aren't constant.</summary>
        public static readonly DiagnosticDescriptor heapArray = new DiagnosticDescriptor("QCLR2002",
            "Tier 0 has no heap: array allocation", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "Creating an array at run time allocates on the heap, which Tier 0 (netrt1.0) doesn't have. Constant elements in a static readonly array or a ReadOnlySpan<T> of a primitive type are static data.");

        /// <summary>QCLR2003: a concrete value type boxed by a conversion, an inherited method or a type pattern.</summary>
        public static readonly DiagnosticDescriptor boxing = new DiagnosticDescriptor("QCLR2003",
            "Tier 0 has no heap: boxing", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "Boxing copies a value type to the heap, which Tier 0 (netrt1.0) doesn't have.");

        /// <summary>QCLR2004: a delegate, or an event that combines delegates.</summary>
        public static readonly DiagnosticDescriptor @delegate = new DiagnosticDescriptor("QCLR2004",
            "Tier 0 has no heap: delegates", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "A delegate is a heap object, and events combine delegates with Delegate.Combine; Tier 0 (netrt1.0) has neither. Function pointers (delegate*) work.");

        /// <summary>QCLR2005: a throw statement or expression.</summary>
        public static readonly DiagnosticDescriptor @throw = new DiagnosticDescriptor("QCLR2005",
            "Tier 0 has no exceptions: throw", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "Tier 0 (netrt1.0) fails fast: there is no exception handling, and an exception object needs the heap. Runtime.Fail(reason, message) prints the message and exits with reason as the status.");

        /// <summary>QCLR2006: a catch clause, which never runs.</summary>
        public static readonly DiagnosticDescriptor @catch = new DiagnosticDescriptor("QCLR2006",
            "Tier 0 has no exceptions: catch", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "Tier 0 (netrt1.0) fails fast, so nothing reaches a catch clause. try/finally stays allowed.");

        /// <summary>QCLR2007: string concatenation, interpolation, equality or a switch on strings at run time.</summary>
        public static readonly DiagnosticDescriptor stringWork = new DiagnosticDescriptor("QCLR2007",
            "Tier 0 has no string operations", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "QClr.Rt's String has no Concat, Format or op_Equality, so the compiler can't emit string concatenation, interpolation or comparison. Write the parts with Runtime.Write; compare UTF-8 spans (\"x\"u8).");

        /// <summary>QCLR2008: lock, async/await or typeof.</summary>
        public static readonly DiagnosticDescriptor unsupported = new DiagnosticDescriptor("QCLR2008",
            "Tier 0 doesn't support this feature", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "lock needs Monitor, async needs the task machinery and typeof needs System.Type at run time; QClr.Rt (netrt1.0) has none of them.");

        /// <summary>QCLR2009: a DllImport that ILCompiler can't bind directly.</summary>
        public static readonly DiagnosticDescriptor dllImport = new DiagnosticDescriptor("QCLR2009",
            "Tier 0 imports only from libc and declared native modules", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "Tier 0 (netrt1.0) links P/Invokes directly (--directpinvoke, compared case-sensitively): the module name must be exactly \"libc\", \"libc.so\" or \"*\", or the Module of one of the project's QClrNativeSource items.");

        /// <summary>QCLR2010: allocation reached from a function that isn't [Allocates].</summary>
        public static readonly DiagnosticDescriptor allocation = new DiagnosticDescriptor("QCLR2010",
            "Allocation outside [Allocates] code", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "A method marked [QClr.Rt.Allocates] may allocate or free memory or kernel resources. Only a function that is itself [Allocates] may call one, take its address, use one through a property, operator, using or foreach, or override or implement a member with one that is; and an import of a known allocating native function must be marked. So a function without the attribute (a control loop) is checked not to reach allocation through C#. Native code is trusted to be marked. Not followed: calls through function pointers, a generic `where T : IDisposable` Dispose, a class's implicit constructor calling a marked base constructor, foreach element and compound-assignment conversions, collection expressions' builders, list patterns' Length and indexer. Top-level statements can't be marked: put allocating start-up in a marked Main.");

        /// <summary>QCLR2011: an unsafe modifier or block, a native import, or an Unsafe/MemoryMarshal call, with no // SAFETY: comment.</summary>
        public static readonly DiagnosticDescriptor undocumentedUnsafe = new DiagnosticDescriptor("QCLR2011",
            "Unchecked code needs a // SAFETY: comment", "{0}", Category, DiagnosticSeverity.Warning, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable,
            description: "The compiler doesn't check unsafe code (pointers, fixed, stackalloc into a pointer), what a native function does, or System.Runtime.CompilerServices.Unsafe and System.Runtime.InteropServices.MemoryMarshal calls, so each is part of the trusted base and needs a reviewer's reasoning beside it: a comment containing 'SAFETY:' before the unsafe modifier's declaration, the unsafe block, or the import (an import may share one on its containing type); for an Unsafe or MemoryMarshal call, on its statement, an enclosing statement or member, or a containing type. Like every Tier 0 rule it can't be reconfigured, so WarningsAsErrors doesn't make it an error either; the build property QClrSafetyCommentsAsErrors=true reports it as an error (QCLR's own libraries set it).");
        #endregion
    }
}
