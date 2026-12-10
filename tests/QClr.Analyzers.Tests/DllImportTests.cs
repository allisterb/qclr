namespace QClr.Analyzers.Tests;

using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>
/// QCLR2009: DllImports that ILCompiler can't bind directly (anything but "libc", "libc.so", "*" or a module in
/// build_property.QClrNativeModules).
/// </summary>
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
            // SAFETY: test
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
            // SAFETY: test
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
            // SAFETY: test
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
            // SAFETY: test
            static class P
            {
                static int M()
                {
                    // SAFETY: test
                    [{|QCLR2009:DllImport("libfoo")|}] static extern int Foo();
                    // SAFETY: test
                    [DllImport("libc")] static extern int Pid();
                    return Foo() + Pid();
                }
            }
            """);

    // Task 0022: the SDK passes the QClrNativeSource modules as build_property.QClrNativeModules
    private static Dictionary<string, string> Modules(string value) => new() { ["build_property.QClrNativeModules"] = value };

    [Fact]
    public async Task DeclaredModule_IsSilent() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [DllImport("qclr_usbdi")] static extern int Open(int cls);
            }
            """, globalOptions: Modules("qclr_usbdi"));

    [Fact]
    public async Task UndeclaredModule_WithModulesDeclared_IsReported()
    {
        var result = await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [DllImport("qclr_usbdi")] static extern int Open(int cls);
                [{|QCLR2009:DllImport("usbdi")|}] static extern int Connect();
            }
            """, globalOptions: Modules("qclr_usbdi"));

        var message = Assert.Single(result.Analyzer).GetMessage();
        Assert.Contains("QClrNativeSource", message);
        Assert.Contains("Module=\"usbdi\"", message);
    }

    [Theory]
    [InlineData("QCLR_USBDI")]
    [InlineData("Qclr_usbdi")]
    [InlineData("LIBqclr_usbdi")]
    [InlineData("qclr_usbdi.SO")]
    [InlineData("libqclr_usbdi.so.2")]
    [InlineData("qclr_usbdi.so.so")]
    [InlineData("liblibqclr_usbdi")]
    [InlineData("qclr_usbdi.dll")]
    public async Task DeclaredModule_ComparesOrdinally(string module) =>
        await Tier0.VerifyAsync($$"""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [{|QCLR2009:DllImport("{{module}}")|}] static extern int Open(int cls);
            }
            """, globalOptions: Modules("qclr_usbdi"));

    // ILCompiler's Linux name variations: the name, without ".so", without "lib", without both
    [Theory]
    [InlineData("qclr_usbdi.so")]
    [InlineData("libqclr_usbdi")]
    [InlineData("libqclr_usbdi.so")]
    public async Task DeclaredModule_LinuxNameVariations_AreSilent(string module) =>
        await Tier0.VerifyAsync($$"""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [DllImport("{{module}}")] static extern int Open(int cls);
            }
            """, globalOptions: Modules("qclr_usbdi"));

    [Theory]
    [InlineData("qclr_usbdi.so")]
    [InlineData("libqclr_usbdi")]
    public async Task NameVariations_WithoutDeclaredModules_AreReported(string module) =>
        await Tier0.VerifyAsync($$"""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [{|QCLR2009:DllImport("{{module}}")|}] static extern int Open(int cls);
            }
            """);

    [Fact]
    public async Task SeveralModules_AreCommaSeparated_Trimmed_AndEmptyEntriesIgnored() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [DllImport("a")] static extern int A();
                [DllImport("b")] static extern int B();
                [{|QCLR2009:DllImport(" a ")|}] static extern int Padded();
                [{|QCLR2009:DllImport("c")|}] static extern int C();
            }
            """, globalOptions: Modules(" a , ,b"));

    // the editorconfig cuts a value at ';', so the SDK writes commas; a ';' is part of a name here
    [Fact]
    public async Task Semicolon_IsNotASeparator() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [{|QCLR2009:DllImport("a")|}] static extern int A();
                [{|QCLR2009:DllImport("b")|}] static extern int B();
            }
            """, globalOptions: Modules("a;b"));

    [Fact]
    public async Task Message_SuggestsTheItem_ForAModuleName()
    {
        var result = await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [{|QCLR2009:DllImport("qclr_Usb2")|}] static extern int F();
            }
            """);

        Assert.Contains("Declare <QClrNativeSource Include=\"….c\" Module=\"qclr_Usb2\" />", Assert.Single(result.Analyzer).GetMessage());
    }

    [Theory]
    [InlineData("libusbdi.so.2")]
    [InlineData("qclr-usb")]
    [InlineData("usb/di")]
    [InlineData("modül")]
    public async Task Message_DoesNotSuggestAModuleItCantDeclare(string module)
    {
        var result = await Tier0.VerifyAsync($$"""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [{|QCLR2009:DllImport("{{module}}")|}] static extern int F();
            }
            """);

        var message = Assert.Single(result.Analyzer).GetMessage();
        Assert.DoesNotContain("Module=", message);
        Assert.Contains("Import it from a QClrNativeSource module, or from \"libc\"", message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ")]
    public async Task NoDeclaredModules_OnlyLibcIsSilent(string? value) =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [DllImport("libc")] static extern int Pid();
                [{|QCLR2009:DllImport("qclr_usbdi")|}] static extern int Open(int cls);
            }
            """, globalOptions: value is null ? new Dictionary<string, string>() : Modules(value));

    [Fact]
    public async Task DeclaredModule_InExternLocalFunction_IsSilent() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                static int M()
                {
                    // SAFETY: test
                    [DllImport("qclr_usbdi")] static extern int Open(int cls);
                    // SAFETY: test
                    [{|QCLR2009:DllImport("libfoo")|}] static extern int Foo();
                    return Open(14) + Foo();
                }
            }
            """, globalOptions: Modules("qclr_usbdi"));

    [Theory]
    [InlineData("libc")]
    [InlineData("libc.so")]
    [InlineData("*")]
    public async Task LibcNames_StaySilent_WithModulesDeclared(string module) =>
        await Tier0.VerifyAsync($$"""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [DllImport("{{module}}", EntryPoint = "getpid")] static extern int F();
                [DllImport("qclr_usbdi")] static extern int Open(int cls);
            }
            """, globalOptions: Modules("qclr_usbdi"));

    [Fact]
    public async Task OtherBuildProperties_DoNotDeclareModules() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [{|QCLR2009:DllImport("qclr_usbdi")|}] static extern int Open(int cls);
            }
            """, globalOptions: new Dictionary<string, string> { ["build_property.QClrNativeLibraries"] = "qclr_usbdi" });
}
