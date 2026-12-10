namespace QClr.Analyzers.Tests;

using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>
/// QCLR2011 (task 0022, a Warning): an <c>unsafe</c> modifier, an <c>unsafe</c> block or a native import (<c>extern</c>)
/// with no comment containing "SAFETY:" before it. An import may rely on its containing type's comment.
/// </summary>
public sealed class SafetyTests
{
    // ---- reported ----

    [Fact]
    public async Task UnsafeTypes_AreReportedAtTheKeyword()
    {
        var result = await Tier0.VerifyAsync("""
            {|QCLR2011!:unsafe|} class C { }
            {|QCLR2011!:unsafe|} struct S { }
            public {|QCLR2011!:unsafe|} delegate void D(int* p);
            """);

        Assert.All(result.Analyzer, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
        Assert.Contains("'unsafe' on 'C'", result.Analyzer[0].GetMessage());
        Assert.Contains("'unsafe' on 'S'", result.Analyzer[1].GetMessage());
        Assert.Contains("'unsafe' on 'D'", result.Analyzer[2].GetMessage());
        Assert.All(result.Analyzer, d => Assert.Contains("SAFETY:", d.GetMessage()));
    }

    [Fact]
    public async Task UnsafeMembers_AreReportedAtTheKeyword()
    {
        var result = await Tier0.VerifyAsync("""
            struct S
            {
                public {|QCLR2011!:unsafe|} fixed byte Buf[4];
                {|QCLR2011!:unsafe|} S(int* p) { }
                static {|QCLR2011!:unsafe|} int* Pointer => null;
                public static {|QCLR2011!:unsafe|} int Foo(int* p) => *p;
                public static {|QCLR2011!:unsafe|} S operator +(S a, S b) => a;
            }
            """);

        Assert.Contains("'unsafe' on 'Buf'", result.Analyzer[0].GetMessage());
        Assert.Contains("'unsafe' on the 'S' constructor", result.Analyzer[1].GetMessage());
        Assert.Contains("'unsafe' on 'Pointer'", result.Analyzer[2].GetMessage());
        Assert.Contains("'unsafe' on 'Foo'", result.Analyzer[3].GetMessage());
    }

    [Fact]
    public async Task UnsafeLocalFunction_IsReported()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static int M()
                {
                    {|QCLR2011!:unsafe|} int Local() { int x = 1; int* p = &x; return *p; }
                    return Local();
                }
            }
            """);

        Assert.Contains("'unsafe' on 'Local'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task UnsafeBlock_IsReportedAtTheKeyword()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static int M()
                {
                    int x = 1;
                    {|QCLR2011!:unsafe|}
                    {
                        int* p = &x;
                        return *p;
                    }
                }
            }
            """);

        Assert.StartsWith("This unsafe block needs a // SAFETY: comment", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task ExternImport_InAnUndocumentedType_IsReportedAtItsName()
    {
        var result = await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                [DllImport("libc")] static extern int {|QCLR2011!:getpid|}();
                [DllImport("libc", EntryPoint = "getppid")] public static extern int {|QCLR2011!:Parent|}();
            }
            """);

        Assert.StartsWith("The native import 'getpid' needs a // SAFETY: comment", result.At("getpid").GetMessage());
        Assert.Contains("'Parent'", result.At("Parent").GetMessage());
    }

    [Fact]
    public async Task ExternLocalFunction_IsReportedAtItsName_EvenInADocumentedMethod() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                // SAFETY: test
                static int M()
                {
                    [DllImport("libc")] static extern int {|QCLR2011!:getpid|}();
                    return getpid();
                }
            }
            """);

    [Fact]
    public async Task UnsafeExternMethod_IsReportedOnce_AtUnsafe()
    {
        var result = await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                [DllImport("libc")] static {|QCLR2011!:unsafe|} extern void* {|QCLR2010:malloc|}(nuint n);
            }
            """);

        // malloc is also an allocator: QCLR2010 at its name; QCLR2011 only once, at unsafe
        Assert.Single(result.Analyzer, d => d.Id == "QCLR2011");
    }

    [Fact]
    public async Task UnsafeExternMethod_InADocumentedType_StillNeedsItsOwnComment() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [DllImport("libc")] static {|QCLR2011!:unsafe|} extern int* getenv(byte* name);
            }
            """);

    // ---- what counts as a SAFETY comment ----

    [Theory]
    [InlineData("// SAFETY: the pointer is to a local\n")]
    [InlineData("/* SAFETY: the pointer is to a local */\n")]
    [InlineData("/// SAFETY: the pointer is to a local\n")]
    [InlineData("/** SAFETY: the pointer is to a local */\n")]
    [InlineData("// one line\n// and SAFETY: on the next\n")]
    [InlineData("// SAFETY: separated by a blank line\n\n")]
    public async Task CommentBeforeTheDeclaration_Counts(string comment) =>
        await Tier0.VerifyAsync($$"""
            static class P
            {
                {{comment}}static unsafe int M() { int x = 1; int* p = &x; return *p; }
            }
            """);

    [Fact]
    public async Task CommentBeforeTheAttributes_Counts() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                // SAFETY: getpid reads nothing
                [DllImport("libc")]
                static extern int getpid();
                // SAFETY: test
                [System.Obsolete]
                static unsafe int M() { int x = 1; int* p = &x; return *p; }
            }
            """);

    [Fact]
    public async Task CommentBetweenAttributesAndExtern_Counts() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                [DllImport("libc")]
                // SAFETY: getpid reads nothing
                static extern int getpid();
                [DllImport("libc", EntryPoint = "getppid")]
                /* SAFETY: nor does getppid */
                public static extern int Parent();
            }
            """);

    [Fact]
    public async Task CommentBetweenAttributesAndUnsafe_Counts() =>
        await Tier0.VerifyAsync("""
            using System;
            static class P
            {
                [Obsolete]
                // SAFETY: p points at a local
                static unsafe int M() { int x = 1; int* p = &x; return *p; }
                [Obsolete]
                // SAFETY: unsafe as the first modifier
                unsafe static int N() { int x = 1; int* p = &x; return *p; }
            }
            """);

    [Fact]
    public async Task CommentBetweenAttributesAndModifiers_CountsForLocalFunctions() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                static int M()
                {
                    [DllImport("libc")]
                    // SAFETY: getpid reads nothing
                    static extern int getpid();
                    return getpid();
                }
            }
            """);

    [Fact]
    public async Task CommentAfterTheFirstModifier_DoesNotCount() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                [DllImport("libc")]
                static /* SAFETY: too late */ extern int {|QCLR2011!:getpid|}();
            }
            """);

    [Fact]
    public async Task CommentAfterAttributes_OnADeclarationWithoutModifiers_IsSilent() =>
        await Tier0.VerifyAsync("""
            using System;
            struct S
            {
                [Obsolete]
                // SAFETY: nothing unsafe here
                void M() { }
                [Obsolete]
                // SAFETY: nor here
                int P => 1;
                void N()
                {
                    [Obsolete]
                    // SAFETY: a local function without modifiers
                    void Local() { }
                    Local();
                }
            }
            """);

    [Fact]
    public async Task CommentBeforeAnUnsafeBlock_Counts() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static int M()
                {
                    int x = 1;
                    // SAFETY: p points at x, which outlives the block
                    unsafe
                    {
                        int* p = &x;
                        return *p;
                    }
                }
            }
            """);

    [Fact]
    public async Task CommentOnTheType_CoversItsExternImports() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: these take and return plain integers
            static class P
            {
                [DllImport("libc")] static extern int getpid();
                [DllImport("libc")] static extern int getppid();
            }
            """);

    [Fact]
    public async Task CommentOnTheType_DoesNotCoverItsUnsafeMembersOrBlocks() =>
        await Tier0.VerifyAsync("""
            // SAFETY: test
            static unsafe class P
            {
                static {|QCLR2011!:unsafe|} int M(int* p) => *p;
                static int N()
                {
                    int x = 1;
                    {|QCLR2011!:unsafe|} { return *&x; }
                }
            }
            """);

    [Fact]
    public async Task DocumentedUnsafeMethod_DoesNotCoverAnUnsafeBlockInside() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                // SAFETY: test
                static unsafe int M()
                {
                    int x = 1;
                    {|QCLR2011!:unsafe|} { return *&x; }
                }
            }
            """);

    [Theory]
    [InlineData("// safety: lower case\n")]
    [InlineData("// SAFETY without the colon\n")]
    [InlineData("// this is safe\n")]
    [InlineData("// Safety: mixed case\n")]
    public async Task CommentWithoutSafetyColon_DoesNotCount(string comment) =>
        await Tier0.VerifyAsync($$"""
            static class P
            {
                {{comment}}static {|QCLR2011!:unsafe|} int M() { int x = 1; int* p = &x; return *p; }
            }
            """);

    [Fact]
    public async Task CommentInsideTheBody_DoesNotCount() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static {|QCLR2011!:unsafe|} int M()
                {
                    // SAFETY: in the body: too late
                    int x = 1;
                    int* p = &x;
                    return *p;
                }
                static int N()
                {
                    int x = 1;
                    {|QCLR2011!:unsafe|}
                    {
                        // SAFETY: inside the block: too late
                        return *&x;
                    }
                }
            }
            """);

    [Fact]
    public async Task CommentTrailingThePreviousLine_DoesNotCount() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static int a; // SAFETY: belongs to a
                static {|QCLR2011!:unsafe|} int M(int* p) => *p + a;
            }
            """);

    [Fact]
    public async Task CommentInsideAString_DoesNotCount() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                const string S = "// SAFETY: not a comment";
                static {|QCLR2011!:unsafe|} int M(int* p) => *p;
            }
            """);

    // ---- not reported ----

    [Fact]
    public async Task SafeCodeAndPointerTypesWithoutUnsafe_AreSilent() =>
        await Tier0.VerifyAsync("""
            using System;
            static class P
            {
                static int M(Span<int> s) { int n = 0; foreach (var x in s) n += x; return n; }
            }
            """);
}
