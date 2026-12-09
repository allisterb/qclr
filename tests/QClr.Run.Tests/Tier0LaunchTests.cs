namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using QClr.Vsix;
using Xunit;

/// <summary>
/// QClr.Vsix's pure Tier 0 F5 logic (task 0019 step 3), compiled into this project from src/QClr.Vsix/Tier0Launch.cs:
/// project detection, value checks, the arguments file, reading qclr-run's output, and quoting.
/// </summary>
public sealed class Tier0LaunchTests
{
    private static string Project(string properties) =>
        $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <Import Project="..\..\..\..\src\QClr.Sdk\Sdk\Sdk.props" />
          <PropertyGroup>
            {properties}
            <OutputType>Exe</OutputType>
          </PropertyGroup>
        </Project>
        """;

    // Classify

    [Theory]
    [InlineData("<TargetFramework>netrt1.0</TargetFramework>")]
    [InlineData("<TargetFramework Condition=\"'$(Configuration)' == 'Debug'\">netrt1.0</TargetFramework>")]
    [InlineData("<TargetFramework >netrt1.0</TargetFramework>")]
    [InlineData("<TARGETFRAMEWORK>NETRT1.0</TARGETFRAMEWORK>")]
    [InlineData("<targetframework>NetRt1.0</targetframework>")]
    [InlineData("<TargetFramework>  netrt1.0 \r\n    </TargetFramework>")]
    [InlineData("<TargetFrameworks>netrt1.0</TargetFrameworks>")]
    [InlineData("<TargetFrameworks>netrt1.0;netrt1.0</TargetFrameworks>")]
    [InlineData("<TargetFrameworks>netrt1.0;NETRT1.0</TargetFrameworks>")]
    [InlineData("<TargetFrameworks>netrt1.0;</TargetFrameworks>")]
    [InlineData("<TargetFrameworks> ; netrt1.0 ; </TargetFrameworks>")]
    public void Classify_OnlyNetrt10_IsYes(string properties) =>
        Assert.Equal(Tier0Project.Yes, Tier0Launch.Classify(Project(properties), null));

    [Theory]
    [InlineData("<TargetFramework>net10.0</TargetFramework>")]
    [InlineData("<TargetFramework>netnano1.0</TargetFramework>")]
    [InlineData("<TargetFramework>netrt100</TargetFramework>")]
    // the moniker before 2026-12-09: the SDK no longer maps it
    [InlineData("<TargetFramework>netrt10</TargetFramework>")]
    [InlineData("<TargetFramework>netrt1.00</TargetFramework>")]
    [InlineData("<TargetFramework>netrt1</TargetFramework>")]
    [InlineData("<TargetFrameworks>net10.0;netnano1.0</TargetFrameworks>")]
    [InlineData("<TargetFrameworkVersion>netrt1.0</TargetFrameworkVersion>")]
    [InlineData("<TargetFrameworkIdentifier>netrt1.0</TargetFrameworkIdentifier>")]
    [InlineData("<TargetFramework />")]
    [InlineData("<RootNamespace>netrt1.0</RootNamespace>")]
    [InlineData("")]
    public void Classify_NoNetrt10_IsNo(string properties) =>
        Assert.Equal(Tier0Project.No, Tier0Launch.Classify(Project(properties), null));

    [Theory]
    [InlineData("<!-- <TargetFramework>netrt1.0</TargetFramework> --><TargetFramework>net10.0</TargetFramework>")]
    [InlineData("<!--\n  <TargetFramework>netrt1.0</TargetFramework>\n--><TargetFramework>net10.0</TargetFramework>")]
    [InlineData("<!-- a --><TargetFramework>net10.0</TargetFramework><!-- <TargetFramework>netrt1.0</TargetFramework> -->")]
    public void Classify_CommentedOutNetrt10_IsIgnored(string properties) =>
        Assert.Equal(Tier0Project.No, Tier0Launch.Classify(Project(properties), null));

    [Fact]
    public void Classify_CommentedOutOtherFramework_LeavesNetrt10Alone() =>
        Assert.Equal(Tier0Project.Yes, Tier0Launch.Classify(Project("<!-- <TargetFrameworks>netrt1.0;net10.0</TargetFrameworks> --><TargetFramework>netrt1.0</TargetFramework>"), null));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Classify_MultiTargetedWithNoFramework_NeedsFramework(string? framework) =>
        Assert.Equal(Tier0Project.NeedsFramework, Tier0Launch.Classify(Project("<TargetFrameworks>netrt1.0;netnano1.0</TargetFrameworks>"), framework));

    [Theory]
    [InlineData("netrt1.0")]
    [InlineData("NETRT1.0")]
    public void Classify_MultiTargetedWithNetrt10Chosen_IsYes(string framework) =>
        Assert.Equal(Tier0Project.Yes, Tier0Launch.Classify(Project("<TargetFrameworks>netrt1.0;netnano1.0</TargetFrameworks>"), framework));

    [Theory]
    [InlineData("netnano1.0")]
    [InlineData("net10.0")]
    public void Classify_MultiTargetedWithAnotherFrameworkChosen_IsNo(string framework) =>
        Assert.Equal(Tier0Project.No, Tier0Launch.Classify(Project("<TargetFrameworks>netrt1.0;netnano1.0</TargetFrameworks>"), framework));

    [Theory]
    [InlineData("netrt1.0")]
    [InlineData("net10.0")]
    public void Classify_FrameworkGivenButNoNetrt10InTheProject_IsNo(string framework) =>
        Assert.Equal(Tier0Project.No, Tier0Launch.Classify(Project("<TargetFramework>net10.0</TargetFramework>"), framework));

    [Fact]
    public void Classify_SingleNetrt10WithNetrt10Chosen_IsYes() =>
        Assert.Equal(Tier0Project.Yes, Tier0Launch.Classify(Project("<TargetFramework>netrt1.0</TargetFramework>"), "netrt1.0"));

    [Fact]
    public void Classify_ConditionalTargetFrameworkPair_NeedsFramework() =>
        Assert.Equal(Tier0Project.NeedsFramework,
                     Tier0Launch.Classify(Project("<TargetFramework Condition=\"'$(Rt)' == 'true'\">netrt1.0</TargetFramework>" +
                                                  "<TargetFramework Condition=\"'$(Rt)' != 'true'\">net10.0</TargetFramework>"), null));

    [Fact]
    public void Classify_ConditionalTargetFrameworkPairWithNetrt10Chosen_IsYes() =>
        Assert.Equal(Tier0Project.Yes,
                     Tier0Launch.Classify(Project("<TargetFramework Condition=\"'$(Rt)' == 'true'\">netrt1.0</TargetFramework>" +
                                                  "<TargetFramework Condition=\"'$(Rt)' != 'true'\">net10.0</TargetFramework>"), "netrt1.0"));

    [Fact]
    public void Classify_FrameworksAcrossPropertyGroups_AreCombined() =>
        Assert.Equal(Tier0Project.NeedsFramework,
                     Tier0Launch.Classify(Project("<TargetFramework>netrt1.0</TargetFramework></PropertyGroup><PropertyGroup><TargetFrameworks>netrt1.0;net10.0</TargetFrameworks>"), null));

    // ImportsQClrSdk

    [Theory]
    [InlineData(@"<Import Project=""..\..\..\..\src\QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Condition=""x"" Project=""..\..\src\QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""../../src/QClr.Sdk/Sdk/Sdk.props"" />")]
    [InlineData(@"<Import Project=""$(RepoRoot)src\QClr.Sdk/Sdk\Sdk.props"" />")]
    [InlineData(@"<import project=""..\qclr.sdk\sdk\SDK.PROPS""/>")]
    [InlineData(@"<Import Project = ""..\QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""C:\Projects\qflat\src\QClr.Sdk\Sdk\Sdk.props""></Import>")]
    [InlineData("<Import\n    Project=\"..\\QClr.Sdk\\Sdk\\Sdk.props\"\n    Condition=\"x\" />")]
    [InlineData(@"<Import Project='..\..\src\QClr.Sdk\Sdk\Sdk.props' />")]
    [InlineData(@"<Import Condition=""'$(X)' == ''"" Project='../QClr.Sdk/Sdk/Sdk.props' />")]
    [InlineData(@"<Import Project=""QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project='QClr.Sdk/Sdk/Sdk.props' />")]
    [InlineData(@"<Import Project=""$(Root)QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""C:/x/QClr.Sdk/Sdk/Sdk.props"" />")]
    [InlineData(@"<Import Project=""C:\x y\QClr.Sdk\Sdk\Sdk.props"" />")]
    public void ImportsQClrSdk_SdkPropsByPath_IsTrue(string import) =>
        Assert.True(Tier0Launch.ImportsQClrSdk($"<Project>{import}</Project>"));

    [Theory]
    [InlineData(@"<!-- <Import Project=""..\QClr.Sdk\Sdk\Sdk.props"" /> -->")]
    [InlineData("<!--\n<Import Project=\"..\\QClr.Sdk\\Sdk\\Sdk.props\" />\n-->")]
    [InlineData(@"<Import Project=""..\QClr.Sdk\Sdk\Sdk.targets"" />")]
    [InlineData(@"<Import Project=""..\Microsoft.NET.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""..\QClr.Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""..\QClr.Sdk\Sdk\Sdk.props.user"" />")]
    [InlineData(@"<Import Project=""Sdk.props"" Sdk=""QClr.Sdk"" />")]
    [InlineData(@"<None Include=""..\QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""..\MyQClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project='..\MyQClr.Sdk\Sdk\Sdk.props' />")]
    [InlineData(@"<Import Project=""..\My.QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""..\My-QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""..\My_QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""..\2QClr.Sdk\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project=""..\QClr.SdkX\Sdk\Sdk.props"" />")]
    [InlineData(@"<Import Project='..\QClr.Sdk\Sdk\Sdk.targets' />")]
    [InlineData(@"<!-- <Import Project='..\QClr.Sdk\Sdk\Sdk.props' /> -->")]
    [InlineData("")]
    public void ImportsQClrSdk_AnythingElse_IsFalse(string import) =>
        Assert.False(Tier0Launch.ImportsQClrSdk($"<Project Sdk=\"Microsoft.NET.Sdk\">{import}</Project>"));

    // Name

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Name_NullOrEmpty_IsNull(string? value) => Assert.Null(Tier0Launch.Name(value, "target"));

    [Theory]
    [InlineData("qemu")]
    [InlineData("Debug")]
    [InlineData("pi4")]
    [InlineData("1st")]
    [InlineData("my-target_1.x+y")]
    [InlineData("a")]
    [InlineData("a-")]
    public void Name_ValidName_IsReturned(string value) => Assert.Equal(value, Tier0Launch.Name(value, "target"));

    [Theory]
    [InlineData("-x")]
    [InlineData(".hidden")]
    [InlineData("_x")]
    [InlineData("+x")]
    [InlineData("a b")]
    [InlineData(" a")]
    [InlineData("a ")]
    [InlineData("a;b")]
    [InlineData("a=b")]
    [InlineData("a\"b")]
    [InlineData("a'b")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("$(x)")]
    [InlineData("qemu\n")]
    [InlineData("qemu\r\n")]
    [InlineData("qe\nmu")]
    [InlineData("é")]
    [InlineData("qemü")]
    public void Name_Invalid_IsRefused(string value)
    {
        var e = Assert.Throws<InvalidOperationException>(() => Tier0Launch.Name(value, "The launch profile's target"));

        Assert.Equal($"The launch profile's target '{value}' must be a name ([A-Za-z0-9._+-], starting with a letter or digit).", e.Message);
    }

    // Arguments

    [Fact]
    public void Arguments_OrdinaryValues_PassInOrder()
    {
        string[] values = ["2000", "a b", "say \"hi\"", "'x'", @"C:\x\", "grüße", "日本", "😀", "$HOME;*", " ", "\u00a0"];

        Assert.Equal(values, Tier0Launch.Arguments(values));
    }

    public static TheoryData<string[]> WithAnEmptyArgument => new()
    {
        new[] { "" },
        new[] { "", "a" },
        new[] { "a", "", "b" },
        new[] { "a", "" },
    };

    [Theory]
    [MemberData(nameof(WithAnEmptyArgument))]
    public void Arguments_Empty_IsRefused(string[] values)
    {
        var e = Assert.Throws<InvalidOperationException>(() => Tier0Launch.Arguments(values));

        Assert.Equal("A launch profile argument is empty: QNX would drop it and every argument after it.", e.Message);
    }

    [Fact]
    public void Arguments_None_IsEmpty() => Assert.Empty(Tier0Launch.Arguments([]));

    [Theory]
    [InlineData("a\rb", "a\\rb")]
    [InlineData("a\nb", "a\\nb")]
    [InlineData("a\r\n", "a\\r\\n")]
    [InlineData("a\tb", "a\tb")]
    [InlineData("a\0b", "a\0b")]
    [InlineData("\u001b[31m", "\u001b[31m")]
    [InlineData("\u0085", "\u0085")]
    public void Arguments_ControlCharacter_IsRefused(string value, string shown)
    {
        var e = Assert.Throws<InvalidOperationException>(() => Tier0Launch.Arguments(["ok", value]));

        Assert.Equal($"The launch profile argument '{shown}' contains a control character, which can't reach a Tier 0 program.", e.Message);
        Assert.DoesNotContain('\r', e.Message);
        Assert.DoesNotContain('\n', e.Message);
    }

    // ArgumentsFileText

    [Fact]
    public void ArgumentsFileText_None_IsEmpty() => Assert.Equal("", Tier0Launch.ArgumentsFileText([]));

    [Fact]
    public void ArgumentsFileText_IsOneArgumentPerLfEndedLine() => Assert.Equal("a\nb c\n", Tier0Launch.ArgumentsFileText(["a", "b c"]));

    public static TheoryData<string[]> RoundTripArguments => new()
    {
        Array.Empty<string>(),
        new[] { "a" },
        new[] { "a", "b c" },
        new[] { "2000", "say \"hi\"", "'x'", @"C:\x\ y\", "$HOME;*|&", "--", "@rsp", "--target" },
        new[] { "grüße", "ελληνικά", "日本", "😀" },
        new[] { "  padded  " },
        new[] { "" },
        new[] { "", "a" },
        new[] { "a", "" },
        new[] { "a", "", "b" },
    };

    [Theory]
    [MemberData(nameof(RoundTripArguments))]
    public void ArgumentsFileText_RoundTripsThroughProgramArgumentsFile(string[] arguments)
    {
        using var temp = new TempFolder();
        var path = temp.Combine("args.txt");
        File.WriteAllText(path, Tier0Launch.ArgumentsFileText(arguments), new System.Text.UTF8Encoding(false));

        Assert.Equal(arguments, Program.ArgumentsFile(path));
    }

    [Fact]
    public void ArgumentsFileText_RoundTripsWithAUtf8Bom()
    {
        using var temp = new TempFolder();
        var path = temp.Combine("args.txt");
        File.WriteAllText(path, Tier0Launch.ArgumentsFileText(["a", "grüße"]), new System.Text.UTF8Encoding(true));

        Assert.Equal(["a", "grüße"], Program.ArgumentsFile(path));
    }

    // ReadOutput

    private const string Remote = "/tmp/qclr-debug-0123456789abcdef0123456789abcdef-App";

    private static readonly string[] BuildOutput =
    [
        "  Determining projects to restore...",
        "  All projects are up-to-date for restore.",
        @"  App -> C:\a b\bin\Debug\netrt1.0\App.dll",
        @"  [qclr-run] gdb options: C:\a b\obj\Debug\netrt1.0\qclr-gdb.xml (target qemu, qconn 192.168.8.202:8000, x86_64)",
        "  [qclr-run] remote program: " + Remote,
        @"  [qclr-run] in VS's Command Window: Debug.MIDebugLaunch /Executable:""C:\a b\bin\Debug\netrt1.0\qnx\x86_64\App"" /OptionsFile:""C:\a b\obj\Debug\netrt1.0\qclr-gdb.xml""",
        "",
        "Build succeeded.",
        "    0 Warning(s)",
        "    0 Error(s)",
    ];

    [Fact]
    public void ReadOutput_SuccessfulBuild_GivesTheOptionsTargetAndRemote()
    {
        var (options, remote, target, error) = Tier0Launch.ReadOutput(BuildOutput);

        Assert.Equal(@"C:\a b\obj\Debug\netrt1.0\qclr-gdb.xml", options);
        Assert.Equal(Remote, remote);
        Assert.Equal("qemu", target);
        Assert.Null(error);
    }

    [Fact]
    public void ReadOutput_UnindentedLines_AreReadToo()
    {
        var (options, remote, target, _) = Tier0Launch.ReadOutput(
            [@"[qclr-run] gdb options: C:\o\qclr-gdb.xml (target pi, qconn pi.local:8100, aarch64)", "[qclr-run] remote program: " + Remote]);

        Assert.Equal((@"C:\o\qclr-gdb.xml", Remote, "pi"), (options, remote, target));
    }

    [Fact]
    public void ReadOutput_TargetWithDotsAndDashes_IsWhole()
    {
        var (_, _, target, _) = Tier0Launch.ReadOutput([@"  [qclr-run] gdb options: C:\o.xml (target my-pi.4+x, qconn 10.0.0.2:8000, aarch64)"]);

        Assert.Equal("my-pi.4+x", target);
    }

    [Fact]
    public void ReadOutput_NoLines_IsAllNull() => Assert.Equal(default((string?, string?, string?, string?)), Tier0Launch.ReadOutput([]));

    [Fact]
    public void ReadOutput_UnrelatedLines_AreAllNull() =>
        Assert.Equal(default((string?, string?, string?, string?)), Tier0Launch.ReadOutput(["  Determining projects to restore...", "Build succeeded.", "    0 Error(s)"]));

    [Fact]
    public void ReadOutput_MsBuildError_IsTheCodeAndMessageWithoutTheProject()
    {
        var (options, _, _, error) = Tier0Launch.ReadOutput(
        [
            "  Determining projects to restore...",
            @"C:\x\QClr.Native.targets(345,5): error QCLR1069: Debugging a Tier 0 program needs a Debug build, not Release. [C:\p\App.csproj]",
            "",
            "Build FAILED.",
        ]);

        Assert.Equal("QCLR1069: Debugging a Tier 0 program needs a Debug build, not Release.", error);
        Assert.Null(options);
    }

    [Fact]
    public void ReadOutput_QclrRunError_IsTheCodeAndMessageWithoutTheProject()
    {
        var (_, _, _, error) = Tier0Launch.ReadOutput(
            [@"  qclr-run : error QCLR1040: no QNX target: give --target, set QCLR_TARGET or add a default [C:\p\App.csproj]"]);

        Assert.Equal("QCLR1040: no QNX target: give --target, set QCLR_TARGET or add a default", error);
    }

    [Fact]
    public void ReadOutput_ErrorWithoutAProject_IsKeptWhole() =>
        Assert.Equal("QCLR1069: no qclr-gdb at C:\\t\\qclr-gdb.exe", Tier0Launch.ReadOutput(["qclr-run : error QCLR1069: no qclr-gdb at C:\\t\\qclr-gdb.exe"]).FirstError);

    [Fact]
    public void ReadOutput_SeveralErrors_GivesTheFirst()
    {
        var (_, _, _, error) = Tier0Launch.ReadOutput(
        [
            @"C:\p\Program.cs(3,1): error CS0103: The name 'x' does not exist in the current context [C:\p\App.csproj]",
            @"C:\x\QClr.Native.targets(345,5): error QCLR1069: Debugging a Tier 0 program needs a Debug build [C:\p\App.csproj]",
            "Build FAILED.",
            @"C:\p\Program.cs(3,1): error CS0103: The name 'x' does not exist in the current context [C:\p\App.csproj]",
        ]);

        Assert.Equal("CS0103: The name 'x' does not exist in the current context", error);
    }

    [Theory]
    [InlineData(@"C:\Program Files\dotnet\sdk\10.0.100\Sdks\Microsoft.NET.Sdk\targets\Microsoft.NET.TargetFrameworkInference.targets(166,5): error NETSDK1045: The current .NET SDK does not support targeting netrt1.0. [C:\p\App.csproj]",
                "NETSDK1045: The current .NET SDK does not support targeting netrt1.0.")]
    [InlineData(@"C:\p\App.csproj : error NU1101: Unable to find package QClr.Rt. [C:\p\App.csproj]", "NU1101: Unable to find package QClr.Rt.")]
    [InlineData(@"MSBUILD : error MSB1009: Project file does not exist.", "MSB1009: Project file does not exist.")]
    [InlineData(@"C:\p\App.csproj(12,3): error MSB4019: The imported project ""C:\x\Sdk.props"" was not found. [C:\p\App.csproj]",
                @"MSB4019: The imported project ""C:\x\Sdk.props"" was not found.")]
    public void ReadOutput_OtherToolErrors_AreRead(string line, string expected) =>
        Assert.Equal(expected, Tier0Launch.ReadOutput([line]).FirstError);

    [Theory]
    [InlineData(@"qclr-run : error: unknown option --x [C:\p\App.csproj]", "unknown option --x")]
    [InlineData("qclr-run : error: unknown option --x", "unknown option --x")]
    [InlineData(@"  qclr-run : error: --app-name '-App' must be [A-Za-z0-9._+-] [C:\p\App.csproj]", "--app-name '-App' must be [A-Za-z0-9._+-]")]
    [InlineData(@"C:\p\App.csproj : error : something [C:\p\App.csproj]", "something")]
    [InlineData(@"C:\p\App.csproj : error : something", "something")]
    [InlineData("error: at the start", "at the start")]
    [InlineData(@"C:\x\QClr.Native.targets(345,5):error QCLR1069: no space before it [C:\p\App.csproj]", "QCLR1069: no space before it")]
    public void ReadOutput_UncodedErrors_AreTheMessageAlone(string line, string expected) =>
        Assert.Equal(expected, Tier0Launch.ReadOutput([line]).FirstError);

    [Theory]
    [InlineData(@"C:\p\Program.cs(3,1): error IDE0001: Name can be simplified [C:\p\App.csproj]", "IDE0001: Name can be simplified")]
    [InlineData(@"C:\p\Program.cs(3,1): error VSTHRD010: Invoke on the main thread [C:\p\App.csproj]", "VSTHRD010: Invoke on the main thread")]
    [InlineData(@"C:\p\App.csproj : error NU1101 : Unable to find package X. [C:\p\App.csproj]", "NU1101: Unable to find package X.")]
    [InlineData(@"C:\x\QClr.Native.targets(345,5): error QCLR1069: brackets [inside] the message [C:\p\App.csproj]", "QCLR1069: brackets [inside] the message")]
    public void ReadOutput_AnyUpperCaseCode_IsKept(string line, string expected) =>
        Assert.Equal(expected, Tier0Launch.ReadOutput([line]).FirstError);

    [Fact]
    public void ReadOutput_UncodedErrorAfterAnOptionsLine_IsStillRead()
    {
        var (options, _, _, error) = Tier0Launch.ReadOutput(
            [@"  [qclr-run] gdb options: C:\o.xml (target qemu, qconn h:1, x86_64)", @"qclr-run : error: unknown option --x [C:\p\App.csproj]"]);

        Assert.Equal((@"C:\o.xml", "unknown option --x"), (options, error));
    }

    [Theory]
    [InlineData(@"C:\p\Program.cs(3,1): warning CS0168: The variable 'e' is declared but never used [C:\p\App.csproj]")]
    [InlineData(@"C:\x\QClr.Native.targets(10,5): warning QCLR1050: something [C:\p\App.csproj]")]
    [InlineData("    0 Error(s)")]
    [InlineData("    0 Warning(s)")]
    [InlineData("    1 error(s)")]
    [InlineData("Build succeeded with 0 error(s) in 1.2s")]
    [InlineData("  3 errors: see above")]
    [InlineData("  terror: not an error")]
    [InlineData(@"  App -> C:\error\bin\App.dll")]
    [InlineData("Build FAILED.")]
    [InlineData(@"C:\p\x.cs(1,1): warning X1: the error: y [p]")]
    [InlineData(@"C:\p\x.cs(1,1): warning CS1: an error CS2: z")]
    [InlineData("warning: the error: y")]
    [InlineData(@"C:\p\App.csproj : warning : an error NU1101: z [p]")]
    [InlineData(@"C:\p\x.cs(1,1):warning X1: the error: y")]
    [InlineData("qclr-run : error:")]
    [InlineData("qclr-run : error:   ")]
    [InlineData(@"C:\x\QClr.Native.targets(1,1): error QCLR1069:")]
    public void ReadOutput_WarningsAndSummaries_AreNotErrors(string line) => Assert.Null(Tier0Launch.ReadOutput([line]).FirstError);

    [Fact]
    public void ReadOutput_WarningMentioningAnError_IsSkippedForTheNextRealError()
    {
        var (_, _, _, error) = Tier0Launch.ReadOutput(
        [
            @"C:\p\x.cs(1,1): warning X1: the error: y [p]",
            @"C:\p\x.cs(2,1): warning CS1: an error CS2: z [p]",
            @"C:\p\Program.cs(3,1): error CS0103: The name 'x' does not exist in the current context [C:\p\App.csproj]",
        ]);

        Assert.Equal("CS0103: The name 'x' does not exist in the current context", error);
    }

    [Fact]
    public void ReadOutput_ErrorMentioningAWarning_IsStillAnError() =>
        Assert.Equal("CS0103: see warning X1: y", Tier0Launch.ReadOutput([@"C:\p\Program.cs(3,1): error CS0103: see warning X1: y [p]"]).FirstError);

    [Fact]
    public void ReadOutput_EmptyErrors_AreSkippedForTheNextError()
    {
        var (_, _, _, error) = Tier0Launch.ReadOutput(
            ["qclr-run : error:", @"C:\x\QClr.Native.targets(1,1): error QCLR1069:  ", @"qclr-run : error: unknown option --x [C:\p\App.csproj]"]);

        Assert.Equal("unknown option --x", error);
    }

    [Fact]
    public void ReadOutput_RepeatedOptionsLines_KeepTheFirst()
    {
        var (options, remote, target, _) = Tier0Launch.ReadOutput(
        [
            @"[qclr-run] gdb options: C:\first.xml (target a, qconn h:1, x86_64)",
            "[qclr-run] remote program: /tmp/qclr-debug-0123456789abcdef0123456789abcdef-A",
            @"[qclr-run] gdb options: C:\second.xml (target b, qconn h:1, x86_64)",
            "[qclr-run] remote program: /tmp/qclr-debug-ffffffffffffffffffffffffffffffff-B",
        ]);

        Assert.Equal((@"C:\first.xml", "/tmp/qclr-debug-0123456789abcdef0123456789abcdef-A", "a"), (options, remote, target));
    }

    [Fact]
    public void ReadOutput_TheRealGdbOptionsOutput_IsRead()
    {
        // qclr-run's own lines, as gdb-options prints them (ProgramTests checks the format)
        var remote = GdbLaunchOptions.RemotePath("App", Guid.NewGuid().ToString("N"));
        var lines = new List<string>
        {
            @"[qclr-run] gdb options: C:\my obj\options.xml (target pi, qconn 192.0.2.1:8000, x86_64)",
            $"[qclr-run] remote program: {remote}",
        };

        var (options, read, target, _) = Tier0Launch.ReadOutput(lines);

        Assert.Equal((@"C:\my obj\options.xml", remote, "pi"), (options, read, target));
        Assert.True(GdbLaunchOptions.IsRemotePath(read!));
    }

    // MsBuildEscape and WindowsArgument

    [Theory]
    [InlineData("", "")]
    [InlineData(@"C:\a b\x", @"C:\a b\x")]
    [InlineData("a;b", "a%3Bb")]
    [InlineData("a,b", "a%2Cb")]
    [InlineData("100%", "100%25")]
    [InlineData("%3B", "%253B")]
    [InlineData("%;", "%25%3B")]
    [InlineData(@"C:\q;1,2%x\", @"C:\q%3B1%2C2%25x\")]
    public void MsBuildEscape_EscapesPercentFirstThenSemicolonAndComma(string value, string expected) =>
        Assert.Equal(expected, Tier0Launch.MsBuildEscape(value));

    [Theory]
    [MemberData(nameof(GdbLaunchOptionsTests.WindowsValues), MemberType = typeof(GdbLaunchOptionsTests))]
    public void WindowsArgument_AgreesWithGdbLaunchOptions(string value) =>
        Assert.Equal(GdbLaunchOptions.WindowsArgument(value), Tier0Launch.WindowsArgument(value));

    [Theory]
    [MemberData(nameof(GdbLaunchOptionsTests.WindowsValues), MemberType = typeof(GdbLaunchOptionsTests))]
    public void WindowsArgument_RoundTripsThroughCommandLineToArgvW(string value)
    {
        GdbLaunchOptionsTests.RequireWindows();

        Assert.Equal(["prog", value, "next"], GdbLaunchOptionsTests.CommandLineToArgv("prog " + Tier0Launch.WindowsArgument(value) + " next"));
    }
}
