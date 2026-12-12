namespace QClr.Debug.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;

/// <summary>
/// <see cref="DebugSession"/> with its debugger created once the runtime is known (task 0014, "Backend choice"), without
/// a child: what the client sets before the debugger exists, the attach's backend choice and the replay into it, and the
/// breakpoint events for what the backend changed.
/// </summary>
public sealed class DebugSessionDeferredTests : IDisposable
{
    private readonly SessionHarness h = new(deferred: true);

    private readonly TempFolder temp = new();

    public void Dispose()
    {
        h.Dispose();
        temp.Dispose();
    }

    private const string File1 = @"C:\src\a.cs";

    private JsonObject Body(string command, string? arguments = null) => h.Call(command, arguments)["body"]!.AsObject();

    private string Failure(string command, string? arguments = null)
    {
        var request = h.Send(command, arguments);
        var response = h.Next();
        SessionHarness.AssertResponse(response, request, success: false);
        return (string)response["message"]!;
    }

    private string TokenFile(string content)
    {
        var path = Path.Combine(temp.Path, "token");
        File.WriteAllText(path, content);
        return path;
    }

    private static string Json(string text) => JsonValue.Create(text).ToJsonString();

    private JsonArray SetBreakpoints(string path, params int[] lines) =>
        Body("setBreakpoints", $$"""{"source":{"path":{{Json(path)}}},"breakpoints":[{{string.Join(",", lines.Select(l => $$"""{"line":{{l}}}"""))}}]}""")
            ["breakpoints"]!.AsArray();

    private static (int Id, bool Verified, int Line, string? Message) Of(JsonNode? b) =>
        ((int)b!["id"]!, (bool)b["verified"]!, (int)b["line"]!, (string?)b["message"]);

    // Attaches (mono) and lets the program connect and run; the messages up to the attach's response
    private async Task<List<JsonObject>> Attached(string members = "")
    {
        var request = h.Send("attach", $$"""{"port":5555{{(members.Length > 0 ? "," + members : "")}}}""");
        h.Debugger.WaitForConnect();
        var ready = h.Debugger.RaiseReady();
        var seen = h.Until(m => SessionHarness.IsResponse(m, "attach"));
        SessionHarness.AssertResponse(seen[^1], request);
        h.Call("configurationDone");
        await ready.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
        return seen;
    }

    // --- before the debugger exists

    [Fact]
    public void SetBreakpoints_BeforeTheDebugger_AreVerifiedOnTheirOwnLinesWithTheSessionsIds()
    {
        var first = Body("setBreakpoints", $$"""{"source":{"path":{{Json(File1)}}},"breakpoints":[{"line":10},{"line":20,"condition":"i > 3"}]}""");
        var second = SetBreakpoints(File1, 30);

        Assert.Equal([(1, true, 10, null), (2, true, 20, null)], first["breakpoints"]!.AsArray().Select(Of));
        Assert.Equal([(3, true, 30, (string?)null)], second.Select(Of));
        Assert.Empty(h.Calls);
    }

    [Fact]
    public void Threads_BeforeTheDebugger_IsAnEmptyList()
    {
        Assert.Equal("""{"threads":[]}""", Body("threads").ToJsonString());
        Assert.Empty(h.Calls);
    }

    [Fact]
    public void SetExceptionBreakpoints_BeforeTheDebugger_IsAnswered()
    {
        Assert.Equal("{}", Body("setExceptionBreakpoints", """{"filters":["all"]}""").ToJsonString());
        Assert.Empty(h.Calls);
    }

    [Theory]
    [InlineData("stackTrace", """{"threadId":1}""")]
    [InlineData("scopes", """{"frameId":1}""")]
    [InlineData("variables", """{"variablesReference":1}""")]
    [InlineData("exceptionInfo", """{"threadId":1}""")]
    [InlineData("continue", """{"threadId":1}""")]
    [InlineData("next", """{"threadId":1}""")]
    [InlineData("stepIn", """{"threadId":1}""")]
    [InlineData("stepOut", """{"threadId":1}""")]
    [InlineData("pause", """{"threadId":1}""")]
    public void StopTimeRequests_BeforeTheDebugger_FailSayingTheProgramHasntStarted(string command, string arguments)
    {
        Assert.Equal("the program hasn't started yet", Failure(command, arguments));
        Assert.Empty(h.Calls);
    }

    [Fact]
    public void Evaluate_BeforeTheDebugger_ShowsWhyAsTheResult()
    {
        var body = Body("evaluate", """{"expression":"x","context":"hover"}""");

        Assert.Equal("the program hasn't started yet", (string?)body["result"]);
    }

    // --- attach: the backend and the replay

    [Fact]
    public async Task Attach_NanoClr_CreatesItsDebuggerWithTheTokenAndSymbols_ThenReplaysWhatTheClientSet()
    {
        SetBreakpoints(File1, 10, 20);
        h.Call("setExceptionBreakpoints", """{"filters":["all"]}""");
        h.Debugger.Breakpoints = [new(99, true, 10, null), new(98, false, 20, "no code here")];

        var seen = await Attached($$"""
            "runtime":"nanoclr","tokenFile":{{Json(TokenFile("s3cret\n"))}},"symbols":["C:\\app\\bin","D:\\lib"]
            """);

        Assert.Equal(["Create(nanoclr)", $"SetBreakpoints({File1}: 10/-, 20/-)", "BreakOnAllExceptions(True)", "Connect(127.0.0.1, 5555, 30)"],
                     h.Calls.Take(4));
        var target = Assert.Single(h.Targets);
        Assert.Equal(("nanoclr", "s3cret"), (target.Runtime, Encoding.ASCII.GetString(target.Token!)));
        Assert.True(target.ProgramOutput);
        Assert.Equal([@"C:\app\bin", @"D:\lib"], target.SymbolFolders);
        // only the breakpoint that differs from what the client was told, with the session's id
        var changed = Assert.Single(seen, m => SessionHarness.IsEvent(m, "breakpoint"));
        Assert.Equal("changed", (string?)changed["body"]!["reason"]);
        Assert.Equal((2, false, 20, "no code here"), Of(changed["body"]!["breakpoint"]));
        Assert.True(seen.IndexOf(changed) < seen.Count - 1, "the event comes before the attach's answer");
    }

    [Fact]
    public async Task Attach_WithoutRuntime_CreatesTheMonoDebuggerWithoutAToken()
    {
        await Attached();

        var target = Assert.Single(h.Targets);
        Assert.Equal(("mono", null), (target.Runtime, target.Token));
        Assert.Empty(target.SymbolFolders);
        Assert.DoesNotContain(h.Calls, c => c.StartsWith("BreakOnAllExceptions", StringComparison.Ordinal));
        Assert.DoesNotContain(h.Calls, c => c.StartsWith("SetBreakpoints", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Attach_FilterTurnedOffBefore_IsReplayedAsOff()
    {
        h.Call("setExceptionBreakpoints", """{"filters":["all"]}""");
        h.Call("setExceptionBreakpoints", """{"filters":[]}""");

        await Attached();

        Assert.Equal(1, h.CountOf("BreakOnAllExceptions(False)"));
        Assert.Equal(0, h.CountOf("BreakOnAllExceptions(True)"));
    }

    [Fact]
    public async Task Attach_ReplayedBreakpointsThatMatch_SendNoEvents()
    {
        SetBreakpoints(File1, 10);
        h.Debugger.Breakpoints = [new(57, true, 10, null)];

        var seen = await Attached();

        Assert.DoesNotContain(seen, m => SessionHarness.IsEvent(m, "breakpoint"));
    }

    [Theory]
    [InlineData("\"runtime\":\"Mono\"", "\"runtime\" must be \"mono\" or \"nanoclr\"")]
    [InlineData("\"runtime\":5", "\"runtime\" must be \"mono\" or \"nanoclr\"")]
    [InlineData("\"runtime\":\"nanoclr\"", "attaching to nanoCLR needs \"tokenFile\"")]
    [InlineData("\"symbols\":\"C:\\\\x\"", "\"symbols\" must be an array of folders")]
    public void Attach_BadBackendArguments_FailWithoutCreatingADebugger(string members, string message)
    {
        Assert.StartsWith(message, Failure("attach", $$"""{"port":5555,{{members}}}"""));
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Attach_AfterABadOne_StillCreatesTheDebugger()
    {
        Failure("attach", """{"port":5555,"runtime":"jvm"}""");

        await Attached();

        Assert.Equal(1, h.CountOf("Create(mono)"));
    }

    [Fact]
    public void Attach_MonoConnectFails_SuggestsTheNanoClrSettings()
    {
        // a nanoCLR runner doesn't answer Mono's handshake
        h.Debugger.OnConnect = (_, _, _) => throw new IOException("connection refused");
        var request = h.Send("attach", """{"port":5555}""");

        var response = h.Until(m => SessionHarness.IsResponse(m, "attach"))[^1];

        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("couldn't attach to 127.0.0.1:5555 (for a nanoCLR app, set \"runtime\": \"nanoclr\" and \"tokenFile\") (connection refused)",
                     (string?)response["message"]);
    }

    [Fact]
    public void Attach_NanoClrConnectFails_HasNoRuntimeHint()
    {
        h.Debugger.OnConnect = (_, _, _) => throw new IOException("connection refused");
        var request = h.Send("attach", $$"""{"port":5555,"runtime":"nanoclr","tokenFile":{{Json(TokenFile("t"))}}}""");

        var response = h.Until(m => SessionHarness.IsResponse(m, "attach"))[^1];

        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("couldn't attach to 127.0.0.1:5555 (connection refused)", (string?)response["message"]);
    }

    [Fact]
    public void Attach_FactoryThatThrows_FailsTheAttachWithItsMessage()
    {
        h.CreateFailure = new InvalidOperationException("no token for nanoCLR");

        Assert.Equal("no token for nanoCLR", Failure("attach", """{"port":5555}"""));
        Assert.Equal(["Create(mono)"], h.Calls);
    }

    // --- the backend's changes

    [Fact]
    public async Task SetBreakpoints_WithTheDebugger_AnswersWithTheSessionsIdsByPosition()
    {
        await Attached();
        h.Debugger.Breakpoints = [new(70, true, 10, null), new(71, false, 20, "later")];

        var answered = SetBreakpoints(File1, 10, 20);

        Assert.Equal([(1, true, 10, null), (2, false, 20, "later")], answered.Select(Of));
    }

    [Fact]
    public async Task BreakpointsChanged_SendsAnEventOnlyForEachBreakpointThatDiffers()
    {
        await Attached();
        h.Debugger.Breakpoints = [new(70, true, 10, null), new(71, true, 20, null), new(72, false, 30, "x")];
        SetBreakpoints(File1, 10, 20, 30);

        h.Debugger.RaiseBreakpointsChanged(File1, [new(80, true, 10, null), new(81, true, 22, null), new(82, true, 30, null)]);

        var first = h.Next();
        var second = h.Next();
        h.AssertQuiet();
        Assert.Equal((2, true, 22, (string?)null), Of(first["body"]!["breakpoint"]));
        Assert.Equal((3, true, 30, (string?)null), Of(second["body"]!["breakpoint"]));
        Assert.All(new[] { first, second }, e => Assert.Equal("changed", (string?)e["body"]!["reason"]));
    }

    [Fact]
    public async Task BreakpointsChanged_TheSameAgain_SendsNothing()
    {
        await Attached();
        h.Debugger.Breakpoints = [new(70, true, 10, null)];
        SetBreakpoints(File1, 10);

        h.Debugger.RaiseBreakpointsChanged(File1, [new(90, true, 12, null)]);
        SessionHarness.AssertEvent(h.Next(), "breakpoint");
        h.Debugger.RaiseBreakpointsChanged(File1, [new(91, true, 12, null)]);

        h.AssertQuiet();
    }

    [Fact]
    public async Task BreakpointsChanged_PathInAnotherCase_IsTheSameFile()
    {
        await Attached();
        h.Debugger.Breakpoints = [new(70, true, 10, null)];
        SetBreakpoints(File1, 10);

        h.Debugger.RaiseBreakpointsChanged(File1.ToUpperInvariant(), [new(90, false, 10, "gone")]);

        Assert.Equal((1, false, 10, "gone"), Of(h.Next()["body"]!["breakpoint"]));
    }

    [Fact]
    public async Task BreakpointsChanged_UnknownFileOrExtraResults_AreIgnored()
    {
        await Attached();
        h.Debugger.Breakpoints = [new(70, true, 10, null)];
        SetBreakpoints(File1, 10);

        h.Debugger.RaiseBreakpointsChanged(@"C:\src\other.cs", [new(1, false, 1, "x")]);
        h.Debugger.RaiseBreakpointsChanged(File1, [new(70, true, 10, null), new(71, false, 11, "extra")]);
        h.Debugger.RaiseBreakpointsChanged(File1, []);

        h.AssertQuiet();
    }

    [Fact]
    public async Task BreakpointsChanged_ForLinesTheClientHasSinceReplaced_IsIgnored()
    {
        // results for the file's older lines would be matched by position against the new answer
        await Attached();
        h.Debugger.Breakpoints = [new(70, true, 10, null), new(71, true, 20, null)];
        SetBreakpoints(File1, 10, 20);
        var older = h.Debugger.LinesFor(File1)!;
        SetBreakpoints(File1, 40, 50);

        h.Debugger.RaiseBreakpointsChanged(File1, [new(80, false, 10, "moved"), new(81, true, 25, null)], older);
        h.AssertQuiet();
        // the current lines' results still count
        h.Debugger.RaiseBreakpointsChanged(File1, [new(82, true, 10, null), new(83, true, 51, null)]);

        Assert.Equal((4, true, 51, (string?)null), Of(h.Next()["body"]!["breakpoint"]));
        h.AssertQuiet();
    }

    [Fact]
    public async Task BreakpointsChanged_ForEqualButOtherLines_IsIgnored()
    {
        // only the very list the session passed counts
        await Attached();
        h.Debugger.Breakpoints = [new(70, true, 10, null)];
        SetBreakpoints(File1, 10);

        h.Debugger.RaiseBreakpointsChanged(File1, [new(80, false, 10, "gone")], [(10, null)]);

        h.AssertQuiet();
    }

    [Fact]
    public async Task BreakpointsChanged_AfterTheClientSetTheFileAgain_ComparesWithTheNewAnswer()
    {
        await Attached();
        h.Debugger.Breakpoints = [new(70, true, 10, null)];
        SetBreakpoints(File1, 10);
        h.Debugger.Breakpoints = [new(71, true, 40, null)];
        SetBreakpoints(File1, 40);

        h.Debugger.RaiseBreakpointsChanged(File1, [new(72, true, 41, null)]);

        Assert.Equal((2, true, 41, (string?)null), Of(h.Next()["body"]!["breakpoint"]));
    }
}

/// <summary><see cref="DebugSession.AttachTarget"/>: an attach's <c>runtime</c>, <c>tokenFile</c> and <c>symbols</c> (task 0014).</summary>
public sealed class AttachTargetTests : IDisposable
{
    private readonly TempFolder temp = new();

    public void Dispose() => temp.Dispose();

    private static DebugTarget Target(string json) => DebugSession.AttachTarget(JsonNode.Parse(json)!.AsObject());

    private static ArgumentException Rejected(string json) => Assert.Throws<ArgumentException>(() => Target(json));

    private string TokenFile(byte[] content)
    {
        var path = Path.Combine(temp.Path, "token-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, content);
        return path;
    }

    private string NanoClr(byte[] token) => $$"""{"runtime":"nanoclr","tokenFile":{{JsonValue.Create(TokenFile(token)).ToJsonString()}}}""";

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"runtime":null}""")]
    [InlineData("""{"runtime":"mono"}""")]
    public void Runtime_AbsentOrMono_IsMonoWithoutAToken(string json)
    {
        var t = Target(json);

        Assert.Equal((DebugTarget.Mono, null), (t.Runtime, t.Token));
        Assert.Empty(t.SymbolFolders);
    }

    [Fact]
    public void Runtime_Mono_DoesNotReadATokenFile() =>
        Assert.Null(Target("""{"runtime":"mono","tokenFile":"C:\\no\\such\\token"}""").Token);

    [Theory]
    [InlineData("\"nanoCLR\"")]
    [InlineData("\"Mono\"")]
    [InlineData("\"\"")]
    [InlineData("\"coreclr\"")]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("[\"mono\"]")]
    [InlineData("{}")]
    public void Runtime_Other_IsRejected(string runtime) =>
        Assert.Equal("\"runtime\" must be \"mono\" or \"nanoclr\"", Rejected($$"""{"runtime":{{runtime}}}""").Message);

    [Theory]
    [InlineData("""{"runtime":"nanoclr"}""")]
    [InlineData("""{"runtime":"nanoclr","tokenFile":null}""")]
    [InlineData("""{"runtime":"nanoclr","tokenFile":5}""")]
    public void NanoClr_WithoutTokenFile_IsRejectedAskingForIt(string json) =>
        Assert.StartsWith("attaching to nanoCLR needs \"tokenFile\"", Rejected(json).Message);

    [Fact]
    public void NanoClr_MissingTokenFile_IsRejectedNamingIt()
    {
        var missing = Path.Combine(temp.Path, "missing");

        var e = Rejected($$"""{"runtime":"nanoclr","tokenFile":{{JsonValue.Create(missing).ToJsonString()}}}""");

        Assert.StartsWith($"\"tokenFile\" {missing}: ", e.Message);
    }

    [Theory]
    [InlineData("abc", "abc")]
    [InlineData("abc\n", "abc")]
    [InlineData("abc\r\n", "abc")]
    [InlineData("abc\n\n", "abc\n")]
    [InlineData("abc\r", "abc\r")]
    [InlineData(" abc ", " abc ")]
    public void NanoClr_Token_IsTheFileWithoutOneTrailingLineEnd(string content, string token)
    {
        var t = Target(NanoClr(Encoding.ASCII.GetBytes(content)));

        Assert.Equal(DebugTarget.NanoClr, t.Runtime);
        Assert.Equal(token, Encoding.ASCII.GetString(t.Token!));
    }

    [Theory]
    [InlineData(64, "")]
    [InlineData(64, "\n")]
    [InlineData(64, "\r\n")]
    [InlineData(1, "")]
    public void NanoClr_TokenOfOneTo64Bytes_IsAccepted(int length, string end)
    {
        var token = Encoding.ASCII.GetBytes(new string('a', length) + end);

        Assert.Equal(length, Target(NanoClr(token)).Token!.Length);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(0, "\n")]
    [InlineData(0, "\r\n")]
    [InlineData(65, "")]
    [InlineData(64, "\n\n")] // 65 after one line end
    [InlineData(65, "\r\n")]
    public void NanoClr_TokenOfNoneOrOver64Bytes_IsRejected(int length, string end) =>
        Assert.EndsWith("the token must be 1 to 64 bytes",
                        Rejected(NanoClr(Encoding.ASCII.GetBytes(new string('a', length) + end))).Message);

    [Fact]
    public void NanoClr_LargeTokenFile_IsRejectedWithoutReadingItAll() =>
        Assert.EndsWith("the token must be 1 to 64 bytes", Rejected(NanoClr(new byte[1 << 20])).Message);

    [Fact]
    public void NanoClr_BinaryToken_IsKeptAsBytes()
    {
        byte[] token = [0, 1, 0xFF, 0x80];

        Assert.Equal(token, Target(NanoClr(token)).Token);
    }

    [Theory]
    [InlineData("""{"symbols":[]}""", new string[0])]
    [InlineData("""{"symbols":null}""", new string[0])]
    [InlineData("""{"symbols":["C:\\app\\bin","/opt/lib"]}""", new[] { @"C:\app\bin", "/opt/lib" })]
    public void Symbols_AreTheFoldersGiven(string json, string[] folders) => Assert.Equal(folders, Target(json).SymbolFolders);

    [Theory]
    [InlineData("\"C:\\\\app\"")]
    [InlineData("5")]
    [InlineData("[5]")]
    [InlineData("[null]")]
    [InlineData("[[\"a\"]]")]
    [InlineData("{}")]
    public void Symbols_NotAnArrayOfStrings_IsRejected(string symbols) =>
        Assert.Equal("\"symbols\" must be an array of folders", Rejected($$"""{"symbols":{{symbols}}}""").Message);

    [Fact]
    public void ProgramOutput_IsOnForANanoClrAttachOnly()
    {
        // no qclr-run relays an attached program's output; only nanoCLR's debugger carries it (Mono's agent doesn't)
        Assert.False(Target("{}").ProgramOutput);
        Assert.False(Target("""{"runtime":"mono"}""").ProgramOutput);
        Assert.True(Target(NanoClr("t"u8.ToArray())).ProgramOutput);
    }

    [Fact]
    public void ProgramOutput_IsOffByDefault() => Assert.False(new DebugTarget(DebugTarget.NanoClr, [1], []).ProgramOutput);

    [Fact]
    public void NanoClr_TakesTheSymbolsToo()
    {
        var json = NanoClr("t"u8.ToArray()).TrimEnd('}') + ""","symbols":["C:\\s"]}""";

        Assert.Equal([@"C:\s"], Target(json).SymbolFolders);
    }
}

/// <summary>
/// <see cref="DebugSession"/>'s launch with a deferred debugger (task 0014): the runtime from qclr-run's ready line, the
/// symbols lines before it, and the debugger token's file. The child is <c>cmd.exe</c> (Windows only), as in
/// <see cref="DebugSessionLaunchTests"/>.
/// </summary>
public sealed class DebugSessionBackendLaunchTests : IAsyncDisposable
{
    public DebugSessionBackendLaunchTests()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("launch tests run cmd.exe as the child");
        h = new SessionHarness((args, folder) =>
        {
            startedWith = args;
            // the token as dotnet run would find it when it starts
            tokenAtStart = args.FirstOrDefault(a => a.StartsWith(TokenProperty, StringComparison.Ordinal)) is { } a && File.Exists(a[TokenProperty.Length..])
                ? File.ReadAllText(a[TokenProperty.Length..]) : null;
            return child = Cmd.Start(script, folder);
        }, deferred: true);
    }

    public async ValueTask DisposeAsync()
    {
        h?.Dispose();
        if (h is not null && await Task.WhenAny(h.Session.Finished, Task.Delay(Waits.Long)) != h.Session.Finished) child?.Kill();
        temp.Dispose();
    }

    private const string NanoReadyLine = Cmd.ReadyLine + " nanoclr";

    // symbols lines (one on stdout, one after the ready line: neither counts), the nanoCLR ready line, then the stop channel
    private const string NanoScript = @"1>&2 echo [qclr-run] symbols: C:\sym\app& 1>&2 echo [qclr-run] symbols: D:\b c& " +
                                      @"echo [qclr-run] symbols: E:\stdout& 1>&2 echo " + NanoReadyLine + @"& " +
                                      @"1>&2 echo [qclr-run] symbols: F:\late& set /p x=& exit 42";

    private readonly TempProject temp = new();

    private readonly SessionHarness h = null!;

    private string script = NanoScript;

    private ChildRun? child;

    private IReadOnlyList<string>? startedWith;

    private string? tokenAtStart;

    private const string TokenProperty = "-p:QClrDebugTokenFile=";

    private string LaunchArguments() => $$"""{"project":{{JsonValue.Create(temp.Project).ToJsonString()}}}""";

    // Launches; the program connects as soon as Connect is called, and is configured: the launch's messages
    private async Task<List<JsonObject>> Launched()
    {
        var ready = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Debugger.OnConnect = (_, _, _) => ready.TrySetResult(h.Debugger.RaiseReady());
        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsResponse(m, "launch"));
        SessionHarness.AssertResponse(seen[^1], request);
        h.Call("configurationDone");
        await (await ready.Task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken)).WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
        return seen;
    }

    private string TokenPath()
    {
        var at = startedWith!.ToList().FindIndex(a => a.StartsWith(TokenProperty, StringComparison.Ordinal));
        Assert.True(at >= 0, "no QClrDebugTokenFile: " + string.Join(" ", startedWith!));
        return startedWith![at][TokenProperty.Length..];
    }

    [Fact]
    public async Task Launch_NanoClrReadyLine_CreatesTheNanoClrDebuggerWithTheSymbolsLinesBeforeIt()
    {
        await Launched();

        var target = Assert.Single(h.Targets);
        Assert.Equal(DebugTarget.NanoClr, target.Runtime);
        Assert.Equal([@"C:\sym\app", @"D:\b c"], target.SymbolFolders);
        // qclr-run relays a launched program's output itself
        Assert.False(target.ProgramOutput);
        Assert.Equal(["Create(nanoclr)", "Connect(127.0.0.1, 5555, 30)"], h.Calls.Take(2));
    }

    [Fact]
    public async Task Launch_MonoReadyLine_CreatesTheMonoDebugger()
    {
        script = Cmd.ReadyThenWait;

        await Launched();

        var target = Assert.Single(h.Targets);
        Assert.Equal(DebugTarget.Mono, target.Runtime);
        Assert.Empty(target.SymbolFolders);
        Assert.False(target.ProgramOutput);
    }

    [Fact]
    public async Task Launch_PassesAFreshTokenFileToDotnetRun_AndTheSameTokenToTheDebugger()
    {
        await Launched();

        var config = LaunchConfig.Parse(JsonNode.Parse(LaunchArguments())!.AsObject());
        var path = TokenPath();
        Assert.Equal(config.DotnetArguments(path), startedWith);
        Assert.Equal("token", Path.GetFileName(path));
        var folder = Path.GetDirectoryName(path)!;
        Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\'), Path.GetFullPath(Path.GetDirectoryName(folder)!).TrimEnd('\\'));
        Assert.Matches("^qclr-debug-[0-9a-f]{32}$", Path.GetFileName(folder));
        Assert.NotNull(tokenAtStart);
        Assert.Matches("^[0-9a-f]{64}$", tokenAtStart);
        Assert.Equal(tokenAtStart, Encoding.ASCII.GetString(Assert.Single(h.Targets).Token!));
    }

    [Fact]
    public async Task Launch_TokenFolder_IsDeletedOnceTheReadyLineHasCreatedTheDebugger()
    {
        // qclr-run has uploaded the token by its ready line, and the debugger holds its bytes
        await Launched();

        Assert.NotNull(tokenAtStart);
        Assert.False(Directory.Exists(Path.GetDirectoryName(TokenPath())), "the token's folder outlived the ready line");
        Assert.False(h.Session.Finished.IsCompleted);
    }

    [Fact]
    public async Task Launch_TokenFolder_IsDeletedWhenTheFactoryThrows()
    {
        h.CreateFailure = new InvalidOperationException("no debugger");

        h.Send("launch", LaunchArguments());
        h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        Assert.NotNull(tokenAtStart);
        // deleted as the ready line's handler ends, which may be just after the failed launch is written
        SessionHarness.WaitUntil(() => !Directory.Exists(Path.GetDirectoryName(TokenPath())), "the token's folder is still there");
        Assert.False(h.Session.Finished.IsCompleted);
        await child!.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Disconnect_DuringTheBuild_DeletesTheTokenFolderBeforeTheChildHasStopped()
    {
        // no ready line yet, and a child that ignores its stop channel: the folder goes as the shutdown starts
        script = "ping -n 30 127.0.0.1 >nul& exit 42";
        h.Send("launch", LaunchArguments());
        Assert.NotNull(tokenAtStart);
        var folder = Path.GetDirectoryName(TokenPath())!;
        Assert.True(Directory.Exists(folder));

        h.Exchange("disconnect");

        Assert.False(Directory.Exists(folder), "the token's folder outlived the start of the shutdown");
        Assert.False(child!.Exited.IsCompleted, "the child had already stopped");
        Assert.False(h.Session.Finished.IsCompleted);
        child.Kill();
        await h.Session.Finished.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Launch_ChildEndingBeforeTheReadyLine_TokenFolderIsDeletedWhenTheSessionEnds()
    {
        // never reaching the ready line: the session's end deletes it
        script = "echo Building...& exit 3";
        h.Send("launch", LaunchArguments());
        h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        var folder = Path.GetDirectoryName(TokenPath())!;
        Assert.True(Directory.Exists(folder), "the token's folder went before the session ended");

        h.Exchange("disconnect");
        await h.Session.Finished.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(folder), "the token's folder is still there");
    }

    [Fact]
    public async Task Launch_BreakpointsAndFilterSetBefore_AreReplayedIntoTheDebuggerItCreates()
    {
        h.Call("setBreakpoints", """{"source":{"path":"C:\\src\\a.cs"},"breakpoints":[{"line":7}]}""");
        h.Call("setExceptionBreakpoints", """{"filters":["all"]}""");
        h.Debugger.Breakpoints = [new(1, true, 7, null)];

        await Launched();

        Assert.Equal(["Create(nanoclr)", @"SetBreakpoints(C:\src\a.cs: 7/-)", "BreakOnAllExceptions(True)", "Connect(127.0.0.1, 5555, 30)"],
                     h.Calls.Take(4));
    }

    [Fact]
    public async Task Launch_FactoryThatThrows_FailsTheLaunchNamingTheRuntimeAndStopsTheChild()
    {
        h.CreateFailure = new InvalidOperationException("no debugger token for nanoCLR");

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        var response = seen.Single(m => SessionHarness.IsResponse(m, "launch"));
        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("couldn't start the nanoclr debugger: no debugger token for nanoCLR", (string?)response["message"]);
        Assert.Equal(42, await child!.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
        Assert.Null(h.Debugger.Connected);
        Assert.DoesNotContain(seen, m => SessionHarness.IsEvent(m, "exited"));
    }

    [Fact]
    public async Task Launch_WithProgress_FactoryThatThrows_EndsTheProgressBeforeTheFailedLaunch()
    {
        // VS Code drops the session on the failed launch: a progressEnd after it would leave "Starting App on QNX" up
        // nothing printed after the ready line, so the session must be quiet once the child has stopped
        script = Cmd.ReadyThenWait;
        h.CreateFailure = new InvalidOperationException("no Mono debugger");
        h.Call("initialize", """{"supportsProgressReporting":true}""");
        SessionHarness.AssertEvent(h.Next(), "initialized");

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        string[] order = ["progressStart", "progressEnd", "launch", "terminated"];
        var names = seen.Select(m => (string?)m["event"] ?? (string?)m["command"]).Where(n => order.Contains(n)).ToList();
        Assert.Equal(order, names);
        SessionHarness.AssertResponse(seen.Single(m => SessionHarness.IsResponse(m, "launch")), request, success: false);
        Assert.Equal(42, await child!.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
        h.AssertQuiet();
    }
}

/// <summary>
/// <see cref="DebugSession"/> over a real <see cref="NanoDebugger"/> and a <see cref="FakeNanoDevice"/> (task 0014): an
/// attach with <c>"runtime": "nanoclr"</c> from the first request to a breakpoint stop and a detach.
/// </summary>
public sealed class DebugSessionNanoClrAttachTests : IDisposable
{
    public DebugSessionNanoClrAttachTests()
    {
        device.Assemblies.AddRange([(Wire.Index(NfFixture.CorAsm, 0), "mscorlib"), (Wire.Index(NfFixture.NfAsm, 0), "nfdebug")]);
        device.Threads = [5];
        File.WriteAllText(Path.Combine(temp.Path, "token"), "secret\n");
        sink = new FrameSink();
        session = new DebugSession(new DapStream(Stream.Null, sink), target =>
        {
            Assert.Equal(DebugTarget.NanoClr, target.Runtime);
            return debugger = new NanoDebugger(_ => { }, target.Token!, target.SymbolFolders, (_, _) => device.Client);
        });
    }

    public void Dispose()
    {
        if (!session.Finished.IsCompleted) Send("disconnect");
        debugger?.Dispose();
        device.Dispose();
        temp.Dispose();
    }

    private readonly FakeNanoDevice device = new();

    private readonly TempFolder temp = new();

    private readonly FrameSink sink;

    private int seq;

    private readonly DebugSession session;

    private NanoDebugger? debugger;

    private JsonObject Next() => sink.TryTake(Waits.Long) ?? throw new Xunit.Sdk.XunitException("the session wrote nothing more");

    private List<JsonObject> Until(Func<JsonObject, bool> match)
    {
        var seen = new List<JsonObject>();
        while (seen.Count == 0 || !match(seen[^1])) seen.Add(Next());
        return seen;
    }

    private JsonObject Send(string command, string? arguments = null)
    {
        var request = new JsonObject
        {
            ["seq"] = ++seq, ["type"] = "request", ["command"] = command, ["arguments"] = arguments is null ? null : JsonNode.Parse(arguments)
        };
        session.Handle(request);
        return request;
    }

    [Fact]
    public async Task Attach_EarlyBreakpointMovesAtReady_ThenStopsThereAndDetaches()
    {
        var comment = NfFixture.LineOf("// QCLR-DEBUG markers go on");
        var path = JsonValue.Create(NfFixture.Source).ToJsonString();
        Send("setBreakpoints", $$"""{"source":{"path":{{path}}},"breakpoints":[{"line":{{comment}}}]}""");
        var early = Next()["body"]!["breakpoints"]![0]!;
        Assert.Equal((1, true, comment), ((int)early["id"]!, (bool)early["verified"]!, (int)early["line"]!));

        var attach = Send("attach", $$"""
            {"port":5555,"runtime":"nanoclr","tokenFile":{{JsonValue.Create(Path.Combine(temp.Path, "token")).ToJsonString()}},
             "symbols":[{{JsonValue.Create(NfFixture.Folder).ToJsonString()}}]}
            """);
        var seen = Until(m => SessionHarness.IsResponse(m, "attach"));

        SessionHarness.AssertResponse(seen[^1], attach);
        Assert.Equal("secret", Encoding.ASCII.GetString(Assert.Single(device.Tokens)));
        var moved = Assert.Single(seen, m => SessionHarness.IsEvent(m, "breakpoint"))["body"]!["breakpoint"]!;
        Assert.Equal((1, true, NfFixture.Marker("next")), ((int)moved["id"]!, (bool)moved["verified"]!, (int)moved["line"]!));
        Assert.Equal(0, device.Resumes);

        Send("configurationDone");
        device.WaitForResumes(1);
        var hard = BreakpointDef.Hard(1, NfFixture.Md("Compute"), NfFixture.At(NfFixture.Marker("next")).NanoIL);
        Assert.Contains(hard, device.Installed);
        device.Stacks[5] = [NfFixture.MainCallingCompute, NfFixture.FrameAt(NfFixture.Marker("next"))];
        device.Hit(hard with { Pid = 5, Depth = 1 });
        var stopped = Until(m => SessionHarness.IsEvent(m, "stopped"))[^1];
        Assert.Equal("breakpoint", (string?)stopped["body"]!["reason"]);

        Send("disconnect");
        await session.Finished.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.Empty(device.Installed);
        Assert.True(device.Target.ClientGone.Wait(Waits.Long, TestContext.Current.CancellationToken));
    }
}

/// <summary>
/// The sweep of token folders that killed adapters left behind (task 0014 step 7): a launch first deletes
/// <c>%TEMP%/qclr-debug-*</c> folders last written over a day ago. The folders here are real, in the real temp folder,
/// with their times set back.
/// </summary>
public sealed class DebugSessionTokenSweepTests : IDisposable
{
    public DebugSessionTokenSweepTests() =>
        // the launch fails at once after its token is made: no child is needed
        h = new SessionHarness((_, _) => throw new InvalidOperationException("no dotnet here"), deferred: true);

    public void Dispose()
    {
        h.Dispose();
        foreach (var f in folders)
        {
            try { if (Directory.Exists(f)) Directory.Delete(f, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        temp.Dispose();
    }

    private readonly SessionHarness h;

    private readonly TempProject temp = new();

    private readonly List<string> folders = [];

    // A token folder named as DebugSession names them (32 hex digits), holding a token, last written `age` ago; first
    // sets its first digit, to sort it among the others
    private string TokenFolder(TimeSpan age, char? first = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(Path.GetTempPath(), $"qclr-debug-{(first is { } c ? c + id[1..] : id)}");
        Directory.CreateDirectory(folder);
        folders.Add(folder);
        File.WriteAllText(Path.Combine(folder, "token"), "old");
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow - age);
        return folder;
    }

    private void Launch()
    {
        var request = h.Send("launch", $$"""{"project":{{JsonValue.Create(temp.Project).ToJsonString()}}}""");
        var response = h.Next();
        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("no dotnet here", (string?)response["message"]);
    }

    [Fact]
    public void Launch_DeletesTokenFoldersOverADayOld_AndKeepsNewerOnes()
    {
        var old = TokenFolder(TimeSpan.FromDays(2));
        var recent = TokenFolder(TimeSpan.FromHours(23));
        var fresh = TokenFolder(TimeSpan.Zero);

        Launch();

        Assert.False(Directory.Exists(old), "the day-old folder is still there");
        Assert.True(Directory.Exists(recent));
        Assert.True(Directory.Exists(fresh));
    }

    // Old folders whose names aren't exactly a token folder's: a near miss, and this suite's own work folders
    [Theory]
    [InlineData("qclr-debugX-{0}")]
    [InlineData("qclr-debug-tests-{0}")]
    [InlineData("qclr-debug-{0}-x")]
    public void Launch_OtherOldFoldersInTemp_AreLeftAlone(string pattern)
    {
        var other = Path.Combine(Path.GetTempPath(), string.Format(pattern, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(other);
        folders.Add(other);
        File.WriteAllText(Path.Combine(other, "token"), "not ours");
        Directory.SetLastWriteTimeUtc(other, DateTime.UtcNow - TimeSpan.FromDays(5));

        Launch();

        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void Launch_OldTokenFolderHoldingMoreThanItsToken_IsLeftAlone()
    {
        var folder = TokenFolder(TimeSpan.FromDays(2));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "someone's");
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow - TimeSpan.FromDays(2));

        Launch();

        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void Launch_OldFolderThatCannotBeDeleted_DoesNotStopTheLaunch()
    {
        var locked = TokenFolder(TimeSpan.FromDays(2));
        using var open = new FileStream(Path.Combine(locked, "token"), FileMode.Open, FileAccess.Read, FileShare.None);
        Directory.SetLastWriteTimeUtc(locked, DateTime.UtcNow - TimeSpan.FromDays(2));

        Launch();

        Assert.True(Directory.Exists(locked));
    }

    [Fact]
    public void Launch_OldFolderThatCannotBeDeleted_DoesNotStopTheSweepOfTheOthers()
    {
        // '0' sorts before the other folder's 'f', so the failure comes first
        var locked = TokenFolder(TimeSpan.FromDays(2), first: '0');
        var old = TokenFolder(TimeSpan.FromDays(2), first: 'f');
        using var open = new FileStream(Path.Combine(locked, "token"), FileMode.Open, FileAccess.Read, FileShare.None);
        Directory.SetLastWriteTimeUtc(locked, DateTime.UtcNow - TimeSpan.FromDays(2));

        Launch();

        Assert.True(Directory.Exists(locked));
        Assert.False(Directory.Exists(old), "a failed deletion stopped the sweep");
    }
}
