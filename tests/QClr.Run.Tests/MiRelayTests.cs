namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using QClr.Gdb;
using Xunit;

/// <summary>qclr-gdb's line decisions (task 0019): interrupt translation, the SIGINT rewrite and thread-group dedupe.</summary>
public sealed class MiRelayTests
{
    private const string Running = "*running,thread-id=\"all\"";

    private const string Signal0Stop = "*stopped,reason=\"signal-received\",signal-name=\"0\",signal-meaning=\"Signal 0\",frame={func=\"TimerTimeout\"},thread-id=\"1\"";

    private const string SigintStop = "*stopped,reason=\"signal-received\",signal-name=\"SIGINT\",signal-meaning=\"Interrupt\",frame={func=\"TimerTimeout\"},thread-id=\"1\"";

    private const string BreakpointStop = "*stopped,reason=\"breakpoint-hit\",disp=\"keep\",bkptno=\"1\",thread-id=\"1\"";

    /// <summary>A stand-in for the console break: counts its calls and returns <see cref="Succeeds"/>.</summary>
    private sealed class Breaks(bool succeeds = true)
    {
        public bool Succeeds { get; } = succeeds;

        public int Calls { get; private set; }

        public bool Interrupt()
        {
            Calls++;
            return Succeeds;
        }
    }

    private static MiRelay RunningRelay()
    {
        var relay = new MiRelay();
        Assert.Equal(Running, relay.FromGdb(Running));
        return relay;
    }

    private static MiRelay InterruptedRelay()
    {
        var relay = RunningRelay();
        Assert.True(relay.FromDebugger("9-exec-interrupt", () => true).Interrupt);
        return relay;
    }

    // Interrupt translation

    [Fact]
    public void FromDebugger_InterruptWhileRunning_BreaksOnceAndAnswersDone()
    {
        var breaks = new Breaks();

        var action = RunningRelay().FromDebugger("17-exec-interrupt", breaks.Interrupt);

        Assert.Equal(new InputAction(null, "17^done", true), action);
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void FromDebugger_InterruptBeforeAnyRunning_IsForwardedWithoutBreaking()
    {
        var breaks = new Breaks();

        var action = new MiRelay().FromDebugger("17-exec-interrupt", breaks.Interrupt);

        Assert.Equal(new InputAction("17-exec-interrupt", null, false), action);
        Assert.Equal(0, breaks.Calls);
    }

    [Fact]
    public void FromDebugger_InterruptAfterStopped_IsForwardedWithoutBreaking()
    {
        var relay = RunningRelay();
        relay.FromGdb(BreakpointStop);
        var breaks = new Breaks();

        var action = relay.FromDebugger("18-exec-interrupt", breaks.Interrupt);

        Assert.Equal(new InputAction("18-exec-interrupt", null, false), action);
        Assert.Equal(0, breaks.Calls);
    }

    [Fact]
    public void FromDebugger_InterruptAfterSecondRunning_BreaksAgain()
    {
        var relay = RunningRelay();
        relay.FromGdb(BreakpointStop);
        relay.FromGdb(Running);
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "20^done", true), relay.FromDebugger("20-exec-interrupt", breaks.Interrupt));
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void FromDebugger_InterruptWithoutToken_AnswersBareDone()
    {
        var action = RunningRelay().FromDebugger("-exec-interrupt", () => true);

        Assert.Equal(new InputAction(null, "^done", true), action);
    }

    [Theory]
    [InlineData("3-exec-interrupt --all", "3^done")]
    [InlineData("4-exec-interrupt --thread-group i1", "4^done")]
    [InlineData("-exec-interrupt --all", "^done")]
    public void FromDebugger_InterruptWithArguments_IsAnswered(string line, string answer)
    {
        var breaks = new Breaks();

        var action = RunningRelay().FromDebugger(line, breaks.Interrupt);

        Assert.Equal(new InputAction(null, answer, true), action);
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void FromDebugger_SecondInterruptWhilePending_AnswersDoneWithoutBreaking()
    {
        var relay = RunningRelay();
        var breaks = new Breaks();
        relay.FromDebugger("21-exec-interrupt", breaks.Interrupt);

        var action = relay.FromDebugger("22-exec-interrupt --all", breaks.Interrupt);

        Assert.Equal(new InputAction(null, "22^done", false), action);
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void FromDebugger_SecondInterruptWhilePending_StillOneSigintRewrite()
    {
        var relay = InterruptedRelay();
        relay.FromDebugger("23-exec-interrupt", () => true);

        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
        relay.FromGdb(Running);
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void FromDebugger_BreakFails_AnswersErrorAndDoesNotInterrupt()
    {
        var breaks = new Breaks(succeeds: false);

        var action = RunningRelay().FromDebugger("24-exec-interrupt", breaks.Interrupt);

        Assert.Equal(new InputAction(null, "24^error,msg=\"qclr-gdb: the console break to GDB failed\"", false), action);
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void FromDebugger_BreakFailsWithoutToken_AnswersBareError()
    {
        var action = RunningRelay().FromDebugger("-exec-interrupt", () => false);

        Assert.Equal("^error,msg=\"qclr-gdb: the console break to GDB failed\"", action.Answer);
        Assert.Null(action.ToGdb);
    }

    [Fact]
    public void FromDebugger_BreakFailed_LaterSignal0StopIsNotRewritten()
    {
        var relay = RunningRelay();
        relay.FromDebugger("25-exec-interrupt", () => false);

        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void FromDebugger_BreakFailed_NextInterruptTriesAgain()
    {
        var relay = RunningRelay();
        var failing = new Breaks(succeeds: false);
        var working = new Breaks();
        relay.FromDebugger("26-exec-interrupt", failing.Interrupt);

        var action = relay.FromDebugger("27-exec-interrupt", working.Interrupt);

        Assert.Equal(new InputAction(null, "27^done", true), action);
        Assert.Equal((1, 1), (failing.Calls, working.Calls));
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void FromDebugger_BreakThrows_ExceptionPropagatesAndNothingIsPending()
    {
        var relay = RunningRelay();

        Assert.Throws<InvalidOperationException>(() => relay.FromDebugger("28-exec-interrupt", () => throw new InvalidOperationException()));
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Theory]
    [InlineData("5-exec-interrupt-foo")]
    [InlineData("x-exec-interrupt")]
    [InlineData("5x-exec-interrupt")]
    [InlineData(" 5-exec-interrupt")]
    [InlineData("5-exec-continue")]
    [InlineData("5-exec-interruptx")]
    [InlineData("-interpreter-exec console \"-exec-interrupt\"")]
    public void FromDebugger_NotAnInterruptCommand_IsForwardedWhileRunning(string line)
    {
        var breaks = new Breaks();

        var action = RunningRelay().FromDebugger(line, breaks.Interrupt);

        Assert.Equal(new InputAction(line, null, false), action);
        Assert.Equal(0, breaks.Calls);
    }

    [Theory]
    [InlineData("1-gdb-set mi-async on")]
    [InlineData("-file-exec-and-symbols \"C:/a b/app\"")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a\rb")]
    [InlineData("kill")]
    public void FromDebugger_OtherLines_AreForwardedUnchanged(string line)
    {
        var breaks = new Breaks();

        var action = new MiRelay().FromDebugger(line, breaks.Interrupt);

        Assert.Equal(new InputAction(line, null, false), action);
        Assert.Same(line, action.ToGdb);
        Assert.Equal(0, breaks.Calls);
    }

    [Fact]
    public void FromDebugger_EmptyLineWhileRunning_IsForwarded()
    {
        // MIEngine sends an empty line after each command
        var action = RunningRelay().FromDebugger("", () => throw new InvalidOperationException("no break expected"));

        Assert.Equal(new InputAction("", null, false), action);
    }

    // The SIGINT rewrite

    [Fact]
    public void FromGdb_Signal0StopAfterInterrupt_BecomesSigint()
    {
        Assert.Equal(SigintStop, InterruptedRelay().FromGdb(Signal0Stop));
    }

    [Fact]
    public void FromGdb_Signal0StopWithoutInterrupt_IsUnchanged()
    {
        var relay = RunningRelay();

        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void FromGdb_Signal0StopAfterForwardedInterrupt_IsUnchanged()
    {
        // an interrupt while stopped goes to GDB and marks nothing pending
        var relay = new MiRelay();
        relay.FromDebugger("2-exec-interrupt", () => true);
        relay.FromGdb(Running);

        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void FromGdb_SecondSignal0Stop_IsUnchanged()
    {
        var relay = InterruptedRelay();
        relay.FromGdb(Signal0Stop);
        relay.FromGdb(Running);

        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void FromGdb_Signal0Twice_OnlyFirstOccurrenceRewritten()
    {
        const string twice = "*stopped,signal-name=\"0\",signal-meaning=\"Signal 0\",x=\"signal-name=\"0\",signal-meaning=\"Signal 0\"\"";

        var line = InterruptedRelay().FromGdb(twice);

        Assert.Equal("*stopped,signal-name=\"SIGINT\",signal-meaning=\"Interrupt\",x=\"signal-name=\"0\",signal-meaning=\"Signal 0\"\"", line);
    }

    [Fact]
    public void FromGdb_BreakpointStopAfterInterrupt_IsUnchangedAndClearsPending()
    {
        var relay = InterruptedRelay();

        Assert.Equal(BreakpointStop, relay.FromGdb(BreakpointStop));

        relay.FromGdb(Running);
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void FromGdb_NonStopLinesWhilePending_DoNotConsumeThePendingInterrupt()
    {
        var relay = InterruptedRelay();

        Assert.Equal("~\"signal-name=\\\"0\\\"\"", relay.FromGdb("~\"signal-name=\\\"0\\\"\""));
        Assert.Equal("=library-loaded,id=\"libc.so.6\"", relay.FromGdb("=library-loaded,id=\"libc.so.6\""));
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void FromGdb_OtherSignalAfterInterrupt_IsUnchanged()
    {
        const string segv = "*stopped,reason=\"signal-received\",signal-name=\"SIGSEGV\",signal-meaning=\"Segmentation fault\"";

        Assert.Equal(segv, InterruptedRelay().FromGdb(segv));
    }

    [Fact]
    public void FromDebugger_InterruptAfterStoppedClearsRunning_NextInterruptIsForwarded()
    {
        var relay = InterruptedRelay();
        relay.FromGdb(Signal0Stop);

        Assert.Equal(new InputAction("10-exec-interrupt", null, false), relay.FromDebugger("10-exec-interrupt", () => true));
    }

    // Thread-group dedupe

    [Fact]
    public void FromGdb_RepeatedThreadGroupStarted_IsDropped()
    {
        var relay = new MiRelay();
        const string started = "=thread-group-started,id=\"i1\",pid=\"42\"";

        Assert.Equal(started, relay.FromGdb(started));
        Assert.Null(relay.FromGdb(started));
        Assert.Null(relay.FromGdb(started));
    }

    [Fact]
    public void FromGdb_ThreadGroupStartedDifferentPid_IsKept()
    {
        var relay = new MiRelay();
        relay.FromGdb("=thread-group-started,id=\"i1\",pid=\"42\"");

        Assert.Equal("=thread-group-started,id=\"i1\",pid=\"43\"", relay.FromGdb("=thread-group-started,id=\"i1\",pid=\"43\""));
    }

    [Fact]
    public void FromGdb_ThreadGroupStartedDifferentId_IsKept()
    {
        var relay = new MiRelay();
        relay.FromGdb("=thread-group-started,id=\"i1\",pid=\"42\"");

        Assert.Equal("=thread-group-started,id=\"i2\",pid=\"42\"", relay.FromGdb("=thread-group-started,id=\"i2\",pid=\"42\""));
    }

    [Fact]
    public void FromGdb_ThreadGroupStartedAfterExited_IsAcceptedAgain()
    {
        var relay = new MiRelay();
        const string started = "=thread-group-started,id=\"i1\",pid=\"42\"";
        relay.FromGdb(started);

        Assert.Equal("=thread-group-exited,id=\"i1\",exit-code=\"0\"", relay.FromGdb("=thread-group-exited,id=\"i1\",exit-code=\"0\""));
        Assert.Equal(started, relay.FromGdb(started));
        Assert.Null(relay.FromGdb(started));
    }

    [Fact]
    public void FromGdb_ThreadGroupExitedOtherId_KeepsTheGroup()
    {
        var relay = new MiRelay();
        const string started = "=thread-group-started,id=\"i1\",pid=\"42\"";
        relay.FromGdb(started);

        // "i10" must not forget "i1" (or the reverse) by prefix
        relay.FromGdb("=thread-group-exited,id=\"i10\"");
        relay.FromGdb("=thread-group-exited,id=\"i\"");

        Assert.Null(relay.FromGdb(started));
    }

    [Fact]
    public void FromGdb_ThreadGroupAdded_IsNotDeduplicated()
    {
        var relay = new MiRelay();
        const string added = "=thread-group-added,id=\"i1\"";

        Assert.Equal(added, relay.FromGdb(added));
        Assert.Equal(added, relay.FromGdb(added));
    }

    // Everything else passes through

    [Theory]
    [InlineData("12^done")]
    [InlineData("^done")]
    [InlineData("3^done,value=\"1\"")]
    [InlineData("4^error,msg=\"No symbol \\\"x\\\" in current context.\"")]
    [InlineData("^running")]
    [InlineData("~\"GNU gdb (GDB) 12.1\\n\"")]
    [InlineData("@\"hello from the target\\n\"")]
    [InlineData("&\"warning: \\\"x\\\"\\n\"")]
    [InlineData("(gdb) ")]
    [InlineData("=breakpoint-modified,bkpt={number=\"1\"}")]
    [InlineData("=thread-created,id=\"1\",group-id=\"i1\"")]
    [InlineData("")]
    [InlineData("  trailing space  ")]
    [InlineData("é ü 中文 \t tab")]
    public void FromGdb_OtherLines_AreUnchanged(string line)
    {
        var relay = new MiRelay();

        var forwarded = relay.FromGdb(line);

        Assert.Equal(line, forwarded);
        Assert.Same(line, forwarded);
    }

    [Fact]
    public void FromGdb_StoppedWithoutPending_IsTheSameString()
    {
        var relay = RunningRelay();

        Assert.Same(BreakpointStop, relay.FromGdb(BreakpointStop));
    }

    // Entry deferral (step 3): no break before main's entry stop once GDB has accepted the options' -break-insert -t main

    private const string EntryCommand = "5-break-insert -t main";

    private const string EntryAccepted = "5^done,bkpt={number=\"1\",type=\"breakpoint\",disp=\"del\",func=\"main\"}";

    private const string EntryStop = "*stopped,reason=\"breakpoint-hit\",disp=\"del\",bkptno=\"1\",frame={func=\"main\"},thread-id=\"1\"";

    private const string ExitStop = "*stopped,reason=\"exited-normally\"";

    /// <summary>A fake clock and timer: <see cref="Now"/> is set by the test, and <c>after</c> callbacks wait to be fired.</summary>
    private sealed class Clock
    {
        public long Now { get; set; }

        public List<(int Ms, Action Run)> Scheduled { get; } = [];

        // queued, not run at once: the relay calls after with its (re-entrant) lock held
        public MiRelay Relay(int settleMs = 0) => new(settleMs, () => Now, (ms, run) => Scheduled.Add((ms, run)));

        public void FireAll()
        {
            var due = Scheduled.ToList();
            Scheduled.Clear();
            foreach (var (_, run) in due) run();
        }
    }

    // The options' entry breakpoint sent and accepted, then the program started
    private static MiRelay EnteringRelay(MiRelay relay)
    {
        Assert.Equal(new InputAction(EntryCommand, null, false), relay.FromDebugger(EntryCommand, () => throw new InvalidOperationException("no break expected")));
        Assert.Same(EntryAccepted, relay.FromGdb(EntryAccepted));
        Assert.Equal(Running, relay.FromGdb(Running));
        return relay;
    }

    [Fact]
    public void EntryDeferral_InterruptBeforeMain_AnswersDoneAndWaitsForTheEntryDeadline()
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay());
        var breaks = new Breaks();

        var action = relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);

        Assert.Equal(new InputAction(null, "6^done", false), action);
        Assert.Equal(0, breaks.Calls);
        Assert.Equal(MiRelay.EntryWaitMs, Assert.Single(clock.Scheduled).Ms);
    }

    [Fact]
    public void EntryDeferral_MainsEntryStop_IsForwardedUnchangedWithoutBreaking()
    {
        var relay = EnteringRelay(new Clock().Relay());
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);

        Assert.Same(EntryStop, relay.FromGdb(EntryStop));
        Assert.Equal(0, breaks.Calls);
    }

    [Fact]
    public void EntryDeferral_BreakGoesOnTheRunningAfterMain_AndItsStopIsSigint()
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay());
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);
        relay.FromGdb(EntryStop);

        Assert.Equal(Running, relay.FromGdb(Running));

        Assert.Equal(1, breaks.Calls);
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
        // the entry deadline's callback, fired late, sends nothing more
        clock.Now = MiRelay.EntryWaitMs;
        clock.FireAll();
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void EntryDeferral_OnlyOneBreakForSeveralInterruptsBeforeMain()
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay());
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "6^done", false), relay.FromDebugger("6-exec-interrupt", breaks.Interrupt));
        Assert.Equal(new InputAction(null, "7^done", false), relay.FromDebugger("7-exec-interrupt --all", breaks.Interrupt));
        Assert.Single(clock.Scheduled);
        relay.FromGdb(EntryStop);
        relay.FromGdb(Running);
        clock.FireAll();

        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void EntryDeferral_ProgramStuckBeforeMain_BreaksAtTheEntryDeadline()
    {
        var clock = new Clock { Now = 1000 };
        var relay = EnteringRelay(clock.Relay(100));
        clock.Now = 1500;
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);

        Assert.Equal(MiRelay.EntryWaitMs - 500, Assert.Single(clock.Scheduled).Ms);
        clock.Now = 1000 + MiRelay.EntryWaitMs;
        clock.FireAll();

        Assert.Equal(1, breaks.Calls);
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void EntryDeferral_DeadlineCountsFromTheFirstRunning()
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay());
        // a stop in the loader (not a breakpoint) and a resume before main don't move the deadline
        clock.Now = 3000;
        relay.FromGdb("*stopped,reason=\"signal-received\",signal-name=\"SIGUSR1\",signal-meaning=\"User defined signal 1\"");
        relay.FromGdb(Running);
        clock.Now = 4000;
        var breaks = new Breaks();

        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);

        Assert.Equal(MiRelay.EntryWaitMs - 4000, Assert.Single(clock.Scheduled).Ms);
    }

    [Fact]
    public void EntryDeferral_NoWish_MainsEntryAndRunningSendNoBreak()
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay());
        relay.FromGdb(EntryStop);

        Assert.Equal(Running, relay.FromGdb(Running));
        Assert.Empty(clock.Scheduled);
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void EntryDeferral_AfterMain_InterruptBreaksAtOnce()
    {
        var relay = EnteringRelay(new Clock().Relay());
        relay.FromGdb(EntryStop);
        relay.FromGdb(Running);
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "8^done", true), relay.FromDebugger("8-exec-interrupt", breaks.Interrupt));
        Assert.Equal(1, breaks.Calls);
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void EntryDeferral_OnlyTheFirstBreakpointHitIsTheEntry()
    {
        var relay = EnteringRelay(new Clock().Relay());
        relay.FromGdb(EntryStop);
        relay.FromGdb(Running);
        relay.FromGdb(BreakpointStop);
        relay.FromGdb(Running);
        var breaks = new Breaks();

        Assert.True(relay.FromDebugger("9-exec-interrupt", breaks.Interrupt).Interrupt);
        Assert.Equal(1, breaks.Calls);
    }

    [Theory]
    [InlineData("*stopped,reason=\"exited-normally\"")]
    [InlineData("*stopped,reason=\"exited\",exit-code=\"03\"")]
    [InlineData("*stopped,reason=\"exited-signalled\",signal-name=\"SIGSEGV\"")]
    public void EntryDeferral_ExitBeforeMain_DropsTheWish(string exit)
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay());
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);

        Assert.Same(exit, relay.FromGdb(exit));
        relay.FromGdb(Running);
        clock.Now = 10 * MiRelay.EntryWaitMs;
        clock.FireAll();

        Assert.Equal(0, breaks.Calls);
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void EntryDeferral_ExitBeforeMain_Disarms()
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay());
        relay.FromGdb(ExitStop);
        relay.FromGdb(Running);
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "6^done", true), relay.FromDebugger("6-exec-interrupt", breaks.Interrupt));
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void EntryDeferral_InterruptWhileStoppedBeforeMain_IsForwarded()
    {
        var relay = new Clock().Relay();
        relay.FromDebugger(EntryCommand, () => true);
        relay.FromGdb(EntryAccepted);

        Assert.Equal(new InputAction("6-exec-interrupt", null, false), relay.FromDebugger("6-exec-interrupt", () => true));
    }

    [Theory]
    [InlineData("12-break-insert -t main", "12^done,bkpt={number=\"1\"}")]
    [InlineData("12-break-insert -t main  ", "12^done")]
    [InlineData("0-break-insert -t main", "0^done")]
    public void EntryDeferral_EntryCommandForms_Defer(string command, string accepted)
    {
        var relay = new Clock().Relay();
        Assert.Equal(new InputAction(command, null, false), relay.FromDebugger(command, () => true));
        relay.FromGdb(accepted);
        relay.FromGdb(Running);
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "6^done", false), relay.FromDebugger("6-exec-interrupt", breaks.Interrupt));
        Assert.Equal(0, breaks.Calls);
    }

    [Theory]
    [InlineData("5^error,msg=\"Function \\\"main\\\" not defined.\"")] // GDB refused it
    [InlineData("6^done")]                                            // another command's answer
    [InlineData("^done")]
    [InlineData("55^done")]
    public void EntryDeferral_EntryCommandNotAcceptedByItsAnswer_DoesNotDefer(string answer)
    {
        var relay = new Clock().Relay();
        relay.FromDebugger(EntryCommand, () => true);
        relay.FromGdb(answer);
        relay.FromGdb(Running);
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "7^done", true), relay.FromDebugger("7-exec-interrupt", breaks.Interrupt));
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void EntryDeferral_EntryCommandWithoutAToken_DoesNotDefer()
    {
        // its answer can't be matched to it, so it never arms (MIEngine always sends tokens)
        var relay = new Clock().Relay();
        relay.FromDebugger("-break-insert -t main", () => true);
        relay.FromGdb("^done");
        relay.FromGdb(Running);

        Assert.True(relay.FromDebugger("7-exec-interrupt", () => true).Interrupt);
    }

    [Theory]
    [InlineData("12-break-insert main")]
    [InlineData("12-break-insert -f qclr_rt_fail")]
    [InlineData("12-break-insert -t qclr_rt_fail")]
    [InlineData("12-break-insert -t main.c:3")]
    [InlineData("12-break-insert -t mainx")]
    [InlineData("12-break-insert -t -f main")]
    [InlineData(" 12-break-insert -t main")]
    [InlineData("-interpreter-exec console \"-break-insert -t main\"")]
    [InlineData("-interpreter-exec console \"tbreak main\"")]
    public void EntryDeferral_OtherCommands_DoNotDefer(string command)
    {
        var relay = new Clock().Relay();
        relay.FromDebugger(command, () => true);
        relay.FromGdb("12^done");
        relay.FromGdb(Running);
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "6^done", true), relay.FromDebugger("6-exec-interrupt", breaks.Interrupt));
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void EntryDeferral_DeferredBreakFailsEveryTry_DropsTheWish()
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay(100));
        var breaks = new Breaks(succeeds: false);
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);
        relay.FromGdb(EntryStop);
        clock.Scheduled.Clear(); // the entry deadline's

        Assert.Equal(Running, relay.FromGdb(Running));
        Assert.Equal(0, breaks.Calls);
        for (var i = 1; i <= 5; i++)
        {
            clock.Now = i * 100;
            clock.FireAll();
        }

        Assert.Equal(3, breaks.Calls);
        Assert.Empty(clock.Scheduled);
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    // Settle (step 3): no break within settleMs of *running

    [Fact]
    public void Settle_InterruptAfterTheSettleTime_BreaksAtOnce()
    {
        var clock = new Clock { Now = 1000 };
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        clock.Now = 1100;
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "6^done", true), relay.FromDebugger("6-exec-interrupt", breaks.Interrupt));
        Assert.Equal(1, breaks.Calls);
        Assert.Empty(clock.Scheduled);
    }

    [Fact]
    public void Settle_InterruptTooSoon_AnswersDoneAndSchedulesTheRest()
    {
        var clock = new Clock { Now = 1000 };
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        clock.Now = 1030;
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "6^done", false), relay.FromDebugger("6-exec-interrupt", breaks.Interrupt));
        Assert.Equal(0, breaks.Calls);
        Assert.Equal(70, Assert.Single(clock.Scheduled).Ms);
    }

    [Fact]
    public void Settle_ScheduledBreakWhileRunning_Breaks_AndItsStopIsSigint()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        clock.Now = 30;
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);

        clock.Now = 100;
        clock.FireAll();

        Assert.Equal(1, breaks.Calls);
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void Settle_ScheduledBreakAfterAStop_DoesNotBreak()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        clock.Now = 30;
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);
        Assert.Same(BreakpointStop, relay.FromGdb(BreakpointStop));

        clock.Now = 100;
        clock.FireAll();

        Assert.Equal(0, breaks.Calls);
        // and the wish is gone: the next resume sends nothing
        relay.FromGdb(Running);
        clock.Now = 300;
        clock.FireAll();
        Assert.Equal(0, breaks.Calls);
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void Settle_SecondInterruptWhileWanted_OnlyAnswersDone()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        clock.Now = 30;
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);
        clock.Now = 60;

        Assert.Equal(new InputAction(null, "7^done", false), relay.FromDebugger("7-exec-interrupt", breaks.Interrupt));
        Assert.Single(clock.Scheduled);
        Assert.Equal(0, breaks.Calls);

        clock.Now = 100;
        clock.FireAll();
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void Settle_ScheduledBreakFiredTwice_BreaksOnce()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);
        var (_, run) = Assert.Single(clock.Scheduled);
        clock.Now = 100;

        run();
        run();

        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void Settle_FiredEarly_SchedulesTheRemainderAgain()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);
        clock.Now = 40;

        clock.FireAll();

        Assert.Equal(0, breaks.Calls);
        Assert.Equal(60, Assert.Single(clock.Scheduled).Ms);
    }

    [Fact]
    public void Settle_ExactlyAtTheSettleTime_BreaksAtOnce()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        clock.Now = 100;
        var breaks = new Breaks();

        Assert.True(relay.FromDebugger("6-exec-interrupt", breaks.Interrupt).Interrupt);
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void Settle_EachRunningStartsAFreshSettle()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        clock.Now = 150;
        relay.FromGdb(BreakpointStop);
        clock.Now = 200;
        relay.FromGdb(Running);
        clock.Now = 250;
        var breaks = new Breaks();

        Assert.Equal(new InputAction(null, "6^done", false), relay.FromDebugger("6-exec-interrupt", breaks.Interrupt));
        Assert.Equal(50, Assert.Single(clock.Scheduled).Ms);
        Assert.Equal(0, breaks.Calls);
    }

    [Fact]
    public void Settle_ScheduledBreakFails_IsTriedThreeTimesThenDropped()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        var failing = new Breaks(succeeds: false);
        Assert.Equal(new InputAction(null, "6^done", false), relay.FromDebugger("6-exec-interrupt", failing.Interrupt));
        clock.Now = 100;

        clock.FireAll();
        Assert.Equal(100, Assert.Single(clock.Scheduled).Ms);
        clock.FireAll();
        clock.FireAll();

        Assert.Equal(3, failing.Calls);
        Assert.Empty(clock.Scheduled);
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void Settle_ScheduledBreakRetry_WithNoSettle_WaitsOneMillisecond()
    {
        // settle 0 can still schedule: before main, for the entry deadline
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay());
        relay.FromDebugger("6-exec-interrupt", () => false);
        clock.Now = MiRelay.EntryWaitMs;

        clock.FireAll();

        Assert.Equal(1, Assert.Single(clock.Scheduled).Ms);
    }

    [Fact]
    public void Settle_ScheduledBreakFailsOnceThenWorks_StopIsSigint()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        var tries = 0;
        relay.FromDebugger("6-exec-interrupt", () => ++tries > 1);
        clock.Now = 100;

        clock.FireAll();
        clock.FireAll();

        Assert.Equal(2, tries);
        Assert.Empty(clock.Scheduled);
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void Settle_ScheduledBreakRetry_IsDroppedByAStop()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        var failing = new Breaks(succeeds: false);
        relay.FromDebugger("6-exec-interrupt", failing.Interrupt);
        clock.Now = 100;
        clock.FireAll();

        relay.FromGdb(BreakpointStop);
        clock.FireAll();

        Assert.Equal(1, failing.Calls);
    }

    [Fact]
    public void Settle_NewInterrupt_ResetsTheTryCount()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        var failing = new Breaks(succeeds: false);
        relay.FromDebugger("6-exec-interrupt", failing.Interrupt);
        clock.Now = 100;
        clock.FireAll();
        clock.FireAll(); // two tries failed
        relay.FromGdb(BreakpointStop);
        clock.FireAll(); // the third is dropped by the stop
        relay.FromGdb(Running);
        relay.FromDebugger("7-exec-interrupt", failing.Interrupt);
        Assert.Equal(2, failing.Calls);

        clock.Now = 200;
        for (var i = 0; i < 5; i++) clock.FireAll();

        Assert.Equal(5, failing.Calls);
    }

    [Fact]
    public void Settle_ScheduledBreakFailedEveryTry_NextInterruptTriesAgain()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        relay.FromDebugger("6-exec-interrupt", () => false);
        clock.Now = 100;
        for (var i = 0; i < 3; i++) clock.FireAll();
        var working = new Breaks();

        Assert.Equal(new InputAction(null, "7^done", true), relay.FromDebugger("7-exec-interrupt", working.Interrupt));
        Assert.Equal(1, working.Calls);
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void Settle_ImmediateBreakFails_StillAnswersErrorWithoutRetrying()
    {
        var clock = new Clock();
        var relay = clock.Relay(100);
        relay.FromGdb(Running);
        clock.Now = 500;

        Assert.Equal(new InputAction(null, "6^error,msg=\"qclr-gdb: the console break to GDB failed\"", false),
                     relay.FromDebugger("6-exec-interrupt", () => false));
        Assert.Empty(clock.Scheduled);
    }

    [Fact]
    public void Settle_DeferredEntryBreak_WaitsForTheSettleTimeAfterTheRunning()
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay(100));
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);
        clock.Now = 2000;
        relay.FromGdb(EntryStop);
        clock.Scheduled.Clear(); // the entry deadline's
        clock.Now = 2010;

        relay.FromGdb(Running);

        Assert.Equal(0, breaks.Calls);
        Assert.Equal(100, Assert.Single(clock.Scheduled).Ms);
        clock.Now = 2110;
        clock.FireAll();
        Assert.Equal(1, breaks.Calls);
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void Settle_DefaultIsZero_BreaksAtOnceAfterRunning()
    {
        var breaks = new Breaks();

        Assert.True(RunningRelay().FromDebugger("6-exec-interrupt", breaks.Interrupt).Interrupt);
        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public async Task Settle_DefaultTimer_SendsTheBreakLater()
    {
        var relay = new MiRelay(settleMs: 50);
        relay.FromGdb(Running);
        // continuations off the timer thread, which holds the relay's lock while it breaks
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.Equal(new InputAction(null, "6^done", false), relay.FromDebugger("6-exec-interrupt", () => sent.TrySetResult()));

        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    // Stops that aren't the break (step 3)

    [Theory]
    [InlineData(BreakpointStop)]
    [InlineData("*stopped,reason=\"end-stepping-range\",thread-id=\"1\"")]
    [InlineData("*stopped,reason=\"function-finished\",thread-id=\"1\"")]
    [InlineData("*stopped,reason=\"signal-received\",signal-name=\"SIGSEGV\",signal-meaning=\"Segmentation fault\"")]
    [InlineData(ExitStop)]
    public void OtherStop_AfterMainWhileABreakWaits_ClearsTheWish(string stop)
    {
        var clock = new Clock();
        var relay = EnteringRelay(clock.Relay(100));
        relay.FromGdb(EntryStop);
        relay.FromGdb(Running);
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);

        Assert.Same(stop, relay.FromGdb(stop));
        clock.Now = 1000;
        clock.FireAll();
        relay.FromGdb(Running);
        clock.Now = 2000;
        clock.FireAll();

        Assert.Equal(0, breaks.Calls);
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void OtherStop_AfterTheBreakWent_IsNotRewrittenAndClearsTheWish()
    {
        var relay = EnteringRelay(new Clock().Relay());
        relay.FromGdb(EntryStop);
        relay.FromGdb(Running);
        var breaks = new Breaks();
        Assert.True(relay.FromDebugger("6-exec-interrupt", breaks.Interrupt).Interrupt);

        Assert.Equal(BreakpointStop, relay.FromGdb(BreakpointStop));
        relay.FromGdb(Running);

        Assert.Equal(1, breaks.Calls);
        Assert.Equal(Signal0Stop, relay.FromGdb(Signal0Stop));
    }

    [Fact]
    public void OtherStop_BeforeMainThatIsntABreakpoint_KeepsTheWish()
    {
        // e.g. a signal in the loader: the program goes on to main, where the break is still wanted
        const string segv = "*stopped,reason=\"signal-received\",signal-name=\"SIGUSR1\",signal-meaning=\"User defined signal 1\"";
        var relay = EnteringRelay(new Clock().Relay());
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);
        relay.FromGdb(segv);
        relay.FromGdb(Running);
        Assert.Equal(0, breaks.Calls);

        relay.FromGdb(EntryStop);
        relay.FromGdb(Running);

        Assert.Equal(1, breaks.Calls);
    }

    [Fact]
    public void Running_RepeatedWhileTheBreakIsOut_DoesNotBreakAgain()
    {
        // GDB may report *running more than once for one resume (per thread)
        var relay = RunningRelay();
        var breaks = new Breaks();
        relay.FromDebugger("6-exec-interrupt", breaks.Interrupt);

        relay.FromGdb("*running,thread-id=\"1\"");
        relay.FromGdb(Running);

        Assert.Equal(1, breaks.Calls);
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }

    // Threads

    [Fact]
    public async Task FromDebuggerAndFromGdb_InParallel_DoNotThrowAndStayConsistent()
    {
        var relay = new MiRelay();

        var debugger = Task.Run(() => Enumerable.Range(0, 20_000)
            .Select(i => relay.FromDebugger(i % 3 == 0 ? $"{i}-exec-interrupt" : $"{i}-stack-list-frames", () => i % 2 == 0))
            .Count(a => a.Interrupt));
        var gdb = Task.Run(() => Enumerable.Range(0, 20_000)
            .Select(i => (i % 4) switch
            {
                0 => relay.FromGdb(Running),
                1 => relay.FromGdb(Signal0Stop),
                2 => relay.FromGdb($"=thread-group-started,id=\"i{i % 7}\",pid=\"{i % 5}\""),
                _ => relay.FromGdb($"=thread-group-exited,id=\"i{i % 7}\""),
            })
            .Count());
        await Task.WhenAll(debugger, gdb);

        Assert.Equal(20_000, await gdb);
        Assert.InRange(await debugger, 0, 20_000);

        // still coherent afterwards
        relay.FromGdb(BreakpointStop);
        relay.FromGdb(Running);
        Assert.Equal(new InputAction(null, "1^done", true), relay.FromDebugger("1-exec-interrupt", () => true));
        Assert.Equal(SigintStop, relay.FromGdb(Signal0Stop));
    }
}
