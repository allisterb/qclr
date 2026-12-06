namespace QClr.Debug.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;
using static NfFixture;

/// <summary>
/// <see cref="NanoDebugger"/> when the program's CLR restarts (a ClrOnly reboot, announced by the target's own Ping;
/// task 0014): the Ping answered holding the program, the old run's threads and state dropped, a run to the new
/// assemblies' load, then breakpoints, Just My Code and threads set up again for the new run.
/// </summary>
public sealed class NanoDebuggerRestartTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    private static readonly BreakpointDef ExceptionDef = BreakpointDef.Event(0x7F00, BreakpointDef.FlagExceptionThrown);

    private static readonly BreakpointDef LoadedDef = BreakpointDef.Event(0x7F02, BreakpointDef.FlagAssembliesLoaded);

    private static BreakpointDef LoadedHit(uint pid) =>
        new(0x7F02, BreakpointDef.FlagAssembliesLoaded, (int)pid, 0, 0, 0, 0, 0, 0, 0);

    private async Task Running()
    {
        await rig.Connect();
        rig.Until("Thread ");
    }

    // The device's hits after each resume from here on, in order (then none)
    private void AfterResumes(params BreakpointDef[][] hits)
    {
        var queue = new ConcurrentQueue<BreakpointDef[]>(hits);
        rig.Device.OnResume = () => queue.TryDequeue(out var next) ? next : null;
    }

    private void Restart() => rig.Device.SendRequest(Wire.Ping, Wire.Words(Wire.PingSourceClr, 0));

    // Restarted and running to the new load, which the test sends itself: the list count and resumes at that point
    private async Task<(int Lists, int Resumes)> RestartedAwaitingTheLoad()
    {
        await Running();
        var lists = rig.Device.BreakpointLists.Count;
        var resumes = rig.Device.Resumes;
        Restart();
        Assert.Equal([LoadedDef], rig.Device.WaitForBreakpointList(lists + 1));
        rig.Device.WaitForResumes(resumes + 1);
        Assert.Equal(["Message the program's runtime restarted", "Thread 1 exited"], rig.Until("Thread 1"));
        return (lists + 1, resumes + 1);
    }

    private static WireFrame[] AtBreak => [MainCallingCompute, FrameAt(Marker("break"))];

    [Fact]
    public async Task SetBreakpoints_WhileRestarting_LeavesTheLoadOnlyListUntilTheLoadThenInstallsIt()
    {
        var (lists, resumes) = await RestartedAwaitingTheLoad();
        IReadOnlyList<(int Line, string? Condition)> lines = [(Marker("break"), null)];

        Assert.Single(rig.Debugger.SetBreakpoints(Source, lines));
        await Task.Delay(Waits.Quiet, TestContext.Current.CancellationToken);

        // the device still runs to its load with the assemblies-loaded definition alone
        Assert.Equal(lists, rig.Device.BreakpointLists.Count);
        Assert.Equal([LoadedDef], rig.Device.Installed);
        rig.Device.Hit(LoadedHit(NanoRig.MainPid));
        Assert.Equal([BreakpointDef.Hard(1, Md("Compute"), At(Marker("break")).NanoIL), ExceptionDef], rig.Device.WaitForBreakpointList(lists + 1));
        rig.Device.WaitForResumes(resumes + 1);
        rig.Until($"BreakpointsChanged {Source}");
        var bound = rig.Changed.Last(c => ReferenceEquals(c.Lines, lines));
        Assert.True(Assert.Single(bound.Results).Verified);
        // restarting is over: a hard hit stops
        Assert.Equal(rig.ThreadId(NanoRig.MainPid), rig.StopAt(NanoRig.MainPid, AtBreak));
    }

    [Fact]
    public async Task SecondRestartPing_WhileRestarting_IsAnsweredButDoesNotRestartAgain()
    {
        // discovery repeats its Ping until one is answered
        var (lists, resumes) = await RestartedAwaitingTheLoad();
        Assert.Equal(Wire.Ping, rig.Device.Target.Next().Command);

        Restart();

        var reply = rig.Device.Target.Next();
        Assert.Equal(Wire.Words(Wire.PingSourceHost, Wire.PingStop), reply.Payload);
        Assert.NotEqual(0u, reply.Flags & Wire.FlagReply);
        rig.AssertQuiet();
        // the load hit follows on the same worker as the second Ping's handling, so by then it has run
        rig.Device.Hit(LoadedHit(NanoRig.MainPid));
        Assert.Equal([ExceptionDef], rig.Device.WaitForBreakpointList(lists + 1));
        rig.Device.WaitForResumes(resumes + 1);
        await Task.Delay(Waits.Quiet, TestContext.Current.CancellationToken);
        Assert.Equal(lists + 1, rig.Device.BreakpointLists.Count);
        Assert.Equal(resumes + 1, rig.Device.Resumes);
        Assert.DoesNotContain(rig.Timeline.SkipWhile(t => t != "Thread 1 exited"), t => t == "Message the program's runtime restarted");
        Assert.Equal(rig.ThreadId(NanoRig.MainPid), rig.StopAt(NanoRig.MainPid, AtBreak));
    }

    [Fact]
    public async Task RestartPing_IsAnsweredWithTheStopFlag()
    {
        await Running();
        AfterResumes([LoadedHit(NanoRig.MainPid)]);

        Restart();

        var reply = rig.Device.Target.Next();
        Assert.Equal(Wire.Ping, reply.Command);
        Assert.NotEqual(0u, reply.Flags & Wire.FlagReply);
        Assert.NotEqual(0u, reply.Flags & Wire.FlagAck);
        Assert.Equal(Wire.Words(Wire.PingSourceHost, Wire.PingStop), reply.Payload);
    }

    [Fact]
    public async Task Restart_RunsToTheNewLoadThenSetsBreakpointsJustMyCodeAndThreadsUpForTheNewRun()
    {
        rig.Debugger.SetBreakpoints(Source, [(Marker("break"), null)]);
        await Running();
        var lists = rig.Device.BreakpointLists.Count;
        var changes = rig.Device.ConditionChanges.Count;
        var resumes = rig.Device.Resumes;
        // the new run loads the app as another assembly index, on another thread
        rig.Device.Assemblies.Clear();
        rig.Device.Assemblies.AddRange([(Wire.Index(CorAsm, 0), "mscorlib"), (Wire.Index(3, 0), "nfdebug")]);
        rig.Device.Threads = [7];
        AfterResumes([LoadedHit(7)]);

        Restart();

        Assert.Equal("Message the program's runtime restarted", rig.Next());
        Assert.Equal("Thread 1 exited", rig.Next());
        Assert.Equal([LoadedDef], rig.Device.WaitForBreakpointList(lists + 1));
        Assert.Equal([BreakpointDef.Hard(1, Wire.Index(3, Row("Compute")), At(Marker("break")).NanoIL), ExceptionDef],
                     rig.Device.WaitForBreakpointList(lists + 2));
        Assert.Contains((Wire.ConditionSourceLevelDebugging, 0u), rig.Device.ConditionChanges.Skip(changes));
        Assert.Equal((1u, Wire.ReflectionAssembly, Wire.Index(3, 0)), rig.Device.Jmc.Last());
        rig.Device.WaitForResumes(resumes + 2);
        Assert.Equal([new DebugThread(2, "Thread 7")], rig.Debugger.Threads());
        Assert.Equal("nfdebug", rig.Debugger.EntryAssemblyName);
    }

    [Fact]
    public async Task Restart_AtTheNewLoad_ReportsTheReboundBreakpointsAndTheNewRunsThreads()
    {
        IReadOnlyList<(int Line, string? Condition)> lines = [(Marker("break"), null)];
        rig.Debugger.SetBreakpoints(Source, lines);
        await Running();
        rig.Device.Threads = [7];
        AfterResumes([LoadedHit(7)]);

        Restart();

        Assert.Equal(["Message the program's runtime restarted", "Thread 1 exited", $"BreakpointsChanged {Source}", "Thread 2 started"],
                     rig.Until("Thread 2"));
        var (path, forLines, results) = rig.Changed.Last();
        Assert.Equal(Source, path);
        Assert.Same(lines, forLines);
        Assert.True(Assert.Single(results).Verified);
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Restart_NewRunsThreadWithAnOldPid_GetsANewId()
    {
        await Running();
        var resumes = rig.Device.Resumes;
        AfterResumes([LoadedHit(NanoRig.MainPid)]);

        Restart();

        Assert.Equal(["Message the program's runtime restarted", "Thread 1 exited"], rig.Until("Thread 1"));
        rig.Device.WaitForResumes(resumes + 2);
        Assert.Equal(2, rig.ThreadId(NanoRig.MainPid));
        Assert.Equal(2, rig.StopAt(NanoRig.MainPid, MainCallingCompute, FrameAt(Marker("break"))));
        Assert.Contains("no thread 1", Assert.Throws<ArgumentException>(() => rig.Debugger.StackTrace(1, 0, 0, out _)).Message);
    }

    [Fact]
    public async Task Restart_OtherHitsBeforeTheLoad_AreResumedWithoutAStop()
    {
        rig.Debugger.SetBreakpoints(Source, [(Marker("break"), null)]);
        await Running();
        var resumes = rig.Device.Resumes;
        var lists = rig.Device.BreakpointLists.Count;
        rig.Device.Stacks[NanoRig.MainPid] = [MainCallingCompute, FrameAt(Marker("break"))];
        AfterResumes([NanoRig.Hard(NanoRig.MainPid, rig.Device.Stacks[NanoRig.MainPid])], [LoadedHit(NanoRig.MainPid)]);

        Restart();

        // the hard hit is resumed, then the load sets the breakpoints up and resumes
        rig.Device.WaitForResumes(resumes + 3);
        Assert.Equal(2, rig.Device.WaitForBreakpointList(lists + 2).Length);
        var seen = new List<string>();
        while (rig.Events.TryTake(out var e, Waits.Quiet)) seen.Add(e);
        Assert.DoesNotContain(seen, e => e.StartsWith("Stopped ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_DuringAStep_DropsTheStep()
    {
        await Running();
        var thread = rig.StopAt(NanoRig.MainPid, MainCallingCompute, FrameAt(Marker("break")));
        rig.Debugger.Next(thread);
        Assert.Contains(rig.Device.WaitForBreakpointList(rig.Device.BreakpointLists.Count), d => d.Id == 0x7F01);
        var lists = rig.Device.BreakpointLists.Count;
        AfterResumes([LoadedHit(NanoRig.MainPid)]);

        Restart();

        Assert.Equal([ExceptionDef], rig.Device.WaitForBreakpointList(lists + 2));
        // a step hit of the old run's step is just resumed
        rig.Device.WaitForResumes(4);
        rig.Device.Hit(new BreakpointDef(0x7F01, BreakpointDef.FlagStepOver, (int)NanoRig.MainPid, 1, 0, 0, 0, 0, 0, 0));
        rig.Device.WaitForResumes(5);
        var seen = new List<string>();
        while (rig.Events.TryTake(out var e, Waits.Quiet)) seen.Add(e);
        Assert.DoesNotContain(seen, e => e.StartsWith("Stopped ", StringComparison.Ordinal));
    }
}
