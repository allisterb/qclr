namespace QClr.Debug.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// <see cref="DebugSession"/>'s launch mode (task 0013, "The child"): the child is a real <c>cmd.exe</c> standing in for
/// <c>dotnet run</c> (Windows only), printing qclr-run's ready line to stderr and treating its stdin as the stop channel:
/// it exits 42 only when its stdin closes, so an exit code of 42 means it was stopped, not killed.
/// </summary>
public sealed class DebugSessionLaunchTests : IAsyncDisposable
{
    public DebugSessionLaunchTests()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("launch tests run cmd.exe as the child");
        h = new SessionHarness((args, folder) =>
        {
            startedWith = (args, folder);
            if (startFailure is { } e) throw e;
            return child = Cmd.Start(script, folder);
        });
    }

    public async ValueTask DisposeAsync()
    {
        // the harness's disconnect makes the session stop the child through its stdin and wait for it to exit. Killing
        // the child here as well raced that exit: Kill on a tree that is exiting can throw AggregateException ("Access is
        // denied"), which ChildRun.Kill doesn't catch, so the kill is only a last resort
        h?.Dispose();
        if (h is not null && await Task.WhenAny(h.Session.Finished, Task.Delay(Waits.Long)) != h.Session.Finished) child?.Kill();
        temp.Dispose();
    }

    private const int Stopped = 42;

    private readonly TempProject temp = new();

    private readonly SessionHarness h = null!;

    private string script = Cmd.ReadyThenWait;

    private Exception? startFailure;

    private ChildRun? child;

    private (IReadOnlyList<string> Args, string Folder)? startedWith;

    private static async Task Ended(Task task) => await task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

    private async Task<int> ChildExit() => await child!.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

    private string LaunchArguments(string members = "") =>
        $$"""{"project":{{JsonValue.Create(temp.Project).ToJsonString()}}{{(members.Length > 0 ? "," + members : "")}}}""";

    private void Initialize(bool progress)
    {
        h.Call("initialize", $$"""{"supportsProgressReporting":{{(progress ? "true" : "false")}}}""");
        SessionHarness.AssertEvent(h.Next(), "initialized");
    }

    // The program connects as soon as Connect is called; gives the Ready handler's task, whose result is the debugger's
    // disposal count as the handler returns
    private TaskCompletionSource<Task<int>> ConnectRaisesReady()
    {
        var ready = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Debugger.OnConnect = (_, _, _) => ready.TrySetResult(h.Debugger.RaiseReady(() => h.Debugger.Disposals));
        return ready;
    }

    // Launches, waits for the launch's success, and returns the Ready handler's task (still holding the program)
    private async Task<Task<int>> LaunchedAndHeld(string members = "")
    {
        var ready = ConnectRaisesReady();
        var request = h.Send("launch", LaunchArguments(members));
        SessionHarness.AssertResponse(h.Until(m => SessionHarness.IsResponse(m, "launch"))[^1], request);
        return await ready.Task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
    }

    // Launched, configured and running
    private async Task Launched(string members = "")
    {
        var ready = await LaunchedAndHeld(members);
        h.Call("configurationDone");
        await Ended(ready);
    }

    private static string Describe(IEnumerable<JsonObject> messages) => string.Join(" | ", messages.Select(m => m.ToJsonString()));

    private static void AssertNoExited(List<JsonObject> seen) =>
        Assert.True(!seen.Any(m => SessionHarness.IsEvent(m, "exited")), Describe(seen.Where(m => SessionHarness.IsEvent(m, "exited"))));

    // qclr-run's ready line, relayed as output before ChildRun raises Ready, so before anything the attach reports
    private static bool IsReadyLineOutput(JsonObject m) =>
        SessionHarness.IsEvent(m, "output") && (string?)m["body"]!["output"] == Cmd.ReadyLine + "\n";

    // The ready line's output came, once, before the first message that matches
    private static void AssertReadyLineBefore(List<JsonObject> seen, Func<JsonObject, bool> later)
    {
        var ready = seen.FindIndex(IsReadyLineOutput);
        Assert.True(ready >= 0, "no ready line output: " + Describe(seen));
        Assert.Equal(1, seen.Count(IsReadyLineOutput));
        Assert.True(ready < seen.FindIndex(m => later(m)), Describe(seen));
    }

    // Each entry is in the timeline before the debugger's Dispose, which End does before it completes Finished: so they were
    // written before the adapter could exit
    private void AssertWrittenBeforeTheEnd(params string[] entries)
    {
        var timeline = h.Timeline.ToList();
        var order = string.Join(" | ", timeline);
        var disposed = timeline.IndexOf("Dispose()");
        Assert.True(disposed >= 0, order);
        Assert.All(entries, e => Assert.True(timeline.IndexOf(e) is var i && i >= 0 && i < disposed, $"{e}: {order}"));
    }

    private static bool IsProgress(JsonObject m) => ((string?)m["event"])?.StartsWith("progress") == true;

    // One progressStart, then one progressEnd, both before terminated (which comes once)
    private static void AssertOneProgressBeforeTerminated(List<JsonObject> seen)
    {
        Assert.Equal(1, seen.Count(m => SessionHarness.IsEvent(m, "progressStart")));
        Assert.Equal(1, seen.Count(m => SessionHarness.IsEvent(m, "progressEnd")));
        Assert.Equal(1, seen.Count(m => SessionHarness.IsEvent(m, "terminated")));
        var start = seen.FindIndex(m => SessionHarness.IsEvent(m, "progressStart"));
        var end = seen.FindIndex(m => SessionHarness.IsEvent(m, "progressEnd"));
        var terminated = seen.FindIndex(m => SessionHarness.IsEvent(m, "terminated"));
        Assert.True(start < end && end < terminated, Describe(seen));
    }

    // A failed launch with progress: progressStart, progressEnd, the failed response, then terminated, each once, and no
    // progress event after terminated. VS Code drops the session on the failed response, so a progressEnd after it would
    // leave the "Starting ..." notification up. Gives the response
    private static JsonObject AssertProgressEndedBeforeTheFailedLaunch(List<JsonObject> seen, JsonObject request)
    {
        AssertOneProgressBeforeTerminated(seen);
        var response = seen.Single(m => SessionHarness.IsResponse(m, "launch"));
        SessionHarness.AssertResponse(response, request, success: false);
        var start = seen.FindIndex(m => SessionHarness.IsEvent(m, "progressStart"));
        var end = seen.FindIndex(m => SessionHarness.IsEvent(m, "progressEnd"));
        var failed = seen.IndexOf(response);
        var terminated = seen.FindIndex(m => SessionHarness.IsEvent(m, "terminated"));
        Assert.True(start < end && end < failed && failed < terminated, Describe(seen));
        Assert.DoesNotContain(seen.Skip(terminated + 1), IsProgress);
        return response;
    }

    // After terminated: nothing until the client disconnects, and no progress event in the disconnect's messages
    private async Task<List<JsonObject>> DisconnectedAfterTerminated()
    {
        h.AssertQuiet();
        var seen = h.Exchange("disconnect");
        await Ended(h.Session.Finished);
        Assert.DoesNotContain(seen, IsProgress);
        h.AssertQuiet();
        return seen;
    }

    private const string WrongProgramMessage = "another program on the target is using the debugger port";

    // Prints the ready line, then runs about 30 s whatever its stdin does (ping doesn't read it): only a kill ends it
    private const string IgnoresStdin = "1>&2 echo " + Cmd.ReadyLine + "& ping -n 30 127.0.0.1 >nul& exit 42";

    // Handles a disconnect or terminate: the messages up to its response and terminated, whichever comes later
    private List<JsonObject> Ending(string command, string? arguments = null)
    {
        var seen = h.Exchange(command, arguments);
        if (!seen.Any(m => SessionHarness.IsEvent(m, "terminated"))) seen.AddRange(h.Until(m => SessionHarness.IsEvent(m, "terminated")));
        return seen;
    }

    [Fact]
    public void Launch_StartsDotnetRunWithTheConfigsArgumentsInTheProjectsFolder()
    {
        h.Send("launch", LaunchArguments("\"target\":\"qemu\",\"args\":[\"a b\"]"));

        Assert.NotNull(startedWith);
        Assert.Equal(LaunchConfig.Parse(JsonNode.Parse(LaunchArguments("\"target\":\"qemu\",\"args\":[\"a b\"]"))!.AsObject()).DotnetArguments(),
                     startedWith.Value.Args);
        Assert.Equal(temp.Folder, startedWith.Value.Folder);
    }

    [Fact]
    public void Launch_BadConfiguration_FailsWithoutStartingAnything()
    {
        var request = h.Send("launch", """{"project":"App.csproj"}""");

        var response = h.Next();

        SessionHarness.AssertResponse(response, request, success: false);
        Assert.StartsWith("\"project\" must be an absolute path", (string?)response["message"]);
        Assert.Null(startedWith);
        h.AssertQuiet();
    }

    [Fact]
    public void Launch_ChildThatCannotStart_FailsTheLaunchAndClosesTheProgress()
    {
        startFailure = new InvalidOperationException("couldn't start dotnet");
        Initialize(progress: true);

        var request = h.Send("launch", LaunchArguments());

        SessionHarness.AssertEvent(h.Next(), "progressStart");
        SessionHarness.AssertEvent(h.Next(), "progressEnd");
        var response = h.Next();
        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("couldn't start dotnet", (string?)response["message"]);
        h.AssertQuiet();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("App")]
    [InlineData("app")]
    [InlineData("APP")]
    public async Task Launch_ReadyLine_ConnectsToItsPortAndAnswersWhenTheProgramIsReady(string? entry)
    {
        h.Debugger.EntryAssemblyName = entry;
        var ready = ConnectRaisesReady();
        Initialize(progress: false);

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsResponse(m, "launch"));

        SessionHarness.AssertResponse(seen[^1], request);
        Assert.Equal((IPAddress.Loopback, 5555, TimeSpan.FromSeconds(30)), h.Debugger.Connected);
        AssertReadyLineBefore(seen, m => SessionHarness.IsResponse(m, "launch"));
        Assert.Equal("stderr", (string?)seen.Single(IsReadyLineOutput)["body"]!["category"]);
        Assert.DoesNotContain(seen, m => ((string?)m["event"])?.StartsWith("progress") == true);
        var held = await ready.Task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
        await Task.Delay(Waits.Quiet, TestContext.Current.CancellationToken);
        Assert.False(held.IsCompleted, "Ready returned before configurationDone");

        h.Call("configurationDone");

        Assert.Equal(0, await held.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("Detach()", h.Calls);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("\"justMyCode\":true", true)]
    [InlineData("\"justMyCode\":false", false)]
    public async Task Launch_ConnectsWithTheConfigsJustMyCode(string members, bool expected)
    {
        await Launched(members);

        Assert.Equal(expected, h.Debugger.JustMyCode);
        Assert.Equal(1, h.CountOf("Connect(127.0.0.1, 5555, 30)"));
    }

    [Fact]
    public void Launch_JustMyCodeNotABoolean_FailsWithoutStartingAnything()
    {
        var request = h.Send("launch", LaunchArguments("\"justMyCode\":\"no\""));

        var response = h.Next();

        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("\"justMyCode\" must be true or false", (string?)response["message"]);
        Assert.Null(startedWith);
        Assert.Null(h.Debugger.JustMyCode);
        h.AssertQuiet();
    }

    [Fact]
    public async Task Launch_WithProgress_StartsBeforeTheChildsOutputAndEndsAfterTheResponse()
    {
        var ready = ConnectRaisesReady();
        Initialize(progress: true);

        h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "progressEnd"));

        var names = seen.Select(m => (string?)m["event"] ?? "response " + m["command"]).ToList();
        Assert.True(names.IndexOf("progressStart") == 0, Describe(seen));
        Assert.True(names.IndexOf("response launch") < names.IndexOf("progressEnd"), Describe(seen));
        Assert.Equal("""{"progressId":"qclr-launch","title":"Starting App on QNX"}""", seen[0]["body"]!.ToJsonString());
        Assert.Equal("""{"progressId":"qclr-launch"}""", seen[^1]["body"]!.ToJsonString());
        h.Call("configurationDone");
        await Ended(await ready.Task);
    }

    [Fact]
    public async Task Launch_WithProgress_ChildExitsAfterReady_SendsOneProgressEndBeforeTerminated()
    {
        Initialize(progress: true);
        var ready = ConnectRaisesReady();
        h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsResponse(m, "launch"));
        seen.AddRange(h.Exchange("configurationDone"));
        await Ended(await ready.Task);

        child!.Stop();
        seen.AddRange(h.Until(m => SessionHarness.IsEvent(m, "terminated")));

        AssertOneProgressBeforeTerminated(seen);
        Assert.True(seen.FindIndex(m => SessionHarness.IsResponse(m, "launch")) < seen.FindIndex(m => SessionHarness.IsEvent(m, "progressEnd")),
                    Describe(seen));
        Assert.Equal(Stopped, (int)seen.Single(m => SessionHarness.IsEvent(m, "exited"))["body"]!["exitCode"]!);
        await DisconnectedAfterTerminated();
    }

    [Fact]
    public async Task Launch_WithProgress_ProgramExitsAsTheLaunchIsAnswered_SendsOneProgressEndBeforeTerminated()
    {
        // the race the exit gate closes: the child exits between the launch's answer and the Ready handler's progressEnd.
        // The handler is held inside the response's write until the child has exited and its exit handling has had time to
        // reach Exit, so the exit and the handler's progressEnd compete
        Initialize(progress: true);
        var ready = ConnectRaisesReady();
        h.OnMessage = m =>
        {
            if (!SessionHarness.IsResponse(m, "launch")) return;
            h.OnMessage = null;
            h.Debugger.RaiseExited();
            child!.Stop();
            child.Exited.Wait(Waits.Long);
            Thread.Sleep(Waits.Quiet);
        };

        h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        seen.AddRange(h.Exchange("configurationDone"));
        await Ended(await ready.Task);

        Assert.True(SessionHarness.IsResponse(seen.First(m => !SessionHarness.IsEvent(m, "output") && !IsProgress(m)), "launch"), Describe(seen));
        AssertOneProgressBeforeTerminated(seen);
        Assert.Single(seen, m => SessionHarness.IsEvent(m, "exited"));
        Assert.DoesNotContain(seen.SkipWhile(m => !SessionHarness.IsEvent(m, "terminated")).Skip(1), IsProgress);
        await DisconnectedAfterTerminated();
    }

    [Fact]
    public async Task Launch_WithProgress_ChildExitsBeforeTheReadyLine_SendsOneProgressEndBeforeTerminated()
    {
        script = "echo Building...& exit 3";
        Initialize(progress: true);

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        AssertProgressEndedBeforeTheFailedLaunch(seen, request);
        AssertNoExited(seen);
        await DisconnectedAfterTerminated();
    }

    [Fact]
    public async Task Launch_WithProgress_ChildPrintsAnErrorAndExitsBeforeTheReadyLine_EndsTheProgressBeforeTheFailedLaunch()
    {
        // the user-visible bug: qclr-run failing before its ready line (here on the target's host key) left VS Code's
        // "Starting App on QNX" notification up, as its progressEnd came after the failed launch
        script = "echo Building...& 1>&2 echo qclr-run: error: the host key of 192.168.8.203 doesn't match& exit 1";
        Initialize(progress: true);

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        var response = AssertProgressEndedBeforeTheFailedLaunch(seen, request);
        Assert.Equal("qclr-run: error: the host key of 192.168.8.203 doesn't match", (string?)response["message"]);
        AssertNoExited(seen);
        Assert.Null(h.Debugger.Connected);
        await DisconnectedAfterTerminated();
    }

    [Fact]
    public async Task Launch_WithProgress_ConnectionEndsBeforeReady_EndsTheProgressBeforeTheFailedLaunch()
    {
        // Connect's failures arrive as Exited while the launch is pending (OnProgramGone)
        h.Debugger.OnConnect = (_, _, _) => h.Debugger.RaiseExited();
        Initialize(progress: true);

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        var response = AssertProgressEndedBeforeTheFailedLaunch(seen, request);
        Assert.StartsWith("couldn't attach to the program through 127.0.0.1:5555", (string?)response["message"]);
        AssertReadyLineBefore(seen, m => SessionHarness.IsEvent(m, "progressEnd"));
        Assert.Equal(Stopped, await ChildExit());
        AssertNoExited(seen);
        await DisconnectedAfterTerminated();
    }

    [Fact]
    public async Task Launch_WithProgress_ConnectThrows_EndsTheProgressBeforeTheFailedLaunch()
    {
        h.Debugger.OnConnect = (_, _, _) => throw new IOException("connection refused");
        Initialize(progress: true);

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        var response = AssertProgressEndedBeforeTheFailedLaunch(seen, request);
        Assert.EndsWith("(connection refused)", (string?)response["message"]);
        Assert.Equal(Stopped, await ChildExit());
        AssertNoExited(seen);
        await DisconnectedAfterTerminated();
    }

    [Fact]
    public async Task Launch_WithProgress_DisconnectBeforeTheReadyLine_SendsOneProgressEndBeforeTerminated()
    {
        script = "set /p x=& exit 42";
        Initialize(progress: true);
        var request = h.Send("launch", LaunchArguments());

        var seen = h.Exchange("disconnect");
        await Ended(h.Session.Finished);

        var response = AssertProgressEndedBeforeTheFailedLaunch(seen, request);
        Assert.Equal("the launch was stopped", (string?)response["message"]);
        Assert.Equal(Stopped, await ChildExit());
        h.AssertQuiet();
    }

    [Fact]
    public async Task Launch_WithoutProgressSupport_SendsNoProgressEventsFromLaunchToTheEnd()
    {
        Initialize(progress: false);
        var ready = ConnectRaisesReady();
        h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsResponse(m, "launch"));
        seen.AddRange(h.Exchange("configurationDone"));
        await Ended(await ready.Task);

        child!.Stop();
        seen.AddRange(h.Until(m => SessionHarness.IsEvent(m, "terminated")));
        seen.AddRange(await DisconnectedAfterTerminated());

        Assert.DoesNotContain(seen, IsProgress);
        Assert.Single(seen, m => SessionHarness.IsEvent(m, "exited"));
    }

    [Fact]
    public async Task Launch_WithoutProgressSupport_FailedLaunchSendsNoProgressEvents()
    {
        script = "echo Building...& exit 3";
        Initialize(progress: false);

        h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        seen.AddRange(await DisconnectedAfterTerminated());

        Assert.DoesNotContain(seen, IsProgress);
    }

    [Theory]
    [InlineData("Other", null)]
    [InlineData("App", "Robot")]
    public async Task Launch_ProgramWithAnotherEntryAssembly_FailsTheLaunchDetachesAndStopsTheChild(string entry, string? assemblyName)
    {
        h.Debugger.EntryAssemblyName = entry;
        var ready = ConnectRaisesReady();
        Initialize(progress: true);

        var request = h.Send("launch", LaunchArguments(assemblyName is null ? "" : $"\"assemblyName\":\"{assemblyName}\""));
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        var held = await ready.Task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        var response = AssertProgressEndedBeforeTheFailedLaunch(seen, request);
        Assert.StartsWith($"the debugger reached {entry}, not {assemblyName ?? "App"}: {WrongProgramMessage}", (string?)response["message"]);
        AssertReadyLineBefore(seen, m => SessionHarness.IsResponse(m, "launch"));
        SessionHarness.WaitUntil(() => h.CountOf("Detach()") == 1, "Detach wasn't called");
        // stopped through stdin, not killed
        Assert.Equal(Stopped, await ChildExit());
        Assert.False(held.IsCompleted, "Ready returned with the wrong program detached");
        // nothing (in particular no late progressEnd) after terminated
        h.AssertQuiet();
    }

    [Fact]
    public async Task Launch_ProgramWithAnotherEntryAssembly_HoldsReadyUntilTheSessionHasEnded()
    {
        // returning would let Mono.Debugging go on with the detached program and reconnect to it
        h.Debugger.EntryAssemblyName = "Other";
        var ready = ConnectRaisesReady();
        h.Send("launch", LaunchArguments());
        h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        var held = await ready.Task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
        await ChildExit();
        await Task.Delay(Waits.Quiet, TestContext.Current.CancellationToken);
        Assert.False(held.IsCompleted, "Ready returned before the session ended");

        h.Call("disconnect");

        // returns only once the debugger is disposed (the handler's result is the disposal count as it returns)
        Assert.Equal(1, await held.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
        await Ended(h.Session.Finished);
        Assert.Equal(1, h.CountOf("Detach()"));
        Assert.Equal(1, h.Debugger.Disposals);
    }

    [Fact]
    public async Task Launch_FailedLaunch_SendsNoExitedEvent()
    {
        // was a bug: the stopped child's exit code was reported as the program's
        h.Debugger.EntryAssemblyName = "Other";
        var ready = ConnectRaisesReady();

        h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        var held = await ready.Task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
        await ChildExit();

        AssertNoExited(seen);
        h.AssertQuiet();

        // nor when the session ends afterwards
        h.Call("disconnect");
        await Ended(held);
        await Ended(h.Session.Finished);
        h.AssertQuiet();
    }

    [Fact]
    public async Task Launch_ConnectThrows_FailsTheLaunchNamingThePortAndTheReason()
    {
        h.Debugger.OnConnect = (_, _, _) => throw new IOException("connection refused");

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        var response = seen.Single(m => SessionHarness.IsResponse(m, "launch"));
        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("couldn't attach to the program through 127.0.0.1:5555; if the target refuses SSH port forwarding, " +
                     "allow AllowTcpForwarding in its sshd configuration (connection refused)", (string?)response["message"]);
        Assert.Equal(Stopped, await ChildExit());
        AssertNoExited(seen);
        AssertReadyLineBefore(seen, m => SessionHarness.IsResponse(m, "launch"));
        h.AssertQuiet();
    }

    [Fact]
    public async Task Launch_ConnectionEndsBeforeReady_FailsTheLaunchNamingThePort()
    {
        // Connect only starts connecting: its failures arrive as Exited
        h.Debugger.OnConnect = (_, _, _) => h.Debugger.RaiseExited();

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        var response = seen.Single(m => SessionHarness.IsResponse(m, "launch"));
        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("couldn't attach to the program through 127.0.0.1:5555; if the target refuses SSH port forwarding, " +
                     "allow AllowTcpForwarding in its sshd configuration", (string?)response["message"]);
        Assert.Equal(Stopped, await ChildExit());
        AssertNoExited(seen);
        AssertReadyLineBefore(seen, m => SessionHarness.IsResponse(m, "launch"));
        h.AssertQuiet();
    }

    [Fact]
    public void Launch_ChildExitsBeforeTheReadyLine_FailsWithItsLastErrorLine()
    {
        script = "echo Building...& 1>&2 echo C:\\src\\App.csproj : error QCLR1040: no QNX target& exit 1";

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        var response = seen.Single(m => SessionHarness.IsResponse(m, "launch"));
        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("C:\\src\\App.csproj : error QCLR1040: no QNX target", (string?)response["message"]);
        Assert.Contains(seen, m => SessionHarness.IsEvent(m, "output") && (string?)m["body"]!["output"] == "Building...\n"
                                   && (string?)m["body"]!["category"] == "stdout");
        AssertNoExited(seen);
        Assert.Null(h.Debugger.Connected);
    }

    [Fact]
    public void Launch_ChildExitsBeforeTheReadyLineWithoutAnErrorLine_FailsWithItsExitCode()
    {
        script = "echo Building...& exit 3";

        var request = h.Send("launch", LaunchArguments());
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        var response = seen.Single(m => SessionHarness.IsResponse(m, "launch"));
        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("dotnet run ended with exit code 3 before the program started", (string?)response["message"]);
    }

    [Fact]
    public async Task EntryAssemblyAfterReady_Mismatch_IsReportedOnStderrThenDetachesAndStopsTheChild()
    {
        // a program that hasn't started has no entry assembly at Ready: it is checked when the runtime opens it
        await Launched();

        h.Debugger.EntryAssemblyName = "Other";
        h.Debugger.RaiseAssemblyLoaded();
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));

        var output = seen.Single(m => SessionHarness.IsEvent(m, "output") && ((string?)m["body"]!["output"])!.Contains(WrongProgramMessage));
        Assert.Equal("stderr", (string?)output["body"]!["category"]);
        Assert.StartsWith("the debugger reached Other, not App: ", (string?)output["body"]!["output"]);
        Assert.EndsWith("\n", (string?)output["body"]!["output"]);
        Assert.DoesNotContain(seen, m => (string?)m["type"] == "response");
        Assert.Equal(Stopped, await ChildExit());
        SessionHarness.WaitUntil(() => h.CountOf("Detach()") == 1, "Detach wasn't called");
        AssertNoExited(seen);
    }

    [Theory]
    [InlineData("App")]
    [InlineData("aPP")]
    public async Task EntryAssemblyAfterReady_Match_IsCheckedOnlyOnce(string entry)
    {
        await Launched();

        h.Debugger.EntryAssemblyName = entry;
        h.Debugger.RaiseAssemblyLoaded();
        h.Debugger.EntryAssemblyName = "Other";
        h.Debugger.RaiseAssemblyLoaded();

        h.AssertQuiet();
        Assert.DoesNotContain("Detach()", h.Calls);
        Assert.False(child!.Exited.IsCompleted);
    }

    [Fact]
    public async Task EntryAssemblyAfterReady_StillUnknown_WaitsForALaterAssemblyLoaded()
    {
        await Launched();

        h.Debugger.RaiseAssemblyLoaded();
        h.Debugger.RaiseAssemblyLoaded();
        h.AssertQuiet();
        h.Debugger.EntryAssemblyName = "Other";
        h.Debugger.RaiseAssemblyLoaded();

        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        Assert.Contains(seen, m => SessionHarness.IsEvent(m, "output") && ((string?)m["body"]!["output"])!.Contains(WrongProgramMessage));
        Assert.Equal(Stopped, await ChildExit());
    }

    [Fact]
    public async Task EntryAssemblyKnownAtReady_IsNotCheckedAgainOnAssemblyLoaded()
    {
        h.Debugger.EntryAssemblyName = "App";
        await Launched();

        h.Debugger.EntryAssemblyName = "Other";
        h.Debugger.RaiseAssemblyLoaded();

        h.AssertQuiet();
        Assert.DoesNotContain("Detach()", h.Calls);
    }

    [Theory]
    [InlineData("disconnect", null)]
    [InlineData("disconnect", """{"terminateDebuggee":false}""")]
    [InlineData("disconnect", """{"terminateDebuggee":true}""")]
    [InlineData("terminate", null)]
    public async Task Disconnect_AfterLaunch_AlwaysStopsTheChildThroughStdin_ThenReportsItsExitCode(string command, string? arguments)
    {
        // the program always ends with the session: dotnet run's stdin closes when the adapter exits anyway
        bool? finishedAtDispose = null;
        h.Debugger.OnDispose = () => finishedAtDispose = h.Session.Finished.IsCompleted;
        await Launched();

        var seen = Ending(command, arguments);
        await Ended(h.Session.Finished);

        var exited = seen.Single(m => SessionHarness.IsEvent(m, "exited"));
        Assert.Equal(Stopped, (int)exited["body"]!["exitCode"]!);
        Assert.Equal(Stopped, await ChildExit());
        Assert.Equal(["Dispose()"], h.Calls.Skip(1));
        Assert.False(finishedAtDispose);
        // a disconnect is answered last, once the child has stopped
        if (command == "disconnect") Assert.True(SessionHarness.IsResponse(seen[^1], "disconnect"), Describe(seen));
        h.AssertQuiet();
    }

    [Fact]
    public async Task Disconnect_AfterLaunch_ChildThatStopsOnStdin_IsAnsweredAfterExitedAndTerminated_WellWithinDisconnectWait()
    {
        await Launched();

        var took = Stopwatch.StartNew();
        var request = h.Send("disconnect");
        took.Stop();

        // the session had ended when Handle answered and returned, before the cap
        Assert.True(h.Session.Finished.IsCompleted, $"disconnect was answered before the session ended ({took.Elapsed})");
        Assert.True(took.Elapsed < DebugSession.DisconnectWait, $"disconnect took {took.Elapsed}");
        var seen = h.Until(m => SessionHarness.IsResponse(m, "disconnect"));
        SessionHarness.AssertResponse(seen[^1], request);
        var exited = seen.FindIndex(m => SessionHarness.IsEvent(m, "exited"));
        var terminated = seen.FindIndex(m => SessionHarness.IsEvent(m, "terminated"));
        Assert.True(exited >= 0 && exited < terminated && terminated < seen.Count - 1, Describe(seen));
        Assert.Equal(Stopped, (int)seen[exited]["body"]!["exitCode"]!);
        AssertWrittenBeforeTheEnd("event exited", "event terminated");
        // nothing after the answer: the client discards it, and kills the adapter
        h.AssertQuiet();
    }

    [Fact]
    public async Task Disconnect_AfterLaunch_ChildThatIgnoresStdin_IsAnsweredAfterDisconnectWait_BeforeTheShutdownEnds()
    {
        // the program keeps running for now: the 15 s kill fallback is left to end it, and the test kills it sooner
        script = IgnoresStdin;
        await Launched();

        var took = Stopwatch.StartNew();
        h.Call("disconnect");
        took.Stop();

        Assert.InRange(took.Elapsed, DebugSession.DisconnectWait - TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
        Assert.False(h.Session.Finished.IsCompleted, "the session ended with the child still running");
        Assert.False(child!.Exited.IsCompleted, "the child exited although it ignores stdin");
        Assert.Equal(0, h.Debugger.Disposals);

        // the shutdown goes on after the answer, and ends with the child
        child.Kill();
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        await Ended(h.Session.Finished);
        Assert.NotEqual(Stopped, (int)seen.Single(m => SessionHarness.IsEvent(m, "exited"))["body"]!["exitCode"]!);
        Assert.Equal(1, h.Debugger.Disposals);
        AssertWrittenBeforeTheEnd("event exited", "event terminated");
    }

    [Fact]
    public async Task Terminate_AfterLaunch_IsAnsweredAtOnce_BeforeTerminated()
    {
        // a child that ignores stdin keeps terminated back until the test kills it, so the order is deterministic
        script = IgnoresStdin;
        await Launched();

        var took = Stopwatch.StartNew();
        h.Call("terminate");
        took.Stop();

        Assert.True(took.Elapsed < DebugSession.DisconnectWait, $"terminate took {took.Elapsed}");
        h.AssertQuiet();
        Assert.False(h.Session.Finished.IsCompleted);

        child!.Kill();
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        await Ended(h.Session.Finished);
        Assert.Contains(seen, m => SessionHarness.IsEvent(m, "exited"));
        Assert.Equal(1, h.Debugger.Disposals);
    }

    [Fact]
    public async Task Disconnect_DuringTheHold_KeepsTheProgramSuspendedUntilTheSessionHasEnded()
    {
        var ready = await LaunchedAndHeld();
        Assert.False(ready.IsCompleted);

        var seen = h.Exchange("disconnect", """{"terminateDebuggee":false}""");

        // Ready returns only once the child was stopped and the debugger disposed
        Assert.Equal(1, await ready.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
        Assert.Equal(Stopped, await ChildExit());
        await Ended(h.Session.Finished);
        Assert.DoesNotContain("Detach()", h.Calls);
        Assert.Contains(seen, m => SessionHarness.IsEvent(m, "terminated"));
    }

    [Fact]
    public async Task Disconnect_BeforeTheReadyLine_StopsTheChildAndFailsTheLaunch()
    {
        script = "set /p x=& exit 42";
        var launch = h.Send("launch", LaunchArguments());

        var seen = h.Exchange("disconnect");
        await Ended(h.Session.Finished);

        var response = seen.Single(m => SessionHarness.IsResponse(m, "launch"));
        SessionHarness.AssertResponse(response, launch, success: false);
        // the client stopped it: the child's own end (perhaps over the token it no longer finds) isn't the reason
        Assert.Equal("the launch was stopped", (string?)response["message"]);
        // the failed launch and terminated come before the disconnect's answer, which is last
        Assert.True(seen.FindIndex(m => SessionHarness.IsEvent(m, "terminated")) is var t && t >= 0 && t < seen.Count - 1, Describe(seen));
        Assert.Equal(Stopped, await ChildExit());
        AssertNoExited(seen);
        Assert.Null(h.Debugger.Connected);
        Assert.Equal(1, h.Debugger.Disposals);
        h.AssertQuiet();
    }

    [Fact]
    public async Task Run_InputEndsAfterLaunch_StopsTheChildThroughStdin()
    {
        await Launched();

        await Ended(Task.Run(h.Session.Run, TestContext.Current.CancellationToken));

        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        Assert.Equal(Stopped, (int)seen.Single(m => SessionHarness.IsEvent(m, "exited"))["body"]!["exitCode"]!);
        Assert.Equal(Stopped, await ChildExit());
        Assert.Equal(["Dispose()"], h.Calls.Skip(1));
    }

    // Shutdown awaits the child's exit handling before End, so these are written before Dispose (formerly a race)
    [Theory]
    [InlineData("disconnect")]
    [InlineData("terminate")]
    public async Task Disconnect_AfterLaunch_WritesExitedAndTerminatedBeforeTheSessionEnds(string command)
    {
        await Launched();

        Ending(command);
        await Ended(h.Session.Finished);

        AssertWrittenBeforeTheEnd("event exited", "event terminated");
    }

    [Fact]
    public async Task Disconnect_BeforeTheReadyLine_WritesTheFailedLaunchAndTerminatedBeforeTheSessionEnds()
    {
        script = "set /p x=& exit 42";
        h.Send("launch", LaunchArguments());

        h.Exchange("disconnect");
        await Ended(h.Session.Finished);

        AssertWrittenBeforeTheEnd("response launch failed", "event terminated");
    }

    [Fact]
    public async Task Run_InputEndsAfterLaunch_WritesExitedAndTerminatedBeforeRunReturns()
    {
        await Launched();

        await Ended(Task.Run(h.Session.Run, TestContext.Current.CancellationToken));

        AssertWrittenBeforeTheEnd("event exited", "event terminated");
    }

    [Fact]
    public async Task ProgramEnds_ExitedAndTerminatedAreSentOnce_WithTheChildsExitCode()
    {
        await Launched();

        // the connection drops first (twice, as a detach and an exit can both report it), then qclr-run exits
        h.Debugger.RaiseExited();
        h.Debugger.RaiseExited();
        child!.Stop();
        var seen = h.Until(m => SessionHarness.IsEvent(m, "terminated"));
        await ChildExit();

        var exited = seen.Single(m => SessionHarness.IsEvent(m, "exited"));
        Assert.Equal(Stopped, (int)exited["body"]!["exitCode"]!);
        Assert.True(seen.IndexOf(exited) < seen.Count - 1);
        h.AssertQuiet();

        h.Call("disconnect");
        await Ended(h.Session.Finished);
        Assert.Equal(1, h.Debugger.Disposals);
    }
}
