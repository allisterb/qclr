namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>QCLR2005 (throw) and QCLR2006 (catch).</summary>
public sealed class ExceptionTests
{
    private const string Ex = """
        using System;
        class Ex : Exception { }
        """;

    [Fact]
    public async Task ThrowStatement_PointsAtRuntimeFail()
    {
        var result = await Tier0.VerifyAsync(Ex + """
            static class P
            {
                static void M(int n) { if (n > 9) {|QCLR2005:throw new Ex();|} }
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("Runtime.Fail(reason, message)", d.GetMessage());
    }

    [Fact]
    public async Task ThrowExpressions_AreReported() =>
        await Tier0.VerifyAsync(Ex + """
            static class P
            {
                static readonly Ex Cached = default;
                static string A(string s) => s ?? {|QCLR2005:throw new Ex()|};
                static int B() => {|QCLR2005:throw new Ex()|};
                static int C(int n) => n > 5 ? {|QCLR2005:throw Cached|} : 1;
                static void D(Exception e) { {|QCLR2005:throw e;|} }
            }
            """);

    [Fact]
    public async Task Catch_IsReportedAtKeyword_WithRethrow()
    {
        var result = await Tier0.VerifyAsync(Ex + """
            static class P
            {
                static void M(int n)
                {
                    try { n++; } {|QCLR2006:catch|} (Ex) { {|QCLR2005:throw;|} }
                    try { n++; } {|QCLR2006:catch|} { }
                    try { n++; } {|QCLR2006:catch|} (Ex e) when (n > 1) { }
                }
            }
            """);

        var message = result.Analyzer[0].GetMessage();
        Assert.Equal("QCLR2006", result.Analyzer[0].Id);
        Assert.Contains("never runs", message);
        Assert.Contains("try/finally stays allowed", message);
    }

    [Fact]
    public async Task TryFinally_IsSilent() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static int M(int n)
                {
                    try { n++; } finally { n--; }
                    return n;
                }
            }
            """);
}
