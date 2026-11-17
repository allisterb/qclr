"""Build tests/monogc/MonoEintrProbe.cs and run it on Mono on a QNX target, to check that blocking calls survive GC
stops. Boehm stops the world by signalling every thread and QNX has no SA_RESTART, so each interrupted call must retry
by itself; SGen builds use cooperative suspend and serve as the control.

Usage: python -I tools/mono_eintr.py --host HOST --known-hosts FILE --pack DIR --libs-pack DIR [--build NAME ...]
                                     [--seconds N] [--checks a:b:...] [--params MONO_GC_PARAMS] [--mono-opt=OPT ...]

--checks defaults to all of them; the socket checks (poll, pipe, socket, apipe, asocket, aping, apipeping) need qflat's QNX socket event
port in libSystem.Native. Runs the probe once per --build (default: mono-qnx-x86_64-release and
mono-qnx-x86_64-boehm-release), prints its [EINTR] lines and saves the output, with a run.json (settings, ext/runtime
revision, hashes of each mono-sgen and of libSystem.Native.so), under <out>/eintr/<timestamp>/. --params is checked
as mono_gcbench checks it: on a Boehm build only incremental[=<budget us>] (which needs --interpreter, and the run
must confirm it), on SGen anything SGen accepts without warning. Exits 1 if any run failed.
"""
import argparse, datetime, json, re, subprocess, sys
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the import below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import mono_gcbench  # noqa: E402

SOURCE = mono_gcbench.REPO / "tests" / "monogc" / "MonoEintrProbe.cs"
CHECKS = ("sleep", "event", "monitor", "join", "tryenter", "process", "poll", "pipe", "socket", "apipe", "asocket",
          "aping", "apipeping")
SOCKET_CHECKS = ("poll", "pipe", "socket", "apipe", "asocket", "aping", "apipeping")
# The socket checks need the QNX socket event port in libSystem.Native (QNX has neither epoll nor kqueue; qflat's port
# uses ionotify). apipe and asocket use async I/O, which is what goes through it.
DEFAULT_CHECKS = ":".join(CHECKS)
# mono_gcbench's list plus more unused libraries: the QEMU guest's /tmp barely holds the rest.
EXCLUDE = mono_gcbench.EXCLUDE + ["System.Runtime.Serialization*", "System.ServiceModel.Web.dll",
                                  "System.Text.Encoding.CodePages.dll", "System.Text.Encodings.Web.dll",
                                  "System.IO.Compression*", "System.IO.Packaging.dll", "System.Formats.*",
                                  "System.Threading.Tasks.Dataflow.dll", "System.Collections.Immutable.dll"]
# With the socket checks, keep System.Net.Sockets and what it needs, but still leave out the rest of System.Net.
NET_EXCLUDE = [f"System.Net.{n}*" for n in ("Http", "Quic", "Mail", "WebSockets", "Requests", "HttpListener",
                                            "Security", "Ping", "WebClient", "WebProxy", "ServicePoint",
                                            "WebHeaderCollection")]
# The Android CoreLib asks System.Native for the default time zone, which QNX's build does not implement, and
# Process uses DateTime.Now when a child exits.
RUN_ENV = ["DOTNET_SYSTEM_TIMEZONE_INVARIANT=1"]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--pack", required=True, type=Path)
    ap.add_argument("--libs-pack", required=True, type=Path)
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--build", action="append", help="runtime build folder under --out (repeatable)")
    ap.add_argument("--seconds", type=int, default=20)
    ap.add_argument("--checks", default=DEFAULT_CHECKS)
    ap.add_argument("--params", default="", help="MONO_GC_PARAMS for every run")
    ap.add_argument("--mono-opt", action="append", default=[], help="mono-sgen option, e.g. --mono-opt=--interpreter")
    a = ap.parse_args()
    builds = a.build or ["mono-qnx-x86_64-release", "mono-qnx-x86_64-boehm-release"]
    checks = a.checks.split(":")
    if any(not re.fullmatch(r"mono-qnx-[a-z0-9_-]+", b) for b in builds):
        mono_gcbench.fail("--build: a mono-qnx-... folder name")
    if not 1 <= a.seconds <= 600 or any(c not in CHECKS for c in checks) or len(set(checks)) != len(checks):
        mono_gcbench.fail(f"--seconds is 1-600 and --checks a :-separated subset of {':'.join(CHECKS)}, "
                          "each named once")
    if not re.fullmatch(r"[a-z0-9=,:-]*", a.params):
        mono_gcbench.fail("--params: refusing unusual MONO_GC_PARAMS")
    for b in builds:
        # Boehm ignores MONO_GC_PARAMS it does not know, so a typo would quietly test the default collector.
        if "boehm" in b and a.params and not mono_gcbench.BOEHM_PARAMS.fullmatch(a.params):
            mono_gcbench.fail(f"--params: a Boehm build ({b}) takes only incremental[=<budget us>]")
        if "boehm" not in b and a.params.startswith("incremental"):
            mono_gcbench.fail(f"--params: incremental is a Boehm option, but {b} is SGen")
    if a.params.startswith("incremental") and "--interpreter" not in a.mono_opt:
        mono_gcbench.fail("Boehm's incremental mode needs --mono-opt=--interpreter (the JIT emits no barriers for it)")

    sockets = any(c in SOCKET_CHECKS for c in checks)
    exclude = [g for g in EXCLUDE if not (sockets and g == "System.Net.*")] + (NET_EXCLUDE if sockets else [])
    app = mono_gcbench.build(a.out / "eintr-probe", SOURCE, "eintrprobe")
    run_dir = a.out / "eintr" / datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
    run_dir.mkdir(parents=True, exist_ok=True)
    native = a.out / "native-qnx-x86_64" / "System.Native" / "libSystem.Native.so"
    rev = subprocess.run(["git", "-C", str(mono_gcbench.REPO / "ext" / "runtime"), "rev-parse", "HEAD"],
                         capture_output=True, text=True).stdout.strip()
    dirty = subprocess.run(["git", "-C", str(mono_gcbench.REPO / "ext" / "runtime"), "status", "--porcelain"],
                           capture_output=True, text=True).stdout.strip() != ""
    files = [a.out / b / "out" / "bin" / "mono-sgen" for b in builds] + [native, app, SOURCE]
    meta = dict(host=a.host, seconds=a.seconds, checks=checks, params=a.params, mono_opts=a.mono_opt, builds=builds,
                runtime_rev=rev, runtime_dirty=dirty,
                hashes={str(p.relative_to(a.out) if a.out in p.parents else p.name): mono_gcbench.sha256(p)
                        for p in files if p.is_file()})
    failed, results = 0, {}
    for b in builds:
        env = RUN_ENV + [f"QFLAT_EINTR={a.seconds},{a.checks}"] + ([f"MONO_GC_PARAMS={a.params}"] if a.params else [])
        cmd = [sys.executable, "-I", str(mono_gcbench.REPO / "tools" / "mono_qnx_run.py"), "--host", a.host,
               "--known-hosts", str(a.known_hosts), "--pack", str(a.pack), "--libs-pack", str(a.libs_pack),
               "--out", str(a.out), "--build", b, *(f"--exclude={g}" for g in exclude), "--app", str(app),
               "--timeout", str(a.seconds + 240), *(f"--env={e}" for e in env), "--", *a.mono_opt]
        r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        text = r.stdout + r.stderr
        (run_dir / f"{b}.txt").write_text(text, encoding="utf-8")
        bad_params = ("Warning: In environment variable `MONO_GC_PARAMS'" in text
                      or ("boehm" in b and a.params.startswith("incremental")
                          and "[MONO_BOEHM] incremental" not in text))
        ok = "[EINTR] summary ok" in text and "[exit=0]" in text and not bad_params
        failed += not ok
        results[b] = dict(ok=ok, bad_params=bad_params,
                          lines=[ln for ln in text.splitlines() if ln.startswith("[EINTR]")])
        print(f"== {b}: {'ok' if ok else 'FAILED'}"
              f"{' (MONO_GC_PARAMS rejected or not applied)' if bad_params else ''}", flush=True)
        for line in results[b]["lines"]:
            print("  " + line, flush=True)
        if "[EINTR] summary" not in text:
            print("  " + "\n  ".join(text.splitlines()[-15:]), flush=True)
    (run_dir / "run.json").write_text(json.dumps(dict(meta, results=results), indent=1), encoding="utf-8")
    print(f"results in {run_dir}")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
