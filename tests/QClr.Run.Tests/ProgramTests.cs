namespace QClr.Run.Tests;

using System;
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
        Assert.Contains("always exits 0", output);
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

    // --debug, --debug-timeout and --stop-on-stdin (task 0013)

    [Fact]
    public async Task Run_DebugWithNanoClr_IsQclr1043BeforeConnecting()
    {
        AddTarget("pi", isDefault: true);

        var (code, _, error) = await RunTool("run", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), "--debug", "0", AppFile());

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --debug is for Mono apps: nanoCLR is debugged with the nanoFramework extension", error.Trim());
    }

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

        var (_, _, error) = await RunTool("deploy", "--runtime", "nanoclr", "--app-name", "App", "--interpreter", Interpreter(), "--debug", "0", AppFile());

        Assert.StartsWith("qclr-run : error QCLR1043: --debug is for run, not deploy", error);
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

        Assert.Contains("[--debug PORT [--debug-timeout SECONDS]] (Mono only) [--stop-on-stdin]", text);
        Assert.Contains("\"[qclr-run] debugger: 127.0.0.1:PORT\" says the forward is open and the program is starting; the agent " +
                        "listens a moment later, so a debugger retries its handshake for a few seconds.", text);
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
}
