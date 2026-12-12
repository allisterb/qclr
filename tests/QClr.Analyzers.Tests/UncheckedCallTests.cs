namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>
/// QCLR2011 on calls into System.Runtime.CompilerServices.Unsafe and System.Runtime.InteropServices.MemoryMarshal (QClr.Rt
/// defines both): a comment containing "SAFETY:" must be on the call's statement, an enclosing statement or member, or a
/// containing type.
/// </summary>
public sealed class UncheckedCallTests
{
    private const string Usings = """
        using System;
        using System.Runtime.CompilerServices;
        using System.Runtime.InteropServices;

        """;

    // ---- reported ----

    [Fact]
    public async Task UndocumentedUnsafeCall_IsReportedOnce_AtTheCall()
    {
        var result = await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int M()
                {
                    var n = {|QCLR2011!:Unsafe.SizeOf<long>()|};
                    return n;
                }
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
        Assert.StartsWith("'Unsafe.SizeOf' isn't checked by the compiler", d.GetMessage());
        Assert.Contains("SAFETY:", d.GetMessage());
    }

    [Fact]
    public async Task UndocumentedMemoryMarshalCall_IsReportedAtTheCall()
    {
        var result = await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int First(Span<int> s) => {|QCLR2011!:MemoryMarshal.GetReference(s)|};
            }
            """);

        Assert.StartsWith("'MemoryMarshal.GetReference' isn't checked by the compiler", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task UsingStaticCall_IsReported() =>
        await Tier0.VerifyAsync("""
            using static System.Runtime.CompilerServices.Unsafe;
            static class P
            {
                static int M() => {|QCLR2011!:SizeOf<int>()|};
            }
            """);

    [Fact]
    public async Task TwoUndocumentedCallsInOneStatement_AreReportedSeparately() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int M()
                {
                    var n = {|QCLR2011!:Unsafe.SizeOf<int>()|} + {|QCLR2011!:Unsafe.SizeOf<long>()|};
                    return n;
                }
            }
            """);

    [Fact]
    public async Task NestedUndocumentedCalls_AreReportedSeparately() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static ref int M(ref int r) => ref {|QCLR2011!:Unsafe.Add(ref {|QCLR2011!:Unsafe.Add(ref r, 1)|}, 1)|};
            }
            """);

    [Fact]
    public async Task UndocumentedFieldInitializerCall_IsReported() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static readonly int Size = {|QCLR2011!:Unsafe.SizeOf<long>()|};
            }
            """);

    [Fact]
    public async Task CommentOnAPreviousStatement_DoesNotCoverTheNext() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int M()
                {
                    // SAFETY: covers a only
                    var a = Unsafe.SizeOf<int>();
                    var b = {|QCLR2011!:Unsafe.SizeOf<long>()|};
                    return a + b;
                }
            }
            """);

    [Fact]
    public async Task CommentTrailingThePreviousLine_DoesNotCount() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int M()
                {
                    var a = 1; // SAFETY: belongs to a
                    var b = {|QCLR2011!:Unsafe.SizeOf<long>()|};
                    return a + b;
                }
            }
            """);

    [Theory]
    [InlineData("// safety: lower case")]
    [InlineData("// SAFETY without the colon")]
    [InlineData("// Safety: mixed case")]
    public async Task CommentWithoutSafetyColon_DoesNotCount(string comment) =>
        await Tier0.VerifyAsync(Usings + $$"""
            static class P
            {
                static int M()
                {
                    {{comment}}
                    return {|QCLR2011!:Unsafe.SizeOf<long>()|};
                }
            }
            """);

    // a type named Unsafe in another namespace still marks calls to the real one
    [Fact]
    public async Task SourceDefinedUnsafe_IsRecognizedByItsFullName() =>
        await Tier0.VerifyAsync("""
            namespace System.Runtime.CompilerServices
            {
                public static class Unsafe
                {
                    public static int One() => 1;
                }
            }
            static class P
            {
                static int M() => {|QCLR2011!:System.Runtime.CompilerServices.Unsafe.One()|};
            }
            """);

    // ---- documented placements ----

    [Theory]
    [InlineData("// SAFETY: a size, no memory touched")]
    [InlineData("/* SAFETY: a size, no memory touched */")]
    public async Task CommentOnTheCallsStatement_Counts(string comment) =>
        await Tier0.VerifyAsync(Usings + $$"""
            static class P
            {
                static int M()
                {
                    {{comment}}
                    var n = Unsafe.SizeOf<long>();
                    return n;
                }
            }
            """);

    [Fact]
    public async Task CommentOnAReturnStatement_Counts() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int First(Span<int> s)
                {
                    if (s.Length == 0) return 0;
                    // SAFETY: s isn't empty, so its reference is to its first element
                    return MemoryMarshal.GetReference(s);
                }
            }
            """);

    [Fact]
    public async Task CommentOnAnEnclosingForLoop_Counts() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int Sum(Span<int> s)
                {
                    var sum = 0;
                    ref var r = ref s[0];
                    // SAFETY: i < s.Length, so every element read is in s
                    for (var i = 0; i < s.Length; i++)
                    {
                        sum += Unsafe.Add(ref r, i);
                    }
                    return sum;
                }
            }
            """);

    [Fact]
    public async Task CommentOnAnEnclosingMethod_CoversEveryCallInIt() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                // SAFETY: sizes only, and the span's own first element
                static int M(Span<int> s)
                {
                    var n = Unsafe.SizeOf<int>() + Unsafe.SizeOf<long>();
                    return n + MemoryMarshal.GetReference(s);
                }
            }
            """);

    [Fact]
    public async Task CommentOnAnExpressionBodiedMember_CoversItsCall() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                // SAFETY: a size, no memory touched
                static int M() => Unsafe.SizeOf<long>();
                // SAFETY: a size, no memory touched
                static int Size => Unsafe.SizeOf<long>();
            }
            """);

    [Fact]
    public async Task CommentOnAPropertyWithAnAccessorBody_CoversItsCall() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                // SAFETY: a size, no memory touched
                static int Size
                {
                    get { return Unsafe.SizeOf<long>(); }
                }
            }
            """);

    [Fact]
    public async Task CommentOnAFieldInitializer_CoversItsCall() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                // SAFETY: a size, no memory touched
                static readonly int Size = Unsafe.SizeOf<long>();
            }
            """);

    [Fact]
    public async Task CommentBetweenAttributesAndModifiers_CoversTheMembersCall() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                [Obsolete]
                // SAFETY: a size, no memory touched
                static int M() => Unsafe.SizeOf<long>();
            }
            """);

    [Fact]
    public async Task CommentOnTheContainingType_CoversItsCalls() =>
        await Tier0.VerifyAsync(Usings + """
            // SAFETY: sizes only
            static class P
            {
                static readonly int A = Unsafe.SizeOf<int>();
                static int B() => Unsafe.SizeOf<long>();
                static int C(Span<int> s) => MemoryMarshal.GetReference(s);
            }
            """);

    [Fact]
    public async Task CommentOnAnOuterType_CoversANestedTypesCalls() =>
        await Tier0.VerifyAsync(Usings + """
            // SAFETY: sizes only
            static class Outer
            {
                static class Inner
                {
                    static int M() => Unsafe.SizeOf<long>();
                }
            }
            """);

    [Fact]
    public async Task CommentOnALocalFunction_CoversItsCall() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int M()
                {
                    // SAFETY: a size, no memory touched
                    int Local() => Unsafe.SizeOf<long>();
                    return Local();
                }
            }
            """);

    // ---- accessors ----

    [Fact]
    public async Task CommentOnAnAccessor_CoversItsCall() =>
        await Tier0.VerifyAsync(Usings + """
            struct S
            {
                int size;
                int Size
                {
                    // SAFETY: a size, no memory touched
                    get { return Unsafe.SizeOf<long>(); }
                    // SAFETY: as get
                    set => size = value + Unsafe.SizeOf<int>();
                }
                int this[int i]
                {
                    // SAFETY: a size, no memory touched
                    get => i + Unsafe.SizeOf<long>();
                }
            }
            """);

    [Fact]
    public async Task CommentOnAnEventAccessor_CoversItsCall() =>
        await Tier0.VerifyAsync(Usings + """
            delegate void D();
            static class P
            {
                static int n;
                static event D E
                {
                    // SAFETY: a size, no memory touched
                    add { n = Unsafe.SizeOf<long>(); }
                    remove { }
                }
            }
            """);

    [Fact]
    public async Task CommentOnOneAccessor_DoesNotCoverTheOther() =>
        await Tier0.VerifyAsync(Usings + """
            struct S
            {
                int size;
                int Size
                {
                    // SAFETY: a size, no memory touched
                    get { return Unsafe.SizeOf<long>(); }
                    set => size = value + {|QCLR2011!:Unsafe.SizeOf<int>()|};
                }
            }
            """);

    [Fact]
    public async Task UndocumentedAccessorCall_IsReported() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int Size
                {
                    get { return {|QCLR2011!:Unsafe.SizeOf<long>()|}; }
                }
            }
            """);

    // ---- namespaces ----

    [Fact]
    public async Task CommentOnABlockScopedNamespace_DoesNotCount() =>
        await Tier0.VerifyAsync(Usings + """
            // SAFETY: a namespace is wider than a type
            namespace N
            {
                static class P
                {
                    static int M() => {|QCLR2011!:Unsafe.SizeOf<long>()|};
                }
            }
            """);

    [Fact]
    public async Task CommentOnAFileScopedNamespace_DoesNotCount() =>
        await Tier0.VerifyAsync(Usings + """
            // SAFETY: a namespace is wider than a type
            namespace N;
            static class P
            {
                static int M() => {|QCLR2011!:Unsafe.SizeOf<long>()|};
            }
            """);

    [Fact]
    public async Task CommentOnATypeInANamespace_StillCounts() =>
        await Tier0.VerifyAsync(Usings + """
            namespace N
            {
                // SAFETY: sizes only
                static class P
                {
                    static int M() => Unsafe.SizeOf<long>();
                }
            }
            """);

    [Fact]
    public async Task CommentOnATypeInAFileScopedNamespace_StillCounts() =>
        await Tier0.VerifyAsync(Usings + """
            namespace N;
            // SAFETY: sizes only
            static class P
            {
                static int M() => Unsafe.SizeOf<long>();
            }
            """);

    // ---- lambdas (each also a QCLR2004 delegate: QClrAnalyzerRules=safety is ignored where QClr.Rt is referenced) ----

    [Fact]
    public async Task UndocumentedCallInALambda_IsReported() =>
        await Tier0.VerifyAsync(Usings + """
            delegate int F();
            static class P
            {
                static int M()
                {
                    F f = {|QCLR2004:() => {|QCLR2011!:Unsafe.SizeOf<long>()|}|};
                    return f();
                }
            }
            """);

    [Fact]
    public async Task CommentOnTheLambdasStatement_CoversItsCall() =>
        await Tier0.VerifyAsync(Usings + """
            delegate int F();
            static class P
            {
                static int M()
                {
                    // SAFETY: a size, no memory touched
                    F f = {|QCLR2004:() => Unsafe.SizeOf<long>()|};
                    return f();
                }
            }
            """);

    [Fact]
    public async Task CommentInsideALambdaBody_CoversItsStatement() =>
        await Tier0.VerifyAsync(Usings + """
            delegate int F();
            static class P
            {
                static int M()
                {
                    F f = {|QCLR2004:() =>
                    {
                        var a = {|QCLR2011!:Unsafe.SizeOf<int>()|};
                        // SAFETY: a size, no memory touched
                        return a + Unsafe.SizeOf<long>();
                    }|};
                    return f();
                }
            }
            """);

    [Fact]
    public async Task CommentOnANamespace_DoesNotCoverALambdasCall() =>
        await Tier0.VerifyAsync(Usings + """
            // SAFETY: a namespace is wider than a type
            namespace N
            {
                delegate int F();
                static class P
                {
                    static int M()
                    {
                        F f = {|QCLR2004:() => {|QCLR2011!:Unsafe.SizeOf<long>()|}|};
                        return f();
                    }
                }
            }
            """);

    // ---- strict (QClrSafetyCommentsAsErrors=true): a type's comment doesn't cover calls ----

    private static readonly System.Collections.Generic.Dictionary<string, string> strict =
        new() { ["build_property.QClrSafetyCommentsAsErrors"] = "true" };

    [Fact]
    public async Task Strict_CommentOnTheContainingType_DoesNotCoverItsCalls()
    {
        var result = await Tier0.VerifyAsync(Usings + """
            // SAFETY: sizes only
            static class P
            {
                static readonly int A = {|QCLR2011:Unsafe.SizeOf<int>()|};
                static int B() => {|QCLR2011:Unsafe.SizeOf<long>()|};
                static int C(Span<int> s) => {|QCLR2011:MemoryMarshal.GetReference(s)|};
            }
            """, globalOptions: strict);

        Assert.All(result.Analyzer, d => Assert.Contains("(on its statement or an enclosing statement or member)", d.GetMessage()));
        Assert.All(result.Analyzer, d => Assert.DoesNotContain("its type", d.GetMessage()));
    }

    [Fact]
    public async Task Default_MessageMentionsTheType() =>
        Assert.Contains("(on its statement, an enclosing statement or member, or its type)",
            Assert.Single((await Tier0.VerifyAsync(Usings + """
                static class P
                {
                    static int B() => {|QCLR2011!:Unsafe.SizeOf<long>()|};
                }
                """)).Analyzer).GetMessage());

    [Fact]
    public async Task Strict_CommentOnAnOuterType_DoesNotCoverANestedTypesCalls() =>
        await Tier0.VerifyAsync(Usings + """
            // SAFETY: sizes only
            static class Outer
            {
                // SAFETY: nor the inner type's
                static class Inner
                {
                    static int M() => {|QCLR2011:Unsafe.SizeOf<long>()|};
                }
            }
            """, globalOptions: strict);

    [Fact]
    public async Task Strict_StatementMemberAccessorAndLocalFunctionComments_StillCount() =>
        await Tier0.VerifyAsync(Usings + """
            struct S
            {
                // SAFETY: a size, no memory touched
                static readonly int A = Unsafe.SizeOf<int>();
                // SAFETY: a size, no memory touched
                static int B() => Unsafe.SizeOf<long>();
                static int C
                {
                    // SAFETY: a size, no memory touched
                    get { return Unsafe.SizeOf<long>(); }
                }
                static int D(Span<int> s)
                {
                    // SAFETY: a size, no memory touched
                    var n = Unsafe.SizeOf<long>();
                    // SAFETY: i < s.Length
                    for (var i = 0; i < s.Length; i++) n += Unsafe.Add(ref MemoryMarshal.GetReference(s), i);
                    // SAFETY: a size, no memory touched
                    int Local() => Unsafe.SizeOf<int>();
                    return n + Local();
                }
            }
            """, globalOptions: strict);

    // strict mode changes only calls: an import still shares its type's comment
    [Fact]
    public async Task Strict_CommentOnTheType_StillCoversItsImports() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: these take and return plain integers
            static class P
            {
                [DllImport("libc")] static extern int getpid();
            }
            """, globalOptions: strict);

    // ---- Marshal, CollectionsMarshal and NativeMemory ----

    private static readonly System.Collections.Generic.Dictionary<string, string> bclSafety =
        new() { ["build_property.QClrAnalyzerRules"] = "safety" };

    // QClr.Rt has none of the three: the real ones, from the running .NET
    [Fact]
    public async Task BclMarshalCollectionsMarshalAndNativeMemory_AreReported()
    {
        var result = await Tier0.VerifyAsync("""
            using System;
            using System.Collections.Generic;
            using System.Runtime.InteropServices;
            static class P
            {
                static IntPtr A() => {|QCLR2011!:Marshal.AllocHGlobal(16)|};
                static int B() => {|QCLR2011!:Marshal.SizeOf<long>()|};
                static Span<int> C(List<int> list) => {|QCLR2011!:CollectionsMarshal.AsSpan(list)|};
            }
            """, globalOptions: bclSafety, references: Tier0.Bcl);

        Assert.StartsWith("'Marshal.AllocHGlobal' isn't checked", result.Analyzer[0].GetMessage());
        Assert.StartsWith("'CollectionsMarshal.AsSpan' isn't checked", result.Analyzer[2].GetMessage());
    }

    // NativeMemory's pointers need an unsafe context; strict, so the type's comment (for its unsafe) doesn't cover them
    [Fact]
    public async Task BclNativeMemory_IsReported() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: the unsafe context NativeMemory's pointers need
            static unsafe class P
            {
                static void M() => {|QCLR2011:NativeMemory.Free({|QCLR2011:NativeMemory.Alloc(16)|})|};
            }
            """, globalOptions: new System.Collections.Generic.Dictionary<string, string>(bclSafety) { ["build_property.QClrSafetyCommentsAsErrors"] = "true" }, references: Tier0.Bcl);

    [Fact]
    public async Task BclMarshalErrorCodeMembers_AreSilent() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                static int M()
                {
                    Marshal.SetLastPInvokeError(0);
                    Marshal.SetLastSystemError(0);
                    return Marshal.GetLastPInvokeError() + Marshal.GetLastWin32Error() + Marshal.GetLastSystemError();
                }
            }
            """, globalOptions: bclSafety, references: Tier0.Bcl);

    // source stand-ins with QClr.Rt referenced, so with every Tier 0 rule running
    [Fact]
    public async Task StandInUncheckedTypes_AreReported_ExceptMarshalsErrorCodes() =>
        await Tier0.VerifyAsync("""
            namespace System.Runtime.InteropServices
            {
                public static class Marshal
                {
                    public static int GetLastPInvokeError() => 0;
                    public static void SetLastPInvokeError(int error) { }
                    public static int GetLastWin32Error() => 0;
                    public static int GetLastSystemError() => 0;
                    public static void SetLastSystemError(int error) { }
                    public static int ReadInt32(nint p) => 0;
                }
                public static class CollectionsMarshal { public static int Count(int x) => x; }
                public static class NativeMemory { public static nuint Alloc(nuint n) => n; }
            }
            static class P
            {
                static int M()
                {
                    System.Runtime.InteropServices.Marshal.SetLastPInvokeError(0);
                    System.Runtime.InteropServices.Marshal.SetLastSystemError(0);
                    var e = System.Runtime.InteropServices.Marshal.GetLastPInvokeError() + System.Runtime.InteropServices.Marshal.GetLastWin32Error()
                        + System.Runtime.InteropServices.Marshal.GetLastSystemError();
                    return e + {|QCLR2011!:System.Runtime.InteropServices.Marshal.ReadInt32(0)|}
                        + {|QCLR2011!:System.Runtime.InteropServices.CollectionsMarshal.Count(1)|}
                        + (int){|QCLR2011!:System.Runtime.InteropServices.NativeMemory.Alloc(4)|};
                }
            }
            """);

    // the exemption is for Marshal alone
    [Fact]
    public async Task ErrorCodeNamesOnOtherUncheckedTypes_AreReported() =>
        await Tier0.VerifyAsync("""
            namespace System.Runtime.InteropServices
            {
                public static class NativeMemory { public static int GetLastPInvokeError() => 0; }
            }
            static class P
            {
                static int M() => {|QCLR2011!:System.Runtime.InteropServices.NativeMemory.GetLastPInvokeError()|};
            }
            """);

    [Fact]
    public async Task NestedOrOtherNamespaceMarshalTypes_AreSilent() =>
        await Tier0.VerifyAsync("""
            namespace System.Runtime.InteropServices
            {
                public static class Holder
                {
                    public static class Marshal { public static int ReadInt32(nint p) => 0; }
                    public static class NativeMemory { public static int Alloc(int n) => n; }
                }
            }
            namespace My
            {
                public static class CollectionsMarshal { public static int Count(int x) => x; }
            }
            static class P
            {
                static int M() => System.Runtime.InteropServices.Holder.Marshal.ReadInt32(0)
                    + System.Runtime.InteropServices.Holder.NativeMemory.Alloc(1) + My.CollectionsMarshal.Count(1);
            }
            """);

    // ---- not reported ----

    [Fact]
    public async Task NestedTypesNamedUnsafeOrMemoryMarshal_InThoseNamespaces_AreSilent() =>
        await Tier0.VerifyAsync("""
            namespace System.Runtime.CompilerServices
            {
                public static class Holder { public static class Unsafe { public static int One() => 1; } }
            }
            namespace System.Runtime.InteropServices
            {
                public static class Holder { public static class MemoryMarshal { public static int One() => 1; } }
            }
            static class P
            {
                static int M() => System.Runtime.CompilerServices.Holder.Unsafe.One()
                    + System.Runtime.InteropServices.Holder.MemoryMarshal.One();
            }
            """);

    [Fact]
    public async Task CallInsideUnsafeItself_IsSilent() =>
        await Tier0.VerifyAsync("""
            namespace System.Runtime.CompilerServices
            {
                public static class Unsafe
                {
                    public static int One() => 1;
                    public static int Two() => One() + 1;
                    public static int Three()
                    {
                        int Local() => Two() + 1;
                        return Local();
                    }
                }
            }
            """);

    [Fact]
    public async Task TypeNamedUnsafeInAnotherNamespace_IsSilent() =>
        await Tier0.VerifyAsync("""
            namespace My
            {
                public static class Unsafe
                {
                    public static int SizeOf<T>() => 0;
                }
                public static class MemoryMarshal
                {
                    public static int GetReference(int x) => x;
                }
            }
            static class P
            {
                static int M() => My.Unsafe.SizeOf<long>() + My.MemoryMarshal.GetReference(1);
            }
            """);

    [Fact]
    public async Task OtherCallsInTheSameStatement_AreSilent() =>
        await Tier0.VerifyAsync(Usings + """
            static class P
            {
                static int Twice(int x) => x * 2;
                static int M(Span<int> s) => Twice(s.Length) + {|QCLR2011!:Unsafe.SizeOf<long>()|};
            }
            """);
}
