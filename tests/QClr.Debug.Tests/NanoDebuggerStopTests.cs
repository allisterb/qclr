namespace QClr.Debug.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;
using static NfFixture;

/// <summary>
/// <see cref="NanoDebugger"/>'s stops against <see cref="FakeNanoDevice"/> (task 0014, "Stops", "Exceptions", "Pause",
/// "Threads", "Stack"): which hits stop and with what reason, the exception filter's auto-resume, thread events from the
/// thread list, the pause stop, and the stack's order and names.
/// </summary>
public sealed class NanoDebuggerStopTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    private const uint Pid = NanoRig.MainPid;

    // A method of mscorlib, which has no symbols here
    private static readonly WireFrame CorlibFrame = new(Wire.Index(CorAsm, 7), 12);

    private static WireFrame[] AtBreak => [MainCallingCompute, FrameAt(Marker("break"))];

    private async Task Running(bool justMyCode = true)
    {
        await rig.Connect(justMyCode);
        rig.Until("Thread ");
    }

    // The device's resumes reach count and no stop event comes
    private void AssertResumedSilently(int resumes)
    {
        rig.Device.WaitForResumes(resumes);
        rig.AssertQuiet();
    }

    // --- hits

    [Fact]
    public async Task HardHit_IsABreakpointStopOnItsThread_AfterDrainingTheQueue()
    {
        await Running();

        var thread = rig.StopAt(Pid, AtBreak);

        Assert.Equal(rig.ThreadId(Pid), thread);
        Assert.True(rig.Device.StatusRequests >= 1);
        Assert.Equal(1, rig.Device.Resumes);
    }

    [Fact]
    public async Task SeveralHitsQueued_TheHardOneWins_WithOneStop()
    {
        await Running();
        rig.Device.Stacks[Pid] = AtBreak;

        rig.Device.Hit(NanoRig.Thrown(Pid, BreakpointDef.DepthExceptionHandlerFound), NanoRig.Hard(Pid, AtBreak));

        Assert.EndsWith(" breakpoint", rig.Next());
        rig.AssertQuiet();
    }

    [Fact]
    public async Task UncaughtException_AlwaysStops()
    {
        await Running();

        rig.StopOn(Pid, NanoRig.Thrown(Pid, BreakpointDef.DepthUncaught), "exception", AtBreak);
    }

    [Fact]
    public async Task UncaughtException_StopsEvenWithJustMyCodeAndNoAppFrame()
    {
        await Running(justMyCode: true);

        rig.StopOn(Pid, NanoRig.Thrown(Pid, BreakpointDef.DepthUncaught), "exception", CorlibFrame);
    }

    [Fact]
    public async Task FirstChanceException_WithoutTheAllFilter_IsResumedSilently()
    {
        await Running();
        rig.Device.Stacks[Pid] = AtBreak;

        rig.Device.Hit(NanoRig.Thrown(Pid, BreakpointDef.DepthExceptionFirstChance));

        AssertResumedSilently(2);
    }

    [Fact]
    public async Task FirstChanceException_WithTheAllFilterAndTheAppsFrameOnTheThread_Stops()
    {
        await Running();
        rig.Debugger.BreakOnAllExceptions(true);

        rig.StopOn(Pid, NanoRig.Thrown(Pid, BreakpointDef.DepthExceptionFirstChance), "exception", [.. AtBreak, CorlibFrame]);
    }

    [Fact]
    public async Task FirstChanceException_AllFilterTurnedOffAgain_IsResumedSilently()
    {
        await Running();
        rig.Debugger.BreakOnAllExceptions(true);
        rig.Debugger.BreakOnAllExceptions(false);
        rig.Device.Stacks[Pid] = AtBreak;

        rig.Device.Hit(NanoRig.Thrown(Pid, BreakpointDef.DepthExceptionFirstChance));

        AssertResumedSilently(2);
    }

    [Fact]
    public async Task FirstChanceException_JustMyCodeAndNoAppFrameOnTheThread_IsResumedSilently()
    {
        await Running(justMyCode: true);
        rig.Debugger.BreakOnAllExceptions(true);
        rig.Device.Stacks[Pid] = [CorlibFrame];

        rig.Device.Hit(NanoRig.Thrown(Pid, BreakpointDef.DepthExceptionFirstChance));

        AssertResumedSilently(2);
    }

    [Fact]
    public async Task FirstChanceException_JustMyCodeWithNoUserCodeMarked_StopsWithoutAnAppFrame()
    {
        // the device refused to mark the app: Just My Code is off in effect
        rig.Device.RefuseJmc = true;
        await Running(justMyCode: true);
        rig.Debugger.BreakOnAllExceptions(true);

        rig.StopOn(Pid, NanoRig.Thrown(Pid, BreakpointDef.DepthExceptionFirstChance), "exception", CorlibFrame);
    }

    [Fact]
    public async Task FirstChanceException_WithoutJustMyCode_StopsWithoutAnAppFrame()
    {
        await Running(justMyCode: false);
        rig.Debugger.BreakOnAllExceptions(true);

        rig.StopOn(Pid, NanoRig.Thrown(Pid, BreakpointDef.DepthExceptionFirstChance), "exception", CorlibFrame);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(BreakpointDef.DepthExceptionHandlerFound)]
    public async Task LaterExceptionHits_EvenWithTheAllFilter_AreResumedSilently(uint handlerDepth)
    {
        // the user's chance and the handler found: stopping would make two stops of one throw
        await Running();
        rig.Debugger.BreakOnAllExceptions(true);
        rig.Device.Stacks[Pid] = AtBreak;

        rig.Device.Hit(NanoRig.Thrown(Pid, handlerDepth));

        AssertResumedSilently(2);
    }

    [Fact]
    public async Task StepHitWithoutAStep_IsResumedSilently()
    {
        await Running();
        rig.Device.Stacks[Pid] = AtBreak;

        rig.Device.Hit(new BreakpointDef(0x7F01, BreakpointDef.FlagStepOver, (int)Pid, 1, 0, 0, 0, 0, 0, 0));

        AssertResumedSilently(2);
    }

    // --- threads

    [Fact]
    public async Task Stop_ReportsNewThreadsBeforeTheStop_AndEndedOnesAtTheNext()
    {
        await Running();
        rig.Device.Threads = [Pid, 9];
        rig.Device.Stacks[Pid] = AtBreak;

        rig.Device.Hit(NanoRig.Hard(Pid, AtBreak));
        var first = rig.Until("Stopped ");
        var nine = rig.ThreadId(9);
        rig.Debugger.Continue();
        rig.Device.Threads = [Pid, 12];
        rig.Device.Hit(NanoRig.Hard(Pid, AtBreak));
        var second = rig.Until("Stopped ");

        Assert.Equal([$"Thread {nine} started", $"Stopped {rig.ThreadId(Pid)} breakpoint"], first);
        // ids are never reused
        var twelve = rig.ThreadId(12);
        Assert.Equal(3, twelve);
        Assert.Equal([$"Thread {twelve} started", $"Thread {nine} exited", $"Stopped {rig.ThreadId(Pid)} breakpoint"], second);
    }

    [Fact]
    public async Task Threads_AreNamedByPid()
    {
        await Running();

        Assert.Equal([new DebugThread(1, "Thread 5")], rig.Debugger.Threads());
    }

    // --- pause

    [Fact]
    public async Task Pause_StopsTheProgramAndReportsAPauseOnTheFirstThread()
    {
        rig.Device.Threads = [9, Pid];
        await rig.Connect();
        rig.Until("Thread ");
        rig.Until("Thread ");

        rig.Debugger.Pause();

        Assert.Equal($"Stopped {rig.ThreadId(9)} pause", rig.Next());
        Assert.Equal(2, rig.Device.Pauses);
        Assert.Equal((Wire.ConditionStopped, 0u), rig.Device.ConditionChanges.Last());
    }

    [Fact]
    public async Task Pause_WithAHardHitQueued_ReportsTheBreakpoint_AndItsLateEventIsIgnored()
    {
        // the program hit a breakpoint as the pause came: its event is still on its way
        await Running();
        var hit = NanoRig.Hard(Pid, AtBreak);
        rig.Device.Stacks[Pid] = AtBreak;
        rig.Device.Queue(hit);

        rig.Debugger.Pause();

        Assert.Equal($"Stopped {rig.ThreadId(Pid)} breakpoint", rig.Next());
        var resumes = rig.Device.Resumes;
        rig.Device.SendHitEvent(hit);
        rig.AssertQuiet();
        Assert.Equal(resumes, rig.Device.Resumes);
    }

    [Fact]
    public async Task Pause_WithAnUncaughtExceptionQueued_ReportsTheException()
    {
        await Running();
        rig.Device.Stacks[Pid] = AtBreak;
        rig.Device.Queue(NanoRig.Thrown(Pid, BreakpointDef.DepthUncaught));

        rig.Debugger.Pause();

        Assert.Equal($"Stopped {rig.ThreadId(Pid)} exception", rig.Next());
    }

    [Fact]
    public async Task Pause_WithOnlyAnUnwantedHitQueued_ReportsAPause()
    {
        await Running();
        rig.Device.Stacks[Pid] = AtBreak;
        rig.Device.Queue(NanoRig.Thrown(Pid, BreakpointDef.DepthExceptionHandlerFound));

        rig.Debugger.Pause();

        Assert.Equal($"Stopped {rig.ThreadId(Pid)} pause", rig.Next());
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Pause_ReportsOnTheFirstThreadNotReportedExited()
    {
        await Running();
        rig.Device.Threads = [Pid, 9];
        rig.StopAt(Pid, AtBreak);
        var nine = rig.ThreadId(9);
        rig.Debugger.Continue();
        rig.Device.Threads = [Pid];
        rig.StopAt(Pid, AtBreak);
        rig.Debugger.Continue();
        // the device lists the exited thread first
        rig.Device.Threads = [9, Pid];

        rig.Debugger.Pause();

        Assert.Equal($"Stopped {rig.ThreadId(Pid)} pause", rig.Next());
        Assert.DoesNotContain(rig.Debugger.Threads(), t => t.Id == nine);
    }

    [Fact]
    public async Task HitEventWithAnEmptyQueue_IsIgnored()
    {
        // a pause already took the hit: no stop, and the program isn't resumed
        await Running();
        var resumes = rig.Device.Resumes;
        rig.Device.Stacks[Pid] = AtBreak;

        rig.Device.SendHitEvent(NanoRig.Hard(Pid, AtBreak));

        rig.AssertQuiet();
        Assert.Equal(resumes, rig.Device.Resumes);
        Assert.Throws<InvalidOperationException>(() => rig.Debugger.StackTrace(rig.ThreadId(Pid), 0, 0, out _));
    }

    [Fact]
    public async Task Pause_WithNoThreads_LetsTheProgramRunOnWithoutAStop()
    {
        // DAP needs a thread for a stop
        await Running();
        rig.Device.Threads = [];

        rig.Debugger.Pause();

        rig.Device.WaitForResumes(2);
        Assert.Equal(2, rig.Device.Pauses);
        rig.AssertQuiet();
        Assert.Throws<InvalidOperationException>(() => rig.Debugger.StackTrace(1, 0, 0, out _));
    }

    [Fact]
    public async Task Pause_WithNoThreads_LeavesTheBackendReadyForTheNextStop()
    {
        await Running();
        rig.Device.Threads = [];
        rig.Debugger.Pause();
        rig.Device.WaitForResumes(2);
        rig.Device.Threads = [Pid];

        Assert.Equal(rig.ThreadId(Pid), rig.StopAt(Pid, AtBreak));
        rig.Debugger.Pause();
        rig.AssertQuiet();
    }

    [Fact]
    public async Task ThreadGoneFromTheList_IsNeverReportedStartedAgain()
    {
        await Running();
        rig.Device.Threads = [Pid, 9];
        rig.StopAt(Pid, AtBreak);
        var nine = rig.ThreadId(9);
        rig.Debugger.Continue();
        rig.Device.Threads = [Pid];
        rig.Device.Hit(NanoRig.Hard(Pid, AtBreak));
        Assert.Equal([$"Thread {nine} exited", $"Stopped {rig.ThreadId(Pid)} breakpoint"], rig.Until("Stopped "));
        rig.Debugger.Continue();

        // the device lists it again
        rig.Device.Threads = [Pid, 9];
        rig.Device.Hit(NanoRig.Hard(Pid, AtBreak));

        Assert.Equal([$"Stopped {rig.ThreadId(Pid)} breakpoint"], rig.Until("Stopped "));
    }

    [Fact]
    public async Task ThreadEndedByAStep_IsNeverReportedStartedAgain_WhileTheDeviceStillListsIt()
    {
        await Running();
        rig.Device.Threads = [Pid, 9];
        var thread = rig.StopAt(Pid, AtBreak);
        var nine = rig.ThreadId(9);
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);

        // the step ends with its thread, which the device still lists
        rig.Device.Hit(new BreakpointDef(0x7F01, BreakpointDef.FlagThreadTerminated, (int)Pid, 1, 0, 0, 0, 0, 0, 0));
        Assert.Equal($"Thread {thread} exited", rig.Next());
        rig.Device.WaitForResumes(3);
        rig.Device.Stacks[9] = AtBreak;
        rig.Device.Hit(NanoRig.Hard(9, AtBreak));

        Assert.Equal([$"Stopped {nine} breakpoint"], rig.Until("Stopped "));
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Pause_WhileStopped_DoesNothing()
    {
        await Running();
        rig.StopAt(Pid, AtBreak);

        rig.Debugger.Pause();

        rig.AssertQuiet();
        Assert.Equal(1, rig.Device.Pauses);
    }

    [Fact]
    public void Pause_BeforeConnect_DoesNothing()
    {
        rig.Debugger.Pause();

        rig.AssertQuiet();
        Assert.Empty(rig.Device.Target.Seen);
    }

    [Fact]
    public async Task Pause_ThenContinue_Resumes()
    {
        await Running();
        rig.Debugger.Pause();
        rig.Until("Stopped ");

        rig.Debugger.Continue();

        rig.Device.WaitForResumes(2);
    }

    // --- continue and the stopped state

    [Fact]
    public async Task Continue_Resumes_AndStopTimeRequestsThenFail()
    {
        await Running();
        var thread = rig.StopAt(Pid, AtBreak);

        rig.Debugger.Continue();

        rig.Device.WaitForResumes(2);
        Assert.Contains("isn't stopped", Assert.Throws<InvalidOperationException>(() => rig.Debugger.StackTrace(thread, 0, 0, out _)).Message);
        Assert.Throws<InvalidOperationException>(() => rig.Debugger.Continue());
        Assert.Throws<InvalidOperationException>(() => rig.Debugger.Next(thread));
    }

    [Fact]
    public async Task StopTimeRequests_WhileRunning_Fail()
    {
        await Running();

        Assert.Throws<InvalidOperationException>(() => rig.Debugger.StackTrace(1, 0, 0, out _));
        Assert.Throws<InvalidOperationException>(() => rig.Debugger.Scopes(1));
        Assert.Throws<InvalidOperationException>(() => rig.Debugger.Variables(1, Waits.Long));
        Assert.Throws<InvalidOperationException>(() => rig.Debugger.Evaluate("total", 0, true, Waits.Long));
        Assert.Throws<InvalidOperationException>(() => rig.Debugger.ExceptionInfo(1));
    }

    // --- stack

    [Fact]
    public async Task StackTrace_IsInnermostFirstWithNamesAndSourceLines()
    {
        await Running();
        var thread = rig.StopAt(Pid, AtBreak);

        var frames = rig.Debugger.StackTrace(thread, 0, 0, out var total);

        Assert.Equal(2, total);
        Assert.Equal(["QClr.Tests.NfDebug.DebugTarget.Compute", "QClr.Tests.NfDebug.DebugTarget.Main"], frames.Select(f => f.Name));
        Assert.Equal([Marker("break"), LineOf("s_result = Compute(total);")], frames.Select(f => f.Line));
        Assert.All(frames, f => Assert.True(NanoSymbols.SamePath(Source, f.Path!)));
        Assert.All(frames, f => Assert.True(f.Column >= 1));
        Assert.Equal(2, frames.Select(f => f.Id).Distinct().Count());
    }

    [Fact]
    public async Task StackTrace_NestedTypesMethod_IsNamedWithDots()
    {
        await Running();
        var thread = rig.StopAt(Pid, MainCallingCompute, FrameAt(LineOf("return A + B;")));

        Assert.Equal("QClr.Tests.NfDebug.DebugTarget.Pair.Sum", rig.Debugger.StackTrace(thread, 0, 1, out _).Single().Name);
    }

    [Theory]
    [InlineData(0, 1, new[] { "Compute" })]
    [InlineData(1, 1, new[] { "Main" })]
    [InlineData(1, 0, new[] { "Main" })]
    [InlineData(0, 5, new[] { "Compute", "Main" })]
    [InlineData(2, 1, new string[0])]
    public async Task StackTrace_StartAndLevels_SelectAWindowWithTheWholeTotal(int start, int levels, string[] names)
    {
        await Running();
        var thread = rig.StopAt(Pid, AtBreak);

        var frames = rig.Debugger.StackTrace(thread, start, levels, out var total);

        Assert.Equal(2, total);
        Assert.Equal(names.Select(n => "QClr.Tests.NfDebug.DebugTarget." + n), frames.Select(f => f.Name));
    }

    [Fact]
    public async Task StackTrace_MethodWithoutSymbols_IsNamedByTheDeviceWithoutSource()
    {
        rig.Device.Methods[CorlibFrame.Md] = (Wire.Index(CorAsm, 3), "Equals");
        rig.Device.Types[Wire.Index(CorAsm, 3)] = "System.Object";
        await Running();
        var thread = rig.StopAt(Pid, [.. AtBreak, CorlibFrame]);

        var top = rig.Debugger.StackTrace(thread, 0, 1, out _).Single();

        Assert.Equal(("System.Object.Equals", null, 0, 1), (top.Name, top.Path, top.Line, top.Column));
    }

    [Fact]
    public async Task StackTrace_MethodTheDeviceCannotResolve_IsNamedByItsIndex()
    {
        await Running();
        var thread = rig.StopAt(Pid, [.. AtBreak, CorlibFrame]);

        Assert.Equal("[method 0x01000007]", rig.Debugger.StackTrace(thread, 0, 1, out _).Single().Name);
    }

    [Fact]
    public async Task StackTrace_UnknownThread_Fails()
    {
        await Running();
        rig.StopAt(Pid, AtBreak);

        Assert.Contains("no thread 99", Assert.Throws<ArgumentException>(() => rig.Debugger.StackTrace(99, 0, 0, out _)).Message);
    }

    [Fact]
    public async Task FrameIds_LapseWhenTheProgramResumes()
    {
        await Running();
        var thread = rig.StopAt(Pid, AtBreak);
        var frame = rig.Debugger.StackTrace(thread, 0, 0, out _)[0].Id;
        rig.Debugger.Continue();
        rig.StopAt(Pid, AtBreak);
        var next = rig.Debugger.StackTrace(thread, 0, 1, out _).Single().Id;

        // an earlier stop's id never names a frame of a later one
        Assert.True(next > frame, $"frame ids went back: {frame} then {next}");
        Assert.Contains($"no frame {frame}", Assert.Throws<ArgumentException>(() => rig.Debugger.Scopes(frame)).Message);
        Assert.Throws<ArgumentException>(() => rig.Debugger.Evaluate("total", frame, true, Waits.Long));
        Assert.Single(rig.Debugger.Scopes(next));
    }

    [Fact]
    public async Task FrameIds_GrowWithinAStop()
    {
        await Running();
        var thread = rig.StopAt(Pid, AtBreak);

        var first = rig.Debugger.StackTrace(thread, 0, 0, out _).Select(f => f.Id).ToList();
        var again = rig.Debugger.StackTrace(thread, 0, 0, out _).Select(f => f.Id).ToList();

        Assert.Equal(4, first.Concat(again).Distinct().Count());
        Assert.All(first.Concat(again), id => Assert.Single(rig.Debugger.Scopes(id)));
    }
}
