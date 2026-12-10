namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>QCLR2009: DllImports that ILCompiler can't bind directly (anything but "libc", "libc.so" or "*").</summary>
public sealed class DllImportTests
{
    [Theory]
    [InlineData("c")]
    [InlineData("LIBC")]
    [InlineData("libc.so.6")]
    [InlineData("libm")]
    [InlineData("Libc")]
    public async Task OtherModuleNames_AreReported(string module)
    {
        var result = await Tier0.VerifyAsync($$"""
            using System.Runtime.InteropServices;
            static class P
            {
                [{|QCLR2009:DllImport("{{module}}")|}] static extern int F();
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains($"DllImport(\"{module}\") can't be linked", d.GetMessage());
        Assert.Contains("case-sensitive", d.GetMessage());
    }

    [Theory]
    [InlineData("libc")]
    [InlineData("libc.so")]
    [InlineData("*")]
    public async Task DirectModuleNames_AreSilent(string module) =>
        await Tier0.VerifyAsync($$"""
            using System.Runtime.InteropServices;
            static class P
            {
                [DllImport("{{module}}", EntryPoint = "getpid")] static extern int F();
            }
            """);

    [Fact]
    public async Task NamedArguments_AreInTheSpan_ButNotTheMessage()
    {
        var result = await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                [{|QCLR2009:DllImport("libm", EntryPoint = "sin")|}] static extern double Sin(double x);
            }
            """);

        Assert.StartsWith("DllImport(\"libm\") can't be linked", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task ExternLocalFunction_IsReported() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                static int M()
                {
                    [{|QCLR2009:DllImport("libfoo")|}] static extern int Foo();
                    [DllImport("libc")] static extern int Pid();
                    return Foo() + Pid();
                }
            }
            """);
}
