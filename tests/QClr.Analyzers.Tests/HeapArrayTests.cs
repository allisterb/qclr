namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>QCLR2002: arrays created at run time (explicit, collection expressions, params).</summary>
public sealed class HeapArrayTests
{
    [Fact]
    public async Task NewArray_IsAnError()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static int M(int n) { var a = {|QCLR2002:new int[n]|}; return a.Length; }
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("'new int[]' allocates an array on the heap", d.GetMessage());
        Assert.Contains("stackalloc", d.GetMessage());
    }

    [Fact]
    public async Task ArrayForms_AreReported() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static int M(int n)
                {
                    int[] a = {|QCLR2002:new int[] { 1, 2 }|};
                    int[] b = {|QCLR2002:new int[0]|};
                    var c = {|QCLR2002:new[] { 1, n }|};
                    int[,] d = {|QCLR2002:new int[2, 2]|};
                    return a.Length + b.Length + c.Length;
                }
            }
            """);

    [Fact]
    public async Task CollectionExpression_TypedAsArray_IsReported()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static int M(int n)
                {
                    int[] a = {|QCLR2002:[1, 2, 3]|};
                    int[] b = {|QCLR2002:[]|};
                    int[] c = {|QCLR2002:[n, 2]|};
                    return a.Length + b.Length + c.Length;
                }
            }
            """);

        Assert.Contains("This collection expression ('int[]')", result.At("[1, 2, 3]").GetMessage());
    }

    [Fact]
    public async Task ParamsArray_IsReportedAtTheCall()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static int Sum(params int[] xs) => xs.Length;
                static int M(int[] given) => {|QCLR2002:Sum(1, 2, 3)|} + {|QCLR2002:Sum()|} + Sum(given);
            }
            """);

        Assert.Contains("This call's params array ('int[]')", result.At("Sum(1, 2, 3)").GetMessage());
    }

    [Fact]
    public async Task ReadOnlySpanOfConstantPrimitives_IsStaticData() =>
        await Tier0.VerifyAsync("""
            using System;
            enum E { A, B }
            static class P
            {
                static int M()
                {
                    ReadOnlySpan<byte> a = new byte[] { 1, 2 };
                    ReadOnlySpan<int> b = new int[] { 1, 2 };
                    ReadOnlySpan<int> c = new int[2] { 1, 2 };
                    ReadOnlySpan<E> d = new E[] { E.A, E.B };
                    ReadOnlySpan<byte> u = "abc"u8;
                    return a.Length + b.Length + c.Length + d.Length + u.Length + Take(new int[] { 3, 4 });
                }
                static int Take(ReadOnlySpan<int> s) => s.Length;
            }
            """);

    [Fact]
    public async Task ReadOnlySpan_OfArrayWithoutConstantElements_IsReported() =>
        await Tier0.VerifyAsync("""
            using System;
            static class P
            {
                static int M(int n)
                {
                    ReadOnlySpan<byte> a = {|QCLR2002:new byte[8]|};
                    ReadOnlySpan<byte> b = {|QCLR2002:new byte[] { 1, (byte)n }|};
                    Span<int> c = {|QCLR2002:new int[] { 1, 2 }|};
                    ReadOnlySpan<int> d = {|QCLR2002:new int[0]|};
                    return a.Length + b.Length + c.Length + d.Length;
                }
            }
            """);

    [Fact]
    public async Task LocalArray_InMain_IsAnErrorEvenIfConstant() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static int[] A5;
                static int Main()
                {
                    A5 = {|QCLR2002:new int[] { 9 }|};
                    return A5.Length;
                }
            }
            """, OutputKind.ConsoleApplication);
}
