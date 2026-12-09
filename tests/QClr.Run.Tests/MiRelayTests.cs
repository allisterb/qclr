namespace QClr.Run.Tests;

using System;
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
