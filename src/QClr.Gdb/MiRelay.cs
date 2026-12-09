namespace QClr.Gdb;

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

/// <summary>What the relay does with a line MIEngine sent: pass it to GDB, or answer it and interrupt GDB instead.</summary>
public sealed record InputAction(string? ToGdb, string? Answer, bool Interrupt);

/// <summary>
/// The relay's decisions, without processes: line in, action or line out (task 0019). The QNX GDB target runs
/// synchronously, so GDB reads no command while the program runs, and MIEngine's <c>-exec-interrupt</c> would wait for
/// the program to stop by itself; the relay answers it and interrupts GDB with a console Ctrl+Break instead, then reports
/// the resulting stop (signal "0") as SIGINT, which MIEngine treats as a break. It also drops the second of the
/// identical <c>=thread-group-started</c> records QNX's GDB sends, on which MIEngine's table add throws. Thread-safe:
/// input, output and the delayed breaks arrive on different threads.
/// <para>
/// When a break is sent (measured on QEMU, step 3):
/// <list type="bullet">
/// <item>not before the program reaches <c>main</c>, when the options set its entry breakpoint (<c>-break-insert -t
/// main</c>): a break in the dynamic loader (<c>_dl_debug_state</c>) leaves GDB unable to resume ("Remote exhausted 2
/// retries", pdebug's psinfo or PROC_STOP error). A break asked for earlier waits, and is sent once the program runs on
/// from <c>main</c>;</item>
/// <item>not within <paramref name="settleMs"/> of GDB's <c>*running</c>: GDB ignores a break while it is still resuming
/// (lost at 0 ms, taken from 50 ms), so a break asked for sooner is sent then.</item>
/// </list>
/// A stop that comes first (a breakpoint, an exit) satisfies a waiting break.
/// </para>
/// </summary>
/// <param name="settleMs">How long after <c>*running</c> a break waits (qclr-gdb: 100 ms).</param>
/// <param name="now">Milliseconds on a monotonic clock (default <see cref="Environment.TickCount64"/>).</param>
/// <param name="after">Runs an action after some milliseconds (default <see cref="Task.Delay(int)"/>).</param>
public sealed partial class MiRelay(int settleMs = 0, Func<long>? now = null, Action<int, Action>? after = null)
{
    #region Methods
    /// <summary>
    /// What to do with one line from MIEngine. An interrupt while running is answered <c>^done</c> and sends one console
    /// break (<paramref name="interrupt"/>) per stop, now or when allowed (see the class). If a break sent at once fails,
    /// the request is answered with an error instead, so MIEngine reports it rather than waiting forever (it doesn't
    /// retry for a local GDB).
    /// </summary>
    public InputAction FromDebugger(string line, Func<bool> interrupt)
    {
        lock (gate)
        {
            this.interrupt = interrupt;
            // armed by its ^done: an entry breakpoint GDB refused would hold breaks until the exit
            if (EntryBreakpoint().Match(line) is { Success: true } entry)
            {
                entryToken = entry.Groups["token"].Value;
            }

            if (running && InterruptCommand().Match(line) is { Success: true } m)
            {
                var token = m.Groups["token"].Value;
                if (interruptWanted)
                {
                    return new(null, token + "^done", false);
                }

                (interruptWanted, failedBreaks) = (true, 0);
                return SendBreak() switch
                {
                    false => new(null, token + "^error,msg=\"qclr-gdb: the console break to GDB failed\"", false),
                    true => new(null, token + "^done", true),
                    null => new(null, token + "^done", false)
                };
            }

            return new(line, null, false);
        }
    }

    /// <summary>One line from GDB as MIEngine gets it, or null to drop it.</summary>
    public string? FromGdb(string line)
    {
        lock (gate)
        {
            if (entryToken is { Length: > 0 } token && line.StartsWith(token + "^", StringComparison.Ordinal))
            {
                beforeEntry = line.StartsWith(token + "^done", StringComparison.Ordinal);
                entryToken = null;
            }
            else if (line.StartsWith("*running", StringComparison.Ordinal))
            {
                running = true;
                runningSince = Now();
                if (beforeEntry && entryDeadline is null)
                {
                    entryDeadline = runningSince + EntryWaitMs;
                }
                // a waiting break (asked for before main, or just after the last resume) goes when allowed; MIEngine has
                // its ^done, so a failure is retried. A break already out stays out (*stopped clears it), so another
                // *running for the same resume sends none.
                SendBreak(scheduled: true);
            }
            else if (line.StartsWith("*stopped", StringComparison.Ordinal))
            {
                running = false;
                var entering = beforeEntry && line.Contains("reason=\"breakpoint-hit\"", StringComparison.Ordinal);
                if (breakSent)
                {
                    (breakSent, interruptWanted) = (false, false);
                    // a breakpoint stop that beat the break may be main's entry
                    if (entering)
                    {
                        beforeEntry = false;
                    }
                    return Signal0().Replace(line, "signal-name=\"SIGINT\",signal-meaning=\"Interrupt\"", 1);
                }

                // a stop before the break went satisfies it, except main's entry stop, which MIEngine resumes itself
                if (entering)
                {
                    beforeEntry = false;
                }
                else if (line.Contains("reason=\"exited", StringComparison.Ordinal))
                {
                    (interruptWanted, beforeEntry, entryDeadline) = (false, false, null);
                }
                else if (!beforeEntry)
                {
                    interruptWanted = false;
                }
            }
            else if (ThreadGroupStarted().Match(line) is { Success: true } started)
            {
                if (!startedGroups.Add(started.Groups["id"].Value + "/" + started.Groups["pid"].Value))
                {
                    return null;
                }
            }
            else if (ThreadGroupExited().Match(line) is { Success: true } exited)
            {
                startedGroups.RemoveWhere(g => g.StartsWith(exited.Groups["id"].Value + "/", StringComparison.Ordinal));
            }

            return line;
        }
    }

    // Under the lock: sends the wanted break if it may go now (true, or false if it failed), else schedules another try
    // (null): after the settle time, or before main until main's stop or EntryWaitMs after the first *running (a program
    // stuck before main still breaks). With nothing wanted, null.
    private bool? SendBreak(bool scheduled = false)
    {
        if (!running || !interruptWanted || breakSent || interrupt is null)
        {
            return null;
        }

        var time = Now();
        var wait = Math.Max(settleMs - (time - runningSince), beforeEntry ? (entryDeadline ?? time) - time : 0);
        if (wait > 0)
        {
            Later((int)wait, () =>
            {
                lock (gate) SendBreak(scheduled: true);
            });
            return null;
        }

        breakSent = interrupt();
        if (breakSent || !scheduled)
        {
            interruptWanted = breakSent;
            return breakSent;
        }

        // a delayed break that failed: MIEngine has its ^done and won't ask again, so try again a few times
        if (++failedBreaks < BreakTries)
        {
            Later(Math.Max(settleMs, 1), () =>
            {
                lock (gate) SendBreak(scheduled: true);
            });
        }
        else
        {
            interruptWanted = false;
        }
        return false;
    }

    private long Now() => (now ?? (() => Environment.TickCount64))();

    private void Later(int ms, Action action)
    {
        if (after is not null)
        {
            after(ms, action);
        }
        else
        {
            _ = Task.Delay(ms).ContinueWith(_ => action(), TaskScheduler.Default);
        }
    }

    // [token]-exec-interrupt [options]
    [GeneratedRegex(@"^(?<token>\d*)-exec-interrupt(\s.*)?$")]
    private static partial Regex InterruptCommand();

    // the options' entry breakpoint (qclr-run's GdbLaunchOptions)
    [GeneratedRegex(@"^(?<token>\d*)-break-insert -t main\s*$")]
    private static partial Regex EntryBreakpoint();

    // The QNX target's stop after a console interrupt
    [GeneratedRegex(@"signal-name=""0"",signal-meaning=""Signal 0""")]
    private static partial Regex Signal0();

    [GeneratedRegex(@"^=thread-group-started,id=""(?<id>[^""]*)"",pid=""(?<pid>[^""]*)""")]
    private static partial Regex ThreadGroupStarted();

    [GeneratedRegex(@"^=thread-group-exited,id=""(?<id>[^""]*)""")]
    private static partial Regex ThreadGroupExited();
    #endregion

    #region Fields
    /// <summary>How long after the first <c>*running</c> a break waits for main's entry stop before going anyway.</summary>
    public const int EntryWaitMs = 5000;

    // console breaks tried for one delayed request
    private const int BreakTries = 3;

    private readonly object gate = new();

    // thread group id + "/" + pid, for each group started and not yet exited
    private readonly HashSet<string> startedGroups = new(StringComparer.Ordinal);

    private Func<bool>? interrupt;

    private bool running;

    // MIEngine asked for a break that hasn't stopped the program yet
    private bool interruptWanted;

    // the console break went, and its stop hasn't come
    private bool breakSent;

    // the options set main's entry breakpoint, and it hasn't been hit
    private bool beforeEntry;

    private long runningSince;

    // the entry breakpoint command's token, until GDB answers it
    private string? entryToken;

    // when a break waiting for main goes anyway
    private long? entryDeadline;

    private int failedBreaks;
    #endregion
}
