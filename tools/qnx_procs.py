"""Stopping only a tool's own processes on a QNX target (task 0011 step 4).

The tools used to stop their programs by name (slay -f nanoFramework.nanoCLR.test, slay -f mono-sgen), which also
killed every other program with that name: a qclr-run program, a QClrDeploy'ed app (the PiCar-X program), or another
tool's run. kill_from() instead stops the processes whose executable lives in one of the tool's own remote folders,
read from /proc/<pid>/exefile. That covers what a recorded $! can't: a runner started under `timeout`, where $! names
the timeout process, and runners restarted by the tool.

exefile holds the path as the program was started (measured on QNX 8, 2026-12-04): an absolute path stays as given (so
/tmp/... through the /tmp -> /data/var/tmp symlink), a relative one is resolved physically. Both sides are therefore
compared as physical folders (cd -P).

Usage, in a shell command sent over ssh:  f"{qnx_procs.kill_from('KILL', REMOTE)}; rm -rf {REMOTE}"
"""
import re, shlex

SIGNALS = ("TERM", "KILL", "INT", "HUP")
FOLDER = re.compile(r"/[A-Za-z0-9._/-]+")

# Defines qclr_kill_from SIGNAL FOLDER...; its variables are all qclr_-prefixed and unset on return. It never signals
# its own shell ($$), and skips processes it can't read (gone, or not ours to read). A folder that is a symlink, or
# isn't owned by the caller, is skipped: anyone can create a missing /tmp/<name> as a link to /proc/boot, and root
# would then kill sshd and the drivers (a symlink higher up, /tmp -> /data/var/tmp, is still followed).
FUNCTION = r"""qclr_kill_from() {
    qclr_sig=$1; shift
    qclr_dirs=
    for qclr_d in "$@"; do
        [ -d "$qclr_d" ] && [ ! -L "$qclr_d" ] && [ -O "$qclr_d" ] || continue
        qclr_p=$(cd -P "$qclr_d" 2>/dev/null && pwd -P) && qclr_dirs="$qclr_dirs $qclr_p"
    done
    [ -n "$qclr_dirs" ] || { unset qclr_sig qclr_dirs qclr_d qclr_p; return 0; }
    for qclr_f in /proc/[0-9]*/exefile; do
        qclr_pid=${qclr_f#/proc/}; qclr_pid=${qclr_pid%/exefile}
        [ "$qclr_pid" = "$$" ] && continue
        qclr_e=$(tr -d '\000' < "$qclr_f" 2>/dev/null) || continue
        case "$qclr_e" in /*/*) ;; *) continue;; esac
        qclr_x=$(cd -P "${qclr_e%/*}" 2>/dev/null && pwd -P) || continue
        for qclr_d in $qclr_dirs; do
            [ "$qclr_x" = "$qclr_d" ] && kill -"$qclr_sig" "$qclr_pid" 2>/dev/null
        done
    done
    unset qclr_sig qclr_dirs qclr_d qclr_p qclr_f qclr_pid qclr_e qclr_x
    return 0
}"""


def kill_from(signal, *folders):
    """Shell text that sends <signal> to every process whose executable is in one of <folders> (absolute paths of
    [A-Za-z0-9._/-], the tool's own remote folders). Always exits 0, so `; next` and `&& next` both continue."""
    if signal not in SIGNALS:
        raise ValueError(f"signal {signal!r}: one of {SIGNALS}")
    if not folders or any(not FOLDER.fullmatch(f) or ".." in f or f == "/" for f in folders):
        raise ValueError(f"folders {folders!r}: absolute paths of [A-Za-z0-9._/-], not /")
    return f"{FUNCTION}\nqclr_kill_from {signal} {' '.join(map(shlex.quote, folders))}"
