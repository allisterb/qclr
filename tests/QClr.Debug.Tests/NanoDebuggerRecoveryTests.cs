namespace QClr.Debug.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;
using static NfFixture;

// NanoDebugger's recovery when handling a stop fails on the wire (task 0014, review W1): the device leaves a request
// unanswered, so each of these waits out WireClient.DefaultTimeout (10 s). One class each, so they run in parallel.

/// <summary>Shared steps of the recovery tests.</summary>
internal static class Recovery
{
    public const uint Pid = NanoRig.MainPid;

    public static WireFrame[] AtBreak => [MainCallingCompute, FrameAt(Marker("break"))];

    public static async Task Running(NanoRig rig)
    {
        await rig.Connect();
        rig.Until("Thread ");
    }

    /// <summary>
    /// A restart Ping whose first <paramref name="command"/> request goes unanswered: after the timeout, the user is told,
    /// [ASSEMBLIES_LOADED] alone is installed and the program resumed; the load hit then installs the full list.
    /// </summary>
    public static async Task RestartFailing(NanoRig rig, uint command)
    {
        rig.Debugger.SetBreakpoints(Source, [(Marker("break"), null)]);
        await Running(rig);
        var lists = rig.Device.BreakpointLists.Count;
        var resumes = rig.Device.Resumes;
        var changes = rig.Device.ConditionChanges.Count;
        rig.Device.Silent[command] = true;

        rig.Device.SendRequest(Wire.Ping, Wire.Words(Wire.PingSourceClr, 0));
        WaitForSilence(rig, command);
        rig.Device.Silent.Clear();

        Assert.Equal("Message the program's runtime restarted", NextAfterTimeout(rig));
        Assert.Equal("Thread 1 exited", rig.Next());
        Assert.Equal($"Message debugger: no reply to command 0x{command:X} in 10 s", rig.Next());
        Assert.Equal([BreakpointDef.Event(0x7F02, BreakpointDef.FlagAssembliesLoaded)], rig.Device.WaitForBreakpointList(lists + 1));
        rig.Device.WaitForResumes(resumes + 1);
        // the restarted CLR has source-level debugging set again before it runs (the unanswered request isn't recorded,
        // so when ChangeConditions was the failure this one is the recovery's)
        var after = rig.Device.ConditionChanges.Skip(changes).ToList();
        var resumed = after.FindIndex(c => (c.Reset & Wire.ConditionStopped) != 0);
        Assert.True(resumed > 0, string.Join(", ", after));
        Assert.Equal((Wire.ConditionSourceLevelDebugging, 0u), after[resumed - 1]);
        if (command == Wire.ChangeConditions) Assert.Equal([(Wire.ConditionSourceLevelDebugging, 0u)], after.Take(resumed));

        rig.Device.Hit(new BreakpointDef(0x7F02, BreakpointDef.FlagAssembliesLoaded, (int)Pid, 0, 0, 0, 0, 0, 0, 0));

        Assert.Equal([BreakpointDef.Hard(1, Md("Compute"), At(Marker("break")).NanoIL), BreakpointDef.Event(0x7F00, BreakpointDef.FlagExceptionThrown)],
                     rig.Device.WaitForBreakpointList(lists + 2));
        rig.Device.WaitForResumes(resumes + 2);
        Assert.Equal(rig.ThreadId(Pid), rig.StopAt(Pid, AtBreak));
    }

    /// <summary>Waits until the device has left a request of <paramref name="command"/> unanswered.</summary>
    public static void WaitForSilence(NanoRig rig, uint command) =>
        Assert.True(System.Threading.SpinWait.SpinUntil(() => rig.Timeline.Contains($"device silent 0x{command:X}"), Waits.Long),
                    $"no 0x{command:X} request came");

    /// <summary>The next event, allowing for <paramref name="timeouts"/> wire timeouts before it.</summary>
    public static string NextAfterTimeout(NanoRig rig, int timeouts = 1) =>
        rig.Events.TryTake(out var e, WireClient.DefaultTimeout * timeouts + Waits.Long) ? e
            : throw new Xunit.Sdk.XunitException("no event after the timeout; log: " + string.Join(" | ", rig.Log));
}

/// <summary>A breakpoint stop whose thread list times out: nothing was reported, so the user is told and the program runs.</summary>
public sealed class NanoDebuggerRecoveryThreadListTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task Stop_ThreadListTimesOut_SaysSoAndResumesWithoutAStop()
    {
        await Recovery.Running(rig);
        var resumes = rig.Device.Resumes;
        rig.Device.Stacks[Recovery.Pid] = Recovery.AtBreak;
        rig.Device.Silent[Wire.ThreadList] = true;

        rig.Device.Hit(NanoRig.Hard(Recovery.Pid, Recovery.AtBreak));

        Assert.Equal($"Message debugger: no reply to command 0x{Wire.ThreadList:X} in 10 s", Recovery.NextAfterTimeout(rig));
        rig.Device.WaitForResumes(resumes + 1);
        rig.AssertQuiet();
        // and the next stop is reported
        rig.Device.Silent.Clear();
        Assert.Equal(rig.ThreadId(Recovery.Pid), rig.StopAt(Recovery.Pid, Recovery.AtBreak));
    }
}

/// <summary>
/// A stop whose handling fails while the program hit something else meanwhile (review S11): the recovery drains the
/// target's queue before resuming, since the target sends no event for a hit queued behind others.
/// </summary>
public sealed class NanoDebuggerRecoveryDrainTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task Recovery_DrainsHitsQueuedMeanwhile_ThenResumes()
    {
        await Recovery.Running(rig);
        var resumes = rig.Device.Resumes;
        rig.Device.Stacks[Recovery.Pid] = Recovery.AtBreak;
        rig.Device.Silent[Wire.ThreadList] = true;
        rig.Device.Hit(NanoRig.Hard(Recovery.Pid, Recovery.AtBreak));
        Recovery.WaitForSilence(rig, Wire.ThreadList);
        var status = rig.Device.StatusRequests;

        // another hit, queued behind the one being handled: no event of its own
        rig.Device.Queue(NanoRig.Thrown(Recovery.Pid, BreakpointDef.DepthExceptionHandlerFound));

        Assert.StartsWith("Message debugger: no reply to command", Recovery.NextAfterTimeout(rig));
        rig.Device.WaitForResumes(resumes + 1);
        Assert.Equal(0, rig.Device.QueuedHits);
        Assert.True(rig.Device.StatusRequests > status, "the queue wasn't drained");
        rig.AssertQuiet();
    }
}

/// <summary>A restart whose breakpoint list times out (review W6): the user is told, and the load-only list is installed again.</summary>
public sealed class NanoDebuggerRecoveryRestartListTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task Restart_BreakpointsCommandFails_RetriesTheLoadOnlyListAndResumes_SoTheLoadEndsTheRestart() =>
        await Recovery.RestartFailing(rig, Wire.Breakpoints);
}

/// <summary>A restart whose ChangeConditions times out (review W6): the user is told, the load-only list installed, the program resumed.</summary>
public sealed class NanoDebuggerRecoveryRestartConditionsTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task Restart_ChangeConditionsFails_InstallsTheLoadOnlyListAndResumes_SoTheLoadEndsTheRestart() =>
        await Recovery.RestartFailing(rig, Wire.ChangeConditions);
}

/// <summary>
/// A restart whose ChangeConditions never answers, the recovery's retry included: the program stays held (nothing more is
/// sent that would run it), the user is told, and the backend stays usable.
/// </summary>
public sealed class NanoDebuggerRecoveryRestartRetryTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    // Restarts with ChangeConditions silent for good: the events after the two timeouts
    private async Task<(System.Collections.Generic.List<string> Told, int Lists, int Resumes)> RestartWithConditionsSilent()
    {
        await Recovery.Running(rig);
        var lists = rig.Device.BreakpointLists.Count;
        var resumes = rig.Device.Resumes;
        rig.Device.Silent[Wire.ChangeConditions] = true;

        rig.Device.SendRequest(Wire.Ping, Wire.Words(Wire.PingSourceClr, 0));

        Assert.Equal("Message the program's runtime restarted", Recovery.NextAfterTimeout(rig, timeouts: 2));
        Assert.Equal("Thread 1 exited", rig.Next());
        var told = new System.Collections.Generic.List<string>();
        while (rig.Events.TryTake(out var e, Waits.Quiet)) told.Add(e);
        return (told, lists, resumes);
    }

    [Fact]
    public async Task Restart_ChangeConditionsRetryFailsToo_TellsTheUserTwice()
    {
        var (told, _, _) = await RestartWithConditionsSilent();

        // the failure, then that the program couldn't be let run on (the retry's failure)
        Assert.Equal(["Message debugger: no reply to command 0x20001 in 10 s",
                      "Message debugger: the program couldn't be let run on: no reply to command 0x20001 in 10 s"],
                     told.Where(e => e.StartsWith("Message debugger: ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Restart_ChangeConditionsRetryFailsToo_StaysHeldAndCanStillDetach()
    {
        var (told, lists, resumes) = await RestartWithConditionsSilent();

        Assert.Contains(told, e => e.StartsWith("Message debugger: no reply to command 0x20001", StringComparison.Ordinal));
        Assert.Contains(rig.Log, l => l.StartsWith("resuming: ", StringComparison.Ordinal));
        Assert.DoesNotContain(told, e => e.StartsWith("Stopped ", StringComparison.Ordinal) || e == "Exited");
        // held: no list installed, no resume
        Assert.Equal(lists, rig.Device.BreakpointLists.Count);
        Assert.Equal(resumes, rig.Device.Resumes);
        Assert.Equal(2, rig.Timeline.Count(t => t == $"device silent 0x{Wire.ChangeConditions:X}"));

        // still usable: a detach clears the list and lets it run
        rig.Device.Silent.Clear();
        rig.Debugger.Detach();
        Assert.Empty(rig.Device.Installed);
        Assert.Equal((0u, Wire.ConditionStopped | Wire.ConditionSourceLevelDebugging), rig.Device.ConditionChanges.Last());
        rig.AssertQuiet();
    }
}

/// <summary>A step landing whose stack request times out: the step is dropped, the user told, the program resumed.</summary>
public sealed class NanoDebuggerRecoveryStepTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task StepLanding_ThreadStackTimesOut_SaysSoDropsTheStepAndResumes()
    {
        await Recovery.Running(rig);
        var thread = rig.StopAt(Recovery.Pid, Recovery.AtBreak);
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);
        var lists = rig.Device.BreakpointLists.Count;
        rig.Device.Silent[Wire.ThreadStack] = true;

        rig.Device.Hit(new BreakpointDef(0x7F01, BreakpointDef.FlagStepOver, (int)Recovery.Pid, 1, 0, 0, 0, 0, 0, 0));

        Assert.Equal($"Message debugger: no reply to command 0x{Wire.ThreadStack:X} in 10 s", Recovery.NextAfterTimeout(rig));
        Assert.DoesNotContain(rig.Device.WaitForBreakpointList(lists + 1), d => d.Id == 0x7F01);
        rig.Device.WaitForResumes(3);
        rig.AssertQuiet();
    }
}

/// <summary>
/// A step landing that fails and whose resume fails too (the breakpoint list times out): the program stays stopped with
/// no stop reported, and a pause reports it.
/// </summary>
public sealed class NanoDebuggerRecoveryPauseTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task Pause_AfterAStopThatWasntReportedOrResumed_ReportsAPause()
    {
        await Recovery.Running(rig);
        var thread = rig.StopAt(Recovery.Pid, Recovery.AtBreak);
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);
        rig.Device.Silent[Wire.ThreadStack] = true;
        rig.Device.Silent[Wire.Breakpoints] = true;
        rig.Device.Hit(new BreakpointDef(0x7F01, BreakpointDef.FlagStepOver, (int)Recovery.Pid, 1, 0, 0, 0, 0, 0, 0));
        // the stack request and then the resume's breakpoint list time out: still stopped (the message comes after both)
        Assert.Equal($"Message debugger: no reply to command 0x{Wire.ThreadStack:X} in 10 s", Recovery.NextAfterTimeout(rig, timeouts: 2));
        Assert.Equal($"Message debugger: the program couldn't be let run on: no reply to command 0x{Wire.Breakpoints:X} in 10 s", rig.Next());
        Assert.Contains(rig.Log, l => l.StartsWith("resuming: ", StringComparison.Ordinal));
        Assert.Equal(2, rig.Device.Resumes);
        rig.Device.Silent.Clear();
        var pauses = rig.Device.Pauses;

        rig.Debugger.Pause();

        Assert.Equal($"Stopped {thread} pause", rig.Next());
        // it was stopped already: no pause request
        Assert.Equal(pauses, rig.Device.Pauses);
        Assert.Equal(2, rig.Device.Resumes);
    }
}
