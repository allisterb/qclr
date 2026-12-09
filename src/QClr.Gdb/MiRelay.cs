namespace QClr.Gdb;

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

/// <summary>What the relay does with a line MIEngine sent: pass it to GDB, or answer it and interrupt GDB instead.</summary>
public sealed record InputAction(string? ToGdb, string? Answer, bool Interrupt);

/// <summary>
/// The relay's decisions, without processes: line in, action or line out (task 0019). The QNX GDB target runs
/// synchronously, so GDB reads no command while the program runs, and MIEngine's <c>-exec-interrupt</c> would wait for
/// the program to stop by itself; the relay answers it and interrupts GDB with a console Ctrl+Break instead, then reports
/// the resulting stop (signal "0") as SIGINT, which MIEngine treats as a break. It also drops the second of the
/// identical <c>=thread-group-started</c> records QNX's GDB sends, on which MIEngine's table add throws. Thread-safe:
/// input and output arrive on different threads.
/// <para>
/// A race remains: the relay learns the program stopped only from GDB's <c>*stopped</c>, so a break sent just after a
/// breakpoint stop reaches an idle GDB. That's harmless when GDB is idle (it prints <c>&amp;"Quit"</c>), but if it lands
/// during MIEngine's first command after the stop, that command may fail with "Quit". Unmeasured.
/// </para>
/// </summary>
public sealed partial class MiRelay
{
    #region Methods
    /// <summary>
    /// What to do with one line from MIEngine. An interrupt while running calls <paramref name="interrupt"/> (the
    /// console break) under the relay's lock, once per stop: a second request while one is pending is only answered.
    /// If the break fails, the request is answered with an error, so MIEngine reports it rather than waiting forever
    /// (it doesn't retry for a local GDB).
    /// </summary>
    public InputAction FromDebugger(string line, Func<bool> interrupt)
    {
        lock (gate)
        {
            if (running && InterruptCommand().Match(line) is { Success: true } m)
            {
                var token = m.Groups["token"].Value;
                if (interruptPending)
                {
                    return new(null, token + "^done", false);
                }

                if (!interrupt())
                {
                    return new(null, token + "^error,msg=\"qclr-gdb: the console break to GDB failed\"", false);
                }

                interruptPending = true;
                return new(null, token + "^done", true);
            }

            return new(line, null, false);
        }
    }

    /// <summary>One line from GDB as MIEngine gets it, or null to drop it.</summary>
    public string? FromGdb(string line)
    {
        lock (gate)
        {
            if (line.StartsWith("*running", StringComparison.Ordinal))
            {
                running = true;
            }
            else if (line.StartsWith("*stopped", StringComparison.Ordinal))
            {
                running = false;
                if (interruptPending)
                {
                    interruptPending = false;
                    return Signal0().Replace(line, "signal-name=\"SIGINT\",signal-meaning=\"Interrupt\"", 1);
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

    // [token]-exec-interrupt [options]
    [GeneratedRegex(@"^(?<token>\d*)-exec-interrupt(\s.*)?$")]
    private static partial Regex InterruptCommand();

    // The QNX target's stop after a console interrupt
    [GeneratedRegex(@"signal-name=""0"",signal-meaning=""Signal 0""")]
    private static partial Regex Signal0();

    [GeneratedRegex(@"^=thread-group-started,id=""(?<id>[^""]*)"",pid=""(?<pid>[^""]*)""")]
    private static partial Regex ThreadGroupStarted();

    [GeneratedRegex(@"^=thread-group-exited,id=""(?<id>[^""]*)""")]
    private static partial Regex ThreadGroupExited();
    #endregion

    #region Fields
    private readonly object gate = new();

    // thread group id + "/" + pid, for each group started and not yet exited
    private readonly HashSet<string> startedGroups = new(StringComparer.Ordinal);

    private bool running;

    private bool interruptPending;
    #endregion
}
