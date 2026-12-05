"""Checks tools/qnx_procs.py's kill_from on a QNX target over SSH (task 0011 step 4: no tool in tools/ stops a process it
didn't start).

Usage: python -I tools/qnx_procs_test.py --host HOST --known-hosts FILE [--identity KEY]

  --host         the target (logged in as root); --known-hosts pins its host key
  --identity     SSH key (default ~/.ssh/qflat_qnx_vm)

On the target it uses only /tmp/qclr-procstest-<name> folders, removed at the start if a run left them and at the end.
It starts copies of the target's sleep (toybox: a copy keeps the name sleep) from three folders: "mine" (once by
absolute path, once by a relative one from its parent), "other", and "theirs" (owned by uid 100), plus "link", a
symlink to other's folder. Processes are stopped only by the PIDs it started, each after checking its exefile is
still a copy of its own.

Checks, one "[PROCS] check <name>: ok|FAIL ..." line each:
  validates         kill_from refuses a signal outside SIGNALS, no folders, a relative folder, '/', '..', and a folder
                    with a character outside [A-Za-z0-9._/-] (locally, before anything reaches a shell)
  missing-folder    for a folder that doesn't exist it signals nothing and the shell text exits 0
  refuses-symlink   given the symlink to other's folder, it spares other's sleep
  refuses-not-owned given theirs's folder (owned by uid 100, not the caller), it spares theirs's sleep
  kills-absolute    given mine's folder, it stops the sleep started by absolute path...
  kills-relative    ...and the one started by a relative path (exefile holds that resolved physically), exiting 0
  spares-other      ...while other's and theirs's sleeps, in other folders, keep running

Exits 1 unless every check passed.
"""
import argparse, shlex, subprocess, sys, time
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the import below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import qnx_procs  # noqa: E402  (the code under test)

BASE = "/tmp/qclr-procstest"
MINE, OTHER, THEIRS, LINK = (f"{BASE}-{n}" for n in ("mine", "other", "theirs", "link"))
MISSING = f"{BASE}-missing"
EXPECTED = 7


class Remote:
    def __init__(self, a):
        self.base = ["ssh", "-i", str(a.identity), "-o", "IdentitiesOnly=yes", "-o",
                     f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o", "StrictHostKeyChecking=yes", "-o",
                     "BatchMode=yes", "-o", "ConnectTimeout=10", "root" + "@" + a.host]

    def run(self, cmd, timeout=120):
        r = subprocess.run(self.base + [cmd], capture_output=True, text=True, encoding="utf-8", errors="replace",
                           timeout=timeout, stdin=subprocess.DEVNULL)
        return r.returncode, r.stdout, r.stderr

    def alive(self, pid):
        return self.run(f"kill -0 {pid} 2>/dev/null && echo yes")[1].strip() == "yes"


def cleanup(remote, pids):
    """Stops the sleeps this run started, each only if its exefile is still one of the test's copies, then removes the
    test's folders."""
    for pid in pids:
        remote.run(f"case \"$(tr -d '\\000' < /proc/{pid}/exefile 2>/dev/null)\" in */qclr-procstest-*/bin/sleep) "
                   f"kill -KILL {pid};; esac")
    remote.run(f"rm -rf {MINE} {OTHER} {THEIRS} {LINK} {MISSING}; sync")


def check_validates():
    bad = [(("STOP", MINE), "a signal outside SIGNALS"), (("TERM",), "no folders"), (("TERM", "tmp/x"), "relative"),
           (("TERM", "/"), "'/'"), (("TERM", "/tmp/../proc"), "'..'"), (("TERM", "/tmp/a b"), "a space"),
           (("TERM", "/tmp/x;reboot"), "';'")]
    problems = []
    for args, what in bad:
        try:
            qnx_procs.kill_from(*args)
            problems.append(f"accepted {what}: {args}")
        except ValueError:
            pass
    try:
        qnx_procs.kill_from("KILL", MINE, OTHER)
    except ValueError as e:
        problems.append(f"refused two valid folders: {e}")
    return problems


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", type=Path, required=True)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    a = ap.parse_args()
    a.known_hosts, a.identity = a.known_hosts.resolve(), a.identity.expanduser().resolve()
    for f in (a.known_hosts, a.identity):
        if not f.is_file():
            sys.exit(f"qnx_procs_test: missing {f}")
    remote = Remote(a)
    results = []

    def check(name, problems):
        results.append(not problems)
        print(f"[PROCS] check {name}: " + ("ok" if not problems else "FAIL " + "; ".join(problems)), flush=True)

    check("validates", check_validates())
    cleanup(remote, [])  # what an earlier run left (its sleeps are matched by folder name only in that case: none)
    pids = []
    try:
        rc, out, err = remote.run(f"""set -e
mkdir -m 700 -p {MINE}/bin {OTHER}/bin {THEIRS}/bin
for d in {MINE} {OTHER} {THEIRS}; do cp "$(command -v sleep)" $d/bin/sleep; done
chown 100 {THEIRS}/bin
ln -s {OTHER}/bin {LINK}
{MINE}/bin/sleep 300 </dev/null >/dev/null 2>&1 &
echo "absolute $!"
(cd {MINE} && exec bin/sleep 301) </dev/null >/dev/null 2>&1 &
echo "relative $!"
{OTHER}/bin/sleep 302 </dev/null >/dev/null 2>&1 &
echo "other $!"
{THEIRS}/bin/sleep 303 </dev/null >/dev/null 2>&1 &
echo "theirs $!"
""")
        started = dict(l.split() for l in out.splitlines() if len(l.split()) == 2 and l.split()[1].isdigit())
        pids = list(started.values())
        if rc or set(started) != {"absolute", "relative", "other", "theirs"}:
            sys.exit(f"qnx_procs_test: setting up failed (exit {rc}): {(out + err).strip()}")
        time.sleep(1)
        if not all(remote.alive(p) for p in pids):
            sys.exit(f"qnx_procs_test: the sleeps didn't all start: {started}")

        def kill(*folders):
            return remote.run(qnx_procs.kill_from("TERM", *folders) + "; echo kill-exit=$?")

        def after(signal_result, expect):
            """Problems unless the shell text ended 0 and, a second later, exactly the expected sleeps live."""
            rc, out, err = signal_result
            time.sleep(1)
            problems = [] if rc == 0 and "kill-exit=0" in out else [f"exit {rc}, {(out + err).strip()!r}"]
            return problems + [f"{n} (pid {p}) is {'alive' if remote.alive(p) else 'gone'}, expected "
                               f"{'alive' if expect[n] else 'gone'}" for n, p in started.items()
                               if remote.alive(p) != expect[n]]
        everyone = dict.fromkeys(started, True)
        check("missing-folder", after(kill(MISSING), everyone))
        check("refuses-symlink", after(kill(LINK), everyone))
        check("refuses-not-owned", after(kill(f"{THEIRS}/bin"), everyone))
        result = after(kill(f"{MINE}/bin"), {**everyone, "absolute": False, "relative": False})
        check("kills-absolute", [p for p in result if not p.startswith(("relative", "other", "theirs"))])
        check("kills-relative", [p for p in result if p.startswith("relative")])
        check("spares-other", [p for p in result if p.startswith(("other", "theirs"))])
    finally:
        cleanup(remote, pids)
    left = remote.run(f"ls -d {BASE}-* 2>/dev/null")[1].strip()
    if left:
        print(f"warning: left on the target: {left}")
    passed = sum(results)
    print(f"[PROCS] summary pass={passed} fail={len(results) - passed} expected={EXPECTED}")
    sys.exit(0 if passed == len(results) == EXPECTED else 1)


if __name__ == "__main__":
    main()
