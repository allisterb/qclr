"""Run a curated subset of Mono's legacy runtime tests (ext/runtime/src/mono/mono/tests) on a QNX target, with CoreCLR
on this machine as the reference.

Usage: python -I tools/mono_tests.py --host HOST --known-hosts FILE --pack DIR --libs-pack DIR [--identity KEY]
                                     [--libs-rid RID] [--arch x86_64|aarch64] [--out DIR] [--build NAME ...]
                                     [--mode jit|interp ...] [--test NAME ...] [--timeout S] [--label L]

The subset is the threading, synchronisation, thread pool, GC, finalizer and process-exit tests (AREAS). Each test
file is compiled on its own (with mini's TestDriver.cs and TestHelpers.cs, as upstream did, unless they clash) with
the .NET 10 SDK's Roslyn against the .NET 10 reference pack (no project files, no package restore). A test passes when
it exits with the code its source's "expected exit code: N" comment names (any case), else 0;
threadpool-in-processexit must also print its .stdout.expected text. (Upstream's Makefile also ran the
unhandled-exception tests a second time with TEST_UNHANDLED_EXCEPTION_HANDLER set; that variant is not run.)
--arch and --libs-rid are passed to mono_qnx_run.py; --build and --pack must match --arch (linux-x64's class libraries
serve aarch64 too: --libs-rid linux-x64).

Every test also runs on this machine's .NET 10 CoreCLR (`dotnet <dll>`, as local code, two at a time, with its own
TEMP folder under the run folder, deleted afterwards), so each failure is classed as
  shared    fails on CoreCLR too: .NET 10 semantics (Thread.Abort, AppDomains, Suspend are unsupported) or a legacy test;
  qnx-only  passes on CoreCLR, fails on Mono on QNX: the ones to investigate;
  error     no exit code from the target and no timeout (staging, SSH or the runner failed);
  no-build  does not compile against .NET 10.
CoreCLR on Windows reports an unhandled exception as exit code 0xE0434352; that counts as 1, Mono's code for it.
Results and run.json (rewritten after each build and mode) go to <out>/monotests/<timestamp>/; exits 1 if any test is
qnx-only or error.
"""
import argparse, concurrent.futures, datetime, json, re, shutil, subprocess, sys
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the imports below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import mono_gcbench  # noqa: E402
import mono_eintr  # noqa: E402

TESTS = mono_gcbench.REPO / "ext" / "runtime" / "src" / "mono" / "mono" / "tests"
AREAS = {
    "threads": ["thread", "thread2", "thread3", "thread4", "thread5", "thread6", "thread7", "thread-2",
                "thread-exit", "thread-native-exit", "thread-signal-wait", "thread-static", "thread-static-init",
                "thread-stress", "thread-suspend-selfsuspended", "thread-suspend-suspended", "thread_static_gc_layout",
                "threads-init", "threads-leak", "test-tls", "rgctx-thread-static", "context-static", "suspend-stress-test"],
    "sync": ["autoresetevents", "manualresetevents", "monitor", "monitor-abort", "monitor-resurrection",
             "monitor-stress", "monitor-wait-abort", "mutexes", "namedmutex-destroy-race", "lock", "interlocked",
             "interlocked-2.2", "interlocked-3", "interlocked-4.2", "spinlock-stress", "sleep"],
    "threadpool": ["threadpool", "threadpool1", "threadpool-in-processexit"]
                  + [f"threadpool-exceptions{i}" for i in range(1, 9)],
    "gc": ["gc-altstack", "gc-copy-stress", "gc-graystack-stress", "gc-stress",
           "gchandle-stress", "gchandles", "large-gc-bitmap", "weak-fields", "desweak", "sgen-bridge",
           "sgen-bridge-gchandle", "sgen-bridge-major-fragmentation", "sgen-bridge-pathologies", "sgen-bridge-xref",
           "sgen-case-23400", "sgen-cementing-stress", "sgen-descriptors", "sgen-domain-unload", "sgen-domain-unload-2",
           "sgen-gshared-vtype", "sgen-long-vtype", "sgen-new-threads-collect", "sgen-new-threads-dont-join-stw",
           "sgen-new-threads-dont-join-stw-2", "sgen-suspend", "sgen-weakref-stress"],
    "finalizers": ["finalize-parent", "finalizer-abort", "finalizer-exception", "finalizer-exit", "finalizer-thread",
                   "finalizer-wait", "dynamic-method-finalize.2"],
    "exit": ["main-exit", "subthread-exit", "delegate-exit", "delegate-async-exit", "exit-stress",
             "exit-stress-threadpool", "block_guard_restore_alignment_on_exit", "stack-overflow"]
            + [f"unhandled-exception-{i}" for i in range(1, 10)],
}
# Left out of the subset on purpose (same areas):
#   handleref, safehandle.2, sgen-toggleref: P/Invoke into libtest, Mono's native test library, which is not built;
#   unhandled-exception-test-case.2/-runner.2: a harness that launches the other with arguments;
#   weakattribute: no Main; thread-dump: interactive (runs until sent SIGQUIT);
#   gc-oom-handling*, sgen-oom-*: need the small heap limit the old Makefile passed (without it they allocate up to
#   ~800 MB, which can exhaust the QNX guest, and test nothing).
HELPERS = [TESTS.parent / "mini" / "TestDriver.cs", TESTS.parent / "mini" / "TestHelpers.cs"]
EXPECTED_EXIT = re.compile(r"(?i)expected exit code:\s*(\d+)")
EXIT_LINE = re.compile(r"\[exit=(\d+)\]")
UNHANDLED_WINDOWS = 0xE0434352
RUNTIMECONFIG = json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App",
                            "version": "10.0.0"}, "configProperties": {"System.Globalization.Invariant": True}}})
DOTNET = Path("C:/Program Files/dotnet")


def newest(folder, prefix):
    """The highest version folder under <folder> whose name starts with <prefix>."""
    found = sorted((p for p in folder.glob(f"{prefix}*") if p.is_dir()),
                   key=lambda p: [int(x) for x in re.findall(r"\d+", p.name)])
    if not found:
        mono_gcbench.fail(f"no {prefix}* under {folder}")
    return found[-1]


def compile_all(names, work):
    """Compiles each test into work/<name>.dll; returns ({name: dll}, {name: errors})."""
    csc = newest(DOTNET / "sdk", "10.") / "Roslyn" / "bincore" / "csc.dll"
    refs = newest(DOTNET / "packs" / "Microsoft.NETCore.App.Ref", "10.") / "ref" / "net10.0"
    if not csc.is_file() or not refs.is_dir():
        mono_gcbench.fail(f"missing {csc} or {refs}")
    common = ["-nologo", "-noconfig", "-nostdlib", "-unsafe", "-debug-", "-optimize-", "-langversion:latest",
              "-nowarn:CS0108,CS0162,CS0168,CS0169,CS0219,CS0414,CS0618,CS0649,SYSLIB0003,SYSLIB0006,SYSLIB0050",
              *(f"-r:{r}" for r in sorted(refs.glob("*.dll")))]

    def one(name):
        dll = work / f"{name}.dll"
        dll.unlink(missing_ok=True)
        # As upstream built them: with mini's TestDriver.cs and TestHelpers.cs (TestDriver, TestTimeout,
        # MonoTests.Helpers), or alone when the test defines a clashing class of its own.
        errors = []
        for extra in (HELPERS, []):
            r = subprocess.run(["dotnet", str(csc), *common, "-target:exe", f"-out:{dll}", str(TESTS / f"{name}.cs"),
                                *map(str, extra)], env=mono_gcbench.CHILD_ENV, capture_output=True, text=True,
                               encoding="utf-8", errors="replace")
            if not r.returncode and dll.is_file():
                break
            errors.append(sorted({m.group(0) for m in re.finditer(r"error CS\d+: [^\r\n]*", r.stdout)})[:3]
                          or [r.stdout.strip()[-300:]])
        if r.returncode or not dll.is_file():
            return name, None, errors[0]  # with the helpers: the alone build only adds "TestDriver not found"
        (work / f"{name}.runtimeconfig.json").write_text(RUNTIMECONFIG, encoding="utf-8")
        return name, dll, None

    with concurrent.futures.ThreadPoolExecutor(6) as pool:
        results = list(pool.map(one, names))
    return {n: d for n, d, _ in results if d}, {n: e for n, _, e in results if e}


def expected(name):
    m = EXPECTED_EXIT.search((TESTS / f"{name}.cs").read_text(encoding="utf-8", errors="replace"))
    return int(m.group(1)) if m else 0


def output_ok(name, text):
    """Tests with a .stdout.expected file must print it."""
    f = TESTS / f"{name}.exe.stdout.expected"
    return not f.is_file() or f.read_text(encoding="utf-8").strip() in text.replace("\r\n", "\n")


def run_coreclr(name, dll, timeout, temp):
    """Runs the test on this machine's CoreCLR, with TEMP and TMP pointed at <temp>/<name> (suspend-stress-test, for
    one, leaves Path.GetTempFileName files behind)."""
    tmp = temp / name
    tmp.mkdir(parents=True, exist_ok=True)
    try:
        r = subprocess.run(["dotnet", str(dll)], env=dict(mono_gcbench.CHILD_ENV, TEMP=str(tmp), TMP=str(tmp)),
                           capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=timeout,
                           stdin=subprocess.DEVNULL)
    except subprocess.TimeoutExpired:
        return dict(exit=None, timeout=True, ok=False)
    code = 1 if r.returncode & 0xFFFFFFFF == UNHANDLED_WINDOWS else r.returncode
    return dict(exit=code, timeout=False, ok=code == expected(name) and output_ok(name, r.stdout))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--pack", required=True, type=Path)
    ap.add_argument("--libs-pack", required=True, type=Path)
    ap.add_argument("--libs-rid", choices=("linux-x64", "linux-arm64"),
                    help="the --libs-pack's RID (default: the target's; see mono_qnx_run.py)")
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--build", action="append", help="runtime build folder under --out (repeatable)")
    ap.add_argument("--mode", action="append", choices=("jit", "interp"), help="default jit")
    ap.add_argument("--test", action="append", help="test name without .cs (repeatable; default all of AREAS)")
    ap.add_argument("--timeout", type=int, default=180, help="seconds per test")
    ap.add_argument("--label", default="")
    a = ap.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        mono_gcbench.fail("--host: a host name or address")
    builds = a.build or [f"mono-qnx-{a.arch}-release", f"mono-qnx-{a.arch}-boehm-release"]
    if any(not re.fullmatch(rf"mono-qnx-{a.arch}(-[a-z0-9_-]+)?", b) for b in builds):
        mono_gcbench.fail(f"--build: a mono-qnx-{a.arch}... folder (pass --arch for another architecture)")
    modes = a.mode or ["jit"]
    area_of = {t: area for area, ts in AREAS.items() for t in ts}
    tests = a.test or list(area_of)
    if any(t not in area_of for t in tests):
        mono_gcbench.fail(f"--test: one of the names in AREAS ({', '.join(sorted(set(tests) - set(area_of)))})")
    if not re.fullmatch(r"[a-z0-9-]*", a.label):
        mono_gcbench.fail("--label: lower-case letters, digits and -")
    out = a.out.resolve()
    if out == mono_gcbench.REPO or mono_gcbench.REPO in out.parents:
        mono_gcbench.fail(f"--out must be outside the repository ({out})")
    run_dir = out / "monotests" / (datetime.datetime.now().strftime("%Y%m%d-%H%M%S") + (f"-{a.label}" if a.label else ""))
    run_dir.mkdir(parents=True)
    work = out / "monotests-build"
    work.mkdir(exist_ok=True)

    dlls, build_errors = compile_all(tests, work)
    print(f"built {len(dlls)} of {len(tests)}", flush=True)

    # Two at a time: the stress tests side by side can push each other past --timeout, which would hide a qnx-only.
    temp = run_dir / "coreclr-temp"
    with concurrent.futures.ThreadPoolExecutor(2) as pool:
        coreclr = dict(zip(dlls, pool.map(lambda n: run_coreclr(n, dlls[n], a.timeout, temp), dlls)))
    shutil.rmtree(temp, ignore_errors=True)  # our own folder under the run folder
    print(f"CoreCLR: {sum(r['ok'] for r in coreclr.values())} of {len(coreclr)} pass", flush=True)

    ssh = ["ssh", "-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}",
           "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", f"root@{a.host}"]
    rev = subprocess.run(["git", "-C", str(mono_gcbench.REPO / "ext" / "runtime"), "rev-parse", "HEAD"],
                         capture_output=True, text=True).stdout.strip()
    dirty = subprocess.run(["git", "-C", str(mono_gcbench.REPO / "ext" / "runtime"), "status", "--porcelain"],
                           capture_output=True, text=True).stdout.strip() != ""
    files = [out / b / "out" / "bin" / "mono-sgen" for b in builds]
    files.append(out / f"native-qnx-{a.arch}" / "System.Native" / "libSystem.Native.so")
    rid = {"x86_64": "x64", "aarch64": "arm64"}[a.arch]
    files.append(a.pack / "runtimes" / f"android-{rid}" / "native" / "System.Private.CoreLib.dll")
    meta = dict(host=a.host, arch=a.arch, libs_rid=a.libs_rid or f"linux-{rid}", builds=builds, modes=modes,
                tests=tests, runtime_rev=rev, runtime_dirty=dirty, build_errors=build_errors,
                hashes={(p.resolve().relative_to(out).as_posix() if out in p.resolve().parents else p.name):
                        mono_gcbench.sha256(p) for p in files if p.is_file()})
    rows = []
    for b in builds:
        staged = False
        for mode in modes:
            for name, dll in dlls.items():
                cmd = [sys.executable, "-I", str(mono_gcbench.REPO / "tools" / "mono_qnx_run.py"), "--host", a.host,
                       "--known-hosts", str(a.known_hosts), "--identity", str(a.identity), "--pack", str(a.pack),
                       "--libs-pack", str(a.libs_pack), "--out", str(a.out), "--build", b, "--arch", a.arch,
                       *(["--libs-rid", a.libs_rid] if a.libs_rid else []),
                       *(f"--exclude={g}" for g in mono_eintr.EXCLUDE), "--app", str(dll),
                       *(f"--app-file={d}" for d in dlls.values() if d != dll and not staged),
                       "--timeout", str(a.timeout), *(f"--env={e}" for e in mono_eintr.RUN_ENV),
                       *(["--no-stage"] if staged else []), "--", *(["--interpreter"] if mode == "interp" else [])]
                r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
                text = r.stdout + r.stderr
                (run_dir / f"{b}-{mode}-{name}.txt").write_text(text, encoding="utf-8")
                found = EXIT_LINE.findall(text)  # the last one: a test could print the pattern itself
                staged = staged or bool(found)
                code = int(found[-1]) if found else None
                ok = code == expected(name) and output_ok(name, text)
                if code is None or code >= 128:  # a crash may leave a core dump of tens of MB on the guest's small /data
                    try:
                        subprocess.run([*ssh, "rm -f /data/var/dumper/*.core*; sync"], capture_output=True, timeout=60)
                    except subprocess.TimeoutExpired:
                        pass
                timed_out = "timed out after" in text  # mono_qnx_run's message: a test result, not a fault
                cls = ("pass" if ok else "error" if code is None and not timed_out
                       else "shared" if not coreclr[name]["ok"] else "qnx-only")
                rows.append(dict(build=b, mode=mode, test=name, area=area_of[name], exit=code,
                                 expected=expected(name), timeout=timed_out, result=cls,
                                 coreclr_exit=coreclr[name]["exit"], coreclr_ok=coreclr[name]["ok"]))
                print(f"{b}-{mode} {name}: {cls} (exit {code}, expected {expected(name)}, CoreCLR "
                      f"{coreclr[name]['exit']})", flush=True)
            # After each build and mode, so an interrupted run keeps what it has.
            (run_dir / "run.json").write_text(json.dumps(dict(meta, rows=rows), indent=1), encoding="utf-8")

    classes = ("pass", "shared", "qnx-only", "error")
    print(f"\nsummary ({' / '.join(classes)} per build and mode; no-build: {len(build_errors)})")
    for b in builds:
        for mode in modes:
            sel = [r for r in rows if r["build"] == b and r["mode"] == mode]
            print(f"  {b}-{mode}: " + " / ".join(str(sum(r["result"] == c for r in sel)) for c in classes)
                  + "".join(f"\n    {r['result']}: {r['test']} (exit {r['exit']})" for r in sel
                            if r["result"] in ("qnx-only", "error")))
    for n, e in sorted(build_errors.items()):
        print(f"  no-build {n}: {e[0]}")
    print(f"results in {run_dir}")
    sys.exit(1 if any(r["result"] in ("qnx-only", "error") for r in rows) else 0)


if __name__ == "__main__":
    main()
