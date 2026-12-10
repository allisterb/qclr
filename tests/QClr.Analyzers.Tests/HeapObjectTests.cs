namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>QCLR2001: class instances, anonymous types and <c>new T()</c>.</summary>
public sealed class HeapObjectTests
{
    [Fact]
    public async Task NewClass_IsAnError()
    {
        var result = await Tier0.VerifyAsync("""
            class Holder { }
            static class P
            {
                static void M() { var h = {|QCLR2001:new Holder()|}; }
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("'new Holder' allocates on the heap", d.GetMessage());
        Assert.Contains("use a struct", d.GetMessage());
    }

    [Fact]
    public async Task TargetTypedNew_AndObjectInitializer_AreReported() =>
        await Tier0.VerifyAsync("""
            class Holder { public int X; }
            static class P
            {
                static void M()
                {
                    Holder a = {|QCLR2001:new()|};
                    Holder b = {|QCLR2001:new() { X = 1 }|};
                }
            }
            """);

    [Fact]
    public async Task NewException_OutsideThrow_IsReported() =>
        await Tier0.VerifyAsync("""
            using System;
            class Ex : Exception { }
            static class P
            {
                static void M()
                {
                    var e = {|QCLR2001:new Ex()|};
                    Exception f = {|QCLR2001:new Ex()|};
                }
            }
            """);

    [Fact]
    public async Task NewException_UnderThrow_IsLeftToQclr2005() =>
        await Tier0.VerifyAsync("""
            using System;
            class Ex : Exception { }
            static class P
            {
                static void M(int n)
                {
                    if (n > 1) {|QCLR2005:throw new Ex();|}
                    if (n > 2) {|QCLR2005:throw new Exception();|}
                }
            }
            """);

    [Fact]
    public async Task NewException_UnderExplicitCastInThrow_IsReportedToo() =>
        await Tier0.VerifyAsync("""
            using System;
            class Ex : Exception { }
            static class P
            {
                static void M() { {|QCLR2005:throw (Exception){|QCLR2001:new Ex()|};|} }
            }
            """);

    [Fact]
    public async Task AnonymousType_IsAnError()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static int M() { var a = {|QCLR2001:new { X = 1 }|}; return a.X; }
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("anonymous type", d.GetMessage());
    }

    [Fact]
    public async Task NewOfTypeParameter_PointsAtDefault()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static T Make<T>() where T : new() => {|QCLR2001:new T()|};
            }
            """);

        var message = Assert.Single(result.Analyzer).GetMessage();
        Assert.Contains("Activator.CreateInstance", message);
        Assert.Contains("default(T)", message);
    }

    [Fact]
    public async Task NewStruct_IsSilent() =>
        await Tier0.VerifyAsync("""
            struct S { public int V; public S(int v) { V = v; } }
            static class P
            {
                static int M()
                {
                    var a = new S();
                    S b = new(2);
                    var c = new S(3) { V = 4 };
                    return a.V + b.V + c.V;
                }
            }
            """);

    [Fact]
    public async Task StackallocAndFixedBuffers_AreSilent() =>
        await Tier0.VerifyAsync("""
            using System;
            // SAFETY: test
            unsafe struct Fixed { public fixed byte Buf[16]; }
            static class P
            {
                // SAFETY: test
                static unsafe int M(int n)
                {
                    Span<int> a = stackalloc int[4];
                    Span<int> b = n > 2 ? stackalloc int[8] : stackalloc int[2];
                    int* c = stackalloc int[3];
                    Fixed f = default;
                    f.Buf[0] = 1;
                    return a.Length + b.Length + c[0] + f.Buf[0];
                }
            }
            """);
}
