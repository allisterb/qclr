"""On-target test matrix for QCLR's Tier 0 runtime (task 0017, step 1).

Usage: python -I tools/qclr_tier0_test.py [--arch x86_64|aarch64 ...] [--work DIR] [--sdp DIR] [--identity KEY]
                                          [--host-x86_64 HOST --known-hosts-x86_64 FILE]
                                          [--host-aarch64 HOST --known-hosts-aarch64 FILE] [--build-only]

Builds each program in tests/tier0 once per architecture with tools/qclr_native_build.py (Roslyn against QClr.Rt,
ILCompiler, qcc), copies the executables to /tmp/qclr-tier0 on that architecture's target over SSH (keys pinned by
the known_hosts file) and runs every case, one at a time. A run case passes when the process exits with the expected
code; a fail-fast case must also print "qclr: fail-fast <reason>:" on stderr, and a success case must print every
expected "[T0] check name=..." line with pass=1. A link case passes when the link fails naming the symbol. --arch
(repeatable) limits the architectures, default both. An architecture without a host is built only: its run cases are
reported SKIP and fail the run unless --build-only is given. Prints one line per case and a summary; exit 0 only if
every case passed. /tmp/qclr-tier0 is removed on each target at the start and the end; a core file a case's program
leaves in /var/dumper (a signal rather than a fail-fast) is removed if that run made or changed it. --work (default
%TEMP%\\qclr-tier0-test) must be outside the repository; each build's output and ilc.log are kept there.

Example (the QEMU guest and the Pi 4):
  python -I tools/qclr_tier0_test.py --host-x86_64 192.168.8.202 --known-hosts-x86_64 D:/qflat-dap/step1/known_hosts
      --host-aarch64 192.168.8.127 --known-hosts-aarch64 C:/Users/<you>/AppData/Local/Temp/qclr-ne0/known_hosts
"""
import argparse, re, shlex, subprocess, sys, tempfile, time
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
TESTS = REPO / "tests" / "tier0"
BUILD = REPO / "tools" / "qclr_native_build.py"
REMOTE = "/tmp/qclr-tier0"
ARCHES = ("x86_64", "aarch64")

HELLO_CHECKS = ("span", "preinit_array", "string_literal", "eager_cctor", "struct")
CHECKS_CHECKS = ("generic_sum_int", "generic_sum_long", "generic_sizeof", "generic_struct", "constrained_call",
                 "inline_array", "ref_struct", "function_pointer", "unmanaged_callers_only", "pinvoke_return",
                 "pinvoke_int", "generic_box_elided", "eager_cctor_reference")

# (case name, program, arguments, expectation). Expectations: ("exit", code, checks) for a success run, ("fail", reason)
# for a fail-fast (QClr.Rt.Runtime.Reason* or a program's own code), ("link", symbol) for a link-time rejection.
CASES = [
    ("hello", "Hello", [], ("exit", 42, HELLO_CHECKS)),
    ("hello-bounds", "Hello", ["bounds"], ("fail", 64)),
    ("hello-fail", "Hello", ["fail"], ("fail", 7)),
    ("alloc-link", "Alloc", [], ("link", "RhpNewFast")),
    ("box-link", "Box", [], ("link", "RhpNewFast")),
    ("checks", "Checks", [], ("exit", 42, CHECKS_CHECKS)),
    ("checks-overflow", "Checks", ["overflow"], ("fail", 66)),
    ("checks-narrow", "Checks", ["narrow"], ("fail", 66)),
    ("checks-convert", "Checks", ["convert"], ("fail", 66)),
    ("checks-divide", "Checks", ["divide"], ("fail", 67)),
    ("checks-array", "Checks", ["array"], ("fail", 64)),
    ("checks-nullstring", "Checks", ["nullstring"], ("fail", 65)),
    ("spaninit", "SpanInit", [], ("exit", 42, ("stackalloc_int_init", "stackalloc_long_init", "stackalloc_byte_init"))),
    ("spandata", "SpanData", [], ("exit", 42, ("readonly_span_byte_data", "readonly_span_int_data"))),
]

SIGNALS = {1: "SIGHUP", 4: "SIGILL", 5: "SIGTRAP", 6: "SIGABRT", 7: "SIGEMT", 8: "SIGFPE", 9: "SIGKILL", 10: "SIGBUS",
           11: "SIGSEGV", 15: "SIGTERM"}


def describe(code):
    return f"{code} ({SIGNALS.get(code - 128, f'signal {code - 128}')})" if code > 128 else str(code)


class Target:
    def __init__(self, host, known_hosts, identity):
        self.dest = "root" + "@" + host
        self.opts = ["-i", str(identity), "-o", f"UserKnownHostsFile={Path(known_hosts).as_posix()}",
                     "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]

    def ssh(self, command, timeout=120):
        return subprocess.run(["ssh", *self.opts, self.dest, command], capture_output=True, text=True,
                              encoding="utf-8", errors="replace", timeout=timeout)

    def clean(self):
        return self.ssh(f"rm -rf {REMOTE}").returncode == 0

    def upload(self, files):
        if self.ssh(f"mkdir -p {REMOTE}").returncode:
            return False
        for f in files:
            if subprocess.run(["scp", "-q", *self.opts, f.name, f"{self.dest}:{REMOTE}/"], cwd=f.parent,
                              timeout=300).returncode:
                return False
        names = " ".join(shlex.quote(f.name) for f in files)
        return self.ssh(f"cd {REMOTE} && chmod +x {names}").returncode == 0


def build(program, arch, work, sdp, link_symbol):
    """Builds program for arch; returns (ok, executable or None, detail)."""
    args = [sys.executable, "-I", BUILD, "--program", TESTS / program, "--arch", arch, "--work", work, "--sdp", sdp]
    if link_symbol:
        args += ["--expect-link-error", link_symbol]
    r = subprocess.run([str(a) for a in args], capture_output=True, text=True, encoding="utf-8", errors="replace")
    text = (r.stdout + r.stderr).strip()
    log = work / f"build-{program}-{arch}.log"
    log.write_text(text + "\n", encoding="utf-8")
    if r.returncode:
        reason = next((l.strip() for l in text.splitlines() if "Expected type" in l or "error CS" in l
                       or "undefined reference" in l), text.splitlines()[-1] if text else "no output")
        return False, None, f"build failed: {reason[:220]} (log {log})"
    if link_symbol:
        line = next((l.strip() for l in text.splitlines()[1:] if link_symbol in l), "")
        return True, None, f"link failed naming {link_symbol}: {line[:160]}"
    return True, work / f"{program}-{arch}" / program, "built"


def judge(expect, output):
    """Checks a run's output (stdout and stderr, then '[exit N]'); returns (ok, detail)."""
    code = re.search(r"\[exit (\d+)\]\s*$", output)
    if not code:
        return False, "no exit code"
    code = int(code[1])
    if expect[0] == "exit":
        want, names = expect[1], expect[2]
        checks = dict(re.findall(r"^\[T0\] check name=(\S+) pass=(\d)", output, re.M))
        missing = [n for n in names if n not in checks]
        failed = [n for n, p in checks.items() if p != "1"]
        problems = ([f"exit {describe(code)}, expected {want}"] if code != want else []) + \
                   ([f"missing checks {','.join(missing)}"] if missing else []) + \
                   ([f"failed checks {','.join(failed)}"] if failed else [])
        return (not problems), "; ".join(problems) or f"exit {code}, {len(checks)} checks pass"
    reason = expect[1]
    line = re.search(r"^qclr: fail-fast (\d+): (.*)$", output, re.M)
    if code == reason and line and int(line[1]) == reason:
        return True, f"exit {code}, \"{line[0].strip()}\""
    got = f"exit {describe(code)}" + (f", \"{line[0].strip()}\"" if line else ", no fail-fast line")
    return False, f"{got}; expected fail-fast {reason}"


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--arch", action="append", choices=ARCHES)
    ap.add_argument("--work", type=Path, default=Path(tempfile.gettempdir()) / "qclr-tier0-test")
    ap.add_argument("--sdp", type=Path, default=Path("D:/qnx800"))
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    for arch in ARCHES:
        ap.add_argument(f"--host-{arch}")
        ap.add_argument(f"--known-hosts-{arch}", type=Path)
    ap.add_argument("--build-only", action="store_true")
    a = ap.parse_args()
    work = a.work.resolve()
    if work == REPO or REPO in work.parents:
        sys.exit("qclr_tier0_test: --work must be outside the repository")
    work.mkdir(parents=True, exist_ok=True)

    results = []  # (arch, case, status, detail)
    started = time.monotonic()
    for arch in a.arch or ARCHES:
        host, known = getattr(a, f"host_{arch}"), getattr(a, f"known_hosts_{arch}")
        if host and (not re.fullmatch(r"[A-Za-z0-9.-]+", host) or not known):
            sys.exit(f"qclr_tier0_test: --host-{arch} needs a host name or address and --known-hosts-{arch}")
        target = Target(host, known, a.identity) if host and not a.build_only else None

        builds = {}
        for _, program, _, expect in CASES:
            key = (program, expect[1] if expect[0] == "link" else None)
            if key not in builds:
                print(f"[{arch}] building {program}...", flush=True)
                builds[key] = build(program, arch, work, a.sdp, key[1])

        exes = sorted({b[1] for b in builds.values() if b[1]})
        uploaded = False
        if target:
            if not target.clean() or not target.upload(exes):
                print(f"[{arch}] cannot reach or upload to {host}", flush=True)
            else:
                uploaded = True

        for name, program, args, expect in CASES:
            ok, exe, detail = builds[(program, expect[1] if expect[0] == "link" else None)]
            if expect[0] == "link" or not ok:
                status = "PASS" if ok else "FAIL"
            elif not target:
                status, detail = ("SKIP", "no target for this architecture")
            elif not uploaded:
                status, detail = ("FAIL", "not uploaded")
            else:
                # A program killed by a signal leaves /var/dumper/<name>.core (2 MB, on the QEMU guest's small
                # /data): remove it if this run made or changed it, after giving dumper a moment to finish.
                core = f"/var/dumper/{shlex.quote(exe.name)}.core"
                cmd = (f"cd {REMOTE} || exit 1; before=$(ls -l {core} 2>/dev/null); ./{shlex.quote(exe.name)} "
                       + " ".join(shlex.quote(x) for x in args) + " 2>&1; code=$?; "
                       + f"if [ $code -gt 128 ]; then sleep 2; fi; after=$(ls -l {core} 2>/dev/null); "
                       + f"if [ -n \"$after\" ] && [ \"$before\" != \"$after\" ]; then rm -f {core}; "
                       + "echo \"[core removed]\"; fi; echo \"[exit $code]\"")
                try:
                    out = target.ssh(cmd).stdout
                except subprocess.TimeoutExpired:
                    out = ""
                (work / f"run-{name}-{arch}.log").write_text(out, encoding="utf-8")
                passed, detail = judge(expect, out)
                status = "PASS" if passed else "FAIL"
                if "[core removed]" in out:
                    detail += "; removed the core it left in /var/dumper"
            results.append((arch, name, status, detail))
            print(f"[{arch}] {status} {name}: {detail}", flush=True)

        if target and not target.clean():
            print(f"[{arch}] warning: could not remove {REMOTE} on {host}")

    counts = {s: sum(1 for r in results if r[2] == s) for s in ("PASS", "FAIL", "SKIP")}
    print(f"summary: {counts['PASS']} passed, {counts['FAIL']} failed, {counts['SKIP']} skipped "
          f"({len(results)} cases, {time.monotonic() - started:.0f} s)")
    bad = counts["FAIL"] + (0 if a.build_only else counts["SKIP"])
    sys.exit(1 if bad else 0)


if __name__ == "__main__":
    main()
