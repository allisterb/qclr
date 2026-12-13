namespace QClr.Run;

using System;
using System.Diagnostics;
using System.Threading;
using Renci.SshNet.Common;

/// <summary>
/// The lock on a target root (task 0011, "The target lock"). <c>&lt;root&gt;/.lock/</c> records the PID of the sshd process
/// serving the holder's connection, that process's executable, and the time. A folder prepared with those is renamed
/// to <c>.lock</c> over SFTP, which fails while <c>.lock</c> exists. The lock is stale when that PID is gone or now runs
/// another executable, or after 15 minutes (a user without /proc access records no executable: see
/// <see cref="TargetSession.CanReadProcesses"/>). Releasing and taking over rename <c>.lock</c> away before deleting it, so
/// <c>.lock</c> is never seen half-deleted.
/// </summary>
public sealed class TargetLock : IDisposable
{
    #region Constructors
    private TargetLock(TargetSession session, string lockPath, string holder)
    {
        this.session = session;
        this.lockPath = lockPath;
        this.holder = holder;
    }
    #endregion

    #region Methods
    /// <summary>Takes the lock on <paramref name="physicalRoot"/>, waiting up to <paramref name="wait"/> for a live holder.</summary>
    public static TargetLock Acquire(TargetSession session, string physicalRoot, Action<string> log, TimeSpan? wait = null,
                                     CancellationToken cancel = default)
    {
        var lockPath = RemoteShell.Join(physicalRoot, ".lock");
        var holder = session.SessionPid;
        var clock = Stopwatch.StartNew();
        var waited = false;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var fresh = RemoteShell.Join(physicalRoot, $".lock-new.{Guid.NewGuid():N}");
            var f = RemoteShell.Quote(fresh);
            var made = session.Run($"mkdir -m 700 {f}");
            if (made.Status != 0) throw new ToolException($"cannot prepare the lock on {session.Target.Name}: {(made.Error + made.Output).Trim()}");
            // the holder may sweep a folder still being prepared; that only costs this attempt
            // a user without /proc access records no executable: then liveness alone decides (Staleness)
            var exe = session.CanReadProcesses ? $"cat /proc/$PPID/exefile > {f}/exe" : $": > {f}/exe";
            if (session.Run($"echo $PPID > {f}/holder && date +%s > {f}/time && {exe}") is { Status: not 0 } prepared)
            {
                log($"preparing the lock on {session.Target.Name} failed (exit {prepared.Status?.ToString() ?? "-"}): {(prepared.Error + prepared.Output).Trim()}");
                session.Run($"rm -rf {f}");
                if (clock.Elapsed > (wait ?? defaultWait)) throw new ToolException($"cannot prepare the lock on {session.Target.Name}");
                cancel.WaitHandle.WaitOne(200);
                continue;
            }
            try
            {
                session.Sftp.RenameFile(fresh, lockPath);
                var taken = new TargetLock(session, lockPath, holder);
                Sweep(session, physicalRoot);
                return taken;
            }
            catch (SshException) { session.Run($"rm -rf {f}"); }

            var state = State(session, lockPath);
            if (!state.Exists) continue;  // released since the rename failed: try again
            if (state.Stale is { } why && clock.Elapsed < (wait ?? defaultWait))
            {
                log($"warning: taking over a stale lock on {session.Target.Name} ({why})");
                Remove(session, lockPath, state.Holder);
                continue;
            }
            if (!waited && state.Stale is null) log($"waiting for the lock on {session.Target.Name}, held by sshd {state.Holder} for {state.Age}s");
            waited = true;
            if (clock.Elapsed > (wait ?? defaultWait))
                throw new ToolException($"{session.Target.Name} is locked by another run (sshd {Show(state.Holder)}, {state.Age}s); 'qclr-run unlock {session.Target.Name}' removes the lock if that run is gone");
            cancel.WaitHandle.WaitOne(1000);
        }
    }

    /// <summary>Removes the lock whatever holds it (<c>qclr-run unlock</c>); returns a description of what was removed.</summary>
    public static string? Break(TargetSession session, string physicalRoot)
    {
        var lockPath = RemoteShell.Join(physicalRoot, ".lock");
        if (!session.Sftp.Exists(lockPath)) return null;
        var state = State(session, lockPath);
        MoveAndDelete(session, lockPath);
        return $"held by sshd {Show(state.Holder)} for {state.Age}s{(state.Stale is { } why ? $", stale: {why}" : ", still live")}";
    }

    /// <summary>Releases the lock if this run still holds it.</summary>
    public void Dispose()
    {
        if (released) return;
        released = true;
        try
        {
            if (session.Run($"cat {RemoteShell.Quote(lockPath)}/holder 2>/dev/null").Output.Trim() == holder) MoveAndDelete(session, lockPath);
        }
        catch (Exception e) when (e is SshException or ObjectDisposedException or InvalidOperationException) { }
    }

    // Whether .lock exists, its holder ("" if none), age in seconds, and why it is stale (null if live)
    private static (bool Exists, string Holder, long Age, string? Stale) State(TargetSession session, string lockPath)
    {
        var l = RemoteShell.Quote(lockPath);
        // one line per value: $(...) drops the files' trailing newlines, tr drops exefile's trailing NUL
        var r = session.Run($"""
            [ -e {l} ] || [ -L {l} ] || exit 7
            h=$(cat {l}/holder 2>/dev/null); t=$(cat {l}/time 2>/dev/null); e=$(tr -d '\000' < {l}/exe 2>/dev/null); c=; a=0
            case "$h" in ''|*[!0-9]*) ;; *) kill -0 "$h" 2>/dev/null && a=1; c=$(tr -d '\000' < /proc/$h/exefile 2>/dev/null);; esac
            printf '%s\n' "$h" "$t" "$(date +%s)" "$e" "$c" "$a"
            """);
        if (r.Status == 7) return (false, "", 0, null);
        var lines = r.Output.Split('\n');
        string At(int i) => lines.Length > i ? lines[i].Trim() : "";
        var holder = At(0);
        var age = long.TryParse(At(2), out var now) && long.TryParse(At(1), out var taken) && taken > 0 ? now - taken : -1;
        return (true, holder, Math.Max(age, 0), Staleness(holder, age, At(3), At(4), At(5) == "1"));
    }

    /// <summary>
    /// Why a lock is stale, or null if it is live: <paramref name="holder"/> (its sshd PID, "" if none), its age in
    /// seconds (-1 if unknown), the executable recorded and the one /proc shows now ("" if unreadable), and whether the
    /// PID can be signalled. The holder is gone when it can't be signalled and /proc doesn't show it; a user without
    /// /proc access sees neither executable, so a live holder is kept until the age limit.
    /// </summary>
    public static string? Staleness(string holder, long age, string recorded, string current, bool alive) =>
        holder.Length == 0 ? (age is < 0 or > 10 ? "it names no holder" : null)
        : !alive && current.Length == 0 ? $"its holder, sshd {holder}, is gone"
        : recorded.Length > 0 && current.Length > 0 && current != recorded ? $"PID {holder} now runs {current}, not {recorded}"
        : age > staleAfter.TotalSeconds ? $"it is {age}s old, over {staleAfter.TotalMinutes} minutes"
        : null;

    // Moves the stale lock aside and deletes it if it still names the holder State saw; otherwise another run took
    // it over in between, and it is moved back.
    private static void Remove(TargetSession session, string lockPath, string staleHolder)
    {
        var aside = $"{lockPath}-stale.{Guid.NewGuid():N}";
        try { session.Sftp.RenameFile(lockPath, aside); }
        catch (SshException) { return; }
        var a = RemoteShell.Quote(aside);
        if (session.Run($"cat {a}/holder 2>/dev/null").Output.Trim() == staleHolder) session.Run($"rm -rf {a}");
        else
        {
            try { session.Sftp.RenameFile(aside, lockPath); }
            catch (SshException) { session.Run($"rm -rf {a}"); }
        }
    }

    private static void MoveAndDelete(TargetSession session, string lockPath)
    {
        var gone = $"{lockPath}-gone.{Guid.NewGuid():N}";
        session.Sftp.RenameFile(lockPath, gone);
        session.Run($"rm -rf {RemoteShell.Quote(gone)}");
    }

    // Folders a killed run left: a prepared lock that was never renamed, or a lock moved aside and not deleted. Only
    // those over 60 s old go, so a lock another run is preparing right now stays.
    private static void Sweep(TargetSession session, string physicalRoot)
    {
        var q = RemoteShell.Quote(physicalRoot);
        session.Run($$"""
            now=$(date +%s)
            for d in {{q}}/.lock-new.* {{q}}/.lock-stale.* {{q}}/.lock-gone.*; do
                [ -d "$d" ] || continue
                t=$(cat "$d/time" 2>/dev/null)
                case "$t" in ''|*[!0-9]*) continue;; esac
                [ $((now - t)) -gt 60 ] && rm -rf "$d"
            done
            true
            """);
    }

    private static string Show(string holder) => holder.Length > 0 ? holder : "?";
    #endregion

    #region Fields
    private static readonly TimeSpan staleAfter = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan defaultWait = TimeSpan.FromSeconds(60);

    private readonly TargetSession session;

    private readonly string lockPath;

    private readonly string holder;

    private bool released;
    #endregion
}
