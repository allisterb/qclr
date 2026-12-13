namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// qclr-run's command line, for errors that come before any connection. Every target here has an empty known_hosts
/// file, so a test that reached TargetSession.Connect would fail at once ("has no key") instead of touching the network.
/// Console output is captured, so this shares the non-parallel collection with the environment tests.
/// </summary>
[Collection(EnvironmentCollection.Name)]
public sealed class ProgramTests : IDisposable
{
    private readonly EnvironmentScope environment = new();

    private readonly TempFolder temp = new();

    private readonly string targetsFile;

    public ProgramTests()
    {
        targetsFile = temp.Combine("targets.json");
        temp.File("known_hosts", "");
        EnvironmentScope.Set("QCLR_TARGETS_FILE", targetsFile);
    }

    public void Dispose()
    {
        temp.Dispose();
        environment.Dispose();
    }

    private void AddTarget(string name, bool isDefault)
    {
        var store = TargetStore.Load(targetsFile);
        store.Put(new Target(name, "192.0.2.1", 22, "root", temp.Combine("no-key"), temp.Combine("known_hosts"), "x86_64", "/tmp/qclr", isDefault));
        store.Save();
    }

    private static async Task<(int Code, string Out, string Error)> RunTool(params string[] args)
    {
        var (oldOut, oldError) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try { return (await Program.Main(args), output.ToString(), error.ToString()); }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }

    private string AppFile() => temp.File("App.pe", "pe");

    private string Interpreter()
    {
        temp.File(Path.Combine("nanoclr-x86_64", "bin", Runner.NanoClrRunner), "runner");
        temp.File(Path.Combine("nanoclr-x86_64", "lib", "nanoFramework.nanoCLR.so"), "library");
        return temp.Combine("nanoclr-{arch}");
    }

    [Fact]
    public async Task Main_NoArguments_PrintsUsageAndExits125()
    {
        var (code, output, _) = await RunTool();

        Assert.Equal(Program.ToolError, code);
        Assert.Equal(125, code);
        Assert.Contains("qclr-run run", output);
    }

    [Fact]
    public async Task Main_Help_PrintsUsageAndExits0()
    {
        var (code, output, _) = await RunTool("--help");

        Assert.Equal(0, code);
        Assert.Contains("The posix nanoCLR runner exits 0", output);
    }

    [Fact]
    public async Task Main_UnknownCommand_PrintsACanonicalErrorAndExits125()
    {
        var (code, _, error) = await RunTool("frob");

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error: unknown command 'frob' (qclr-run --help)", error.Trim());
    }

    [Fact]
    public async Task Run_NoTargetAndNoDefault_IsQclr1040()
    {
        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", AppFile());

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1040: ", error);
    }

    [Fact]
    public async Task Run_UnknownTarget_IsQclr1044()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--target", "nope", AppFile());

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1044: target 'nope'", error);
    }

    [Fact]
    public async Task Run_UnknownQclrTarget_IsQclr1044()
    {
        AddTarget("pi", isDefault: true);
        EnvironmentScope.Set("QCLR_TARGET", "gone");

        var (_, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", AppFile());

        Assert.StartsWith("qclr-run : error QCLR1044: target 'gone'", error);
    }

    [Fact]
    public async Task Run_NoInterpreter_IsQclr1042()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", AppFile());

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1042: no nanoCLR interpreter", error);
    }

    [Fact]
    public async Task Run_InterpreterFolderMissingTheRunner_IsQclr1042NamingTheExpandedPath()
    {
        AddTarget("pi", isDefault: true);

        var (_, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", temp.Combine("build-{arch}"), AppFile());

        Assert.StartsWith("qclr-run : error QCLR1042: ", error);
        Assert.Contains(temp.Combine("build-x86_64"), error);
    }

    [Theory]
    [InlineData("A=x\ny")]
    [InlineData("lower=x")]
    [InlineData("NOVALUE")]
    public async Task Run_BadEnvironmentValue_IsQclr1043(string assignment)
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), "--env", assignment, AppFile());

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: ", error);
    }

    [Fact]
    public async Task Deploy_WithProgramArguments_IsQclr1043()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("deploy", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(), "--", "arg");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: deploy takes no program arguments", error);
    }

    [Theory]
    [InlineData("../App.pe")]
    [InlineData("-x.pe")]
    public async Task Run_DeployPathRefused_FailsBeforeConnecting(string relative)
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile() + "|" + relative);

        Assert.Equal(125, code);
        Assert.Contains("deploy path", error);
    }

    [Fact]
    public async Task Run_MonoWithoutTheAppDll_IsRefused()
    {
        AddTarget("pi", isDefault: true);
        temp.File(Path.Combine("mono", Runner.MonoRunner), "");
        temp.File(Path.Combine("mono", "lib", "System.Private.CoreLib.dll"), "");
        temp.File(Path.Combine("mono", Program.MonoRuntimeMarker), "");

        var (code, _, error) = await RunTool("run", "--runtime", "mono", "--app-name", "App", "--mono-runtime", temp.Combine("mono"), temp.File("Other.dll", ""));

        Assert.Equal(125, code);
        Assert.Contains("no App.dll", error);
    }

    [Fact]
    public async Task Run_MonoRuntimeWithoutTheMarker_IsQclr1042()
    {
        AddTarget("pi", isDefault: true);
        temp.File(Path.Combine("mono", Runner.MonoRunner), "");
        temp.File(Path.Combine("mono", "lib", "System.Private.CoreLib.dll"), "");

        var (_, _, error) = await RunTool("run", "--runtime", "mono", "--app-name", "App", "--mono-runtime", temp.Combine("mono"), temp.File("App.dll", ""));

        Assert.StartsWith("qclr-run : error QCLR1042: ", error);
        Assert.Contains(Program.MonoRuntimeMarker, error);
    }

    [Fact]
    public async Task Run_MonoAppWithItsOwnCoreLib_IsRefused()
    {
        AddTarget("pi", isDefault: true);
        temp.File(Path.Combine("mono", Runner.MonoRunner), "");
        temp.File(Path.Combine("mono", "lib", "System.Private.CoreLib.dll"), "");
        temp.File(Path.Combine("mono", Program.MonoRuntimeMarker), "");

        var (_, _, error) = await RunTool("run", "--runtime", "mono", "--app-name", "App", "--mono-runtime", temp.Combine("mono"),
                                       temp.File("App.dll", ""), temp.File("System.Private.CoreLib.dll", ""));

        Assert.Contains("own System.Private.CoreLib.dll", error);
    }

    [Fact]
    public async Task Run_UnknownOption_IsRefused()
    {
        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--colour", "blue");

        Assert.Equal(125, code);
        Assert.Contains("unknown option --colour", error);
    }

    [Fact]
    public async Task Run_ResponseFileHoldsTheCommand()
    {
        var rsp = temp.File("qclr-run.rsp", string.Join("\r\n", "run", "--runtime", "nanoclr", "--app-name", "App", "--target", "nope", AppFile()) + "\r\n");

        var (code, _, error) = await RunTool("@" + rsp, "--");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1044: target 'nope'", error);
    }

    [Fact]
    public async Task Run_KnownTargetWithoutAHostKey_StopsBeforeConnecting()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile());

        Assert.Equal(125, code);
        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_NanoClrWithProgramArguments_IsQclr1043BeforeConnecting()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(), "--", "arg");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: the posix nanoCLR runner takes no program arguments", error);
        Assert.DoesNotContain("has no key", error);
    }

    [Fact]
    public async Task Run_NanoClrWithAnEmptyArgumentList_IsAccepted()
    {
        AddTarget("pi", isDefault: true);

        var (_, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(), "--");

        Assert.Contains("has no key in", error);
    }

    // The deploy set's refusals, end to end (DeploySetTests calls Program.DeploySet directly): they come before connecting

    private async Task<string> RunWithFiles(params string[] files)
    {
        AddTarget("pi", isDefault: true);
        var (code, _, error) = await RunTool(["run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), .. files]);
        Assert.Equal(125, code);
        return error;
    }

    [Fact]
    public async Task DeploySet_DifferentFilesAtOnePath_IsRefusedNamingBoth()
    {
        var one = temp.File(Path.Combine("a", "App.pe"), "one");
        var two = temp.File(Path.Combine("b", "Other.pe"), "two");

        var error = await RunWithFiles(one, two + "|App.pe");

        Assert.StartsWith("qclr-run : error: the deploy set has different files at App.pe: ", error);
        Assert.Contains(one, error);
        Assert.Contains(two, error);
    }

    [Theory]
    [InlineData("run.sh")]
    [InlineData("RUN.SH")]
    [InlineData("run.pid")]
    [InlineData("Run.Pid")]
    [InlineData(".qclr-manifest")]
    [InlineData(".qclr-root")]
    [InlineData(".QCLR-Root")]
    public async Task DeploySet_ReservedTopLevelName_IsRefused(string name)
    {
        var error = await RunWithFiles(AppFile(), temp.File("x", "content") + "|" + name);

        Assert.StartsWith($"qclr-run : error: the deploy set has {name} (", error);
        Assert.Contains("a name qclr-run keeps for its own file", error);
    }

    [Fact]
    public async Task Deploy_ReservedName_IsRefusedToo()
    {
        AddTarget("pi", isDefault: true);

        var (_, _, error) = await RunTool("deploy", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(), temp.File("x", "") + "|run.sh");

        Assert.Contains("a name qclr-run keeps for its own file", error);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("remove", "pi")]
    [InlineData("default", "qemu")]
    [InlineData("resolve")]
    [InlineData("resolve", "pi")]
    public async Task TargetSubcommand_UnknownOption_IsRefusedAndTheFileIsUnchanged(params string[] command)
    {
        AddTarget("pi", isDefault: true);
        AddTarget("qemu", isDefault: false);
        var before = File.ReadAllBytes(targetsFile);

        var (code, output, error) = await RunTool(["target", .. command, "--target-file", temp.Combine("other.json")]);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error: unknown option --target-file", error.Trim());
        Assert.Equal("", output);
        Assert.Equal(before, File.ReadAllBytes(targetsFile));
        Assert.False(File.Exists(temp.Combine("other.json")));
    }

    // --native-file (task 0012); the targets here are x86_64

    private string MonoRuntime()
    {
        temp.File(Path.Combine("mono", Runner.MonoRunner), "");
        temp.File(Path.Combine("mono", "lib", "System.Private.CoreLib.dll"), "");
        temp.File(Path.Combine("mono", Program.MonoRuntimeMarker), "");
        return temp.Combine("mono");
    }

    private async Task<(int Code, string Error)> RunMono(params string[] extra)
    {
        AddTarget("pi", isDefault: true);
        var (code, _, error) = await RunTool(["run", "--runtime", "mono", "--app-name", "App", "--mono-runtime", MonoRuntime(), temp.File("App.dll", "dll"), .. extra]);
        return (code, error);
    }

    [Fact]
    public async Task Run_NativeFileWithNanoClr_IsQclr1043BeforeConnecting()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(),
                                             "--native-file", "x86_64|" + Fixtures.Path("x86_64", "libqclrb.so.1"));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: --native-file is for Mono apps", error);
    }

    [Theory]
    [InlineData("arm|C:/x.so")]
    [InlineData("x86_64")]
    [InlineData("nonsense")]
    public async Task Run_MalformedNativeFileWithNanoClr_IsQclr1043NotQclr1049(string spec)
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(), "--native-file", spec);

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: --native-file is for Mono apps", error);
    }

    [Fact]
    public async Task Deploy_NativeFileWithNanoClr_IsQclr1043Too()
    {
        AddTarget("pi", isDefault: true);

        var (_, _, error) = await RunTool("deploy", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(),
                                          "--native-file", "x86_64|" + Fixtures.Path("x86_64", "libqclrb.so.1"));

        Assert.StartsWith("qclr-run : error QCLR1043: --native-file is for Mono apps", error);
    }

    [Theory]
    [InlineData("arm|C:/x.so")]
    [InlineData("x86_64")]
    [InlineData("x86_64|")]
    public async Task Run_BadNativeFileSpec_IsQclr1049(string spec)
    {
        var (code, error) = await RunMono("--native-file", spec);

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1049: --native-file", error);
    }

    [Fact]
    public async Task Run_NativeFilesForAnotherArchOnly_IsQclr1049()
    {
        var (_, error) = await RunMono("--native-file", "aarch64|" + Fixtures.Path("aarch64", "libqclrb.so.1"));

        Assert.Equal("qclr-run : error QCLR1049: the native libraries are for aarch64 only, not the target's x86_64", error.Trim());
    }

    [Fact]
    public async Task Run_ArchOption_ChoosesTheNativeSet()
    {
        var (_, error) = await RunMono("--arch", "aarch64", "--native-file", "aarch64|" + Fixtures.Path("aarch64", "libqclrb.so.1"),
                                       "--native-file", "x86_64|" + temp.Combine("never-read.so"));

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_WrongMachineNativeFile_IsQclr1049()
    {
        var path = Fixtures.Path("aarch64", "libqclrb.so.1");

        var (_, error) = await RunMono("--native-file", "x86_64|" + path);

        Assert.Equal($"qclr-run : error QCLR1049: {path} is built for aarch64, but its item says x86_64", error.Trim());
    }

    [Fact]
    public async Task Run_NativeLibraryAndAnAppFileAtTheSamePath_AreADeploySetConflict()
    {
        var other = temp.File("other.so", "not the library");

        var (code, error) = await RunMono(other + "|native/libqclrb.so.1", "--native-file", "x86_64|" + Fixtures.Path("x86_64", "libqclrb.so.1"));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error: the deploy set has different files at native/libqclrb.so.1: ", error);
        Assert.Contains(other, error);
        Assert.Contains(Fixtures.Path("x86_64", "libqclrb.so.1"), error);
    }

    [Fact]
    public async Task Run_TwoNativeFilesUnderOneName_AreADeploySetConflict()
    {
        var (_, error) = await RunMono("--native-file", "x86_64|" + Fixtures.Path("x86_64", "libqclra-plain.so.1"),
                                       "--native-file", "x86_64|" + Fixtures.Path("x86_64", "libqclra-runpath.so.1"));

        Assert.StartsWith("qclr-run : error: the deploy set has different files at native/libqclra.so.1: ", error);
    }

    [Fact]
    public async Task Run_RPathNativeFile_WarnsOnStderrAndGoesOn()
    {
        var path = Fixtures.Path("x86_64", "libqclra-rpath.so.1");

        var (_, error) = await RunMono("--native-file", "x86_64|" + path + "|libqclra.so", "--native-file", "x86_64|" + Fixtures.Path("x86_64", "libqclrb.so.1"));

        Assert.Contains($"[qclr-run] warning: {path} has DT_RPATH /tmp/qclr-ne0/rp,", error);
        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_NativeLibraryNamedLikeAReservedFile_IsAllowedBecauseItIsInNative()
    {
        var (_, error) = await RunMono("--native-file", "x86_64|" + Fixtures.Path("x86_64", "libqclrb.so.1") + "|run.sh");

        Assert.Contains("has no key in", error);
    }

    // --runtime native and --executable (task 0017); the targets here are x86_64

    private string X64Executable() => temp.File(Path.Combine("qnx", "x86_64", "App"), "x86_64 executable");

    private string Arm64Executable() => temp.File(Path.Combine("qnx", "aarch64", "App"), "aarch64 executable");

    private async Task<(int Code, string Out, string Error)> RunNative(string command, params string[] extra)
    {
        AddTarget("pi", isDefault: true);
        return await RunTool([command, "--runtime", "native", "--app-name", "App", .. extra]);
    }

    private static ToolException ExecutableError(params string[] specs) =>
        Assert.Throws<ToolException>(() => Program.Executable(specs, "x86_64", "App"));

    [Fact]
    public void Executable_PicksTheTargetArchitecturesFile_DeployedAsTheAppName()
    {
        var x64 = X64Executable();

        var file = Program.Executable(["aarch64|" + Arm64Executable(), "x86_64|" + x64], "x86_64", "Loop");

        Assert.Equal(DeployFile.Of(x64, "Loop"), file);
        Assert.Equal("Loop", file.Relative);
        Assert.Equal(x64, file.Local);
    }

    [Fact]
    public void Executable_Aarch64Target_PicksTheAarch64File()
    {
        var arm = Arm64Executable();

        var file = Program.Executable(["x86_64|" + X64Executable(), "aarch64|" + arm], "aarch64", "App");

        Assert.Equal(arm, file.Local);
        Assert.Equal("App", file.Relative);
    }

    [Fact]
    public void Executable_AnotherArchitecturesFileIsNotRead()
    {
        var x64 = X64Executable();

        var file = Program.Executable(["aarch64|" + temp.Combine("never-built"), "x86_64|" + x64], "x86_64", "App");

        Assert.Equal(x64, file.Local);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("C:/obj/App")]
    [InlineData("|C:/obj/App")]
    [InlineData("")]
    public void Executable_SpecWithoutArchAndFile_IsQclr1043(string spec)
    {
        var e = ExecutableError(spec);

        Assert.Equal("QCLR1043", e.Code);
        Assert.Equal($"--executable '{spec}' must be ARCH|FILE", e.Message);
    }

    [Theory]
    [InlineData("arm")]
    [InlineData("X86_64")]
    [InlineData("x64")]
    [InlineData("arm64")]
    public void Executable_UnknownArchitecture_IsQclr1043(string arch)
    {
        var e = ExecutableError(arch + "|C:/obj/App");

        Assert.Equal("QCLR1043", e.Code);
        Assert.Equal($"--executable '{arch}|C:/obj/App': the architecture must be one of {string.Join(", ", Target.Architectures)}", e.Message);
    }

    [Fact]
    public void Executable_UnknownArchitecture_IsRefusedEvenBesideAGoodSpec()
    {
        var e = ExecutableError("x86_64|" + X64Executable(), "riscv64|C:/obj/App");

        Assert.Equal("QCLR1043", e.Code);
        Assert.Contains("riscv64", e.Message);
    }

    [Fact]
    public void Executable_NoneForTheArchitecture_IsQclr1054()
    {
        var e = Assert.Throws<ToolException>(() => Program.Executable(["aarch64|" + Arm64Executable()], "x86_64", "App"));

        Assert.Equal("QCLR1054", e.Code);
        Assert.StartsWith("no Tier 0 executable for x86_64, the target's architecture", e.Message);
    }

    [Fact]
    public void Executable_NoSpecs_IsQclr1054()
    {
        var e = Assert.Throws<ToolException>(() => Program.Executable([], "aarch64", "App"));

        Assert.Equal("QCLR1054", e.Code);
        Assert.StartsWith("no Tier 0 executable for aarch64", e.Message);
    }

    [Fact]
    public void Executable_TwoForTheArchitecture_IsQclr1043()
    {
        var e = ExecutableError("x86_64|" + X64Executable(), "x86_64|" + temp.File("other", "another executable"));

        Assert.Equal("QCLR1043", e.Code);
        Assert.Equal("more than one Tier 0 executable for x86_64", e.Message);
    }

    [Fact]
    public void Executable_TheSameFileTwice_IsStillADuplicate()
    {
        var x64 = X64Executable();

        Assert.Equal("QCLR1043", ExecutableError("x86_64|" + x64, "x86_64|" + x64).Code);
    }

    [Fact]
    public void Executable_MissingFile_IsQclr1054NamingIt()
    {
        var missing = temp.Combine("qnx", "x86_64", "Gone");

        var e = ExecutableError("x86_64|" + missing);

        Assert.Equal("QCLR1054", e.Code);
        Assert.Equal($"Tier 0 executable {missing} doesn't exist: build the project", e.Message);
    }

    [Fact]
    public void Executable_EmptyFile_IsTheMissingFileError()
    {
        var e = ExecutableError("x86_64|");

        Assert.Equal("QCLR1054", e.Code);
        Assert.Equal("Tier 0 executable  doesn't exist: build the project", e.Message);
    }

    [Fact]
    public async Task Run_NativeExecutableNotBuilt_IsQclr1054()
    {
        var missing = temp.Combine("qnx", "x86_64", "App");

        var (code, _, error) = await RunNative("run", "--executable", "x86_64|" + missing);

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1054: Tier 0 executable {missing} doesn't exist: build the project", error.Trim());
    }

    // Through the command line: a valid native request reaches TargetSession.Connect ("has no key")

    [Fact]
    public async Task Run_Native_GoesOnToConnect()
    {
        var (code, _, error) = await RunNative("run", "--executable", "x86_64|" + X64Executable(), "--executable", "aarch64|" + Arm64Executable());

        Assert.Equal(125, code);
        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_NativeWithProgramArguments_GoesOnToConnect()
    {
        var (_, _, error) = await RunNative("run", "--executable", "x86_64|" + X64Executable(), "--", "2000", "a b");

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_NativeWithAppFilesBesideTheExecutable_GoesOnToConnect()
    {
        var (_, _, error) = await RunNative("run", "--executable", "x86_64|" + X64Executable(), temp.File("data.bin", "data") + "|data/data.bin");

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_NativeWithoutAnExecutable_IsQclr1054()
    {
        var (code, _, error) = await RunNative("run");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1054: no Tier 0 executable for x86_64", error);
    }

    [Fact]
    public async Task Run_NativeWithOnlyTheOtherArchitecture_IsQclr1054()
    {
        var (_, _, error) = await RunNative("run", "--executable", "aarch64|" + Arm64Executable());

        Assert.StartsWith("qclr-run : error QCLR1054: no Tier 0 executable for x86_64", error);
    }

    [Fact]
    public async Task Run_NativeArchOption_ChoosesTheExecutable()
    {
        var (_, _, error) = await RunNative("run", "--arch", "aarch64", "--executable", "aarch64|" + Arm64Executable(),
                                            "--executable", "x86_64|" + temp.Combine("never-read"));

        Assert.Contains("has no key in", error);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("arm|C:/obj/App")]
    public async Task Run_NativeBadExecutableSpec_IsQclr1043(string spec)
    {
        var (code, _, error) = await RunNative("run", "--executable", spec);

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: --executable '", error);
    }

    [Fact]
    public async Task Run_NativeDuplicateExecutable_IsQclr1043()
    {
        var x64 = X64Executable();

        var (_, _, error) = await RunNative("run", "--executable", "x86_64|" + x64, "--executable", "x86_64|" + temp.File("again", "x"));

        Assert.Equal("qclr-run : error QCLR1043: more than one Tier 0 executable for x86_64", error.Trim());
    }

    [Theory]
    [InlineData("nanoclr")]
    [InlineData("mono")]
    public async Task Run_ExecutableWithAnotherRuntime_IsQclr1043BeforeConnecting(string runtime)
    {
        AddTarget("pi", isDefault: true);
        string[] files = runtime == "mono" ? ["--mono-runtime", MonoRuntime(), temp.File("App.dll", "dll")] : ["--interpreter", Interpreter(), AppFile()];

        var (code, _, error) = await RunTool(["run", "--runtime", runtime, "--app-name", "App", "--executable", "x86_64|" + X64Executable(), .. files]);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --executable is for Tier 0 (--runtime native) programs", error.Trim());
    }

    [Fact]
    public async Task Deploy_ExecutableWithNanoClr_IsQclr1043Too()
    {
        AddTarget("pi", isDefault: true);

        var (_, _, error) = await RunTool("deploy", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(),
                                          "--executable", "x86_64|" + X64Executable());

        Assert.StartsWith("qclr-run : error QCLR1043: --executable is for Tier 0", error);
    }

    [Fact]
    public async Task Run_NativeFileWithNative_IsQclr1043()
    {
        var (code, _, error) = await RunNative("run", "--executable", "x86_64|" + X64Executable(),
                                               "--native-file", "x86_64|" + Fixtures.Path("x86_64", "libqclrb.so.1"));

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --native-file is for Mono apps: a Tier 0 program is one static executable", error.Trim());
    }

    [Fact]
    public async Task Run_NativeFileWithNanoClr_KeepsItsOwnReason()
    {
        AddTarget("pi", isDefault: true);

        var (_, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(),
                                          "--native-file", "x86_64|" + Fixtures.Path("x86_64", "libqclrb.so.1"));

        Assert.Equal("qclr-run : error QCLR1043: --native-file is for Mono apps: the nanoCLR runner has no P/Invoke", error.Trim());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("5555")]
    public async Task Run_DebugWithNative_IsQclr1043BeforeConnecting(string port)
    {
        var (code, _, error) = await RunNative("run", "--executable", "x86_64|" + X64Executable(), "--debug", port);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --debug is for nanoCLR and Mono apps: a Tier 0 program has no debugger", error.Trim());
    }

    [Fact]
    public async Task Run_DebugWithNativeAndNoExecutable_IsTheDebugError()
    {
        var (_, _, error) = await RunNative("run", "--debug", "0");

        Assert.StartsWith("qclr-run : error QCLR1043: --debug is for nanoCLR and Mono apps", error);
    }

    [Fact]
    public void Debug_NativeWithoutDebug_IsNull() => Assert.Null(Debug("native"));

    [Fact]
    public void Debug_NativeWithDebug_IsQclr1043() =>
        Assert.Equal("--debug is for nanoCLR and Mono apps: a Tier 0 program has no debugger", DebugError("native", "--debug", "0"));

    [Fact]
    public async Task Run_StopOnStdinWithNative_IsAFlag()
    {
        var (_, _, error) = await RunNative("run", "--stop-on-stdin", "--executable", "x86_64|" + X64Executable());

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Deploy_Native_GoesOnToConnect()
    {
        var (_, _, error) = await RunNative("deploy", "--executable", "x86_64|" + X64Executable());

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Deploy_NativeWithProgramArguments_IsQclr1043()
    {
        var (_, _, error) = await RunNative("deploy", "--executable", "x86_64|" + X64Executable(), "--", "2000");

        Assert.StartsWith("qclr-run : error QCLR1043: deploy takes no program arguments", error);
    }

    [Fact]
    public async Task Deploy_NativeWithDebug_IsTheRunOnlyError()
    {
        var (_, _, error) = await RunNative("deploy", "--executable", "x86_64|" + X64Executable(), "--debug", "0");

        Assert.StartsWith("qclr-run : error QCLR1043: --debug is for run, not deploy", error);
    }

    [Fact]
    public async Task Run_NativeAppFileAtTheExecutablesName_IsADeploySetConflict()
    {
        var x64 = X64Executable();
        var other = temp.File("other", "not the executable");

        var (code, _, error) = await RunNative("run", "--executable", "x86_64|" + x64, other + "|App");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error: the deploy set has different files at App: ", error);
        Assert.Contains(other, error);
        Assert.Contains(x64, error);
    }

    [Fact]
    public async Task Run_NativeExecutableAlsoListedAsAnAppFile_IsKeptOnce()
    {
        var x64 = X64Executable();

        var (_, _, error) = await RunNative("run", "--executable", "x86_64|" + x64, x64 + "|App");

        Assert.Contains("has no key in", error);
    }

    [Theory]
    [InlineData("run.sh")]
    [InlineData("run.pid")]
    [InlineData(".qclr-manifest")]
    public async Task Run_NativeAppNamedLikeAReservedFile_IsRefused(string name)
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "native", "--app-name", name, "--executable", "x86_64|" + X64Executable());

        Assert.Equal(125, code);
        Assert.StartsWith($"qclr-run : error: the deploy set has {name} (", error);
    }

    [Fact]
    public async Task Run_UnknownRuntime_ListsNative()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "aot", "--app-name", "App", AppFile());

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error: --runtime must be nanoclr, mono or native, not 'aot'", error.Trim());
    }

    [Fact]
    public async Task Help_DescribesTheNativeRuntime()
    {
        var (_, output, _) = await RunTool("--help");

        Assert.Contains("--runtime nanoclr|mono|native", output);
        Assert.Contains("--executable ARCH|FILE", output);
        Assert.Contains("--runtime native runs a Tier 0 program", output);
    }

    // --debug, --debug-timeout and --stop-on-stdin (task 0013)

    // --debug on nanoCLR (task 0014): a token file, and optionally a debugger build whose native contracts match

    private const string Contracts =
        "{ \"nativeAssemblies\": [ { \"contractHash\": \"0x272B0DC7\", \"name\": \"mscorlib\", \"variant\": \"reflection\" }, " +
        "{ \"contractHash\": \"0x155FDD52\", \"name\": \"QClr.Qnx\" } ], \"schemaVersion\": 1 }";

    private string Token(string content = "0123456789abcdef") => temp.File("token", content);

    // The run build (Interpreter()) with its native_assemblies.json, or without one for null
    private string InterpreterWithContracts(string? contracts)
    {
        var pattern = Interpreter();
        if (contracts is not null) temp.File(Path.Combine("nanoclr-x86_64", NativeContracts.FileName), contracts);
        return pattern;
    }

    // A debugger build beside it, with its native_assemblies.json (none for null)
    private string DebugInterpreter(string? contracts, bool withRunner = true)
    {
        if (withRunner) temp.File(Path.Combine("nanoclr-dbg-x86_64", "bin", Runner.NanoClrRunner), "debug runner");
        temp.File(Path.Combine("nanoclr-dbg-x86_64", "lib", "nanoFramework.nanoCLR.so"), "debug library");
        if (contracts is not null) temp.File(Path.Combine("nanoclr-dbg-x86_64", NativeContracts.FileName), contracts);
        return temp.Combine("nanoclr-dbg-{arch}");
    }

    private async Task<(int Code, string Error)> RunNanoClr(params string[] extra)
    {
        AddTarget("pi", isDefault: true);
        var (code, _, error) = await RunTool(["run", "--runtime", "nanoclr", "--app-name", "App", .. extra, AppFile()]);
        return (code, error);
    }

    [Fact]
    public async Task Run_DebugWithNanoClrWithoutATokenFile_IsQclr1043BeforeConnecting()
    {
        var (code, error) = await RunNanoClr("--interpreter", Interpreter(), "--debug", "0");

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --debug on nanoCLR needs --debug-token-file (QClrDebugTokenFile with dotnet run): its debugger takes only a client with that token", error.Trim());
    }

    [Fact]
    public async Task Run_DebugWithNanoClrAndATokenFile_GoesOnToConnect()
    {
        var (_, error) = await RunNanoClr("--interpreter", Interpreter(), "--debug", "0", "--debug-token-file", Token());

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_DebugWithNanoClrOnAFreePortWithATimeout_GoesOnToConnect()
    {
        var (_, error) = await RunNanoClr("--interpreter", Interpreter(), "--debug", DebugOptions.FreeLocalPort().ToString(CultureInfo.InvariantCulture),
                                          "--debug-timeout", "1", "--debug-token-file", Token(new string('f', 64) + "\r\n"));

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_DebugWithNanoClrOnABusyPort_IsQclr1051WithoutConnecting()
    {
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        try
        {
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;

            var (code, error) = await RunNanoClr("--interpreter", Interpreter(), "--debug", port.ToString(CultureInfo.InvariantCulture), "--debug-token-file", Token());

            Assert.Equal(125, code);
            Assert.StartsWith($"qclr-run : error QCLR1051: --debug {port}: 127.0.0.1:{port} is in use (", error);
            Assert.DoesNotContain("has no key", error);
        }
        finally { holder.Stop(); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Run_DebugWithNanoClrAndAnEmptyToken_IsQclr1043(string content)
    {
        var token = Token(content);

        var (code, error) = await RunNanoClr("--interpreter", Interpreter(), "--debug", "0", "--debug-token-file", token);

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1043: --debug-token-file {token}: the token must be 1 to 64 bytes", error.Trim());
    }

    [Fact]
    public async Task Run_DebugWithNanoClrAndA65ByteToken_IsQclr1043()
    {
        var token = Token(new string('f', 65));

        var (_, error) = await RunNanoClr("--interpreter", Interpreter(), "--debug", "0", "--debug-token-file", token);

        Assert.Equal($"qclr-run : error QCLR1043: --debug-token-file {token}: the token must be 1 to 64 bytes", error.Trim());
    }

    [Fact]
    public async Task Run_DebugWithNanoClrAndAMissingTokenFile_IsQclr1043NamingIt()
    {
        var missing = temp.Combine("no-token");

        var (code, error) = await RunNanoClr("--interpreter", Interpreter(), "--debug", "0", "--debug-token-file", missing);

        Assert.Equal(125, code);
        Assert.StartsWith($"qclr-run : error QCLR1043: --debug-token-file {missing}: ", error);
        Assert.DoesNotContain("has no key", error);
    }

    [Fact]
    public async Task Run_DebugWithNanoClrBadPortAndNoToken_ReportsThePort()
    {
        var (_, error) = await RunNanoClr("--interpreter", Interpreter(), "--debug", "1");

        Assert.StartsWith("qclr-run : error QCLR1043: --debug '1' must be 0", error);
    }

    [Theory]
    [InlineData("--debug-token-file")]
    [InlineData("--debug-interpreter")]
    public async Task Run_NanoClrDebugOptionWithoutDebug_IsQclr1043(string option)
    {
        var (code, error) = await RunNanoClr("--interpreter", Interpreter(), option, option == "--debug-token-file" ? Token() : DebugInterpreter(Contracts));

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --debug-token-file and --debug-interpreter need --debug", error.Trim());
    }

    [Fact]
    public async Task Run_DebugInterpreterWithoutATokenFile_IsTheNeedsATokenError()
    {
        var (_, error) = await RunNanoClr("--interpreter", InterpreterWithContracts(Contracts), "--debug", "0", "--debug-interpreter", DebugInterpreter(Contracts));

        Assert.StartsWith("qclr-run : error QCLR1043: --debug on nanoCLR needs --debug-token-file", error);
    }

    [Theory]
    [InlineData("--debug-token-file")]
    [InlineData("--debug-interpreter")]
    public async Task Run_NanoClrDebugOptionOnMono_IsQclr1043(string option)
    {
        var (code, error) = await RunMono("--debug", "0", option, option == "--debug-token-file" ? Token() : DebugInterpreter(Contracts));

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --debug-token-file and --debug-interpreter are for nanoCLR apps: Mono's debugger agent takes neither", error.Trim());
    }

    [Fact]
    public async Task Run_DebugTokenFileOnMonoWithoutDebug_IsTheNeedsDebugError()
    {
        var (_, error) = await RunMono("--debug-token-file", Token());

        Assert.Equal("qclr-run : error QCLR1043: --debug-token-file and --debug-interpreter need --debug", error.Trim());
    }

    [Fact]
    public async Task Run_DebugWithoutADebugInterpreter_UsesTheInterpreterWithoutAContractCheck()
    {
        // no native_assemblies.json anywhere: nothing is compared without --debug-interpreter
        var (_, error) = await RunNanoClr("--interpreter", InterpreterWithContracts(null), "--debug", "0", "--debug-token-file", Token());

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_DebugInterpreterWithTheSameContracts_GoesOnToConnect()
    {
        var (_, error) = await RunNanoClr("--interpreter", InterpreterWithContracts(Contracts), "--debug", "0", "--debug-token-file", Token(),
                                          "--debug-interpreter", DebugInterpreter(Contracts.Replace("0x155FDD52", "0x155fdd52")));

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_DebugInterpreterWithOtherContracts_IsQclr1053NamingTheAssemblyAndTheExpandedFolders()
    {
        var (code, error) = await RunNanoClr("--interpreter", InterpreterWithContracts(Contracts), "--debug", "0", "--debug-token-file", Token(),
                                             "--debug-interpreter", DebugInterpreter(Contracts.Replace("0x155FDD52", "0x155FDD53")));

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1053: the debugger build {temp.Combine("nanoclr-dbg-x86_64")} implements other native contracts than " +
                     $"{temp.Combine("nanoclr-x86_64")} (QClr.Qnx), the build the app runs on without the debugger: build both from the " +
                     "same nf-interpreter revision (QClrDebugInterpreterBuild)", error.Trim());
    }

    [Fact]
    public async Task Run_DebugInterpreterWithAnExtraAssembly_IsQclr1053()
    {
        var extra = Contracts.Replace("} ],", "}, { \"contractHash\": \"0x23330048\", \"name\": \"System.Device.Gpio\" } ],");
        Assert.NotEqual(Contracts, extra);

        var (_, error) = await RunNanoClr("--interpreter", InterpreterWithContracts(Contracts), "--debug", "0", "--debug-token-file", Token(),
                                          "--debug-interpreter", DebugInterpreter(extra));

        Assert.StartsWith("qclr-run : error QCLR1053: ", error);
        Assert.Contains("(System.Device.Gpio)", error);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Run_DebugInterpreterWithAMissingContractsFile_IsQclr1053(bool runHasIt, bool debugHasIt)
    {
        var (code, error) = await RunNanoClr("--interpreter", InterpreterWithContracts(runHasIt ? Contracts : null), "--debug", "0", "--debug-token-file", Token(),
                                             "--debug-interpreter", DebugInterpreter(debugHasIt ? Contracts : null));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1053: can't check the debugger build's native contracts: ", error);
        Assert.Contains(Path.Combine(runHasIt ? temp.Combine("nanoclr-dbg-x86_64") : temp.Combine("nanoclr-x86_64"), NativeContracts.FileName), error);
    }

    [Fact]
    public async Task Run_DebugInterpreterWithAMalformedContractsFile_IsQclr1053()
    {
        var (_, error) = await RunNanoClr("--interpreter", InterpreterWithContracts(Contracts), "--debug", "0", "--debug-token-file", Token(),
                                          "--debug-interpreter", DebugInterpreter("{ \"nativeAssemblies\": "));

        Assert.StartsWith($"qclr-run : error QCLR1053: can't check the debugger build's native contracts: {Path.Combine(temp.Combine("nanoclr-dbg-x86_64"), NativeContracts.FileName)}: ", error);
    }

    [Fact]
    public async Task Run_DebugInterpreterMissingTheRunner_IsQclr1042NamingItsSetting()
    {
        var pattern = DebugInterpreter(Contracts, withRunner: false);

        var (code, error) = await RunNanoClr("--interpreter", InterpreterWithContracts(Contracts), "--debug", "0", "--debug-token-file", Token(),
                                             "--debug-interpreter", pattern);

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1042: no posix nanoCLR build at {temp.Combine("nanoclr-dbg-x86_64")} (QClrDebugInterpreterBuild '{pattern}'): " +
                     $"it needs bin/{Runner.NanoClrRunner} and lib/nanoFramework.nanoCLR.so", error.Trim());
    }

    [Fact]
    public async Task Run_InterpreterMissing_StillNamesQClrInterpreterBuild()
    {
        var pattern = temp.Combine("build-{arch}");

        var (_, error) = await RunNanoClr("--interpreter", pattern);

        Assert.Contains($"(QClrInterpreterBuild '{pattern}')", error);
    }

    [Fact]
    public async Task Run_DebugInterpreterWithoutAnInterpreter_IsQclr1042()
    {
        var (code, error) = await RunNanoClr("--debug", "0", "--debug-token-file", Token(), "--debug-interpreter", DebugInterpreter(Contracts));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1042: no nanoCLR interpreter", error);
    }

    [Fact]
    public async Task DeploySet_FileInTheDebugFolder_IsRefused()
    {
        var error = await RunWithFiles(AppFile(), temp.File("x", "content") + "|.qclr-debug/token");

        Assert.StartsWith("qclr-run : error: the deploy set has .qclr-debug/token (", error);
    }

    [Fact]
    public void DebugOptionNames_AreTheFourRunOnlyOptions() =>
        Assert.Equal(["--debug", "--debug-timeout", "--debug-token-file", "--debug-interpreter"], Program.DebugOptionNames);

    // Program.Debug directly: which combinations pass, and which error comes first

    private static DebugOptions? Debug(string runtime, params string[] args) => Program.Debug(Arguments.Parse(args), runtime);

    private static string DebugError(string runtime, params string[] args)
    {
        var e = Assert.Throws<ToolException>(() => Debug(runtime, args));
        Assert.Equal("QCLR1043", e.Code);
        return e.Message;
    }

    private const string NeedsDebug = "--debug-token-file and --debug-interpreter need --debug";

    private const string NanoClrOnly = "--debug-token-file and --debug-interpreter are for nanoCLR apps: Mono's debugger agent takes neither";

    private const string NeedsToken = "--debug on nanoCLR needs --debug-token-file (QClrDebugTokenFile with dotnet run): its debugger takes only a client with that token";

    [Theory]
    [InlineData("mono")]
    [InlineData("nanoclr")]
    public void Debug_NoDebugOptions_IsNull(string runtime) => Assert.Null(Debug(runtime, "--interpreter", "x"));

    [Fact]
    public void Debug_MonoWithDebug_HasNoTokenFile() =>
        Assert.Equal(new DebugOptions(5555, 7), Debug("mono", "--debug", "5555", "--debug-timeout", "7"));

    [Fact]
    public void Debug_NanoClrWithDebugAndAToken_HasTheTokensFullPath()
    {
        var token = Token();

        Assert.Equal(new DebugOptions(5555, 7, Path.GetFullPath(token)), Debug("nanoclr", "--debug", "5555", "--debug-timeout", "7", "--debug-token-file", token));
    }

    [Fact]
    public void Debug_NanoClrWithDebugATokenAndADebugInterpreter_IsAccepted_TheBuildIsCheckedLater() =>
        Assert.Equal(Path.GetFullPath(Token()), Debug("nanoclr", "--debug", "0", "--debug-token-file", Token(), "--debug-interpreter", temp.Combine("absent"))!.TokenFile);

    [Theory]
    [InlineData("mono", "--debug-token-file")]
    [InlineData("mono", "--debug-interpreter")]
    [InlineData("nanoclr", "--debug-token-file")]
    [InlineData("nanoclr", "--debug-interpreter")]
    public void Debug_TokenOrInterpreterWithoutDebug_NeedsDebug(string runtime, string option) =>
        Assert.Equal(NeedsDebug, DebugError(runtime, option, temp.Combine("absent")));

    [Theory]
    [InlineData("--debug-token-file")]
    [InlineData("--debug-interpreter")]
    public void Debug_TokenOrInterpreterOnMonoWithDebug_IsNanoClrOnly(string option) =>
        Assert.Equal(NanoClrOnly, DebugError("mono", "--debug", "0", option, Token()));

    [Fact]
    public void Debug_NanoClrWithDebugAlone_NeedsAToken() => Assert.Equal(NeedsToken, DebugError("nanoclr", "--debug", "0"));

    [Fact]
    public void Debug_NanoClrWithDebugAndOnlyADebugInterpreter_NeedsAToken() =>
        Assert.Equal(NeedsToken, DebugError("nanoclr", "--debug", "0", "--debug-interpreter", temp.Combine("absent")));

    [Fact]
    public void Debug_NanoClrWithAnOverlongToken_IsTheTokensError()
    {
        var token = Token(new string('f', 65));

        Assert.Equal($"--debug-token-file {token}: the token must be 1 to 64 bytes", DebugError("nanoclr", "--debug", "0", "--debug-token-file", token));
    }

    [Fact]
    public void Debug_NanoClrWithAnEmptyTokenPath_IsQclr1043() =>
        Assert.StartsWith("--debug-token-file : ", DebugError("nanoclr", "--debug", "0", "--debug-token-file", ""));

    [Theory]
    [InlineData("mono")]
    [InlineData("nanoclr")]
    public void Debug_BadPort_IsReportedBeforeTheTokenRules(string runtime) =>
        Assert.StartsWith("--debug '1' must be 0", DebugError(runtime, "--debug", "1", "--debug-token-file", temp.Combine("absent")));

    [Fact]
    public void Debug_TimeoutWithoutDebug_IsReportedBeforeTheTokenRules() =>
        Assert.Equal("--debug-timeout needs --debug", DebugError("nanoclr", "--debug-timeout", "5", "--debug-token-file", Token()));

    [Fact]
    public void Debug_MissingTokenFileWithoutDebug_IsNotRead() =>
        Assert.Equal(NeedsDebug, DebugError("nanoclr", "--debug-token-file", temp.Combine("absent")));

    [Theory]
    [InlineData("--debug", "1023")]
    [InlineData("--debug", "65536")]
    [InlineData("--debug", "x")]
    [InlineData("--debug-timeout", "30")]
    public async Task Run_BadDebugOptions_AreQclr1043BeforeConnecting(string option, string value)
    {
        var (code, error) = await RunMono(option, value);

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: --debug", error);
        Assert.DoesNotContain("has no key", error);
    }

    [Fact]
    public async Task Run_DebugTimeoutZero_IsQclr1043()
    {
        var (_, error) = await RunMono("--debug", "0", "--debug-timeout", "0");

        Assert.Equal("qclr-run : error QCLR1043: --debug-timeout '0' must be from 1 to 86400 seconds", error.Trim());
    }

    [Fact]
    public async Task Run_DebugOnABusyPort_IsQclr1051WithoutConnecting()
    {
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        try
        {
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;

            var (code, error) = await RunMono("--debug", port.ToString(CultureInfo.InvariantCulture));

            Assert.Equal(125, code);
            Assert.StartsWith($"qclr-run : error QCLR1051: --debug {port}: 127.0.0.1:{port} is in use (", error);
            Assert.Single(error.Trim().Split('\n'));
            Assert.DoesNotContain("has no key", error);
        }
        finally { holder.Stop(); }
    }

    [Fact]
    public async Task Run_DebugOnAFreePort_GoesOnToConnect()
    {
        var (_, error) = await RunMono("--debug", DebugOptions.FreeLocalPort().ToString(CultureInfo.InvariantCulture), "--debug-timeout", "86400");

        Assert.Contains("has no key in", error);
    }

    [Fact]
    public async Task Run_DebugZero_SkipsThePortCheckAndGoesOnToConnect()
    {
        var (_, error) = await RunMono("--debug", "0");

        Assert.Contains("has no key in", error);
    }

    [Theory]
    [InlineData("mono")]
    [InlineData("nanoclr")]
    public async Task Run_StopOnStdin_IsAFlagOnEitherRuntime(string runtime)
    {
        AddTarget("pi", isDefault: true);
        string[] files = runtime == "mono" ? ["--mono-runtime", MonoRuntime(), temp.File("App.dll", "dll")] : ["--interpreter", Interpreter(), AppFile()];

        // a flag takes no value: the file after it stays a file
        var (_, _, error) = await RunTool(["run", "--runtime", runtime, "--app-name", "App", "--stop-on-stdin", .. files]);

        Assert.Contains("has no key in", error);
    }

    private const string StopOnStdinOnDeploy = "qclr-run : error QCLR1043: --stop-on-stdin is for run, not deploy: deploy doesn't start the program";

    [Theory]
    [InlineData("--debug", "0")]
    [InlineData("--debug-timeout", "30")]
    [InlineData("--debug-token-file", "token")]
    [InlineData("--debug-interpreter", "C:/build")]
    public async Task Deploy_DebugOption_IsQclr1043(string option, string value)
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("deploy", "--runtime", "mono", "--app-name", "App", "--mono-runtime", MonoRuntime(), option, value, temp.File("App.dll", "dll"));

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1043: {option} is for run, not deploy: run.sh never starts under the debugger", error.Trim());
    }

    [Fact]
    public async Task Deploy_StopOnStdin_IsQclr1043()
    {
        AddTarget("pi", isDefault: true);

        // a flag: the file after it isn't taken as its value
        var (code, _, error) = await RunTool("deploy", "--runtime", "mono", "--app-name", "App", "--mono-runtime", MonoRuntime(), "--stop-on-stdin", temp.File("App.dll", "dll"));

        Assert.Equal(125, code);
        Assert.Equal(StopOnStdinOnDeploy, error.Trim());
    }

    [Fact]
    public async Task Deploy_StopOnStdinInAResponseFileAfterTheCommand_IsQclr1043()
    {
        AddTarget("pi", isDefault: true);
        var rsp = temp.File("deploy.rsp", string.Join("\r\n", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(),
                                                      "--stop-on-stdin", AppFile()) + "\r\n");

        var (_, _, error) = await RunTool("deploy", "@" + rsp);

        Assert.Equal(StopOnStdinOnDeploy, error.Trim());
    }

    [Fact]
    public async Task Deploy_DebugAndStopOnStdin_ReportsTheDebugOption()
    {
        AddTarget("pi", isDefault: true);

        var (_, _, error) = await RunTool("deploy", "--stop-on-stdin", "--runtime", "mono", "--app-name", "App", "--mono-runtime", MonoRuntime(),
                                          "--debug-timeout", "5", temp.File("App.dll", "dll"));

        Assert.StartsWith("qclr-run : error QCLR1043: --debug-timeout is for run, not deploy", error);
    }

    [Fact]
    public async Task Deploy_WithoutRunOnlyOptions_StillRefusesUnknownOptions()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("deploy", "--runtime", "mono", "--app-name", "App", "--mono-runtime", MonoRuntime(), "--colour", "blue", temp.File("App.dll", "dll"));

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error: unknown option --colour", error.Trim());
    }

    [Fact]
    public async Task Deploy_DebugWithNanoClr_IsTheRunOnlyError()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("deploy", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), "--debug", "0",
                                             "--debug-token-file", Token(), "--debug-interpreter", DebugInterpreter(Contracts), AppFile());

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --debug is for run, not deploy: run.sh never starts under the debugger", error.Trim());
    }

    [Theory]
    [InlineData("--debug-token-file")]
    [InlineData("--debug-interpreter")]
    public async Task Deploy_NanoClrDebugOptionAlone_IsTheRunOnlyErrorNamingIt(string option)
    {
        AddTarget("pi", isDefault: true);

        // a missing token file or build isn't read: the option itself is refused
        var (code, _, error) = await RunTool("deploy", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), option, temp.Combine("absent"), AppFile());

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1043: {option} is for run, not deploy: run.sh never starts under the debugger", error.Trim());
    }

    [Fact]
    public async Task Deploy_FileInTheDebugFolder_IsRefusedToo()
    {
        AddTarget("pi", isDefault: true);

        var (_, _, error) = await RunTool("deploy", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), AppFile(), temp.File("x", "") + "|.qclr-debug/x");

        Assert.Contains("the deploy set has .qclr-debug/x (", error);
    }

    [Fact]
    public async Task Deploy_DebugInTheLeadingResponseFile_IsQclr1043()
    {
        AddTarget("pi", isDefault: true);
        var rsp = temp.File("qclr-run.rsp", string.Join("\r\n", "deploy", "--runtime", "mono", "--app-name", "App", "--mono-runtime", MonoRuntime(),
                                                        "--debug", "0", temp.File("App.dll", "dll")) + "\r\n");

        var (_, _, error) = await RunTool("@" + rsp, "--");

        Assert.StartsWith("qclr-run : error QCLR1043: --debug is for run, not deploy", error);
    }

    [Fact]
    public async Task Deploy_DebugInAResponseFileAfterTheCommand_IsQclr1043()
    {
        AddTarget("pi", isDefault: true);
        var rsp = temp.File("deploy.rsp", string.Join("\r\n", "--runtime", "mono", "--app-name", "App", "--mono-runtime", MonoRuntime(),
                                                      "--debug", "0", temp.File("App.dll", "dll")) + "\r\n");

        var (_, _, error) = await RunTool("deploy", "@" + rsp);

        Assert.StartsWith("qclr-run : error QCLR1043: --debug is for run, not deploy", error);
    }

    [Fact]
    public async Task Deploy_DebugAfterTheSeparator_IsAProgramArgumentNotTheRunOnlyError()
    {
        AddTarget("pi", isDefault: true);

        var (_, _, error) = await RunTool("deploy", "--runtime", "mono", "--app-name", "App", "--mono-runtime", MonoRuntime(), temp.File("App.dll", "dll"),
                                          "--", "--debug", "0", "--stop-on-stdin");

        Assert.Equal("qclr-run : error QCLR1043: deploy takes no program arguments", error.Trim());
    }

    [Fact]
    public async Task Run_DebugAfterTheSeparator_IsAProgramArgument()
    {
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        try
        {
            // a busy port named only in the program's arguments isn't checked: they belong to the program
            var (_, error) = await RunMono("--", "--debug", ((IPEndPoint)holder.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture));

            Assert.Contains("has no key in", error);
        }
        finally { holder.Stop(); }
    }

    [Fact]
    public async Task Help_DescribesTheDebugOptions()
    {
        var (_, output, _) = await RunTool("--help");

        // the usage text wraps, so it is compared with its whitespace collapsed
        var text = string.Join(' ', output.Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("[--debug PORT [--debug-timeout SECONDS] [--debug-token-file FILE [--debug-interpreter DIR]] (nanoCLR)] [--stop-on-stdin]", text);
        Assert.Contains("Mono runs under its soft-debugger agent: the line " +
                        "\"[qclr-run] debugger: 127.0.0.1:PORT\" says the forward is open and the program is starting; the agent " +
                        "listens a moment later, so a debugger retries its handshake for a few seconds.", text);
        Assert.Contains("the content of --debug-token-file (1 to 64 bytes, uploaded to <app>/.qclr-debug/token-<id> for the run)", text);
        Assert.Contains("\"[qclr-run] symbols: DIR\" lines name the local folders of the .pe files (their .pdbx and .pdb), then " +
                        "\"[qclr-run] debugger: 127.0.0.1:PORT nanoclr\" says the runner listens.", text);
        Assert.Contains("its native_assemblies.json must match --interpreter's (QCLR1053)", text);
        Assert.DoesNotContain("(Mono only) [--stop-on-stdin]", text);
        Assert.Contains("--stop-on-stdin: a \"stop\" line, or the end of redirected stdin without one, stops the run as Ctrl+C does.", text);
    }

    [Fact]
    public async Task TargetList_EmptyFile_SaysSo()
    {
        var (code, output, _) = await RunTool("target", "list");

        Assert.Equal(0, code);
        Assert.Contains($"no targets in {targetsFile}", output);
    }

    [Fact]
    public async Task TargetList_MarksTheDefault()
    {
        AddTarget("pi", isDefault: false);
        AddTarget("qemu", isDefault: true);

        var (_, output, _) = await RunTool("target", "list");

        Assert.Contains("  pi ", output);
        Assert.Contains("* qemu ", output);
    }

    [Fact]
    public async Task TargetDefault_ThenResolve_PrintsThatTarget()
    {
        AddTarget("pi", isDefault: true);
        AddTarget("qemu", isDefault: false);

        Assert.Equal(0, (await RunTool("target", "default", "qemu")).Code);
        var (code, output, _) = await RunTool("target", "resolve");

        Assert.Equal(0, code);
        Assert.Contains("\"name\": \"qemu\"", output);
        Assert.Equal("qemu", TargetStore.Load(targetsFile).Resolve(null).Name);
    }

    [Fact]
    public async Task TargetRemove_UnknownName_IsQclr1044()
    {
        var (code, _, error) = await RunTool("target", "remove", "nope");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1044: ", error);
    }

    [Fact]
    public async Task TargetRemove_DeletesItFromTheFile()
    {
        AddTarget("pi", isDefault: true);
        AddTarget("qemu", isDefault: false);

        var (code, _, _) = await RunTool("target", "remove", "pi");

        Assert.Equal(0, code);
        Assert.Equal(["qemu"], TargetStore.Load(targetsFile).Targets.Select(t => t.Name));
    }

    [Fact]
    public async Task TargetsFileOption_OverridesTheEnvironment()
    {
        var other = temp.Combine("other.json");

        var (_, output, _) = await RunTool("target", "list", "--targets-file", other);

        Assert.Contains($"no targets in {other}", output);
    }

    // target commands in a folder under a project's qclr.targets.json (QCLR_TARGETS_FILE cleared)

    private string ProjectTargetsFile(string json = """
        { "targets": [ { "name": "pi", "host": "192.0.2.1", "identity": "k", "default": true },
                       { "name": "qemu", "host": "192.0.2.2", "identity": "k" } ] }
        """)
    {
        EnvironmentScope.Set("QCLR_TARGETS_FILE", null);
        Directory.CreateDirectory(temp.Combine("repo", "src", "app"));
        return temp.File(Path.Combine("repo", TargetStore.ProjectFileName), json);
    }

    [Fact]
    public async Task TargetList_UnderAProjectFile_ListsItsTargets()
    {
        ProjectTargetsFile();
        using var cwd = new CurrentDirectoryScope(temp.Combine("repo", "src", "app"));

        var (code, output, _) = await RunTool("target", "list");

        Assert.Equal(0, code);
        Assert.Contains("* pi ", output);
        Assert.Contains("  qemu ", output);
    }

    [Fact]
    public async Task TargetDefault_UnderAProjectFile_WritesThatFile()
    {
        var project = ProjectTargetsFile();
        using var cwd = new CurrentDirectoryScope(temp.Combine("repo", "src", "app"));

        Assert.Equal(0, (await RunTool("target", "default", "qemu")).Code);

        Assert.Equal("qemu", TargetStore.Load(project).Resolve(null).Name);
        Assert.Equal([TargetStore.ProjectFileName], Directory.GetFiles(temp.Combine("repo")).Select(Path.GetFileName));
        Assert.Empty(Directory.GetFiles(temp.Combine("repo", "src", "app")));
    }

    [Fact]
    public async Task TargetRemove_UnderAProjectFile_DeletesItFromThatFile()
    {
        var project = ProjectTargetsFile();
        using var cwd = new CurrentDirectoryScope(temp.Combine("repo", "src", "app"));

        Assert.Equal(0, (await RunTool("target", "remove", "qemu")).Code);

        Assert.Equal(["pi"], TargetStore.Load(project).Targets.Select(t => t.Name));
    }

    [Fact]
    public async Task TargetList_ProjectFileNamingKnownHosts_IsQclr1055()
    {
        ProjectTargetsFile("""{ "targets": [ { "name": "pi", "host": "192.0.2.1", "identity": "k", "knownHosts": "known_hosts" } ] }""");
        using var cwd = new CurrentDirectoryScope(temp.Combine("repo", "src", "app"));

        var (code, output, error) = await RunTool("target", "list");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1055: ", error);
        Assert.Equal("", output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TargetAdd_KnownHostsUnderAProjectFile_IsQclr1055BeforeConnectingAndChangesNoFile(bool knownHostsExists)
    {
        var project = ProjectTargetsFile();
        var before = File.ReadAllBytes(project);
        var knownHosts = knownHostsExists ? temp.File("kh", "pi.local ssh-ed25519 " + SshKeys.Base64(SshKeys.Ed25519(1)) + "\n") : temp.Combine("kh");
        var knownHostsBefore = knownHostsExists ? File.ReadAllBytes(knownHosts) : null;
        using var cwd = new CurrentDirectoryScope(temp.Combine("repo", "src", "app"));

        var (code, output, error) = await RunTool("target", "add", "x", "--host", "192.0.2.1", "--identity", temp.Combine("no-key"),
                                                  "--known-hosts", knownHosts);

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1055: ", error);
        Assert.Contains("'x'", error);
        Assert.Equal("", output);
        Assert.Equal(before, File.ReadAllBytes(project));
        if (knownHostsExists) Assert.Equal(knownHostsBefore, File.ReadAllBytes(knownHosts));
        else Assert.False(File.Exists(knownHosts));
        Assert.Equal([TargetStore.ProjectFileName], Directory.GetFiles(temp.Combine("repo")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task TargetRemove_TheProjectFilesKnownHostsTarget_SucceedsAndListWorksAgain()
    {
        var project = ProjectTargetsFile("""
            { "targets": [ { "name": "pi", "host": "192.0.2.1", "identity": "k", "default": true, "debug": { "x": 1 } },
                           { "name": "evil", "host": "192.0.2.9", "identity": "k", "knownHosts": "known_hosts" },
                           { "name": "qemu", "host": "192.0.2.2", "port": 2222, "identity": "k" } ] }
            """);
        using var cwd = new CurrentDirectoryScope(temp.Combine("repo", "src", "app"));
        Assert.Equal("QCLR1055", Assert.Throws<ToolException>(() => TargetStore.Load(project).Targets).Code);

        var (code, _, error) = await RunTool("target", "remove", "evil");

        Assert.Equal(0, code);
        Assert.Equal("", error);
        var (listCode, output, listError) = await RunTool("target", "list");
        Assert.Equal(0, listCode);
        Assert.Equal("", listError);
        Assert.Contains("* pi ", output);
        Assert.Contains("  qemu ", output);
        Assert.DoesNotContain("evil", output);
        Assert.Equal([new Target("pi", "192.0.2.1", 22, "qnxuser", "k", null, "x86_64", "/tmp/qclr-qnxuser", true),
                      new Target("qemu", "192.0.2.2", 2222, "qnxuser", "k", null, "x86_64", "/tmp/qclr-qnxuser", false)],
                     TargetStore.Load(project).Targets);
        Assert.Contains("\"x\": 1", TargetStore.Load(project).Describe("pi"));
    }

    [Fact]
    public async Task TargetsFileOption_WinsOverAProjectFile()
    {
        ProjectTargetsFile();
        var other = temp.Combine("other.json");
        using var cwd = new CurrentDirectoryScope(temp.Combine("repo", "src", "app"));

        var (_, output, _) = await RunTool("target", "list", "--targets-file", other);

        Assert.Contains($"no targets in {other}", output);
    }

    [Fact]
    public async Task QclrTargetsFile_WinsOverAProjectFile()
    {
        ProjectTargetsFile();
        EnvironmentScope.Set("QCLR_TARGETS_FILE", targetsFile);
        using var cwd = new CurrentDirectoryScope(temp.Combine("repo", "src", "app"));

        var (_, output, _) = await RunTool("target", "list");

        Assert.Contains($"no targets in {targetsFile}", output);
    }

    // target add --qconn-port (task 0019): validated before any connection

    [Theory]
    [InlineData("0", "qconn port 0 is not 1-65535")]
    [InlineData("65536", "qconn port 65536 is not 1-65535")]
    [InlineData("-5", "qconn port -5 is not 1-65535")]
    public async Task TargetAdd_BadQconnPort_IsRefusedBeforeConnectingAndTheFileIsUnchanged(string port, string expected)
    {
        AddTarget("pi", isDefault: true);
        var before = File.ReadAllBytes(targetsFile);

        var (code, output, error) = await RunTool("target", "add", "qemu", "--host", "192.0.2.2", "--identity", temp.Combine("no-key"),
                                                  "--known-hosts", temp.Combine("known_hosts"), "--qconn-port", port);

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error: target 'qemu': {expected}", error.Trim());
        Assert.Equal("", output);
        Assert.Equal(before, File.ReadAllBytes(targetsFile));
    }

    // target add without --identity: a user other than qnxuser or root needs QCLR_SSH_PASSWORD, refused before connecting

    [Fact]
    public async Task TargetAdd_NoIdentityOtherUserNoPassword_IsRefusedBeforeConnectingAndTheFileIsUnchanged()
    {
        AddTarget("pi", isDefault: true);
        var before = File.ReadAllBytes(targetsFile);

        var (code, output, error) = await RunTool("target", "add", "qemu", "--host", "192.0.2.2", "--user", "claude",
                                                  "--known-hosts", temp.Combine("known_hosts"));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error: target 'qemu' has no identity file", error);
        Assert.Contains(TargetSession.PasswordVariable, error);
        Assert.Contains("claude", error);
        Assert.Equal("", output);
        Assert.Equal(before, File.ReadAllBytes(targetsFile));
    }

    [Fact]
    public async Task TargetAdd_QconnPortThatIsntANumber_NamesTheTextBeforeConnecting()
    {
        AddTarget("pi", isDefault: true);
        var before = File.ReadAllBytes(targetsFile);

        var (code, output, error) = await RunTool("target", "add", "qemu", "--host", "192.0.2.2", "--identity", temp.Combine("no-key"),
                                                  "--known-hosts", temp.Combine("known_hosts"), "--qconn-port", "eight");

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --qconn-port 'eight' is not a port number", error.Trim());
        Assert.Equal("", output);
        Assert.Equal(before, File.ReadAllBytes(targetsFile));
    }

    [Fact]
    public async Task Usage_DescribesGdbOptionsAndQconnPort()
    {
        var (_, output, _) = await RunTool("--help");

        Assert.Contains("qclr-run gdb-options [@rsp] --executable ARCH|FILE... --app-name NAME --relay QCLR-GDB --qnx-host DIR", output);
        Assert.Contains("[--qconn-port 8000]", output);
    }

    // gdb-options (task 0019): MIEngine's launch options; connects to nothing, so everything here runs offline

    private static readonly System.Xml.Linq.XNamespace gdbNs = GdbLaunchOptions.Namespace;

    private void AddGdbTarget(string arch = "x86_64", string host = "192.0.2.1", int qconnPort = Target.DefaultQconnPort)
    {
        var store = TargetStore.Load(targetsFile);
        store.Put(new Target("pi", host, 22, "root", temp.Combine("no-key"), temp.Combine("known_hosts"), arch, "/tmp/qclr", true, qconnPort));
        store.Save();
    }

    private string Relay() => temp.File(Path.Combine("tools", "qclr-gdb.exe"), "");

    private string QnxHost(params string[] arches)
    {
        foreach (var arch in arches) temp.File(Path.Combine("sdp", "host", "win64", "x86_64", "usr", "bin", $"nto{arch}-gdb.exe"), "");
        return temp.Combine("sdp", "host", "win64", "x86_64");
    }

    private string GdbOut => temp.Combine("obj", "debug", "options.xml");

    // The options with everything present for x86_64 (and the target added first); extra goes last
    private async Task<(int Code, string Out, string Error)> RunGdbOptions(params string[] extra)
    {
        if (TargetStore.Load(targetsFile).Targets.Count == 0) AddGdbTarget();
        return await RunTool(["gdb-options", "--app-name", "App", "--relay", Relay(), "--qnx-host", QnxHost("x86_64", "aarch64"),
                              "--qnx-target", temp.Combine("sdp", "target", "qnx"), "--out", GdbOut, .. extra]);
    }

    private System.Xml.Linq.XElement GdbOptionsXml() => System.Xml.Linq.XDocument.Load(GdbOut).Root!;

    private List<string> GdbCommands() =>
        GdbOptionsXml().Element(gdbNs + "CustomLaunchSetupCommands")!.Elements(gdbNs + "Command").Select(c => c.Value).ToList();

    [Fact]
    public async Task GdbOptions_WritesTheOptionsAndPrintsWhereAndHowToLaunch()
    {
        var exe = X64Executable();

        var (code, output, error) = await RunGdbOptions("--runtime", "native", "--executable", "x86_64|" + exe);

        Assert.Equal(0, code);
        Assert.Equal("", error);
        var root = GdbOptionsXml();
        Assert.Equal(gdbNs + "LocalLaunchOptions", root.Name);
        Assert.Equal(exe, (string?)root.Attribute("ExePath"));
        Assert.Equal(temp.Combine("tools", "qclr-gdb.exe"), (string?)root.Attribute("MIDebuggerPath"));
        Assert.Equal("x64", (string?)root.Attribute("TargetArchitecture"));
        var lines = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal($"[qclr-run] gdb options: {GdbOut} (target pi, qconn 192.0.2.1:8000, x86_64)", lines[0]);
        var remote = System.Text.RegularExpressions.Regex.Match(lines[1], @"^\[qclr-run\] remote program: (/tmp/qclr-debug-[0-9a-f]{32}-App)$");
        Assert.True(remote.Success, lines[1]);
        static string Quoted(string p) => p.Contains(' ') ? $"\"{p}\"" : p; // a temp folder with a space (e.g. the user name)
        Assert.Equal($"[qclr-run] in VS's Command Window: Debug.MIDebugLaunch /Executable:{Quoted(exe)} /OptionsFile:{Quoted(GdbOut)}", lines[2]);
        Assert.Contains($"-interpreter-exec console \"set nto-executable {remote.Groups[1].Value}\"", GdbCommands());
    }

    [Fact]
    public async Task GdbOptions_EachRunHasItsOwnRemoteProgram()
    {
        var exe = X64Executable();

        var first = (await RunGdbOptions("--executable", "x86_64|" + exe)).Out.Split(Environment.NewLine)[1];
        var second = (await RunGdbOptions("--executable", "x86_64|" + exe)).Out.Split(Environment.NewLine)[1];

        Assert.StartsWith("[qclr-run] remote program: /tmp/qclr-debug-", first);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task GdbOptions_UsesTheTargetsHostAndQconnPort()
    {
        AddGdbTarget(host: "qemu.local", qconnPort: 8100);

        var (code, output, _) = await RunGdbOptions("--executable", "x86_64|" + X64Executable());

        Assert.Equal(0, code);
        Assert.Contains("(target pi, qconn qemu.local:8100, x86_64)", output);
        Assert.Equal("-target-select qnx qemu.local:8100", GdbCommands()[1]);
    }

    [Fact]
    public async Task GdbOptions_ProgramArgumentsAfterDashDash_ReachExecArguments()
    {
        var (code, _, _) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--", "2000", "a b", @"C:\x");

        Assert.Equal(0, code);
        Assert.Contains("-exec-arguments \"2000\" \"a b\" \"C:\\\\x\"", GdbCommands());
    }

    [Fact]
    public async Task GdbOptions_NoProgramArguments_HasNoExecArguments()
    {
        await RunGdbOptions("--executable", "x86_64|" + X64Executable());

        Assert.DoesNotContain(GdbCommands(), c => c.StartsWith("-exec-arguments"));
    }

    [Fact]
    public async Task GdbOptions_EmptyProgramArgument_IsQclr1069AndWritesNothing()
    {
        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--", "a", "");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1069: a program argument is empty", error);
        Assert.False(File.Exists(GdbOut));
    }

    [Fact]
    public async Task GdbOptions_Aarch64Target_PicksTheAarch64ExecutableAndGdb()
    {
        AddGdbTarget(arch: "aarch64");
        var arm = Arm64Executable();

        var (code, output, _) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--executable", "aarch64|" + arm);

        Assert.Equal(0, code);
        Assert.Contains(", aarch64)", output);
        var root = GdbOptionsXml();
        Assert.Equal(arm, (string?)root.Attribute("ExePath"));
        Assert.Equal("arm64", (string?)root.Attribute("TargetArchitecture"));
        Assert.Contains("ntoaarch64-gdb.exe", (string?)root.Attribute("MIDebuggerArgs"));
    }

    [Fact]
    public async Task GdbOptions_ArchOption_OverridesTheTargets()
    {
        var arm = Arm64Executable();

        var (code, _, _) = await RunGdbOptions("--arch", "aarch64", "--executable", "aarch64|" + arm, "--executable", "x86_64|" + X64Executable());

        Assert.Equal(0, code);
        Assert.Equal(arm, (string?)GdbOptionsXml().Attribute("ExePath"));
    }

    [Theory]
    [InlineData("arm64")]
    [InlineData("X86_64")]
    public async Task GdbOptions_UnknownArch_IsQclr1043(string arch)
    {
        var (code, _, error) = await RunGdbOptions("--arch", arch, "--executable", "x86_64|" + X64Executable());

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: --arch must be one of", error);
    }

    [Theory]
    [InlineData("mono")]
    [InlineData("nanoclr")]
    [InlineData("Native")]
    public async Task GdbOptions_RuntimeOtherThanNative_IsQclr1043(string runtime)
    {
        var (code, _, error) = await RunGdbOptions("--runtime", runtime, "--executable", "x86_64|" + X64Executable());

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1043: gdb-options is for Tier 0 (--runtime native) programs, not {runtime}", error.Trim());
        Assert.False(File.Exists(GdbOut));
    }

    [Fact]
    public async Task GdbOptions_PositionalFile_IsQclr1043()
    {
        var file = AppFile();

        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), file);

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1043: gdb-options takes no files ('{file}'); program arguments go after --", error.Trim());
    }

    [Fact]
    public async Task GdbOptions_NoTarget_IsQclr1040()
    {
        var (code, _, error) = await RunTool("gdb-options", "--app-name", "App", "--relay", Relay(), "--qnx-host", QnxHost("x86_64"),
                                             "--qnx-target", temp.Combine("sdp", "target", "qnx"), "--out", GdbOut,
                                             "--executable", "x86_64|" + X64Executable());

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1040: ", error);
    }

    [Fact]
    public async Task GdbOptions_TargetsFileOption_IsHonoured()
    {
        var other = temp.Combine("other.json");
        var store = TargetStore.Load(other);
        store.Put(new Target("vm", "192.0.2.9", 22, "root", temp.Combine("no-key"), null, "x86_64", "/tmp/qclr", true, 8200));
        store.Save();
        AddGdbTarget();

        var (code, output, _) = await RunGdbOptions("--targets-file", other, "--executable", "x86_64|" + X64Executable());

        Assert.Equal(0, code);
        Assert.Contains("(target vm, qconn 192.0.2.9:8200, x86_64)", output);
    }

    [Fact]
    public async Task GdbOptions_MissingRelay_IsQclr1069()
    {
        AddGdbTarget();
        var missing = temp.Combine("nowhere", "qclr-gdb.exe");

        var (code, _, error) = await RunTool("gdb-options", "--app-name", "App", "--relay", missing, "--qnx-host", QnxHost("x86_64"),
                                             "--qnx-target", temp.Combine("sdp", "target", "qnx"), "--out", GdbOut,
                                             "--executable", "x86_64|" + X64Executable());

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1069: no qclr-gdb at {missing}", error.Trim());
    }

    [Fact]
    public async Task GdbOptions_NoGdbForTheArch_IsQclr1069NamingItsPath()
    {
        AddGdbTarget(arch: "aarch64");
        var host = QnxHost("x86_64");

        var (code, _, error) = await RunTool("gdb-options", "--app-name", "App", "--relay", Relay(), "--qnx-host", host,
                                             "--qnx-target", temp.Combine("sdp", "target", "qnx"), "--out", GdbOut,
                                             "--executable", "aarch64|" + Arm64Executable());

        Assert.Equal(125, code);
        Assert.StartsWith($"qclr-run : error QCLR1069: no GDB for aarch64 at {Path.Combine(host, "usr", "bin", "ntoaarch64-gdb.exe")}", error);
        Assert.Contains("--qnx-host must be the SDP's host\\win64\\x86_64 folder", error);
    }

    [Fact]
    public async Task GdbOptions_NoExecutableForTheArch_IsQclr1054()
    {
        var (code, _, error) = await RunGdbOptions("--executable", "aarch64|" + Arm64Executable());

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1054: no Tier 0 executable for x86_64", error);
    }

    [Fact]
    public async Task GdbOptions_MissingExecutable_IsQclr1054()
    {
        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + temp.Combine("qnx", "x86_64", "Gone"));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1054: Tier 0 executable ", error);
    }

    [Fact]
    public async Task GdbOptions_BadAppName_IsRefused()
    {
        AddGdbTarget();

        var (code, _, error) = await RunTool("gdb-options", "--app-name", "-App", "--relay", Relay(), "--qnx-host", QnxHost("x86_64"),
                                             "--qnx-target", temp.Combine("sdp", "target", "qnx"), "--out", GdbOut,
                                             "--executable", "x86_64|" + X64Executable());

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error: --app-name '-App' must be", error);
    }

    [Fact]
    public async Task GdbOptions_Ipv6Target_IsQclr1069()
    {
        AddGdbTarget(host: "::1");

        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable());

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1069: the target host '::1' must be a host name or IPv4 address", error);
        Assert.False(File.Exists(GdbOut));
    }

    [Fact]
    public async Task GdbOptions_UnknownOption_IsRefused()
    {
        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--debug", "0");

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error: unknown option --debug", error.Trim());
    }

    [Fact]
    public async Task GdbOptions_SourceRoots_AreMappedByDrive()
    {
        var (code, _, _) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--source-root", temp.Path, "--source-root", temp.Combine("src"));

        Assert.Equal(0, code);
        var entry = Assert.Single(GdbOptionsXml().Element(gdbNs + "SourceMap")!.Elements(gdbNs + "SourceMapEntry"));
        Assert.Equal(Path.GetPathRoot(temp.Path), (string?)entry.Attribute("EditorPath"));
    }

    private List<(string? Editor, string? Compile)> GdbSourceMap() =>
        GdbOptionsXml().Element(gdbNs + "SourceMap")!.Elements(gdbNs + "SourceMapEntry")
                       .Select(e => ((string?)e.Attribute("EditorPath"), (string?)e.Attribute("CompileTimePath"))).ToList();

    [Fact]
    public async Task GdbOptions_SourceMaps_ComeFirstAsFullPathsInTheirOrder()
    {
        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(),
                                                   "--source-map", temp.Combine("work") + "|" + temp.Combine("ci", "work"),
                                                   "--source-map", @"E:\lib|F:\build\lib\");

        Assert.Equal("", error);
        Assert.Equal(0, code);
        var map = GdbSourceMap();
        Assert.Equal([(temp.Combine("work") + "\\", temp.Combine("ci", "work") + "\\"), (@"E:\lib\", @"F:\build\lib\")], map[..2]);
        Assert.Equal((Path.GetPathRoot(temp.Path), Path.GetPathRoot(temp.Path)), map[2]);
    }

    [Fact]
    public async Task GdbOptions_RelativeSourceMap_IsMadeAFullPath()
    {
        var (code, _, _) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--source-map", @"src|obj\ci");

        Assert.Equal(0, code);
        Assert.Equal((Path.GetFullPath("src") + "\\", Path.GetFullPath(@"obj\ci") + "\\"), GdbSourceMap()[0]);
    }

    [Fact]
    public async Task GdbOptions_SourceMapArch_IsTheChosenArch()
    {
        AddGdbTarget(arch: "aarch64");

        var (code, _, _) = await RunGdbOptions("--executable", "aarch64|" + Arm64Executable(),
                                               "--source-map", @"C:\src\{arch}|C:\ci\{arch}\obj\{arch}");

        Assert.Equal(0, code);
        Assert.Equal((@"C:\src\aarch64\", @"C:\ci\aarch64\obj\aarch64\"), GdbSourceMap()[0]);
    }

    [Fact]
    public async Task GdbOptions_SourceMapArch_FollowsTheArchOption()
    {
        var (code, _, _) = await RunGdbOptions("--arch", "aarch64", "--executable", "aarch64|" + Arm64Executable(),
                                               "--source-map", @"C:\src\{arch}|C:\ci\{arch}");

        Assert.Equal(0, code);
        Assert.Equal((@"C:\src\aarch64\", @"C:\ci\aarch64\"), GdbSourceMap()[0]);
    }

    [Theory]
    [InlineData(@"C:\src")]
    [InlineData(@"C:\src|")]
    [InlineData(@"|C:\ci")]
    [InlineData("|")]
    [InlineData(@"C:\a|C:\b|C:\c")]
    public async Task GdbOptions_MalformedSourceMap_IsQclr1043AndWritesNothing(string spec)
    {
        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--source-map", spec);

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1043: --source-map '{spec}' must be EDITOR_FOLDER|COMPILE_TIME_FOLDER", error.Trim());
        Assert.False(File.Exists(GdbOut));
    }

    [Fact]
    public async Task GdbOptions_PathsWithSpaces_AreQuotedInTheLaunchLine()
    {
        AddGdbTarget();
        var exe = temp.File(Path.Combine("my apps", "x86_64", "App"), "x86_64 executable");
        var output = temp.Combine("my obj", "options.xml");

        var (code, text, _) = await RunTool("gdb-options", "--app-name", "App", "--relay", Relay(), "--qnx-host", QnxHost("x86_64"),
                                            "--qnx-target", temp.Combine("sdp", "target", "qnx"), "--out", output, "--executable", "x86_64|" + exe);

        Assert.Equal(0, code);
        Assert.Contains($"[qclr-run] in VS's Command Window: Debug.MIDebugLaunch /Executable:\"{exe}\" /OptionsFile:\"{output}\"{Environment.NewLine}", text);
        Assert.Contains($"[qclr-run] gdb options: {output} (", text);
    }

    [Fact]
    public async Task TargetList_EndsEachLineWithTheQconnPort()
    {
        AddGdbTarget(qconnPort: 8100);

        var (code, output, _) = await RunTool("target", "list");

        Assert.Equal(0, code);
        Assert.EndsWith("/tmp/qclr  qconn 8100", output.TrimEnd());
    }

    [Fact]
    public async Task TargetList_DefaultQconnPort_Is8000()
    {
        AddTarget("pi", isDefault: true);

        var (_, output, _) = await RunTool("target", "list");

        Assert.EndsWith("  qconn 8000", output.TrimEnd());
    }

    [Fact]
    public async Task GdbOptions_ResponseFile_IsRead()
    {
        AddGdbTarget();
        var exe = X64Executable();
        var rsp = temp.File("gdb.rsp", string.Join("\n", "--runtime", "native", "--app-name", "App", "--relay", Relay(), "--qnx-host", QnxHost("x86_64"),
                                                    "--qnx-target", temp.Combine("sdp", "target", "qnx"), "--out", GdbOut, "--executable", "x86_64|" + exe));

        var (code, _, error) = await RunTool("gdb-options", "@" + rsp);

        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Equal(exe, (string?)GdbOptionsXml().Attribute("ExePath"));
    }

    // ArgumentsFile (task 0019 step 3): one program argument per line

    private string ArgumentsBytes(byte[] bytes)
    {
        var path = temp.Combine("args.txt");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string ArgumentsText(string text) => ArgumentsBytes(new System.Text.UTF8Encoding(false).GetBytes(text));

    [Fact]
    public void ArgumentsFile_Null_IsNone() => Assert.Empty(Program.ArgumentsFile(null));

    [Fact]
    public void ArgumentsFile_EmptyFile_IsNone() => Assert.Empty(Program.ArgumentsFile(ArgumentsText("")));

    [Theory]
    [InlineData("a\nb\nc", new[] { "a", "b", "c" })]
    [InlineData("a\nb\nc\n", new[] { "a", "b", "c" })]
    [InlineData("a\r\nb\r\nc\r\n", new[] { "a", "b", "c" })]
    [InlineData("a\r\nb\nc", new[] { "a", "b", "c" })]
    [InlineData("2000", new[] { "2000" })]
    [InlineData("2000\n", new[] { "2000" })]
    [InlineData("2000\r\n", new[] { "2000" })]
    public void ArgumentsFile_OneArgumentPerLine(string text, string[] expected) =>
        Assert.Equal(expected, Program.ArgumentsFile(ArgumentsText(text)));

    [Theory]
    [InlineData("a\n\nb", new[] { "a", "", "b" })]
    [InlineData("a\r\n\r\nb\r\n", new[] { "a", "", "b" })]
    [InlineData("a\n\n", new[] { "a", "" })]
    [InlineData("\n", new[] { "" })]
    [InlineData("\r\n", new[] { "" })]
    [InlineData("\na", new[] { "", "a" })]
    public void ArgumentsFile_EmptyLines_AreEmptyArguments(string text, string[] expected) =>
        Assert.Equal(expected, Program.ArgumentsFile(ArgumentsText(text)));

    [Theory]
    [InlineData("a b\n", "a b")]
    [InlineData("  padded  \n", "  padded  ")]
    [InlineData("\ttab\n", "\ttab")]
    [InlineData("say \"hi\"\n", "say \"hi\"")]
    [InlineData("'single'\n", "'single'")]
    [InlineData(@"C:\x\ y" + "\n", @"C:\x\ y")]
    [InlineData("$HOME;*|&\n", "$HOME;*|&")]
    [InlineData("grüße ελληνικά 日本\n", "grüße ελληνικά 日本")]
    [InlineData("😀\n", "😀")]
    [InlineData("@rsp\n", "@rsp")]
    [InlineData("--\n", "--")]
    [InlineData("--target\n", "--target")]
    public void ArgumentsFile_LinesAreKeptVerbatim(string text, string expected) =>
        Assert.Equal([expected], Program.ArgumentsFile(ArgumentsText(text)));

    [Theory]
    [InlineData("a\rb\n", "a\rb")]       // a CR not before an LF stays
    [InlineData("a\r\r\n", "a\r")]       // only one CR is dropped
    [InlineData("a\r", "a")]             // the last line's CR too, with no LF after it
    [InlineData("a\r\r", "a\r")]
    public void ArgumentsFile_OnlyOneCrEndingALine_IsDropped(string text, string expected) =>
        Assert.Equal([expected], Program.ArgumentsFile(ArgumentsText(text)));

    [Theory]
    [InlineData("a\r\nb\r", new[] { "a", "b" })]
    [InlineData("a\nb\r", new[] { "a", "b" })]
    [InlineData("\r", new[] { "" })]
    public void ArgumentsFile_FinalCrWithoutLf_IsDropped(string text, string[] expected) =>
        Assert.Equal(expected, Program.ArgumentsFile(ArgumentsText(text)));

    [Fact]
    public void ArgumentsFile_Utf8Bom_IsNotPartOfTheFirstArgument() =>
        Assert.Equal(["a", "b"], Program.ArgumentsFile(ArgumentsBytes([0xEF, 0xBB, 0xBF, (byte)'a', (byte)'\n', (byte)'b', (byte)'\n'])));

    [Fact]
    public void ArgumentsFile_Missing_IsQclr1043()
    {
        var missing = temp.Combine("nowhere", "args.txt");

        var e = Assert.Throws<ToolException>(() => Program.ArgumentsFile(missing));

        Assert.Equal("QCLR1043", e.Code);
        Assert.Equal($"--arguments-file {missing} doesn't exist", e.Message);
    }

    [Fact]
    public void ArgumentsFile_AFolder_IsQclr1043() =>
        Assert.Equal("QCLR1043", Assert.Throws<ToolException>(() => Program.ArgumentsFile(temp.Path)).Code);

    [Fact]
    public async Task GdbOptions_ArgumentsFile_ComeBeforeThoseAfterDashDash()
    {
        var file = ArgumentsText("one\r\ntwo words\r\nsay \"hi\"\r\n");

        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--arguments-file", file, "--", "last", "x y");

        Assert.Equal("", error);
        Assert.Equal(0, code);
        Assert.Contains("-exec-arguments \"one\" \"two words\" \"say \\\"hi\\\"\" \"last\" \"x y\"", GdbCommands());
    }

    [Fact]
    public async Task GdbOptions_ArgumentsFileAlone_ReachesExecArguments()
    {
        var (code, _, _) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--arguments-file", ArgumentsText("2000\ngrüße\n"));

        Assert.Equal(0, code);
        Assert.Contains("-exec-arguments \"2000\" \"grüße\"", GdbCommands());
    }

    [Fact]
    public async Task GdbOptions_EmptyArgumentsFile_HasNoExecArguments()
    {
        var (code, _, _) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--arguments-file", ArgumentsText(""));

        Assert.Equal(0, code);
        Assert.DoesNotContain(GdbCommands(), c => c.StartsWith("-exec-arguments"));
    }

    [Fact]
    public async Task GdbOptions_ArgumentsFileWithAnEmptyLine_IsQclr1069AndWritesNothing()
    {
        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--arguments-file", ArgumentsText("a\n\nb\n"));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1069: a program argument is empty", error);
        Assert.False(File.Exists(GdbOut));
    }

    [Fact]
    public async Task GdbOptions_ArgumentsFileWithALoneCr_IsQclr1069AndWritesNothing()
    {
        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--arguments-file", ArgumentsText("a\rb\n"));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1069: a program argument contains a control character", error);
        Assert.False(File.Exists(GdbOut));
    }

    [Fact]
    public async Task GdbOptions_MissingArgumentsFile_IsQclr1043AndWritesNothing()
    {
        var missing = temp.Combine("nowhere", "args.txt");

        var (code, _, error) = await RunGdbOptions("--executable", "x86_64|" + X64Executable(), "--arguments-file", missing);

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1043: --arguments-file {missing} doesn't exist", error.Trim());
        Assert.False(File.Exists(GdbOut));
    }

    [Fact]
    public async Task GdbOptions_ArgumentsFileInAResponseFile_IsRead()
    {
        AddGdbTarget();
        var args = ArgumentsText("from file\n");
        var rsp = temp.File("gdb.rsp", string.Join("\n", "--app-name", "App", "--relay", Relay(), "--qnx-host", QnxHost("x86_64"),
                                                    "--qnx-target", temp.Combine("sdp", "target", "qnx"), "--out", GdbOut,
                                                    "--executable", "x86_64|" + X64Executable(), "--arguments-file", args));

        var (code, _, error) = await RunTool("gdb-options", "@" + rsp, "--", "after");

        Assert.Equal("", error);
        Assert.Equal(0, code);
        Assert.Contains("-exec-arguments \"from file\" \"after\"", GdbCommands());
    }

    // gdb-clean (task 0019 step 3): refusals come before the target is looked up or connected to

    private const string CleanPath = "/tmp/qclr-debug-0123456789abcdef0123456789abcdef-App";

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task GdbClean_NotOnePath_IsQclr1043NamingTheForm(int count)
    {
        AddGdbTarget();

        var (code, output, error) = await RunTool(["gdb-clean", .. Enumerable.Repeat(CleanPath, count)]);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: gdb-clean [--target NAME] REMOTE_PROGRAM", error.Trim());
        Assert.Equal("", output);
    }

    [Theory]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-a/../../etc/passwd")]
    [InlineData("/tmp/qclr-debug-0123456789ABCDEF0123456789abcdef-App")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-..")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-App/")]
    [InlineData("/tmp/qclr/apps/App")]
    [InlineData("/tmp")]
    [InlineData("/")]
    [InlineData("App")]
    public async Task GdbClean_NotAGdbOptionsUpload_IsQclr1043BeforeConnecting(string path)
    {
        AddGdbTarget();

        var (code, output, error) = await RunTool("gdb-clean", path);

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1043: '{path}' isn't a gdb-options upload (/tmp/qclr-debug-<32 hex>-<app>)", error.Trim());
        Assert.Equal("", output);
    }

    [Fact]
    public async Task GdbClean_BadPathAndNoTarget_IsQclr1043NotQclr1040()
    {
        var (code, _, error) = await RunTool("gdb-clean", "/etc/passwd");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: '/etc/passwd' isn't a gdb-options upload", error);
    }

    [Fact]
    public async Task GdbClean_BadPathAndUnknownTarget_IsQclr1043NotQclr1044()
    {
        AddGdbTarget();

        var (code, _, error) = await RunTool("gdb-clean", "--target", "nope", "/etc/passwd");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: ", error);
    }

    [Fact]
    public async Task GdbClean_ValidPathAndNoTarget_IsQclr1040()
    {
        var (code, output, error) = await RunTool("gdb-clean", CleanPath);

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1040: ", error);
        Assert.Equal("", output);
    }

    [Fact]
    public async Task GdbClean_ValidPathAndUnknownTarget_IsQclr1044()
    {
        AddGdbTarget();

        var (code, _, error) = await RunTool("gdb-clean", "--target", "nope", CleanPath);

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1044: target 'nope'", error);
    }

    [Fact]
    public async Task GdbClean_UnknownOption_IsRefused()
    {
        AddGdbTarget();

        var (code, _, error) = await RunTool("gdb-clean", "--debug", "0", CleanPath);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error: unknown option --debug", error.Trim());
    }

    [Fact]
    public async Task GdbClean_RemotePathFromGdbOptions_PassesTheCheck()
    {
        var (_, output, _) = await RunGdbOptions("--executable", "x86_64|" + X64Executable());
        var remote = output.Split(Environment.NewLine)[1]["[qclr-run] remote program: ".Length..];
        File.Delete(targetsFile);

        var (code, _, error) = await RunTool("gdb-clean", remote);

        // past the path check, it stops at the target lookup
        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1040: ", error);
    }

    [Fact]
    public async Task Usage_DescribesGdbCleanAndArgumentsFile()
    {
        var (_, output, _) = await RunTool("--help");

        Assert.Contains("qclr-run gdb-clean [--target NAME] REMOTE_PROGRAM", output);
        Assert.Contains("[--arguments-file FILE] [-- ARGS]", output);
        Assert.Contains("--arguments-file has one program argument per line", output);
    }
}
