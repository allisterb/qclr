namespace QClr.Debug.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;
using static NfFixture;

/// <summary>
/// <see cref="NanoDebugger"/>'s session order against <see cref="FakeNanoDevice"/> (task 0014, "Session order"): the
/// connection and its retries, authentication, source-level debugging, a held program's run to its assemblies' load,
/// Just My Code marking, breakpoints bound at Ready, the Ready hold, and the ways a session ends.
/// </summary>
public sealed class NanoDebuggerConnectTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    // Each entry's first occurrence comes after the previous one's
    private static void AssertOrder(System.Collections.Generic.IReadOnlyList<string> timeline, params string[] entries)
    {
        var at = -1;
        foreach (var e in entries)
        {
            var i = timeline.ToList().FindIndex(at + 1, t => t == e);
            Assert.True(i > at, $"'{e}' not after the entries before it: {string.Join(" | ", timeline)}");
            at = i;
        }
    }

    // The assemblies-loaded hit the device sends on the first resume of a held program
    private void LoadOnFirstResume()
    {
        var once = 0;
        rig.Device.OnResume = () => Interlocked.Exchange(ref once, 1) == 0
            ? [new BreakpointDef(0x7F02, BreakpointDef.FlagAssembliesLoaded, (int)NanoRig.MainPid, 0, 0, 0, 0, 0, 0, 0)] : null;
    }

    [Fact]
    public async Task Connect_PingsWithTheStopFlagThenAuthenticatesWithTheToken()
    {
        await rig.Connect();

        Assert.Equal([Wire.PingSourceHost, Wire.PingStop], rig.Device.Pings.First());
        Assert.Equal(rig.Token, Assert.Single(rig.Device.Tokens));
        var auth = rig.Device.Target.Seen.Single(p => p.Command == Wire.Authenticate);
        Assert.Equal([.. Wire.Words((uint)rig.Token.Length), .. rig.Token], auth.Payload);
    }

    [Fact]
    public async Task Connect_RunningProgram_PausesReadsAssembliesMarksUserCodeRaisesReadyThenInstallsAndResumes()
    {
        await rig.Connect();

        AssertOrder(rig.Timeline, "device Ping", "device Authenticate", "device Conditions +0x10000000 -0x0", "device Pause",
                    "device Assemblies", "device SetJmc 0x02000000", "Ready", "device ThreadList", "device Breakpoints 1", "device Resume",
                    "Thread 1 started");
        Assert.DoesNotContain(rig.Timeline.TakeWhile(t => t != "Ready"), t => t.StartsWith("device Breakpoints", StringComparison.Ordinal));
        Assert.Equal(1, rig.Device.Resumes);
        Assert.Equal(1, rig.Device.Pauses);
    }

    [Fact]
    public async Task Connect_AfterReady_InstallsOnlyTheExceptionDefinitionForAnyThread()
    {
        await rig.Connect();

        var def = Assert.Single(rig.Device.Installed);
        Assert.Equal(BreakpointDef.Event(0x7F00, BreakpointDef.FlagExceptionThrown), def);
        Assert.Equal(BreakpointDef.PidAny, def.Pid);
    }

    [Fact]
    public async Task Connect_HeldProgram_InstallsAssembliesLoadedResumesAndWaitsForThatStopBeforeReady()
    {
        rig.Device.Held = true;
        LoadOnFirstResume();

        await rig.Connect();

        var first = rig.Device.BreakpointLists.First();
        Assert.Equal([BreakpointDef.Event(0x7F02, BreakpointDef.FlagAssembliesLoaded)], first);
        AssertOrder(rig.Timeline, "device Conditions +0x10000000 -0x0", "device Breakpoints 1", "device Resume", "device Assemblies",
                    "Ready", "device Breakpoints 1", "device Resume");
        Assert.Equal(0, rig.Device.Pauses);
        Assert.Equal(2, rig.Device.Resumes);
        Assert.Equal(BreakpointDef.Event(0x7F00, BreakpointDef.FlagExceptionThrown), Assert.Single(rig.Device.Installed));
        Assert.True(rig.Device.StatusRequests >= 1, "the hit wasn't drained");
    }

    [Fact]
    public async Task Connect_HeldProgram_ConnectionEndsBeforeTheLoad_FailsWithoutReadyOrExited()
    {
        rig.Device.Held = true;
        rig.Device.OnResume = () =>
        {
            Task.Run(rig.Device.Target.Close);
            return null;
        };

        var e = await rig.ConnectFails();

        Assert.IsType<IOException>(e);
        Assert.Contains("before the program loaded", e.Message);
        rig.AssertQuiet();
    }

    [Theory]
    [InlineData(Wire.AuthFailed)]
    [InlineData(Wire.AuthDropped)]
    public async Task Connect_TokenRefused_FailsNamingTheTokenBeforeAnythingElse(uint result)
    {
        rig.Device.AuthResult = result;

        var e = await rig.ConnectFails();

        Assert.IsType<InvalidOperationException>(e);
        Assert.Contains("refused the debugger's token", e.Message);
        // the likely causes, for the launch's or attach's error
        Assert.Contains("a wrong token file, a runner started without --debug-token-file, or another program on the debugger port", e.Message);
        Assert.Empty(rig.Device.ConditionChanges);
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Connect_AuthenticationNotAcknowledged_FailsAsAnIOException()
    {
        rig.Device.AuthResult = null;

        var e = await rig.ConnectFails();

        Assert.IsType<IOException>(e);
        Assert.Contains("authentication", e.Message);
        Assert.Empty(rig.Device.ConditionChanges);
    }

    [Fact]
    public async Task Connect_SourceLevelDebuggingRefused_Fails()
    {
        rig.Device.RefuseConditions = true;

        var e = await rig.ConnectFails();

        Assert.IsType<IOException>(e);
        Assert.Contains("source-level debugging", e.Message);
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Connect_ProgramAlreadyEnded_Fails()
    {
        rig.Device.ExtraConditions = FakeNanoDevice.Exited;

        var e = await rig.ConnectFails();

        Assert.IsType<InvalidOperationException>(e);
        Assert.Contains("already ended", e.Message);
        Assert.Empty(rig.Device.BreakpointLists);
    }

    [Fact]
    public async Task Connect_RefusedTwiceThenAccepted_RetriesWithinRetryFor()
    {
        var attempts = 0;
        rig.Connector = () => Interlocked.Increment(ref attempts) <= 2 ? throw new SocketException((int)SocketError.ConnectionRefused) : rig.Device.Client;

        await rig.Connect(retryFor: TimeSpan.FromSeconds(10));

        Assert.Equal(3, attempts);
        Assert.Equal("Ready", rig.Next());
    }

    [Fact]
    public async Task Connect_NothingAnswersWithinRetryFor_FailsNamingTheAddress()
    {
        rig.Connector = () => throw new SocketException((int)SocketError.ConnectionRefused);

        var e = await rig.ConnectFails(retryFor: TimeSpan.Zero);

        Assert.IsType<IOException>(e);
        Assert.Equal("no nanoCLR debugger answered at 127.0.0.1:5555", e.Message);
    }

    [Fact]
    public async Task Connect_PingNotAcknowledged_ClosesThatConnectionAndTriesANewOne()
    {
        // the forward accepts before the runner's end is open
        using var first = new FakeNanoDevice { PingAck = false };
        var attempts = 0;
        rig.Connector = () => Interlocked.Increment(ref attempts) == 1 ? first.Client : rig.Device.Client;

        await rig.Connect(retryFor: TimeSpan.FromSeconds(10));

        Assert.True(first.Target.ClientGone.Wait(Waits.Long, TestContext.Current.CancellationToken), "the first connection wasn't closed");
        Assert.Empty(first.Tokens);
        Assert.Single(rig.Device.Tokens);
    }

    [Fact]
    public async Task Connect_JustMyCode_MarksTheAppsAssemblyAsTheUsersOnce()
    {
        await rig.Connect(justMyCode: true);

        Assert.Equal([(1u, Wire.ReflectionAssembly, Wire.Index(NfAsm, 0))], rig.Device.Jmc);
    }

    [Fact]
    public async Task Connect_WithoutJustMyCode_MarksNothing()
    {
        await rig.Connect(justMyCode: false);

        Assert.Empty(rig.Device.Jmc);
    }

    [Fact]
    public async Task Connect_JustMyCode_MarksOnlyLoadedAssembliesWithLinesAndNeverMscorlib()
    {
        // mscorlib with lines (a copy of the app's), an assembly without a pdb, and one the device hasn't loaded
        using var folder = new TempFolder();
        CopyAs(folder.Path, "nfdebug");
        CopyAs(folder.Path, "mscorlib");
        CopyAs(folder.Path, "nolines", withPdb: false);
        CopyAs(folder.Path, "absent");
        using var r = new NanoRig([folder.Path]);
        r.Device.Assemblies.Add((Wire.Index(3, 0), "nolines"));

        await r.Connect();

        Assert.Equal([(1u, Wire.ReflectionAssembly, Wire.Index(NfAsm, 0))], r.Device.Jmc);
    }

    [Fact]
    public async Task EntryAssemblyName_IsTheAssemblyWithTheEntryPoint_OnceLoaded()
    {
        Assert.Null(rig.Debugger.EntryAssemblyName);

        await rig.Connect();

        Assert.Equal("nfdebug", rig.Debugger.EntryAssemblyName);
    }

    [Fact]
    public async Task EntryAssemblyName_AppNotLoadedOnTheDevice_IsNull()
    {
        // another program on the debugger port: the adapter's wrong-program check
        rig.Device.Assemblies.RemoveAll(a => a.Name == "nfdebug");

        await rig.Connect();

        Assert.Null(rig.Debugger.EntryAssemblyName);
    }

    [Fact]
    public async Task Connect_NoSymbols_SaysFramesHaveNoSource()
    {
        using var empty = new TempFolder();
        using var r = new NanoRig([empty.Path]);

        await r.Connect();

        Assert.StartsWith("Message no nanoCLR symbols (.pdbx) found", r.Next());
        Assert.Equal("Ready", r.Next());
    }

    [Fact]
    public async Task Connect_BreakpointsSetBefore_AreAnsweredAsAskedThenBoundAndChangedBeforeReady()
    {
        var comment = LineOf("// QCLR-DEBUG markers go on");
        var outside = LineOf("const int Ticks = 24;");
        IReadOnlyList<(int Line, string? Condition)> asked = [(Marker("break"), null), (comment, null), (outside, null), (Marker("next"), "i > 1")];
        var early = rig.Debugger.SetBreakpoints(Source, asked);
        Assert.Equal([Marker("break"), comment, outside, Marker("next")], early.Select(b => b.Line));
        Assert.All(early, b => Assert.True(b.Verified));
        Assert.Empty(rig.Device.BreakpointLists);

        await rig.Connect();

        Assert.Equal($"BreakpointsChanged {Source}", rig.Next());
        Assert.Equal("Ready", rig.Next());
        var (path, lines, results) = Assert.Single(rig.Changed);
        Assert.Equal(Source, path);
        // the very lines object it was given: the session drops results for lines it has replaced
        Assert.Same(asked, lines);
        Assert.Equal([(true, Marker("break")), (true, Marker("next")), (false, outside), (false, Marker("next"))],
                     results.Select(b => (b.Verified, b.Line)));
        Assert.Equal("no code at this line in the app's symbols", results[2].Message);
        Assert.Equal("conditions aren't supported on nanoCLR", results[3].Message);
        // the two verified ones are distinct locations, installed after Ready
        Assert.Equal([BreakpointDef.Hard(1, Md("Compute"), At(Marker("break")).NanoIL), BreakpointDef.Hard(2, Md("Compute"), At(Marker("next")).NanoIL),
                      BreakpointDef.Event(0x7F00, BreakpointDef.FlagExceptionThrown)],
                     rig.Device.Installed);
    }

    [Fact]
    public async Task Connect_ReadyHandlerHoldsTheProgram_UntilItReturns()
    {
        using var release = new ManualResetEventSlim();
        var during = (Resumes: -1, Lists: -1, Threads: 0, Bound: (DebugBreakpoint?)null);
        rig.OnReady = () =>
        {
            during = (rig.Device.Resumes, rig.Device.BreakpointLists.Count, rig.Debugger.Threads().Count,
                      rig.Debugger.SetBreakpoints(Source, [(LineOf("// QCLR-DEBUG markers go on"), null)]).Single());
            release.Wait(Waits.Long, TestContext.Current.CancellationToken);
        };

        var connect = rig.Connect();
        Assert.Equal("Ready", rig.Next());
        await Task.Delay(Waits.Quiet, TestContext.Current.CancellationToken);
        Assert.False(connect.IsCompleted, "Connect returned while Ready held the program");
        release.Set();
        await connect;

        Assert.Equal(0, during.Resumes);
        Assert.Equal(1, during.Threads);
        // bound at once during the hold (and installed then)
        Assert.Equal((true, Marker("next")), (during.Bound!.Verified, during.Bound.Line));
        Assert.Equal(1, rig.Device.Resumes);
    }

    [Fact]
    public async Task Pause_DuringTheReadyHold_ReportsAPause_AndTheProgramStaysPausedAfterReady()
    {
        // the program is held and stopped there, with nothing reported
        rig.OnReady = () =>
        {
            rig.Debugger.Pause();
            Assert.True(SpinWait.SpinUntil(() => rig.Timeline.Any(t => t.EndsWith(" pause", StringComparison.Ordinal)), Waits.Long), "no pause stop");
        };

        await rig.Connect();

        Assert.Equal(["Ready", "Thread 1 started", "Stopped 1 pause"], rig.Until("Stopped "));
        Assert.Equal(0, rig.Device.Resumes);
        // stopped already: no second pause request
        Assert.Equal(1, rig.Device.Pauses);
        Assert.Equal([BreakpointDef.Event(0x7F00, BreakpointDef.FlagExceptionThrown)], rig.Device.Installed);
        // stop-time requests work: it is stopped
        rig.Device.Stacks[NanoRig.MainPid] = [MainCallingCompute, FrameAt(Marker("break"))];
        Assert.Equal(2, rig.Debugger.StackTrace(1, 0, 0, out _).Count);
        rig.AssertQuiet();

        rig.Debugger.Continue();

        rig.Device.WaitForResumes(1);
    }

    [Fact]
    public async Task ReadyHold_WithoutAPause_ResumesWhenReadyReturns()
    {
        await rig.Connect();

        Assert.Equal(1, rig.Device.Resumes);
        Assert.Throws<InvalidOperationException>(() => rig.Debugger.StackTrace(1, 0, 0, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachOrTerminate_DuringTheReadyHold_EndsTheSessionWithoutInstallingOrResumingAfterIt(bool terminate)
    {
        // the session detaches (or terminates) an attach while Ready still holds the program
        using var release = new ManualResetEventSlim();
        rig.OnReady = () => release.Wait(Waits.Long, TestContext.Current.CancellationToken);
        var connect = rig.Connect();
        Assert.Equal("Ready", rig.Next());

        if (terminate) rig.Debugger.Terminate();
        else rig.Debugger.Detach();
        var lists = rig.Device.BreakpointLists.Count;
        var changes = rig.Device.ConditionChanges.Count;
        release.Set();
        await connect;

        Assert.True(rig.Device.Target.ClientGone.Wait(Waits.Long, TestContext.Current.CancellationToken));
        Assert.Equal(lists, rig.Device.BreakpointLists.Count);
        Assert.Equal(changes, rig.Device.ConditionChanges.Count);
        Assert.Equal(terminate ? 1 : 0, rig.Device.Reboots.Count);
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Dispose_WhileRunning_ClosesWithoutExited()
    {
        await rig.Connect();
        rig.Until("Thread ");

        rig.Debugger.Dispose();

        Assert.True(rig.Device.Target.ClientGone.Wait(Waits.Long, TestContext.Current.CancellationToken));
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Threads_BeforeConnect_IsEmpty_AfterIsTheDevicesThreads()
    {
        Assert.Empty(rig.Debugger.Threads());
        rig.Device.Threads = [NanoRig.MainPid, 9];

        await rig.Connect();

        Assert.Equal(["Thread 5", "Thread 9"], rig.Debugger.Threads().Select(t => t.Name).Order());
        Assert.Equal(2, rig.Debugger.Threads().Select(t => t.Id).Distinct().Count());
    }

    [Fact]
    public async Task ConnectionClosedByTheProgram_AfterReady_IsExited()
    {
        await rig.Connect();
        rig.Until("Thread ");

        rig.Device.Target.Close();

        Assert.Equal("Exited", rig.Next());
        Assert.Empty(rig.Debugger.Threads());
    }

    [Fact]
    public async Task Detach_ClearsTheBreakpointsResetsStoppedAndSourceLevelDebuggingAndCloses_WithoutExited()
    {
        rig.Debugger.SetBreakpoints(Source, [(Marker("break"), null)]);
        await rig.Connect();
        rig.Until("Thread ");

        rig.Debugger.Detach();

        Assert.Empty(rig.Device.Installed);
        Assert.Equal((0u, Wire.ConditionStopped | Wire.ConditionSourceLevelDebugging), rig.Device.ConditionChanges.Last());
        Assert.True(rig.Device.Target.ClientGone.Wait(Waits.Long, TestContext.Current.CancellationToken), "the connection wasn't closed");
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Terminate_RebootsPlainlyAndCloses_WithoutExited()
    {
        await rig.Connect();
        rig.Until("Thread ");

        rig.Debugger.Terminate();

        Assert.Equal([0u], rig.Device.Reboots);
        Assert.True(rig.Device.Target.ClientGone.Wait(Waits.Long, TestContext.Current.CancellationToken), "the connection wasn't closed");
        rig.AssertQuiet();
    }

    [Fact]
    public void DetachTerminateAndDispose_BeforeConnect_DoNothing()
    {
        rig.Debugger.Detach();
        rig.Debugger.Terminate();
        rig.Debugger.Dispose();

        Assert.Empty(rig.Device.Target.Seen);
    }

    [Fact]
    public async Task OtherDeviceRequest_IsRefused()
    {
        await rig.Connect();

        rig.Device.SendRequest(Wire.TargetInfo, []);

        var reply = rig.Device.Target.Next();
        Assert.Equal(Wire.TargetInfo, reply.Command);
        Assert.NotEqual(0u, reply.Flags & Wire.FlagNack);
    }
}
