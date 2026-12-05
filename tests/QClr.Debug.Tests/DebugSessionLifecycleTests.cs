namespace QClr.Debug.Tests;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// <see cref="DebugSession"/>'s order and ending without a child: the debugger's events, attach, the configurationDone
/// hold and disconnect (task 0013, "Order of a session" and "Ending a session").
/// </summary>
public sealed class DebugSessionLifecycleTests : IDisposable
{
    private readonly SessionHarness h = new();

    public void Dispose() => h.Dispose();

    private static async Task Ended(Task task) => await task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

    // attach, then the program connects: returns the Ready handler's task, which runs until configurationDone
    private Task AttachAndConnect(string arguments = """{"address":"127.0.0.1","port":5555}""")
    {
        var request = h.Send("attach", arguments);
        h.Debugger.WaitForConnect();
        var ready = h.Debugger.RaiseReady();
        SessionHarness.AssertResponse(h.Next(), request);
        return ready;
    }

    [Fact]
    public void ConfigurationWait_IsTenSeconds() =>
        Assert.Equal(TimeSpan.FromSeconds(10), DebugSession.ConfigurationWait);

    [Fact]
    public void Stopped_IsAStoppedEventWithAllThreadsStopped()
    {
        h.Debugger.RaiseStopped(3, "breakpoint");

        var e = h.Next();

        SessionHarness.AssertEvent(e, "stopped");
        Assert.Equal("""{"reason":"breakpoint","threadId":3,"allThreadsStopped":true}""", e["body"]!.ToJsonString());
    }

    [Theory]
    [InlineData(true, "started")]
    [InlineData(false, "exited")]
    public void ThreadChanged_IsAThreadEvent(bool started, string reason)
    {
        h.Debugger.RaiseThreadChanged(9, started);

        var e = h.Next();

        SessionHarness.AssertEvent(e, "thread");
        Assert.Equal($$"""{"reason":"{{reason}}","threadId":9}""", e["body"]!.ToJsonString());
    }

    [Fact]
    public void Message_IsAConsoleOutputLine()
    {
        h.Debugger.RaiseMessage("Loaded App.dll");

        var e = h.Next();

        SessionHarness.AssertEvent(e, "output");
        Assert.Equal("console", (string?)e["body"]!["category"]);
        Assert.Equal("Loaded App.dll\n", (string?)e["body"]!["output"]);
    }

    [Fact]
    public void Attach_ConnectsToTheGivenAddressAndPort_WithTheRetryWindow()
    {
        h.Send("attach", """{"address":"192.168.8.202","port":6000}""");
        h.Debugger.WaitForConnect();

        Assert.Equal((IPAddress.Parse("192.168.8.202"), 6000, TimeSpan.FromSeconds(30)), h.Debugger.Connected);
    }

    [Fact]
    public void Attach_NoAddress_IsLoopback()
    {
        h.Send("attach", """{"port":6000}""");
        h.Debugger.WaitForConnect();

        Assert.Equal(IPAddress.Loopback, h.Debugger.Connected!.Value.Address);
    }

    [Fact]
    public async Task Attach_ResponseIsWithheldUntilTheProgramIsReady()
    {
        var request = h.Send("attach", """{"port":5555}""");
        h.Debugger.WaitForConnect();
        h.AssertQuiet();

        var ready = h.Debugger.RaiseReady();

        SessionHarness.AssertResponse(h.Next(), request);
        h.Call("configurationDone");
        await Ended(ready);
    }

    [Fact]
    public async Task Ready_HoldsTheProgramUntilConfigurationDone_WhileRequestsAreStillHandled()
    {
        h.Debugger.Breakpoints = [new(1, true, 10, null)];
        var ready = AttachAndConnect();

        // the hold doesn't block the reader's requests
        h.Call("setBreakpoints", """{"source":{"path":"C:\\a.cs"},"breakpoints":[{"line":10}]}""");
        h.Call("setExceptionBreakpoints", """{"filters":["all"]}""");
        h.Call("threads");
        await Task.Delay(Waits.Quiet, TestContext.Current.CancellationToken);
        Assert.False(ready.IsCompleted, "Ready returned before configurationDone");

        h.Call("configurationDone");

        await Ended(ready);
        Assert.Equal(["Connect(127.0.0.1, 5555, 30)", "SetBreakpoints(C:\\a.cs: 10/-)", "BreakOnAllExceptions(True)", "Threads()"], h.Calls);
    }

    [Fact]
    public async Task Ready_AfterConfigurationDone_ReturnsAtOnce()
    {
        h.Call("configurationDone");
        h.Send("attach", """{"port":5555}""");
        h.Debugger.WaitForConnect();

        var ready = h.Debugger.RaiseReady();

        await Ended(ready);
        Assert.True(SessionHarness.IsResponse(h.Next(), "attach"));
    }

    [Fact]
    public async Task Ready_DetachDuringTheHold_ReleasesItAtOnce()
    {
        // an attach's disconnect leaves the program running: the hold ends before the detach has even finished
        using var detaching = new ManualResetEventSlim();
        h.Debugger.OnDetach = () => detaching.Wait(Waits.Long);
        var ready = AttachAndConnect();
        Assert.False(ready.IsCompleted);

        h.Call("disconnect");

        try
        {
            await Ended(ready);
            Assert.False(h.Session.Finished.IsCompleted);
            Assert.Equal(0, h.Debugger.Disposals);
        }
        finally { detaching.Set(); }
        await Ended(h.Session.Finished);
        Assert.Equal(1, h.CountOf("Detach()"));
        Assert.Equal(0, h.CountOf("Terminate()"));
    }

    [Theory]
    [InlineData("disconnect", """{"terminateDebuggee":true}""")]
    [InlineData("terminate", null)]
    public async Task Ready_TerminateDuringTheHold_KeepsItUntilTheSessionHasEnded(string command, string? arguments)
    {
        // returning from Ready would run the program: it stays suspended until it is ended and the debugger disposed
        using var terminating = new ManualResetEventSlim();
        h.Debugger.OnTerminate = () => terminating.Wait(Waits.Long);
        var request = h.Send("attach", """{"port":5555}""");
        h.Debugger.WaitForConnect();
        var ready = h.Debugger.RaiseReady(() => h.Debugger.Disposals);
        SessionHarness.AssertResponse(h.Next(), request);

        h.Call(command, arguments);

        try
        {
            SessionHarness.WaitUntil(() => h.CountOf("Terminate()") == 1, "Terminate wasn't called");
            await Task.Delay(Waits.Quiet, TestContext.Current.CancellationToken);
            Assert.False(ready.IsCompleted, "Ready returned while the program was being terminated");
        }
        finally { terminating.Set(); }
        Assert.Equal(1, await ready.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
        await Ended(h.Session.Finished);
        Assert.Equal(0, h.CountOf("Detach()"));
    }

    [Fact]
    public async Task Attach_WrongEntryAssembly_IsNotChecked()
    {
        h.Debugger.EntryAssemblyName = "SomethingElse";

        var ready = AttachAndConnect();

        h.Call("configurationDone");
        await Ended(ready);
        Assert.DoesNotContain("Detach()", h.Calls);
    }

    [Fact]
    public async Task Attach_EntryAssemblyAfterAssemblyLoaded_IsNotChecked()
    {
        var ready = AttachAndConnect();
        h.Call("configurationDone");
        await Ended(ready);

        h.Debugger.EntryAssemblyName = "SomethingElse";
        h.Debugger.RaiseAssemblyLoaded();

        h.AssertQuiet();
        Assert.DoesNotContain("Detach()", h.Calls);
    }

    [Fact]
    public void Attach_ConnectThrows_FailsTheAttachWithTheReasonThenTerminates()
    {
        h.Debugger.OnConnect = (_, _, _) => throw new IOException("connection refused");
        var request = h.Send("attach", """{"address":"127.0.0.1","port":5555}""");

        var response = h.Next();
        var terminated = h.Next();

        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("couldn't attach to 127.0.0.1:5555 (connection refused)", (string?)response["message"]);
        SessionHarness.AssertEvent(terminated, "terminated");
        h.AssertQuiet();
    }

    [Fact]
    public void Attach_ConnectionEndsBeforeReady_FailsTheAttachThenTerminates()
    {
        // Connect only starts connecting: its failures arrive as Exited
        h.Debugger.OnConnect = (_, _, _) => h.Debugger.RaiseExited();
        var request = h.Send("attach", """{"address":"192.168.8.202","port":6000}""");

        var response = h.Next();
        var terminated = h.Next();

        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("couldn't attach to 192.168.8.202:6000", (string?)response["message"]);
        SessionHarness.AssertEvent(terminated, "terminated");
        h.AssertQuiet();
    }

    [Fact]
    public void Attach_HostThatCannotBeResolved_FailsTheAttachInTheBackgroundThenTerminates()
    {
        // the name is looked up off the reader's thread; one over 255 characters is refused before any lookup, so no
        // network is touched
        var host = new string('a', 300);
        var request = h.Send("attach", $$"""{"address":"{{host}}","port":5555}""");

        var response = h.Next();
        var terminated = h.Next();

        SessionHarness.AssertResponse(response, request, success: false);
        Assert.StartsWith($"couldn't attach to {host}:5555 (", (string?)response["message"]);
        Assert.EndsWith(")", (string?)response["message"]);
        SessionHarness.AssertEvent(terminated, "terminated");
        Assert.Empty(h.Calls);
        h.AssertQuiet();
    }

    [Theory]
    [InlineData("""{"address":"127.0.0.1"}""")]
    [InlineData("""{"address":"127.0.0.1","port":"5555"}""")]
    [InlineData("""{"port":null}""")]
    [InlineData(null)]
    public void Attach_NoPort_FailsAtOnceNamingIt(string? arguments)
    {
        // was a bug: the attach was never answered
        var request = h.Send("attach", arguments);

        // answered before Handle returned
        var response = h.Sink.TryTake(TimeSpan.Zero) ?? throw new Xunit.Sdk.XunitException("no response yet");
        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("the request needs \"port\"", (string?)response["message"]);
        Assert.Empty(h.Calls);
        h.AssertQuiet();
    }

    [Fact]
    public async Task Attach_ProgressIsNeverSent_EvenWhenTheClientShowsIt()
    {
        h.Call("initialize", """{"supportsProgressReporting":true}""");
        Assert.True(SessionHarness.IsEvent(h.Next(), "initialized"));

        var ready = AttachAndConnect();
        h.Call("configurationDone");

        await Ended(ready);
        h.AssertQuiet();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"restart":false}""")]
    [InlineData("""{"terminateDebuggee":false}""")]
    [InlineData("""{"terminateDebuggee":"true"}""")]
    public async Task Disconnect_AfterAttach_RespondsThenDetachesThenDisposesOnce(string? arguments)
    {
        var ready = AttachAndConnect();
        h.Call("configurationDone");
        await Ended(ready);

        h.Call("disconnect", arguments);
        await Ended(h.Session.Finished);

        var timeline = h.Timeline.ToList();
        var order = string.Join(" | ", timeline);
        var responded = timeline.IndexOf("response disconnect ok");
        Assert.True(responded >= 0, order);
        Assert.True(responded < timeline.IndexOf("Detach()"), order);
        Assert.True(timeline.IndexOf("Detach()") < timeline.IndexOf("Dispose()"), order);
        Assert.Equal(1, h.Debugger.Disposals);
        Assert.Equal(0, h.CountOf("Terminate()"));
    }

    [Theory]
    [InlineData("disconnect", """{"terminateDebuggee":true}""")]
    [InlineData("terminate", null)]
    [InlineData("terminate", """{"terminateDebuggee":false}""")]
    public async Task Disconnect_AttachWithTerminate_TerminatesThenDisposesOnce(string command, string? arguments)
    {
        var ready = AttachAndConnect();
        h.Call("configurationDone");
        await Ended(ready);

        h.Call(command, arguments);
        await Ended(h.Session.Finished);

        var order = string.Join(" | ", h.Timeline);
        Assert.Equal(["Terminate()", "Dispose()"], h.Calls.Skip(1));
        Assert.True(h.Timeline.ToList().IndexOf($"response {command} ok") < h.Timeline.ToList().IndexOf("Terminate()"), order);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("terminate")]
    public async Task Disconnect_WithNoProgram_OnlyDisposes(string command)
    {
        h.Call(command);

        await Ended(h.Session.Finished);
        Assert.Equal(["Dispose()"], h.Calls);
    }

    [Fact]
    public async Task Finished_CompletesOnlyAfterTheDebuggerIsDisposed()
    {
        bool? finishedAtDispose = null;
        h.Debugger.OnDispose = () => finishedAtDispose = h.Session.Finished.IsCompleted;

        h.Call("disconnect");
        await Ended(h.Session.Finished);

        Assert.False(finishedAtDispose);
    }

    [Fact]
    public async Task Disconnect_TwiceAfterAttach_DetachesAndDisposesOnce()
    {
        var ready = AttachAndConnect();
        h.Call("configurationDone");
        await Ended(ready);

        h.Call("disconnect");
        h.Call("disconnect", """{"terminateDebuggee":true}""");
        h.Call("terminate");

        await Ended(h.Session.Finished);
        await Task.Delay(Waits.Quiet, TestContext.Current.CancellationToken);
        Assert.Equal(1, h.CountOf("Detach()"));
        Assert.Equal(0, h.CountOf("Terminate()"));
        Assert.Equal(1, h.Debugger.Disposals);
    }

    [Fact]
    public async Task Exited_Twice_SendsTerminatedOnce_AndNoExitedWithoutAChild()
    {
        var ready = AttachAndConnect();
        h.Call("configurationDone");
        await Ended(ready);

        h.Debugger.RaiseExited();
        h.Debugger.RaiseExited();

        SessionHarness.AssertEvent(h.Next(), "terminated");
        h.AssertQuiet();
    }

    [Fact]
    public async Task Exited_ThenDisconnect_IsAnsweredAndEndsTheSession()
    {
        var ready = AttachAndConnect();
        h.Call("configurationDone");
        await Ended(ready);
        h.Debugger.RaiseExited();
        SessionHarness.AssertEvent(h.Next(), "terminated");

        h.Call("disconnect");

        await Ended(h.Session.Finished);
        Assert.Equal(1, h.Debugger.Disposals);
    }

    [Fact]
    public async Task Run_HandlesRequestsUntilTheInputEnds_IgnoringOtherMessages_ThenEnds()
    {
        var sink = new FrameSink();
        var debugger = new FakeDebugger(_ => { });
        var input = Frames.Stream(
            Frames.Of("""{"seq":1,"type":"request","command":"initialize","arguments":{}}"""),
            Frames.Of("""{"seq":2,"type":"event","event":"pause"}"""),
            Frames.Of("""{"seq":3,"type":"response","command":"runInTerminal","success":true}"""),
            Frames.Of("""{"seq":4,"type":"request","command":"threads"}"""),
            Frames.Of("""{"seq":5,"type":5,"command":"pause"}"""));
        var session = new DebugSession(new DapStream(input, sink), debugger);

        await Ended(Task.Run(session.Run, TestContext.Current.CancellationToken));

        Assert.True(session.Finished.IsCompleted);
        Assert.Equal(1, debugger.Disposals);
        Assert.Equal("initialize", (string?)sink.TryTake(Waits.Long)!["command"]);
        Assert.Equal("initialized", (string?)sink.TryTake(Waits.Long)!["event"]);
        Assert.Equal(4, (int)sink.TryTake(Waits.Long)!["request_seq"]!);
        Assert.Null(sink.TryTake(Waits.Quiet));
    }

    [Fact]
    public async Task Run_InputEndsWithNothingStarted_OnlyDisposes()
    {
        await Ended(Task.Run(h.Session.Run, TestContext.Current.CancellationToken));

        Assert.True(h.Session.Finished.IsCompleted);
        Assert.Equal(["Dispose()"], h.Calls);
    }

    [Fact]
    public async Task Run_InputEndsAfterAttach_DetachesThenDisposes()
    {
        // the client is gone: an attached program is left running
        var ready = AttachAndConnect();
        h.Call("configurationDone");
        await Ended(ready);

        await Ended(Task.Run(h.Session.Run, TestContext.Current.CancellationToken));

        Assert.True(h.Session.Finished.IsCompleted);
        Assert.Equal(["Detach()", "Dispose()"], h.Calls.Skip(1));
    }

    [Fact]
    public async Task Run_InputEndsDuringTheHoldAfterAttach_ReleasesReadyAndDetaches()
    {
        var ready = AttachAndConnect();

        await Ended(Task.Run(h.Session.Run, TestContext.Current.CancellationToken));

        await Ended(ready);
        Assert.Equal(["Detach()", "Dispose()"], h.Calls.Skip(1));
    }

    [Fact]
    public async Task Run_AfterDisconnect_ShutsDownOnce()
    {
        var ready = AttachAndConnect();
        h.Call("configurationDone");
        await Ended(ready);
        h.Call("disconnect");

        await Ended(Task.Run(h.Session.Run, TestContext.Current.CancellationToken));

        Assert.Equal(1, h.CountOf("Detach()"));
        Assert.Equal(1, h.Debugger.Disposals);
    }

    [Fact]
    public async Task Run_MalformedInput_ThrowsInvalidDataAfterShuttingDown()
    {
        var debugger = new FakeDebugger(_ => { });
        var session = new DebugSession(new DapStream(Frames.Stream(Frames.Raw("Content-Length: x\r\n\r\n")), new FrameSink()), debugger);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Task.Run(session.Run, TestContext.Current.CancellationToken).WaitAsync(Waits.Long, TestContext.Current.CancellationToken));

        Assert.True(session.Finished.IsCompleted);
        Assert.Equal(1, debugger.Disposals);
    }

    [Fact]
    public async Task Run_BodyThatIsNotJson_ThrowsInvalidDataAfterShuttingDown()
    {
        var debugger = new FakeDebugger(_ => { });
        var session = new DebugSession(new DapStream(Frames.Stream(Frames.Of("{nope")), new FrameSink()), debugger);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Task.Run(session.Run, TestContext.Current.CancellationToken).WaitAsync(Waits.Long, TestContext.Current.CancellationToken));

        Assert.True(session.Finished.IsCompleted);
        Assert.Equal(1, debugger.Disposals);
    }
}
