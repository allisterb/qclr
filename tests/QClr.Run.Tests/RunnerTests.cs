namespace QClr.Run.Tests;

using System.Collections.Generic;
using System.Linq;
using Xunit;

/// <summary>Golden strings for the remote commands that start a program (task 0011, "Running").</summary>
public sealed class RunnerTests
{
    private const string App = "/data/var/tmp/qclr/apps/App-nanoclr";

    private const string MonoApp = "/data/var/tmp/qclr/apps/App-mono";

    private const string Rt = "/data/var/tmp/qclr/runtimes/nanoclr-x86_64-0123456789ab";

    private const string MonoRt = "/data/var/tmp/qclr/runtimes/mono-aarch64-ba9876543210";

    // Hostile values that are still valid environment values (no NUL or newline)
    private static readonly KeyValuePair<string, string>[] hostileEnvironment =
    [
        new("NANOCLR_HEAP_SIZE", "4M"),
        new("MSG", "it's \"q\" $HOME `id` \\ a;b  c"),
    ];

    // Hostile program arguments: anything but NUL is allowed
    private static readonly string[] hostileArguments = ["it's", "\"q\"", "$HOME", "`id`", "back\\slash", "a b", "line1\nline2", "", "@file", "--"];

    private static DeployFile File(string relative) => new(relative, "C:/obj/" + relative, 1, new string('0', 64));

    private static readonly DeployFile[] nanoFiles = [File("App.pe"), File("App.pdbx"), File("Lib.pe"), File("mscorlib.pe"), File("Other.PE")];

    private static RunRequest NanoRequest(IReadOnlyList<KeyValuePair<string, string>>? environment = null) =>
        new("nanoclr", "App", "x86_64", nanoFiles, [], environment ?? [], [], Verbose: false);

    private static RunRequest MonoRequest(IReadOnlyList<KeyValuePair<string, string>>? environment = null, IReadOnlyList<string>? arguments = null) =>
        new("mono", "App", "aarch64", [File("App.dll"), File("App.pdb")], [], environment ?? [], arguments ?? [], Verbose: false);

    [Fact]
    public void NanoClrExec_ExecsTheRunnerWithMscorlibFirstThenDeployOrder()
    {
        var exec = Runner.NanoClrExec(App, Rt, nanoFiles, []);

        Assert.Equal(
            $"exec env LD_LIBRARY_PATH='{Rt}/lib' '{Rt}/nanoFramework.nanoCLR.test' " +
            $"'{App}/mscorlib.pe' '{App}/App.pe' '{App}/Lib.pe' '{App}/Other.PE'",
            exec);
    }

    [Fact]
    public void NanoClrExec_QuotesHostileEnvironmentValues()
    {
        var exec = Runner.NanoClrExec(App, Rt, [File("mscorlib.pe"), File("App.pe")], hostileEnvironment);

        Assert.Equal(
            $"exec env LD_LIBRARY_PATH='{Rt}/lib' NANOCLR_HEAP_SIZE='4M' MSG='it'\\''s \"q\" $HOME `id` \\ a;b  c' " +
            $"'{Rt}/nanoFramework.nanoCLR.test' '{App}/mscorlib.pe' '{App}/App.pe'",
            exec);
    }

    [Fact]
    public void NanoClrExec_JoinsAUserLdLibraryPathBeforeTheRuntimes()
    {
        var exec = Runner.NanoClrExec(App, Rt, [File("App.pe")], [new("LD_LIBRARY_PATH", "/opt/lib"), new("X", "1")]);

        Assert.Equal($"exec env LD_LIBRARY_PATH='/opt/lib:{Rt}/lib' X='1' '{Rt}/nanoFramework.nanoCLR.test' '{App}/App.pe'", exec);
    }

    [Fact]
    public void NanoClrExec_PeFilesInSubfoldersAreIncludedByAbsolutePath()
    {
        var exec = Runner.NanoClrExec(App, Rt, [File("sub/Lib.pe"), File("mscorlib.pe"), File("content/data.txt")], []);

        Assert.EndsWith($" '{App}/mscorlib.pe' '{App}/sub/Lib.pe'", exec);
        Assert.DoesNotContain("data.txt", exec);
    }

    [Fact]
    public void Command_NanoClr_GoldenString()
    {
        var command = Runner.Command(NanoRequest(hostileEnvironment), App, Rt);

        Assert.Equal(
            $"cd '{App}' && echo QCLRPID=$$ && exec env LD_LIBRARY_PATH='{Rt}/lib' NANOCLR_HEAP_SIZE='4M' " +
            $"MSG='it'\\''s \"q\" $HOME `id` \\ a;b  c' '{Rt}/nanoFramework.nanoCLR.test' " +
            $"'{App}/mscorlib.pe' '{App}/App.pe' '{App}/Lib.pe' '{App}/Other.PE'",
            command);
    }

    [Fact]
    public void MonoExec_Defaults_GoldenString()
    {
        var exec = Runner.MonoExec(MonoApp, MonoRt, "App", [], []);

        Assert.Equal(
            $"exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoRt}/lib' DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' " +
            $"DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' '{MonoRt}/mono-sgen' '{MonoApp}/App.dll'",
            exec);
    }

    [Fact]
    public void MonoExec_QuotesEveryProgramArgument()
    {
        var exec = Runner.MonoExec(MonoApp, MonoRt, "App", [], hostileArguments);

        Assert.EndsWith(
            $"'{MonoRt}/mono-sgen' '{MonoApp}/App.dll' 'it'\\''s' '\"q\"' '$HOME' '`id`' 'back\\slash' 'a b' 'line1\nline2' '' '@file' '--'",
            exec);
    }

    [Fact]
    public void MonoExec_JoinsUserSearchPaths_AppUserRuntime_AndUserOverridesComeLast()
    {
        var exec = Runner.MonoExec(MonoApp, MonoRt, "App",
            [new("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "0"), new("MONO_PATH", "/opt/extra"), new("LD_LIBRARY_PATH", "/opt/lib"), new("GREETING", "it's")], []);

        Assert.Equal(
            $"exec env MONO_PATH='{MonoApp}:/opt/extra:{MonoRt}/lib' LD_LIBRARY_PATH='/opt/lib:{MonoRt}/lib' " +
            $"DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='0' GREETING='it'\\''s' " +
            $"'{MonoRt}/mono-sgen' '{MonoApp}/App.dll'",
            exec);
    }

    [Fact]
    public void MonoExec_RepeatedUserSearchPaths_AreAllJoinedInOrder()
    {
        var exec = Runner.MonoExec(MonoApp, MonoRt, "App", [new("MONO_PATH", "/a"), new("MONO_PATH", "/b")], []);

        Assert.StartsWith($"exec env MONO_PATH='{MonoApp}:/a:/b:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoRt}/lib' ", exec);
    }

    [Fact]
    public void MonoExec_EmptyUserSearchPaths_AreDropped()
    {
        var exec = Runner.MonoExec(MonoApp, MonoRt, "App", [new("MONO_PATH", ""), new("LD_LIBRARY_PATH", "")], []);

        Assert.StartsWith($"exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoRt}/lib' DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' ", exec);
    }

    // Native libraries (task 0012): <app>/native goes first in LD_LIBRARY_PATH, then the user's, then the runtime's lib/

    private static NativeLibrary Native(string name) =>
        new(name, new DeployFile($"native/{name}", "C:/libs/" + name, 1, new string('0', 64)), new ElfFile(3, 183, name, [], [], [], [], []));

    [Fact]
    public void MonoExec_WithNatives_GoldenString()
    {
        var exec = Runner.MonoExec(MonoApp, MonoRt, "App", [], ["a b"], natives: true);

        Assert.Equal(
            $"exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoApp}/native:{MonoRt}/lib' DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' " +
            $"DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' '{MonoRt}/mono-sgen' '{MonoApp}/App.dll' 'a b'",
            exec);
    }

    [Fact]
    public void MonoExec_WithNativesAndAUserLdLibraryPath_PutsNativeFirstThenUserThenRuntime()
    {
        var exec = Runner.MonoExec(MonoApp, MonoRt, "App", [new("LD_LIBRARY_PATH", "/data/qclr-ort/lib:/opt/x"), new("MONO_PATH", "/u")], [], natives: true);

        Assert.StartsWith(
            $"exec env MONO_PATH='{MonoApp}:/u:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoApp}/native:/data/qclr-ort/lib:/opt/x:{MonoRt}/lib' ", exec);
    }

    [Fact]
    public void MonoExec_WithoutNatives_HasNoNativeFolder() =>
        Assert.DoesNotContain("/native", Runner.MonoExec(MonoApp, MonoRt, "App", [new("LD_LIBRARY_PATH", "/opt/x")], [], natives: false));

    [Fact]
    public void Exec_MonoRequestWithNatives_UsesTheNativeFolder()
    {
        var request = MonoRequest() with { Natives = [Native("libqclra.so")] };

        Assert.Equal(Runner.MonoExec(MonoApp, MonoRt, "App", [], [], natives: true), Runner.Exec(request, MonoApp, MonoRt));
    }

    [Fact]
    public void Exec_MonoRequestWithEmptyOrNoNatives_HasNoNativeFolder()
    {
        Assert.DoesNotContain("/native", Runner.Exec(MonoRequest() with { Natives = [] }, MonoApp, MonoRt));
        Assert.DoesNotContain("/native", Runner.Exec(MonoRequest() with { Natives = null }, MonoApp, MonoRt));
        Assert.Null(MonoRequest().Natives);
    }

    [Fact]
    public void Exec_NanoClrRequest_IgnoresNatives() =>
        Assert.Equal(Runner.NanoClrExec(App, Rt, nanoFiles, []), Runner.Exec(NanoRequest() with { Natives = [Native("libx.so")] }, App, Rt));

    [Fact]
    public void StartScript_MonoWithNatives_GoldenString()
    {
        var script = Runner.StartScript(MonoRequest([new("LD_LIBRARY_PATH", "/opt/x")]) with { Natives = [Native("libqclra.so")] }, MonoApp, MonoRt);

        Assert.Equal(
            "#!/bin/sh\n" +
            "# Starts App on Mono. Written by qclr-run deploy; a redeploy rewrites it.\n" +
            $"cd '{MonoApp}' || exit 1\n" +
            BootLine +
            RecordLine(MonoApp, MonoRt + "/mono-sgen") +
            $"exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoApp}/native:/opt/x:{MonoRt}/lib' DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' " +
            $"DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' '{MonoRt}/mono-sgen' '{MonoApp}/App.dll' \"$@\"\n",
            script);
    }

    [Fact]
    public void StartScript_MonoWithNatives_ExportsTheNativeFolderWhenRunBySh()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var app = LocalShell.ShellPath(temp.Path);
        // a stand-in mono-sgen that prints the LD_LIBRARY_PATH it was started with
        temp.File("mono-sgen", "printf '%s' \"$LD_LIBRARY_PATH\"\n");
        var script = Runner.StartScript(MonoRequest() with { Natives = [Native("libqclra.so")] }, app, app);
        temp.File("run.sh", script.Replace($"'{app}/mono-sgen'", $"sh '{app}/mono-sgen'"));

        var (code, output, error) = LocalShell.Run($"sh '{app}/run.sh'");

        Assert.True(code == 0, error);
        Assert.Equal($"{app}/native:{app}/lib", output);
    }

    [Fact]
    public void Command_Mono_GoldenString()
    {
        var command = Runner.Command(MonoRequest([new("MSG", "a b")], ["x y", "it's"]), MonoApp, MonoRt);

        Assert.Equal(
            $"cd '{MonoApp}' && echo QCLRPID=$$ && exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoRt}/lib' " +
            $"DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' MSG='a b' " +
            $"'{MonoRt}/mono-sgen' '{MonoApp}/App.dll' 'x y' 'it'\\''s'",
            command);
    }

    [Fact]
    public void Exec_PicksTheRuntimesCommand()
    {
        Assert.Equal(Runner.NanoClrExec(App, Rt, nanoFiles, []), Runner.Exec(NanoRequest(), App, Rt));
        Assert.Equal(Runner.MonoExec(MonoApp, MonoRt, "App", [], ["a"]), Runner.Exec(MonoRequest(arguments: ["a"]), MonoApp, MonoRt));
    }

    // --gc-trace (task 0027 phase 1): the run's command gets GcTrace.MonoEnvironment after the user's variables; run.sh never does

    private const string Shmem = "/dev/shmem/qclr-gc-0123456789abcdef0123456789abcdef.nettrace";

    [Fact]
    public void Command_MonoWithGcTraceEnvironment_GoldenString_AfterTheUsersVariables()
    {
        var request = MonoRequest([new("MSG", "a b")], ["x"]) with { GcTrace = "C:/out/gc.json" };

        var command = Runner.Command(request with { Environment = [.. request.Environment, .. GcTrace.MonoEnvironment(Shmem)] }, MonoApp, MonoRt);

        Assert.Equal(
            $"cd '{MonoApp}' && echo QCLRPID=$$ && exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoRt}/lib' " +
            $"DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' MSG='a b' " +
            $"DOTNET_EnableEventPipe='1' DOTNET_EventPipeOutputPath='{Shmem}' DOTNET_EventPipeOutputStreaming='1' " +
            "DOTNET_EventPipeConfig='Microsoft-DotNETRuntimeMonoProfiler:0x1:5' DOTNET_EventPipeRundown='0' DOTNET_EventPipeEnableStackwalk='0' " +
            $"MONO_DIAGNOSTICS='--diagnostic-mono-profiler=enable' '{MonoRt}/mono-sgen' '{MonoApp}/App.dll' 'x'",
            command);
    }

    [Fact]
    public void Command_GcTraceField_DoesNotChangeTheCommandByItself() =>
        Assert.Equal(Runner.Command(MonoRequest(), MonoApp, MonoRt), Runner.Command(MonoRequest() with { GcTrace = "C:/out/gc.json" }, MonoApp, MonoRt));

    [Fact]
    public void StartScript_MonoWithGcTrace_HasNoTracingVariables()
    {
        var script = Runner.StartScript(MonoRequest() with { GcTrace = "C:/out/gc.json" }, MonoApp, MonoRt);

        Assert.Equal(Runner.StartScript(MonoRequest(), MonoApp, MonoRt), script);
        Assert.DoesNotContain("EventPipe", script);
        Assert.DoesNotContain("MONO_DIAGNOSTICS", script);
    }

    [Fact]
    public void RunRequest_GcTrace_IsNullByDefault() => Assert.Null(MonoRequest().GcTrace);

    [Fact]
    public void MonoExec_GcTraceEnvironment_ReachesTheProgramWhenRunBySh()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var app = LocalShell.ShellPath(temp.Path);
        // a stand-in mono-sgen that prints what the runtime would read
        temp.File("mono-sgen", "printf '%s|%s|%s|%s' \"$DOTNET_EnableEventPipe\" \"$DOTNET_EventPipeOutputPath\" \"$DOTNET_EventPipeConfig\" \"$MONO_DIAGNOSTICS\"\n");
        var exec = Runner.MonoExec(app, app, "App", [new("MSG", "x"), .. GcTrace.MonoEnvironment("/dev/shmem/a b.nettrace")], []);

        var (code, output, error) = LocalShell.Run(exec.Replace($"'{app}/mono-sgen'", $"sh '{app}/mono-sgen'"));

        Assert.True(code == 0, error);
        Assert.Equal("1|/dev/shmem/a b.nettrace|Microsoft-DotNETRuntimeMonoProfiler:0x1:5|--diagnostic-mono-profiler=enable", output);
    }

    // The soft-debugger agent (task 0013): its options go to mono-sgen, between its path and the assembly

    private const string Agent = "'--debug' '--debugger-agent=transport=dt_socket,address=127.0.0.1:40123,server=y,suspend=y,timeout=300000'";

    private static readonly DebugOptions debug = new(0, 300);

    [Fact]
    public void MonoExec_WithRuntimeOptions_GoldenString_OptionsBetweenMonoSgenAndTheAssembly()
    {
        var exec = Runner.MonoExec(MonoApp, MonoRt, "App", [], ["a b"], runtimeOptions: debug.AgentOptions(40123));

        Assert.Equal(
            $"exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoRt}/lib' DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' " +
            $"DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' '{MonoRt}/mono-sgen' {Agent} '{MonoApp}/App.dll' 'a b'",
            exec);
    }

    [Fact]
    public void MonoExec_EmptyOrNoRuntimeOptions_IsTheDefaultCommand()
    {
        var plain = Runner.MonoExec(MonoApp, MonoRt, "App", [], ["a"]);

        Assert.Equal(plain, Runner.MonoExec(MonoApp, MonoRt, "App", [], ["a"], runtimeOptions: null));
        Assert.Equal(plain, Runner.MonoExec(MonoApp, MonoRt, "App", [], ["a"], runtimeOptions: []));
    }

    [Fact]
    public void MonoExec_RuntimeOptions_AreQuoted() =>
        Assert.Contains($"'{MonoRt}/mono-sgen' 'it'\\''s' 'a b' '{MonoApp}/App.dll'",
                        Runner.MonoExec(MonoApp, MonoRt, "App", [], [], runtimeOptions: ["it's", "a b"]));

    [Fact]
    public void MonoExec_WithNativesAndRuntimeOptions_GoldenString()
    {
        var exec = Runner.MonoExec(MonoApp, MonoRt, "App", [], [], natives: true, runtimeOptions: debug.AgentOptions(40123));

        Assert.Equal(
            $"exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoApp}/native:{MonoRt}/lib' DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' " +
            $"DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' '{MonoRt}/mono-sgen' {Agent} '{MonoApp}/App.dll'",
            exec);
    }

    [Fact]
    public void Command_MonoWithDebugAndAnAgentPort_GoldenString()
    {
        var command = Runner.Command(MonoRequest(arguments: ["--debug"]) with { Debug = debug }, MonoApp, MonoRt, agentPort: 40123);

        Assert.Equal(
            $"cd '{MonoApp}' && echo QCLRPID=$$ && exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoRt}/lib' " +
            $"DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' " +
            $"'{MonoRt}/mono-sgen' {Agent} '{MonoApp}/App.dll' '--debug'",
            command);
    }

    [Fact]
    public void Exec_MonoWithDebug_UsesTheRequestsTimeoutAndTheGivenPort()
    {
        var request = MonoRequest() with { Debug = new DebugOptions(5555, 7) };

        Assert.Equal(Runner.MonoExec(MonoApp, MonoRt, "App", [], [], runtimeOptions: new DebugOptions(5555, 7).AgentOptions(6000)),
                     Runner.Exec(request, MonoApp, MonoRt, agentPort: 6000));
        Assert.Contains("address=127.0.0.1:6000,server=y,suspend=y,timeout=7000' ", Runner.Exec(request, MonoApp, MonoRt, agentPort: 6000));
    }

    [Fact]
    public void Exec_MonoWithDebugAndNatives_HasBoth()
    {
        var request = MonoRequest() with { Debug = debug, Natives = [Native("libqclra.so")] };

        Assert.Equal(Runner.MonoExec(MonoApp, MonoRt, "App", [], [], natives: true, runtimeOptions: debug.AgentOptions(40123)),
                     Runner.Exec(request, MonoApp, MonoRt, agentPort: 40123));
    }

    [Fact]
    public void Exec_MonoWithDebugButNoAgentPort_HasNoAgent()
    {
        var request = MonoRequest() with { Debug = debug };

        Assert.Equal(Runner.MonoExec(MonoApp, MonoRt, "App", [], []), Runner.Exec(request, MonoApp, MonoRt));
        Assert.DoesNotContain("--debug", Runner.Command(request, MonoApp, MonoRt));
    }

    [Fact]
    public void Exec_MonoWithAnAgentPortButNoDebug_HasNoAgent() =>
        Assert.Equal(Runner.MonoExec(MonoApp, MonoRt, "App", [], []), Runner.Exec(MonoRequest(), MonoApp, MonoRt, agentPort: 40123));

    // nanoCLR's wire-protocol debugger (task 0014): its options go to the runner, before the .pe files

    private const string Token = $"{App}/.qclr-debug/token-0123abcd";

    private const string NanoDebugger =
        $"'--debug-listen' '127.0.0.1:40123' '--debug-token-file' '{Token}' '--wait-for-debugger' '--debug-attach-timeout' '300'";

    [Fact]
    public void Exec_NanoClrRequestWithDebug_GetsTheRunnerOptions_GoldenString()
    {
        var request = NanoRequest() with { Debug = debug with { TokenFile = "C:/Users/someone/token" } };

        Assert.Equal(
            $"exec env LD_LIBRARY_PATH='{Rt}/lib' '{Rt}/nanoFramework.nanoCLR.test' {NanoDebugger} " +
            $"'{App}/mscorlib.pe' '{App}/App.pe' '{App}/Lib.pe' '{App}/Other.PE'",
            Runner.Exec(request, App, Rt, agentPort: 40123, tokenPath: Token));
    }

    [Fact]
    public void Command_NanoClrWithDebugAndAnAgentPort_GoldenString()
    {
        var command = Runner.Command(NanoRequest([new("NANOCLR_GC_PROFILE", "lowlatency")]) with { Debug = debug }, App, Rt, agentPort: 40123, tokenPath: Token);

        Assert.Equal(
            $"cd '{App}' && echo QCLRPID=$$ && exec env LD_LIBRARY_PATH='{Rt}/lib' NANOCLR_GC_PROFILE='lowlatency' " +
            $"'{Rt}/nanoFramework.nanoCLR.test' {NanoDebugger} '{App}/mscorlib.pe' '{App}/App.pe' '{App}/Lib.pe' '{App}/Other.PE'",
            command);
    }

    [Fact]
    public void Exec_NanoClrWithDebug_UsesTheRequestsTimeoutTheGivenPortAndTheAppsTokenPath()
    {
        var request = NanoRequest() with { Debug = new DebugOptions(5555, 7, "C:/Users/someone/token") };

        var exec = Runner.Exec(request, App, Rt, agentPort: 6000, tokenPath: Token);

        Assert.Equal(Runner.NanoClrExec(App, Rt, nanoFiles, [], new DebugOptions(5555, 7).NanoClrOptions(6000, Token)), exec);
        Assert.Contains($"'--debug-listen' '127.0.0.1:6000' '--debug-token-file' '{Token}' '--wait-for-debugger' '--debug-attach-timeout' '7' ", exec);
        Assert.DoesNotContain("someone", exec);
        Assert.DoesNotContain("5555", exec);
    }

    [Fact]
    public void Exec_NanoClrWithDebugButNoAgentPort_HasNoDebugger()
    {
        var request = NanoRequest() with { Debug = debug };

        Assert.Equal(Runner.NanoClrExec(App, Rt, nanoFiles, []), Runner.Exec(request, App, Rt, tokenPath: Token));
        Assert.DoesNotContain("--debug", Runner.Command(request, App, Rt, tokenPath: Token));
    }

    [Fact]
    public void Exec_NanoClrWithDebugAndAnAgentPortButNoTokenPath_HasNoDebugger() =>
        Assert.Equal(Runner.NanoClrExec(App, Rt, nanoFiles, []), Runner.Exec(NanoRequest() with { Debug = debug }, App, Rt, agentPort: 40123));

    [Fact]
    public void Exec_NanoClrWithAnAgentPortButNoDebug_HasNoDebugger() =>
        Assert.Equal(Runner.NanoClrExec(App, Rt, nanoFiles, []), Runner.Exec(NanoRequest(), App, Rt, agentPort: 40123, tokenPath: Token));

    [Fact]
    public void Exec_NanoClrWithDebugAndNatives_IgnoresTheNatives() =>
        Assert.Equal(Runner.Exec(NanoRequest() with { Debug = debug }, App, Rt, agentPort: 40123, tokenPath: Token),
                     Runner.Exec(NanoRequest() with { Debug = debug, Natives = [Native("libx.so")] }, App, Rt, agentPort: 40123, tokenPath: Token));

    [Fact]
    public void NanoClrExec_EmptyOrNoRunnerOptions_IsTheDefaultCommand()
    {
        var plain = Runner.NanoClrExec(App, Rt, nanoFiles, []);

        Assert.Equal(plain, Runner.NanoClrExec(App, Rt, nanoFiles, [], runnerOptions: null));
        Assert.Equal(plain, Runner.NanoClrExec(App, Rt, nanoFiles, [], runnerOptions: []));
    }

    [Fact]
    public void NanoClrExec_RunnerOptions_AreQuotedAndGoBeforeThePeFiles() =>
        Assert.Equal($"exec env LD_LIBRARY_PATH='{Rt}/lib' '{Rt}/nanoFramework.nanoCLR.test' 'it'\\''s' 'a b' '$HOME' '{App}/mscorlib.pe' '{App}/App.pe'",
                     Runner.NanoClrExec(App, Rt, [File("App.pe"), File("mscorlib.pe")], [], runnerOptions: ["it's", "a b", "$HOME"]));

    [Fact]
    public void NanoClrExec_RunnerOptionsWithNoPeFiles_EndWithoutATrailingArgument() =>
        Assert.Equal($"exec env LD_LIBRARY_PATH='{Rt}/lib' '{Rt}/nanoFramework.nanoCLR.test' '--x' ",
                     Runner.NanoClrExec(App, Rt, [File("data.txt")], [], runnerOptions: ["--x"]));

    [Fact]
    public void TokenPath_IsInTheAppsDebugFolderUnderTheRunsOwnName()
    {
        Assert.Equal(".qclr-debug", Runner.DebugFolder);
        Assert.Equal("token-", Runner.TokenPrefix);
        Assert.Equal($"{App}/.qclr-debug/token-0123abcd", Runner.TokenPath(App, "0123abcd"));
        Assert.Equal("/tmp/it's/.qclr-debug/token-x", Runner.TokenPath("/tmp/it's", "x"));
    }

    [Fact]
    public void AppRun_DebugRunsArguments_StillMatchTheApp()
    {
        var exe = $"{Rt}/{Runner.NanoClrRunner}";
        string[] argv = [exe, .. debug.NanoClrOptions(40123, Token), $"{App}/mscorlib.pe", $"{App}/App.pe"];

        Assert.True(new AppRun("4242", exe, App).Matches(exe, argv));
    }

    // The lines a debug adapter reads on qclr-run's stderr (tasks 0013 and 0014)

    [Fact]
    public void ReadyLine_Mono_IsUnchanged() =>
        Assert.Equal("[qclr-run] debugger: 127.0.0.1:40123", Runner.ReadyLine(40123, "mono"));

    [Fact]
    public void ReadyLine_NanoClr_NamesTheRuntime() =>
        Assert.Equal("[qclr-run] debugger: 127.0.0.1:40123 nanoclr", Runner.ReadyLine(40123, "nanoclr"));

    [Theory]
    [InlineData(1024)]
    [InlineData(65535)]
    public void ReadyLine_StartsWithTheReadyPrefixAndThePort(int port)
    {
        Assert.Equal($"{Runner.ReadyPrefix}127.0.0.1:{port}", Runner.ReadyLine(port, "mono"));
        Assert.Equal($"{Runner.ReadyPrefix}127.0.0.1:{port} nanoclr", Runner.ReadyLine(port, "nanoclr"));
    }

    [Fact]
    public void SymbolsPrefix_IsTheLineAdaptersRead() => Assert.Equal("[qclr-run] symbols: ", Runner.SymbolsPrefix);

    private static DeployFile Local(string relative, string local) => new(relative, local, 1, new string('0', 64));

    [Fact]
    public void SymbolsLines_OneLinePerFolderOfThePeFiles_InOrderOfFirstAppearance()
    {
        using var temp = new TempFolder();

        var lines = Runner.SymbolsLines([Local("mscorlib.pe", temp.Combine("corlib", "mscorlib.pe")), Local("App.pe", temp.Combine("app", "App.pe")),
                                         Local("Lib.pe", temp.Combine("corlib", "Lib.pe"))]);

        Assert.Equal([$"[qclr-run] symbols: {temp.Combine("corlib")}", $"[qclr-run] symbols: {temp.Combine("app")}"], lines);
    }

    [Fact]
    public void SymbolsLines_FoldersDifferingOnlyInCase_AreOneLine_TheFirstSpelling()
    {
        using var temp = new TempFolder();

        var lines = Runner.SymbolsLines([Local("App.pe", temp.Combine("Bin", "App.pe")), Local("Lib.pe", temp.Combine("BIN", "Lib.pe")),
                                         Local("App.pe", temp.Combine("Bin", "App.pe"))]);

        Assert.Equal([$"[qclr-run] symbols: {temp.Combine("Bin")}"], lines);
    }

    [Fact]
    public void SymbolsLines_OnlyPeFilesCount_InAnyCase()
    {
        using var temp = new TempFolder();

        var lines = Runner.SymbolsLines([Local("App.pdbx", temp.Combine("pdbx", "App.pdbx")), Local("App.pdb", temp.Combine("pdb", "App.pdb")),
                                         Local("data.txt", temp.Combine("data", "data.txt")), Local("App.dll", temp.Combine("dll", "App.dll")),
                                         Local("pe", temp.Combine("bare", "pe")), Local("Other.PE", temp.Combine("upper", "Other.PE"))]);

        Assert.Equal([$"[qclr-run] symbols: {temp.Combine("upper")}"], lines);
    }

    [Fact]
    public void SymbolsLines_UseTheLocalFolderNotTheDeployPath()
    {
        using var temp = new TempFolder();

        var lines = Runner.SymbolsLines([Local("sub/deep/App.pe", temp.Combine("obj", "App.pe"))]);

        Assert.Equal([$"[qclr-run] symbols: {temp.Combine("obj")}"], lines);
    }

    [Fact]
    public void SymbolsLines_RelativeLocalPath_IsMadeFull() =>
        Assert.Equal([Runner.SymbolsPrefix + System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "obj")],
                     Runner.SymbolsLines([Local("App.pe", System.IO.Path.Combine("obj", "App.pe"))]));

    [Fact]
    public void SymbolsLines_NoPeFiles_IsEmpty()
    {
        Assert.Empty(Runner.SymbolsLines([]));
        Assert.Empty(Runner.SymbolsLines([Local("App.pdbx", "C:/obj/App.pdbx")]));
    }

    private const string NoDebuggerBuild =
        "this nanoCLR build has no debugger (NANO_POSIX_ENABLE_DEBUGGER): set QClrDebugInterpreterBuild (or --debug-interpreter) to a debugger build, such as posix-qnx-{arch}-ipc-dbgon";

    [Theory]
    [InlineData("error: unexpected argument '--debug-listen' (expected a .pe file)")]
    [InlineData("error: unexpected argument '--debug-listen' (expected a .pe file)\r")]
    [InlineData("error: unexpected argument '--debug-listen'")]
    public void RejectedDebugOption_DebugListen_IsABuildWithoutTheDebugger(string line) =>
        Assert.Equal(NoDebuggerBuild, Runner.RejectedDebugOption(line));

    [Theory]
    [InlineData("--debug-attach-timeout")]
    [InlineData("--debug-token-file")]
    [InlineData("--debug-some-new-option")]
    public void RejectedDebugOption_OtherDebugOption_IsAnOldDebuggerBuild(string option) =>
        Assert.Equal($"this nanoCLR debugger build predates {option}: rebuild it (QClrDebugInterpreterBuild, or --debug-interpreter)",
                     Runner.RejectedDebugOption($"error: unexpected argument '{option}' (expected a .pe file)"));

    [Theory]
    [InlineData("error: unexpected argument 'x' (expected a .pe file)")]
    [InlineData("error: unexpected argument '--verbose' (expected a .pe file)")]
    [InlineData("error: unexpected argument '--debug' (expected a .pe file)")]
    [InlineData("error: unexpected argument '--debug-' (expected a .pe file)")]
    [InlineData("error: unexpected argument '--debug-Listen' (expected a .pe file)")]
    [InlineData("error: unexpected argument '--wait-for-debugger' (expected a .pe file)")]
    [InlineData(" error: unexpected argument '--debug-listen'")]
    [InlineData("my program: error: unexpected argument '--debug-listen'")]
    [InlineData("Error: unexpected argument '--debug-listen'")]
    [InlineData("error: unexpected argument --debug-listen")]
    [InlineData("Debugger listening on 127.0.0.1:40123 (token required)")]
    [InlineData("")]
    public void RejectedDebugOption_AnyOtherLine_IsNull(string line) =>
        Assert.Null(Runner.RejectedDebugOption(line));

    [Theory]
    [InlineData("Debugger listening on 127.0.0.1:40123 (token required)")]
    [InlineData("Debugger listening on 127.0.0.1:40123 (token required)\r")]
    [InlineData("Debugger listening on 127.0.0.1:1")]
    public void IsListeningLine_TheRunnersTcpLine_IsTrue(string line) =>
        Assert.True(Runner.IsListeningLine(line));

    [Theory]
    [InlineData("Debugger listening on /tmp/nanoclr.sock")]
    [InlineData("Debugger listening on 0.0.0.0:40123")]
    [InlineData("Debugger listening on 127.0.0.10:40123")]
    [InlineData("debugger listening on 127.0.0.1:40123")]
    [InlineData(" Debugger listening on 127.0.0.1:40123")]
    [InlineData("Debugger connected.")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:40123 nanoclr")]
    [InlineData("")]
    public void IsListeningLine_AnyOtherLine_IsFalse(string line) =>
        Assert.False(Runner.IsListeningLine(line));

    [Theory]
    [InlineData("mono")]
    [InlineData("nanoclr")]
    public void StartScript_RequestWithDebug_NeverStartsUnderTheAgent(string runtime)
    {
        var (request, app, rt) = runtime == "mono" ? (MonoRequest(), MonoApp, MonoRt) : (NanoRequest(), App, Rt);

        var script = Runner.StartScript(request with { Debug = debug }, app, rt);

        Assert.Equal(Runner.StartScript(request, app, rt), script);
        Assert.DoesNotContain("debugger-agent", script);
        Assert.DoesNotContain("--debug", script);
    }

    [Fact]
    public void ReadyPrefix_IsTheLineAdaptersWaitFor() =>
        Assert.Equal("[qclr-run] debugger: ", Runner.ReadyPrefix);

    // A nanoCLR debug run of a QClrDeploy'ed app (apps/<name>-nanoclr) uses apps/<name>-nanoclr-debug (task 0014). The
    // folder choice itself is inside RunAsync, under the target lock, so it is checked on a device (tools/qclr_run_test.py).
    [Fact]
    public void DebugFolderSuffix_IsDashDebug() => Assert.Equal("-debug", Runner.DebugFolderSuffix);

    [Theory]
    [InlineData("mono", "mono-sgen")]
    [InlineData("nanoclr", "nanoFramework.nanoCLR.test")]
    public void ProgramOf_NamesTheRuntimesExecutable(string runtime, string program) =>
        Assert.Equal(program, Runner.ProgramOf(runtime));

    [Fact]
    public void WithSearchPaths_JoinsFirstUserRuntime_ThenTheOtherVariables()
    {
        var env = Runner.WithSearchPaths([new("A", "1"), new("P", "/u1"), new("B", "2"), new("P", "/u2")], ("P", "/rt", "/first"));

        Assert.Equal([new("P", "/first:/u1:/u2:/rt"), new("A", "1"), new("B", "2")], env);
    }

    [Fact]
    public void WithSearchPaths_NoUserValue_IsJustTheRuntimePart()
    {
        var env = Runner.WithSearchPaths([], ("LD_LIBRARY_PATH", "/rt/lib", null), ("MONO_PATH", "/rt/lib", ""));

        Assert.Equal([new("LD_LIBRARY_PATH", "/rt/lib"), new("MONO_PATH", "/rt/lib")], env);
    }

    [Fact]
    public void WithSearchPaths_DropsEmptyUserValues()
    {
        var env = Runner.WithSearchPaths([new("P", ""), new("P", "/u")], ("P", "/rt", null));

        Assert.Equal([new("P", "/u:/rt")], env);
    }

    [Fact]
    public void WithSearchPaths_NamesAreCaseSensitive()
    {
        var env = Runner.WithSearchPaths([new("ld_library_path", "/u")], ("LD_LIBRARY_PATH", "/rt", null));

        Assert.Equal([new("LD_LIBRARY_PATH", "/rt"), new("ld_library_path", "/u")], env);
    }

    [Fact]
    public void StartScript_NanoClr_GoldenString_PassesNoArguments()
    {
        var script = Runner.StartScript(NanoRequest([new("NANOCLR_GC_PROFILE", "lowlatency")]), App, Rt);

        Assert.Equal(
            "#!/bin/sh\n" +
            "# Starts App on nanoCLR. Written by qclr-run deploy; a redeploy rewrites it.\n" +
            $"cd '{App}' || exit 1\n" +
            BootLine +
            RecordLine(App, Rt + "/nanoFramework.nanoCLR.test") +
            $"exec env LD_LIBRARY_PATH='{Rt}/lib' NANOCLR_GC_PROFILE='lowlatency' '{Rt}/nanoFramework.nanoCLR.test' " +
            $"'{App}/mscorlib.pe' '{App}/App.pe' '{App}/Lib.pe' '{App}/Other.PE'\n",
            script);
        Assert.DoesNotContain("$@", script);
    }

    [Fact]
    public void StartScript_Mono_GoldenString_PassesItsOwnArgumentsNotTheRequests()
    {
        var script = Runner.StartScript(MonoRequest(arguments: ["baked-in"]), MonoApp, MonoRt);

        Assert.Equal(
            "#!/bin/sh\n" +
            "# Starts App on Mono. Written by qclr-run deploy; a redeploy rewrites it.\n" +
            $"cd '{MonoApp}' || exit 1\n" +
            BootLine +
            RecordLine(MonoApp, MonoRt + "/mono-sgen") +
            $"exec env MONO_PATH='{MonoApp}:{MonoRt}/lib' LD_LIBRARY_PATH='{MonoRt}/lib' DOTNET_SYSTEM_GLOBALIZATION_INVARIANT='1' " +
            $"DOTNET_SYSTEM_TIMEZONE_INVARIANT='1' '{MonoRt}/mono-sgen' '{MonoApp}/App.dll' \"$@\"\n",
            script);
    }

    // run.sh records the boot marker (TargetSession.BootId's script) for a user without /proc access
    private static readonly string BootLine = $"b=$({TargetSession.BootScript})\n";

    // run.sh records the run before exec (a temp file, then a rename), so tools see a boot-started app
    private static string RecordLine(string app, string exe) =>
        "{ printf '%s\\n' \"$$\" '" + exe + "' '" + app + "' \"boot=$b\" > .run.pid.$$ && mv -f .run.pid.$$ run.pid; } 2>/dev/null || rm -f .run.pid.$$\n";

    [Fact]
    public void StartScript_RecordsTheRunOnItsOwnLine_BeforeExec()
    {
        var lines = Runner.StartScript(NanoRequest(), App, Rt).Split('\n');

        Assert.Equal($"cd '{App}' || exit 1", lines[2]);
        Assert.Equal(BootLine.TrimEnd('\n'), lines[3]);
        Assert.Equal(RecordLine(App, Rt + "/nanoFramework.nanoCLR.test").TrimEnd('\n'), lines[4]);
        Assert.StartsWith("exec env ", lines[5]);
    }

    [Theory]
    [InlineData("nanoclr")]
    [InlineData("mono")]
    [InlineData("native")]
    public void StartScript_SetsTheBootMarkerBeforeTheRecordLine_WhichWritesIt(string runtime)
    {
        var script = runtime switch
        {
            "mono" => Runner.StartScript(MonoRequest(), MonoApp, MonoRt),
            "native" => Runner.StartScript(NativeRequest(), NativeApp, ""),
            _ => Runner.StartScript(NanoRequest(), App, Rt)
        };
        var lines = script.Split('\n');

        var boot = System.Array.IndexOf(lines, $"b=$({TargetSession.BootScript})");
        var record = System.Array.FindIndex(lines, l => l.Contains("> .run.pid.$$"));
        Assert.True(boot >= 0, "no boot line");
        Assert.Equal(boot + 1, record);
        Assert.Contains("\"boot=$b\" > .run.pid.$$", lines[record]);
        Assert.Single(lines, l => l.StartsWith("b=", System.StringComparison.Ordinal));
    }

    [Fact]
    public void StartScript_QuotesTheRecordedPaths()
    {
        var script = Runner.StartScript(NanoRequest(), "/tmp/it's", "/tmp/rt");

        Assert.Contains("printf '%s\\n' \"$$\" '/tmp/rt/nanoFramework.nanoCLR.test' '/tmp/it'\\''s' \"boot=$b\" > .run.pid.$$", script);
    }

    // Runs only run.sh's boot and record lines in a temp folder and checks run.pid as AppRun.Read would. Without
    // /dev/shmem (this host) the boot script waits 3 s and gives "", so run.pid ends "boot=".
    private static (string Text, string[] Leftovers) RunRecordLine(TempFolder temp, RunRequest request, string app, string runtime)
    {
        var lines = Runner.StartScript(request, app, runtime).Split('\n');
        var (code, _, error) = LocalShell.Run($"cd {RemoteShell.Quote(LocalShell.ShellPath(temp.Path))} || exit 1\n{lines[3]}\n{lines[4]}");
        Assert.True(code == 0, error);
        return (System.IO.File.ReadAllText(temp.Combine("run.pid")), System.IO.Directory.GetFiles(temp.Path, ".run.pid.*"));
    }

    [Theory]
    [InlineData("nanoclr")]
    [InlineData("mono")]
    public void StartScript_RecordLine_WritesRunPidInTheFormatAppRunReads(string runtime)
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var (app, rt) = runtime == "mono" ? (MonoApp, MonoRt) : (App, Rt);
        var request = runtime == "mono" ? MonoRequest() : NanoRequest();

        var (text, leftovers) = RunRecordLine(temp, request, app, rt);

        Assert.Empty(leftovers);
        Assert.EndsWith("\n", text);
        var lines = text.TrimEnd('\n').Split('\n');
        Assert.Equal(4, lines.Length);
        // AppRun.Read's checks: a PID of digits, the program under the runtimes folder (an absolute path), the app
        Assert.Matches("^[0-9]+$", lines[0]);
        Assert.Equal(RemoteShell.Join(rt, Runner.ProgramOf(runtime)), lines[1]);
        Assert.StartsWith("/data/var/tmp/qclr/runtimes/", lines[1]);
        Assert.True(RemoteShell.IsAbsolutePath(lines[1]));
        Assert.Equal(app, lines[2]);
        // no /dev/shmem here, so no marker: Parse reads it as no boot
        Assert.Equal("boot=", lines[3]);
        Assert.Equal(new AppRun(lines[0], lines[1], app), AppRun.Parse(text, app, "/data/var/tmp/qclr/runtimes"));
    }

    [Fact]
    public void StartScript_RecordLine_ReplacesAnOldRunPid()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        temp.File("run.pid", "1\n/old/exe\n/old/app\n");

        var (text, leftovers) = RunRecordLine(temp, NanoRequest(), App, Rt);

        Assert.Empty(leftovers);
        Assert.DoesNotContain("/old/", text);
        Assert.EndsWith($"\n{Rt}/nanoFramework.nanoCLR.test\n{App}\nboot=\n", text);
    }

    [Fact]
    public void StartScript_NanoClr_RecordsThePidThatTheExecdProgramRunsAs()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var app = LocalShell.ShellPath(temp.Combine("app"));
        var rt = LocalShell.ShellPath(temp.Combine("rt"));
        // a stand-in runner that prints its own PID; exec keeps the shell's, which run.sh recorded
        temp.File(System.IO.Path.Combine("rt", Runner.NanoClrRunner), "#!/bin/sh\necho \"pid=$$\"\n");
        temp.File(System.IO.Path.Combine("app", "mscorlib.pe"), "pe");
        temp.File(System.IO.Path.Combine("app", "run.sh"), Runner.StartScript(NanoRequest(), app, rt));

        var (code, output, error) = LocalShell.Run($"sh '{app}/run.sh'");

        Assert.True(code == 0, error);
        var pid = System.IO.File.ReadAllText(temp.Combine("app", "run.pid")).Split('\n');
        Assert.Equal($"pid={pid[0]}", output.Trim());
        Assert.Equal([$"{rt}/{Runner.NanoClrRunner}", app, "boot=", ""], pid[1..]);
        Assert.Empty(System.IO.Directory.GetFiles(temp.Combine("app"), ".run.pid.*"));
    }

    [Fact]
    public void StartScript_Mono_ForwardsArgumentsUnchangedWhenRunBySh()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var app = LocalShell.ShellPath(temp.Path);
        // a stand-in "mono-sgen" that prints its arguments, one per line, so the script runs locally
        var script = Runner.StartScript(MonoRequest(), app, app);
        temp.File("mono-sgen", "shift\nfor a in \"$@\"; do printf '[%s]' \"$a\"; done\n");
        temp.File("run.sh", script.Replace($"'{app}/mono-sgen'", $"sh '{app}/mono-sgen'"));

        var (code, output, error) = LocalShell.Run($"sh '{app}/run.sh' 'it'\\''s' '$HOME' 'a b' ''");

        Assert.True(code == 0, error);
        Assert.Equal("[it's][$HOME][a b][]", output);
    }

    // Tier 0 (task 0017): the app folder's own executable, no runtime folder (EnsureRuntimeOrNone gives "")

    private const string NativeApp = "/data/var/tmp/qclr/apps/Loop-native";

    private static RunRequest NativeRequest(IReadOnlyList<KeyValuePair<string, string>>? environment = null, IReadOnlyList<string>? arguments = null) =>
        new("native", "Loop", "x86_64", [File("Loop")], [], environment ?? [], arguments ?? [], Verbose: false);

    [Fact]
    public void NativeExec_NoEnvironmentOrArguments_ExecsTheExecutableByAbsolutePath() =>
        Assert.Equal($"exec env '{NativeApp}/Loop'", Runner.NativeExec(NativeApp, "Loop", [], []));

    [Fact]
    public void NativeExec_QuotesHostileEnvironmentValues_AndSetsNoSearchPaths()
    {
        var exec = Runner.NativeExec(NativeApp, "Loop", hostileEnvironment, []);

        Assert.Equal($"exec env NANOCLR_HEAP_SIZE='4M' MSG='it'\\''s \"q\" $HOME `id` \\ a;b  c' '{NativeApp}/Loop'", exec);
        Assert.DoesNotContain("LD_LIBRARY_PATH", exec);
    }

    [Fact]
    public void NativeExec_QuotesEveryArgument()
    {
        var exec = Runner.NativeExec(NativeApp, "Loop", [], hostileArguments);

        Assert.Equal(
            $"exec env '{NativeApp}/Loop' 'it'\\''s' '\"q\"' '$HOME' '`id`' 'back\\slash' 'a b' 'line1\nline2' '' '@file' '--'",
            exec);
    }

    [Fact]
    public void NativeExec_EnvironmentGoesBeforeTheExecutable_ArgumentsAfter() =>
        Assert.Equal($"exec env A='1' B='x y' '{NativeApp}/Loop' '2000' 'it'\\''s'",
                     Runner.NativeExec(NativeApp, "Loop", [new("A", "1"), new("B", "x y")], ["2000", "it's"]));

    [Fact]
    public void NativeExec_QuotesTheAppPath() =>
        Assert.Equal("exec env '/tmp/it'\\''s/Loop'", Runner.NativeExec("/tmp/it's", "Loop", [], []));

    [Fact]
    public void Exec_NativeRequest_IsNativeExecWithTheRequestsEnvironmentAndArguments() =>
        Assert.Equal(Runner.NativeExec(NativeApp, "Loop", hostileEnvironment, ["2000", "a b"]),
                     Runner.Exec(NativeRequest(hostileEnvironment, ["2000", "a b"]), NativeApp, ""));

    [Fact]
    public void Exec_NativeRequest_IgnoresTheRuntimeFolderDebugAndNatives()
    {
        var plain = Runner.Exec(NativeRequest(), NativeApp, "");

        Assert.Equal(plain, Runner.Exec(NativeRequest() with { Debug = debug, Natives = [Native("libqclrb.so.1")] }, NativeApp, Rt, 5555, "/tok"));
    }

    [Fact]
    public void Command_Native_GoldenString() =>
        Assert.Equal($"cd '{NativeApp}' && echo QCLRPID=$$ && exec env '{NativeApp}/Loop' '300'",
                     Runner.Command(NativeRequest(arguments: ["300"]), NativeApp, ""));

    [Fact]
    public void ExePath_Native_IsTheAppsOwnExecutable() =>
        Assert.Equal(NativeApp + "/Loop", Runner.ExePath(NativeRequest(), NativeApp, ""));

    [Fact]
    public void ExePath_Native_DoesNotUseTheRuntimeFolder() =>
        Assert.Equal(NativeApp + "/Loop", Runner.ExePath(NativeRequest(), NativeApp + "/", Rt));

    [Theory]
    [InlineData("nanoclr")]
    [InlineData("mono")]
    public void ExePath_Runtimes_IsTheRuntimesProgram(string runtime)
    {
        var (request, app, rt) = runtime == "mono" ? (MonoRequest(), MonoApp, MonoRt) : (NanoRequest(), App, Rt);

        Assert.Equal(rt + "/" + Runner.ProgramOf(runtime), Runner.ExePath(request, app, rt));
    }

    [Theory]
    [InlineData("native")]
    [InlineData("")]
    [InlineData("Mono")]
    public void ProgramOf_AnythingButMonoOrNanoClr_Throws(string runtime) =>
        Assert.Throws<System.ArgumentException>(() => Runner.ProgramOf(runtime));

    [Fact]
    public void NativeRuntimeName_IsNative() => Assert.Equal("native", Runner.NativeRuntimeName);

    [Fact]
    public void StartScript_Native_GoldenString_PassesItsOwnArgumentsNotTheRequests()
    {
        var script = Runner.StartScript(NativeRequest([new("MODE", "fast")], ["baked-in"]), NativeApp, "");

        Assert.Equal(
            "#!/bin/sh\n" +
            "# Starts Loop (Tier 0). Written by qclr-run deploy; a redeploy rewrites it.\n" +
            $"cd '{NativeApp}' || exit 1\n" +
            BootLine +
            RecordLine(NativeApp, NativeApp + "/Loop") +
            $"exec env MODE='fast' '{NativeApp}/Loop' \"$@\"\n",
            script);
        Assert.DoesNotContain("baked-in", script);
    }

    [Fact]
    public void StartScript_NativeWithDebug_IsTheSameScript() =>
        Assert.Equal(Runner.StartScript(NativeRequest(), NativeApp, ""), Runner.StartScript(NativeRequest() with { Debug = debug }, NativeApp, ""));

    [Fact]
    public void StartScript_Native_RecordLine_WritesARunPidAppRunAccepts()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();

        var (text, leftovers) = RunRecordLine(temp, NativeRequest(), NativeApp, "");

        Assert.Empty(leftovers);
        var lines = text.TrimEnd('\n').Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.Matches("^[0-9]+$", lines[0]);
        Assert.Equal([NativeApp + "/Loop", NativeApp, "boot="], lines[1..]);
        // no runtime folder: AppRun takes it as the app folder's own executable
        Assert.Equal(new AppRun(lines[0], NativeApp + "/Loop", NativeApp), AppRun.Parse(text, NativeApp, "/data/var/tmp/qclr/runtimes"));
    }

    [Fact]
    public void StartScript_Native_RecordsThePidThatTheExecdProgramRunsAs_AndForwardsArguments()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var app = LocalShell.ShellPath(temp.Path);
        // a stand-in executable that prints its own PID and its arguments; exec keeps the shell's PID, which run.sh recorded
        temp.File("Loop", "#!/bin/sh\necho \"pid=$$\"\nfor a in \"$@\"; do printf '[%s]' \"$a\"; done\n");
        temp.File("run.sh", Runner.StartScript(NativeRequest(), app, ""));

        var (code, output, error) = LocalShell.Run($"sh '{app}/run.sh' 'it'\\''s' '$HOME' 'a b' ''");

        Assert.True(code == 0, error);
        var pid = System.IO.File.ReadAllText(temp.Combine("run.pid")).Split('\n');
        Assert.Equal($"pid={pid[0]}\n[it's][$HOME][a b][]", output.ReplaceLineEndings("\n"));
        Assert.Equal([$"{app}/Loop", app, "boot=", ""], pid[1..]);
    }

    [Theory]
    [InlineData(false, 0, null, 0)]
    [InlineData(false, 7, null, 7)]
    [InlineData(false, 1, "", 1)]
    [InlineData(false, 255, null, 255)]
    [InlineData(false, null, "TERM", 143)]
    [InlineData(false, null, "KILL", 137)]
    [InlineData(false, null, "SEGV", 139)]
    [InlineData(false, null, "USR1", 144)]
    [InlineData(false, null, "SIGUSR2", 145)]
    [InlineData(false, 0, "TERM", 143)]
    [InlineData(false, null, "NOSUCH", 255)]
    [InlineData(false, null, null, 255)]
    [InlineData(true, null, null, 130)]
    [InlineData(true, 0, null, 130)]
    [InlineData(true, null, "TERM", 130)]
    [InlineData(true, 3, "KILL", 130)]
    public void ExitCode_MapsStatusSignalAndUserStop(bool stoppedByUser, int? status, string? signal, int expected) =>
        Assert.Equal(expected, Runner.ExitCode(stoppedByUser, status, signal));
}

public sealed class AppRunTests
{
    private const string App = "/tmp/qclr/apps/App-nanoclr";

    private const string Exe = "/tmp/qclr/runtimes/nanoclr-x86_64-0123456789ab/nanoFramework.nanoCLR.test";

    private static readonly AppRun run = new("4242", Exe, App);

    [Fact]
    public void Matches_SameExeAndAnArgumentInsideTheApp_IsTrue() =>
        Assert.True(run.Matches(Exe, [Exe, App + "/mscorlib.pe", App + "/App.pe"]));

    [Fact]
    public void Matches_DifferentExe_IsFalse() =>
        Assert.False(run.Matches("/proc/boot/sleep", ["sleep", App + "/App.pe"]));

    [Fact]
    public void Matches_ExeIsComparedExactly() =>
        Assert.False(run.Matches(Exe + "2", [Exe, App + "/App.pe"]));

    [Fact]
    public void Matches_OnlyArgvZeroInsideTheApp_IsFalse() =>
        Assert.False(run.Matches(Exe, [App + "/run.sh"]));

    [Fact]
    public void Matches_NoArguments_IsFalse() => Assert.False(run.Matches(Exe, []));

    [Theory]
    [InlineData(App)]
    [InlineData(App + "2/App.pe")]
    [InlineData("/tmp/qclr/apps/App-nanoclr-old/App.pe")]
    [InlineData("/tmp/qclr/apps/Other-nanoclr/App.pe")]
    [InlineData("x" + App + "/App.pe")]
    public void Matches_ArgumentNotInsideTheAppFolder_IsFalse(string argument) =>
        Assert.False(run.Matches(Exe, [Exe, argument]));

    [Fact]
    public void PathIn_IsRunPidInTheApp() => Assert.Equal(App + "/run.pid", AppRun.PathIn(App));

    // A Tier 0 run (task 0017): the executable's path alone names the app, so no argument is needed

    private const string NativeApp = "/tmp/qclr/apps/Loop-native";

    private const string NativeExe = NativeApp + "/Loop";

    private static readonly AppRun nativeRun = new("4242", NativeExe, NativeApp);

    [Fact]
    public void Matches_OwnExecutableWithNoArguments_IsTrue() => Assert.True(nativeRun.Matches(NativeExe, []));

    [Fact]
    public void Matches_OwnExecutableWithArgumentsOutsideTheApp_IsTrue() =>
        Assert.True(nativeRun.Matches(NativeExe, [NativeExe, "2000", "/etc/passwd"]));

    [Theory]
    [InlineData("/proc/boot/sleep")]
    [InlineData(NativeExe + "2")]
    [InlineData("/tmp/qclr/apps/Other-native/Loop")]
    [InlineData(NativeApp + "/bin/Loop")]
    public void Matches_OwnExecutable_AnotherProcessExe_IsFalse(string exe) =>
        Assert.False(nativeRun.Matches(exe, [exe, NativeApp + "/data"]));

    [Fact]
    public void Matches_ExecutableInASubfolderOfTheApp_StillNeedsAnArgumentInTheApp()
    {
        var sub = new AppRun("4242", NativeApp + "/bin/Loop", NativeApp);

        Assert.False(sub.Matches(NativeApp + "/bin/Loop", []));
        Assert.False(sub.Matches(NativeApp + "/bin/Loop", [NativeApp + "/bin/Loop"]));
        Assert.True(sub.Matches(NativeApp + "/bin/Loop", [NativeApp + "/bin/Loop", NativeApp + "/x"]));
    }

    [Fact]
    public void Matches_ExecutableInAnotherAppsFolder_StillNeedsAnArgumentInTheApp()
    {
        var other = new AppRun("4242", "/tmp/qclr/apps/Other-native/Loop", NativeApp);

        Assert.False(other.Matches("/tmp/qclr/apps/Other-native/Loop", []));
    }

    [Fact]
    public void Matches_EmptyExecutableName_IsNotTheAppsOwn()
    {
        var empty = new AppRun("4242", NativeApp + "/", NativeApp);

        Assert.False(empty.Matches(NativeApp + "/", []));
    }

    [Fact]
    public void Matches_RuntimeProgram_StillNeedsAnArgumentInTheApp() => Assert.False(run.Matches(Exe, [Exe]));
}
