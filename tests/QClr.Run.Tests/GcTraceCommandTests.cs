namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;
using Row = NetTraceBuilder.Row;

/// <summary>
/// qclr-run's <c>--trace</c> option, the <c>trace IN OUT</c> command and the summary line (task 0027 phase 1),
/// through the tool's entry point as <see cref="ProgramTests"/> does: targets have an empty known_hosts file, so a run
/// that gets past its checks fails at once with "has no key" instead of touching the network.
/// </summary>
[Collection(EnvironmentCollection.Name)]
public sealed class GcTraceCommandTests : IDisposable
{
    private readonly EnvironmentScope environment = new();

    private readonly TempFolder temp = new();

    private readonly string targetsFile;

    public GcTraceCommandTests()
    {
        targetsFile = temp.Combine("targets.json");
        temp.File("known_hosts", "");
        EnvironmentScope.Set("QCLR_TARGETS_FILE", targetsFile);
        var store = TargetStore.Load(targetsFile);
        store.Put(new Target("pi", "192.0.2.1", 22, "root", temp.Combine("no-key"), temp.Combine("known_hosts"), "x86_64", "/tmp/qclr", true));
        store.Save();
    }

    public void Dispose()
    {
        temp.Dispose();
        environment.Dispose();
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

    private string[] Mono()
    {
        temp.File(Path.Combine("mono", Runner.MonoRunner), "");
        temp.File(Path.Combine("mono", "lib", "System.Private.CoreLib.dll"), "");
        temp.File(Path.Combine("mono", Program.MonoRuntimeMarker), "");
        return ["--runtime", "mono", "--app-name", "App", "--mono-runtime", temp.Combine("mono"), temp.File("App.dll", "dll")];
    }

    private string[] NanoClr()
    {
        temp.File(Path.Combine("nanoclr-x86_64", "bin", Runner.NanoClrRunner), "runner");
        temp.File(Path.Combine("nanoclr-x86_64", "lib", "nanoFramework.nanoCLR.so"), "library");
        return ["--runtime", "nanoclr", "--app-name", "App", "--interpreter", temp.Combine("nanoclr-{arch}"), temp.File("App.pe", "pe")];
    }

    private string[] Native() => ["--runtime", "native", "--app-name", "App", "--executable", "x86_64|" + temp.File(Path.Combine("qnx", "x86_64", "App"), "exe")];

    private static RunRequest Request(string runtime, params KeyValuePair<string, string>[] environment) =>
        new(runtime, "App", "x86_64", [], [], environment, [], Verbose: false);

    // TraceOption

    [Fact]
    public void TraceOption_Absent_IsNull() => Assert.Null(Program.TraceOption(null, Request("mono")));

    [Fact]
    public void TraceOption_Mono_IsTheFullPath()
    {
        using var _ = new CurrentDirectoryScope(temp.Path);

        Assert.Equal(Path.Combine(temp.Path, "out", "gc.json"), Program.TraceOption(Path.Combine("out", "gc.json"), Request("mono")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void TraceOption_EmptyName_IsQclr1043(string path)
    {
        var e = Assert.Throws<ToolException>(() => Program.TraceOption(path, Request("mono")));

        Assert.Equal("qclr-run : error QCLR1043: --trace needs a file name", e.CanonicalLine);
    }

    [Theory]
    [InlineData("nanoclr", "--trace is for Mono apps; nanoCLR's isn't supported yet")]
    [InlineData("native", "--trace is for Mono apps: a Tier 0 program has no garbage collector")]
    public void TraceOption_OtherRuntimes_AreQclr1043(string runtime, string message) =>
        Assert.Equal($"qclr-run : error QCLR1043: {message}",
                     Assert.Throws<ToolException>(() => Program.TraceOption("gc.json", Request(runtime))).CanonicalLine);

    [Theory]
    [InlineData("MONO_DIAGNOSTICS")]
    [InlineData("DOTNET_EventPipeConfig")]
    [InlineData("DOTNET_EnableEventPipe")]
    [InlineData("DOTNET_EnableDiagnostics")]
    public void TraceOption_UserVariableItSets_IsQclr1043NamingIt(string name) =>
        Assert.Equal($"qclr-run : error QCLR1043: --trace sets the EventPipe and MONO_DIAGNOSTICS variables itself; remove --env {name}",
                     Assert.Throws<ToolException>(() => Program.TraceOption("gc.json", Request("mono", new("MSG", "x"), new(name, "1")))).CanonicalLine);

    [Fact]
    public void TraceOption_OtherUserVariables_AreFine() =>
        Assert.NotNull(Program.TraceOption("gc.json", Request("mono", new("MONO_PATH", "/x"), new("DOTNET_gcServer", "1"))));

    // run --trace, through the entry point

    [Fact]
    public async Task Run_MonoWithGcTrace_GoesOnToConnect()
    {
        var (code, _, error) = await RunTool(["run", "--trace", temp.Combine("gc.json"), .. Mono()]);

        Assert.Equal(125, code);
        Assert.Contains("has no key in", error);
        Assert.False(File.Exists(temp.Combine("gc.json")));
    }

    [Fact]
    public async Task Run_NanoClrWithGcTrace_IsQclr1043BeforeConnecting()
    {
        var (code, _, error) = await RunTool(["run", .. NanoClr(), "--trace", temp.Combine("gc.json")]);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --trace is for Mono apps; nanoCLR's isn't supported yet", error.Trim());
    }

    [Fact]
    public async Task Run_NativeWithGcTrace_IsQclr1043BeforeConnecting()
    {
        var (code, _, error) = await RunTool(["run", .. Native(), "--trace", temp.Combine("gc.json")]);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --trace is for Mono apps: a Tier 0 program has no garbage collector", error.Trim());
    }

    [Fact]
    public async Task Run_GcTraceWithUserEventPipeVariable_IsQclr1043BeforeConnecting()
    {
        var (code, _, error) = await RunTool(["run", "--env", "DOTNET_EventPipeOutputPath=/tmp/x", "--trace", temp.Combine("gc.json"), .. Mono()]);

        Assert.Equal(125, code);
        Assert.EndsWith("remove --env DOTNET_EventPipeOutputPath", error.Trim());
    }

    [Fact]
    public async Task Run_GcTraceEmpty_IsQclr1043()
    {
        var (_, _, error) = await RunTool(["run", "--trace", "", .. Mono()]);

        Assert.Equal("qclr-run : error QCLR1043: --trace needs a file name", error.Trim());
    }

    [Fact]
    public async Task Deploy_GcTrace_IsQclr1043()
    {
        var (code, _, error) = await RunTool(["deploy", "--trace", temp.Combine("gc.json"), .. Mono()]);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: --trace is for run, not deploy: run.sh never traces", error.Trim());
    }

    [Fact]
    public async Task Deploy_GcTraceInAResponseFile_IsQclr1043Too()
    {
        var rsp = temp.File("deploy.rsp", string.Join("\r\n", [.. Mono(), "--trace", "gc.json"]) + "\r\n");

        var (_, _, error) = await RunTool("deploy", "@" + rsp);

        Assert.Equal("qclr-run : error QCLR1043: --trace is for run, not deploy: run.sh never traces", error.Trim());
    }

    [Fact]
    public async Task Help_DescribesGcTraceAndTheCommand()
    {
        var (_, output, _) = await RunTool("--help");

        Assert.Contains("[--trace FILE.json (Mono)]", output);
        Assert.Contains("qclr-run trace IN.nettrace OUT.json", output);
    }

    // trace IN OUT

    private string FixtureCopy()
    {
        var path = temp.Combine("tflite-alloc-filemode.nettrace");
        File.WriteAllBytes(path, NetTraceTests.FileModeFixture());
        return path;
    }

    [Fact]
    public async Task GcTraceCommand_RealTrace_WritesTheJsonAndPrintsTheLine()
    {
        var output = temp.Combine("out", "gc.json");

        var (code, stdout, error) = await RunTool("trace", FixtureCopy(), output);

        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Equal($"[qclr-run] trace: {output} (26 pauses, max 2.316 ms, total 37.282 ms)", stdout.Trim());
        using var json = JsonDocument.Parse(File.ReadAllText(output));
        var root = json.RootElement;
        Assert.Equal("qclr-gc-trace", root.GetProperty("format").GetString());
        Assert.Equal("tflite-alloc-filemode", root.GetProperty("app").GetString());
        Assert.Equal("", root.GetProperty("target").GetString());
        Assert.Equal(53362708, root.GetProperty("processId").GetInt32());
        Assert.Equal(26, root.GetProperty("pauses").GetArrayLength());
        Assert.Equal(26, root.GetProperty("summary").GetProperty("count").GetInt32());
        Assert.Equal(37.282, root.GetProperty("summary").GetProperty("totalMs").GetDouble());
        Assert.Equal(2.3157, root.GetProperty("summary").GetProperty("maxMs").GetDouble());
        Assert.False(root.GetProperty("truncated").GetBoolean());
        Assert.Equal(0, root.GetProperty("unfinishedPauses").GetInt32());
    }

    [Fact]
    public async Task GcTraceCommand_RelativeOutput_PrintsTheFullPath()
    {
        var input = FixtureCopy();
        using var _ = new CurrentDirectoryScope(temp.Path);

        var (_, stdout, _) = await RunTool("trace", input, "rel.json");

        Assert.StartsWith($"[qclr-run] trace: {Path.Combine(temp.Path, "rel.json")} (", stdout);
    }

    [Fact]
    public async Task GcTraceCommand_TraceWithoutGcEvents_IsZeroPauses()
    {
        var input = temp.Combine("other.nettrace");
        File.WriteAllBytes(input, new NetTraceBuilder().Trace().MetadataBlock(true, new NetTraceBuilder.Meta(2, "P", 1, "E", []))
                                                       .EventBlock(true, [new Row(2, 1, 1, 10, [])]).ToArray());

        var (code, stdout, _) = await RunTool("trace", input, temp.Combine("o.json"));

        Assert.Equal(0, code);
        Assert.EndsWith("(0 pauses, max 0 ms, total 0 ms)", stdout.Trim());
    }

    [Fact]
    public async Task GcTraceCommand_TruncatedTraceWithLostEvents_SaysSo()
    {
        var input = temp.Combine("cut.nettrace");
        File.WriteAllBytes(input, new NetTraceBuilder().Trace().MetadataBlock(true, NetTraceBuilder.GcMeta())
            .EventBlock(true, [new Row(1, 1, 77, 2_000, NetTraceBuilder.GcPayload(6)), new Row(1, 4, 77, 2_500, NetTraceBuilder.GcPayload(11))])
            .ToArray(endTag: false));

        var (code, stdout, _) = await RunTool("trace", input, temp.Combine("o.json"));

        Assert.Equal(0, code);
        Assert.EndsWith("(1 pauses, max 0.5 ms, total 0.5 ms, trace cut short, 2 events lost)", stdout.Trim());
    }

    [Fact]
    public async Task GcTraceCommand_NotANetTrace_IsQclr1043NamingTheFile()
    {
        var input = temp.File("bad.nettrace", "not a trace at all");

        var (code, stdout, error) = await RunTool("trace", input, temp.Combine("o.json"));

        Assert.Equal(125, code);
        Assert.Equal("", stdout);
        Assert.Equal($"qclr-run : error QCLR1043: {input}: not a NetTrace file (no 'Nettrace' magic)", error.Trim());
        Assert.False(File.Exists(temp.Combine("o.json")));
    }

    [Fact]
    public async Task GcTraceCommand_CutInsideTheStreamHeader_IsQclr1043NotAnInternalError()
    {
        var input = temp.Combine("cut.nettrace");
        File.WriteAllBytes(input, NetTraceTests.FileModeFixture()[..20]);

        var (code, _, error) = await RunTool("trace", input, temp.Combine("o.json"));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error QCLR1043: ", error);
    }

    [Fact]
    public async Task GcTraceCommand_MissingInput_IsAnErrorWithoutAnOutputFile()
    {
        var (code, _, error) = await RunTool("trace", temp.Combine("missing.nettrace"), temp.Combine("o.json"));

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-run : error : ", error);
        Assert.DoesNotContain("internal error", error);
        Assert.False(File.Exists(temp.Combine("o.json")));
    }

    [Fact]
    public async Task GcTraceCommand_InputOverTheLimit_IsQclr1043WithoutReadingIt()
    {
        var input = temp.Combine("huge.nettrace");
        using (var f = File.Create(input)) f.SetLength(Runner.MaxGcTraceBytes + 1);

        var (code, _, error) = await RunTool("trace", input, temp.Combine("o.json"));

        Assert.Equal(125, code);
        Assert.Equal($"qclr-run : error QCLR1043: {input} is 256 MiB, over the 256 MiB a GC trace may be", error.Trim());
    }

    // task 0028 renamed gc-trace/--gc-trace to trace/--trace with no alias: the old names were never released

    [Fact]
    public async Task GcTraceCommand_OldName_IsUnknown()
    {
        var (code, stdout, error) = await RunTool("gc-trace", FixtureCopy(), temp.Combine("o.json"));

        Assert.Equal(125, code);
        Assert.Equal("", stdout);
        Assert.Equal("qclr-run : error: unknown command 'gc-trace' (qclr-run --help)", error.Trim());
        Assert.False(File.Exists(temp.Combine("o.json")));
    }

    [Fact]
    public async Task Run_OldGcTraceOption_IsUnknown()
    {
        var (code, _, error) = await RunTool(["run", "--gc-trace", temp.Combine("gc.json"), .. Mono()]);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error: unknown option --gc-trace", error.Trim());
        Assert.DoesNotContain("has no key in", error);
        Assert.False(File.Exists(temp.Combine("gc.json")));
    }

    [Fact]
    public void MaxGcTraceBytes_Is256MiB() => Assert.Equal(256L * 1024 * 1024, Runner.MaxGcTraceBytes);

    [Theory]
    [InlineData("")]
    [InlineData("in.nettrace")]
    [InlineData("a|b|c")]
    public async Task GcTraceCommand_WrongArgumentCount_IsQclr1043Usage(string args)
    {
        var (code, _, error) = await RunTool(["trace", .. args.Split('|', StringSplitOptions.RemoveEmptyEntries)]);

        Assert.Equal(125, code);
        Assert.Equal("qclr-run : error QCLR1043: trace IN.nettrace OUT.json", error.Trim());
    }

    // TraceLine

    [Fact]
    public void TraceLine_UsesInvariantNumbersWhateverTheCulture()
    {
        var trace = NetTrace.Read(NetTraceTests.FileModeFixture(), GcTrace.Keep);
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Assert.Equal("[qclr-run] trace: C:/x/gc.json (26 pauses, max 2.316 ms, total 37.282 ms)",
                         Program.TraceLine("C:/x/gc.json", trace, GcTrace.Analyze(trace)));
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void TraceLine_StartsWithThePrefix() =>
        Assert.Equal("[qclr-run] trace: ", GcTrace.Prefix);
}
