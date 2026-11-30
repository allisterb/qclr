"""Build QCLR's GC latency probe (tests/gcstress/GcStress.cs) and run it on a QNX target over SSH, comparing GC
configurations of posix nanoCLR builds in alternating repetitions, and summarise the GC lines the runs print.

Usage:
  python -I tools/nf_gcbench.py run --host IP --known-hosts FILE --corelib DIR [--preset probe40|large400]
         [--heap-mib N] [--mode spin|flat|linked|timer] [--key-space N] [--samples N] [--burst OPS,MS] [--reps N]
         [--config NAME BUILD [NANOCLR_NAME=VALUE ...]] ... [--label NAME] [--work DIR] [--mdp DLL] [--identity KEY]
  python -I tools/nf_gcbench.py summarise RUN_DIR

run: generates the probe's Config class, compiles the probe with the .NET SDK's Roslyn against the shipped
  mscorlib.dll (--corelib: a nanoFramework.CoreLibrary package's lib/netnano1.0 folder holding mscorlib.dll and
  mscorlib.pe) and converts it with the .NET 10 MetadataProcessor (--mdp, default: the Release build in
  ext/metadata-processor). The project is generated in --work, which must be outside the repository; no
  Directory.Build.* file is imported and nothing is restored from NuGet.
  Each --config is a label, a posix nanoCLR build directory with bin/ and lib/ (a plain name resolves under
  ext/nf-interpreter/build/), and NANOCLR_* settings. Every repetition runs each config in turn, so drift on the
  target spreads over all of them. A run is copied to /tmp/qclr-gcbench on the target (SSH key --identity, host keys
  pinned by --known-hosts), started detached at priority 9 (below sshd) under `timeout -s KILL` (the tool refuses
  to start one while another nanoCLR runner is running there), polled until it
  exits, and saved as <config>-<rep>.txt in a new folder under <work>/runs. run.json there records the settings, the
  fork revision and each runner's SHA-256; summary.json and summary.txt hold the results. The target's free memory
  is checked first, since QNX 8 commits the whole heap when it is allocated.
  [GCT] lines need a build with NANO_POSIX_GC_TIMING; incremental [GCC] lines need NANOCLR_GC_INCREMENTAL_STATS=1.
summarise: rewrites summary.json and summary.txt for an existing run folder.
Presets (explicit options override them; --config replaces the configs, which default to the four below with or
  without a preset):
  probe40   40 MiB heap, linked, 140,000 keys, 300 samples, 3 reps: the series in task spec 0002.
  large400  400 MiB heap, linked, 1,400,000 keys, 1,200 samples, 2 reps: the large-heap check.
  Configs, all on posix-qnx-x86_64-inc-timing:
  stw                incremental off.
  incremental        the spec's step-5 GC-stress settings (a slice every 32 allocations, so cycles run back to
                     back), allocation pacing off, stats on.
  incremental-paced  a 5% trigger and 128K-slot slices at quantum boundaries only (allocation pacing off), stats on.
                     Before the allocator fit hints, at probe40 it finished 300 of 301 cycles; since then, allocation
                     overtakes about 110 of 250 at probe40 and 37 of 92 at large400.
  incremental-alloc  production-like: the runtime's defaults, allocation pacing on (PACE=50, 512-slot steps, 1%
                     trigger, 4K quantum slices), stats on.
  A run's line shows finished and aborted cycles, and each finished cycle's longest slice (median and max over the
  run; aborted cycles report no slice times).
Exit codes: 0 when every run exited 0 with a [STRESS] summary and printed no problem line (a bitmap-sweep fallback,
  self-check failure, sweep check or disagreement, free-count mismatch, verify miss, ERROR, or uncaught exception); 1
  otherwise; 2 for setup errors.
"""
import argparse, datetime, hashlib, json, os, re, shlex, shutil, statistics, subprocess, sys, tempfile, time
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
PROBE = REPO / "tests" / "gcstress" / "GcStress.cs"
FORK = REPO / "ext" / "nf-interpreter"
BUILDS = FORK / "build"
DEFAULT_MDP = (REPO / "ext" / "metadata-processor" / "MetadataProcessor.Console.Net" / "bin" / "Release" / "net10.0"
               / "nanoFramework.Tools.MetadataProcessor.dll")
DEFAULT_WORK = Path(tempfile.gettempdir()) / "qclr-gcbench"
REMOTE = "/tmp/qclr-gcbench"
WORK_MARKER = "<!-- written by QCLR tools/nf_gcbench.py -->"
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.-]*")
HOST = re.compile(r"[A-Za-z0-9][A-Za-z0-9.-]*")
RUNNER = "nanoFramework.nanoCLR.test"
ENV = re.compile(r"NANOCLR_[A-Z0-9_]+=[0-9A-Za-z]+")
KV = re.compile(r"(\w+)=(\d+)")
MODES = {"spin": 0, "flat": 1, "linked": 2, "timer": 3}
INCREMENTAL = ["NANOCLR_GC_INCREMENTAL=1", "NANOCLR_GC_INCREMENTAL_TRIGGER=10", "NANOCLR_GC_INCREMENTAL_SLICE=1024",
               "NANOCLR_GC_INCREMENTAL_STRESS=32", "NANOCLR_GC_INCREMENTAL_PACE=0", "NANOCLR_GC_INCREMENTAL_STATS=1"]
# Cycles started by the trigger and marked only at quantum boundaries, no GC-stress mode.
INCREMENTAL_PACED = ["NANOCLR_GC_INCREMENTAL=1", "NANOCLR_GC_INCREMENTAL_TRIGGER=5",
                     "NANOCLR_GC_INCREMENTAL_SLICE=131072", "NANOCLR_GC_INCREMENTAL_PACE=0",
                     "NANOCLR_GC_INCREMENTAL_STATS=1"]
# Production-like: allocation pacing (the runtime's default) with its default trigger, step and quantum slice.
INCREMENTAL_ALLOC = ["NANOCLR_GC_INCREMENTAL=1", "NANOCLR_GC_INCREMENTAL_STATS=1"]
TIMING_BUILD = "posix-qnx-x86_64-inc-timing"
PRESET_CONFIGS = [["stw", TIMING_BUILD], ["incremental", TIMING_BUILD, *INCREMENTAL],
                  ["incremental-paced", TIMING_BUILD, *INCREMENTAL_PACED],
                  ["incremental-alloc", TIMING_BUILD, *INCREMENTAL_ALLOC]]
PRESETS = {
    "probe40": dict(heap_mib=40, mode="linked", key_space=140000, samples=300, reps=3),
    "large400": dict(heap_mib=400, mode="linked", key_space=1400000, samples=1200, reps=2),
}
PROBLEM = re.compile(r"header sweep instead|self-check:|sweep check:|free count mismatch|"
                     r"\[GCS\] (split|kept-dead|freed-live):|"
                     r"\[GCV\] .*misses=[1-9]|ERROR|Uncaught exception|\+\+\+\+ Exception")
CHILD_ENV = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1",
                 DOTNET_NOLOGO="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")


def fail(msg):
    print(f"error: {msg}", file=sys.stderr)
    sys.exit(2)


def checked_name(value, what):
    if not value or not NAME.fullmatch(value):
        fail(f"{what} {value!r} is not a plain name ([A-Za-z0-9][A-Za-z0-9_.-]*)")
    return value


def msbuild_escape(text):
    """Escape MSBuild's special characters so a value is taken literally (XML escaping is ElementTree's job)."""
    text = text.replace("%", "%25")
    for ch, code in (("$", "%24"), ("@", "%40"), (";", "%3B"), ("'", "%27"), ("*", "%2A"), ("?", "%3F")):
        text = text.replace(ch, code)
    return text


def run_tool(args, cwd):
    return subprocess.run(args, cwd=cwd, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          env=CHILD_ENV)


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check_work(work):
    work = work.resolve()
    if work == REPO or REPO in work.parents:
        fail(f"--work must be outside the repository ({work})")
    config = work / "nuget.config"
    text = config.read_text(encoding="utf-8", errors="replace") if config.exists() else None
    # Before the rename (task 0009) the marker said qflat.
    if text is not None and not any(m in text for m in (WORK_MARKER, WORK_MARKER.replace("QCLR", "qflat"))):
        fail(f"{config} exists and was not written by this tool")
    return work


def csproj(sources, mscorlib):
    proj = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    group = ET.SubElement(proj, "PropertyGroup")
    props = dict(OutputType="Exe", TargetFramework="net10.0", AssemblyName="gcstress", NoStdLib="true",
                 NoConfig="true", DisableImplicitFrameworkReferences="true", GenerateAssemblyInfo="false",
                 GenerateTargetFrameworkAttribute="false", RuntimeMetadataVersion="v4.0.30319",
                 ImplicitUsings="disable", Nullable="disable", DefineConstants="DEBUG", Optimize="true",
                 UseAppHost="false", GenerateRuntimeConfigurationFiles="false", EnableDefaultCompileItems="false",
                 Deterministic="true", OutDir="bin/")
    for k, v in props.items():
        ET.SubElement(group, k).text = v
    items = ET.SubElement(proj, "ItemGroup")
    for s in sources:
        ET.SubElement(items, "Compile", Include=msbuild_escape(str(s)), Link=msbuild_escape(s.name))
    ET.SubElement(ET.SubElement(items, "Reference", Include="mscorlib"), "HintPath").text = msbuild_escape(str(mscorlib))
    ET.indent(proj)
    return ET.tostring(proj, encoding="unicode") + "\n"


def build_probe(a, work):
    """Compiles the probe for this run's shape; returns the .pe path."""
    for f in ("mscorlib.dll", "mscorlib.pe"):
        if not (a.corelib / f).is_file():
            fail(f"--corelib has no {f}")
    if not a.mdp.is_file():
        fail(f"MetadataProcessor not found: {a.mdp}")
    work.mkdir(parents=True, exist_ok=True)
    (work / "nuget.config").write_text(f'<?xml version="1.0" encoding="utf-8"?>\n{WORK_MARKER}\n<configuration>\n'
                                       '  <packageSources>\n    <clear />\n  </packageSources>\n</configuration>\n',
                                       encoding="utf-8")
    out = work / "probe"
    shutil.rmtree(out, ignore_errors=True)
    out.mkdir(parents=True)
    config = out / "Config.cs"
    config.write_text("namespace QClrGcStress\n{\n    internal static class Config\n    {\n"
                      f"        internal const int Mode = {MODES[a.mode]};\n"
                      f"        internal const int KeySpace = {a.key_space};\n"
                      f"        internal const int Samples = {a.samples};\n"
                      f"        internal const int ProgressEvery = {max(1, a.samples // 6)};\n"
                      f"        internal const int BurstOps = {a.burst[0]};\n"
                      f"        internal const int BurstSleepMs = {a.burst[1]};\n"
                      "    }\n}\n", encoding="utf-8")
    (out / "gcstress.csproj").write_text(csproj([PROBE, config], a.corelib / "mscorlib.dll"), encoding="utf-8")
    r = run_tool(["dotnet", "build", str(out / "gcstress.csproj"), "-nologo", "-v", "q", "-c", "Release",
                  "-noAutoResponse", "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                  "-p:ImportDirectoryPackagesProps=false"], work)
    dll, pe = out / "bin" / "gcstress.dll", out / "gcstress.pe"
    if r.returncode or not dll.is_file():
        errors = sorted({l.strip() for l in r.stdout.splitlines() if ": error " in l})
        fail(f"probe did not compile: {(chr(10) + '  ').join(e[-220:] for e in errors[:5]) or r.stdout[-400:]}")
    r = run_tool(["dotnet", str(a.mdp), "-loadHints", "mscorlib", str(a.corelib / "mscorlib.dll"), "-parse",
                  str(dll), "-compile", str(pe), "false"], work)
    if r.returncode or not pe.is_file():
        fail(f"metadata-processor failed (exit {r.returncode}): {(r.stdout + r.stderr).strip()[-400:]}")
    return pe


def resolve_configs(raw):
    configs, seen = [], set()
    for item in raw:
        if len(item) < 2:
            fail("--config needs a name and a build directory")
        name, build, envs = checked_name(item[0], "config name"), item[1], item[2:]
        if name in seen:
            fail(f"config {name} given twice")
        seen.add(name)
        path = BUILDS / checked_name(build, "build name") if NAME.fullmatch(build) else Path(build)
        runner, lib = path / "bin" / "nanoFramework.nanoCLR.test", path / "lib" / "nanoFramework.nanoCLR.so"
        if not runner.is_file() or not lib.is_file():
            fail(f"{path} has no bin/nanoFramework.nanoCLR.test and lib/nanoFramework.nanoCLR.so")
        bad = [e for e in envs if not ENV.fullmatch(e) or e.startswith("NANOCLR_HEAP_SIZE=")]
        if bad:
            fail(f"config {name}: {bad[0]!r} is not NANOCLR_NAME=VALUE (alphanumeric; the heap is --heap-mib)")
        configs.append(dict(name=name, build=path.resolve(), env=envs, runner=runner, lib=lib))
    return configs


def fork_state():
    head = run_tool(["git", "-C", str(FORK), "rev-parse", "HEAD"], REPO).stdout.strip()
    dirty = run_tool(["git", "-C", str(FORK), "status", "--porcelain", "--untracked-files=no"], REPO).stdout.strip()
    return {"head": head or None, "uncommitted_changes": bool(dirty)}


def build_options(path):
    cache = path / "CMakeCache.txt"
    if not cache.is_file():
        return None
    return dict(re.findall(r"^(NANO_POSIX_[A-Z_]+):BOOL=(\w+)$", cache.read_text(errors="replace"), re.M))


def run(a):
    work = check_work(a.work)
    for k, v in PRESETS.get(a.preset, {}).items():
        if getattr(a, k) is None:
            setattr(a, k, v)
    missing = [k for k in ("heap_mib", "mode", "key_space", "samples", "reps") if getattr(a, k) is None]
    if missing:
        fail(f"set --{missing[0].replace('_', '-')} or a --preset")
    # The probe's report sorts the samples by insertion, so --samples is capped well below where that would show.
    if not (1 <= a.heap_mib <= 1024 and 1 <= a.key_space <= 1 << 26 and 6 <= a.samples <= 20000 and 1 <= a.reps):
        fail("out of range: --heap-mib 1-1024, --key-space 1-67108864, --samples 6-20000, --reps >= 1")
    m = re.fullmatch(r"(\d{1,9}),(\d{1,4})", a.burst or "0,0")
    if not m or (int(m[1]) > 0) != (int(m[2]) > 0):
        fail("--burst is OPS,MS: both positive, or 0,0 for a Hammer that never sleeps")
    if int(m[1]) and a.mode == "timer":
        fail("--burst needs a Hammer; --mode timer has none")
    a.burst = (int(m[1]), int(m[2]))
    if not HOST.fullmatch(a.host):  # ':' or '@' would change the scp destination
        fail(f"--host {a.host!r} must be an IP address or host name")
    configs = resolve_configs(a.config or PRESET_CONFIGS)
    for p in (a.identity, a.known_hosts):
        if not p.is_file():
            fail(f"missing {p}")
    if re.search(r"\s", a.known_hosts.as_posix()):  # ssh splits UserKnownHostsFile on whitespace
        fail("--known-hosts path must not contain whitespace")
    label = f"-{checked_name(a.label, 'label')}" if a.label else ""
    pe = build_probe(a, work)
    print(f"probe built: {pe} ({pe.stat().st_size} bytes)", flush=True)

    ssh = ["-F", "/dev/null", "-i", str(a.identity), "-o", "IdentitiesOnly=yes",
           "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o", "StrictHostKeyChecking=yes",
           "-o", "ConnectTimeout=10", "-o", "BatchMode=yes"]

    def sh(cmd, timeout=60):
        return subprocess.run(["ssh", *ssh, "-l", "root", "--", a.host, cmd], capture_output=True, text=True,
                              encoding="utf-8", errors="replace", timeout=timeout)

    def scp(files, dest):
        r = subprocess.run(["scp", "-q", *ssh, "--", *(Path(f).as_posix() for f in files),
                            "root" + "@" + f"{a.host}:{dest}"], capture_output=True, text=True, encoding="utf-8",
                           errors="replace")
        if r.returncode:
            fail(f"scp failed (exit {r.returncode}): {r.stderr.strip()[-300:]}")

    remote = shlex.quote(REMOTE)
    try:
        info = sh("pidin info")
        free = re.search(r"FreeMem:(\d+)MB", info.stdout)
        if info.returncode or not free:
            fail(f"cannot read the target's free memory (exit {info.returncode}): {info.stderr.strip()[-300:]}")
        # The heap, nanoCLR's second fixed 10 MB heap, the GC bitmaps and mark stack, and room for the system.
        need = a.heap_mib + a.heap_mib // 8 + 96
        if int(free.group(1)) < need:
            fail(f"the target has {free.group(1)} MB free; a {a.heap_mib} MiB heap needs about {need} MB")
        if sh(f"rm -rf {remote} && mkdir {remote}").returncode:  # our own scratch folder on the target
            fail("cannot create the remote folder")
        scp([a.corelib / "mscorlib.pe", pe], f"{REMOTE}/")
        builds = {}
        for c in configs:
            if c["build"] not in builds:
                sub = f"b{len(builds)}"
                builds[c["build"]] = sub
                sh(f"mkdir {remote}/{sub}")
                scp([c["runner"], c["lib"]], f"{REMOTE}/{sub}/")
                if sh(f"chmod +x {remote}/{sub}/nanoFramework.nanoCLR.test").returncode:
                    fail("chmod on the target failed")
            c["sub"] = builds[c["build"]]
    except subprocess.TimeoutExpired:
        fail("ssh setup timed out")

    stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
    out = work / "runs" / f"{stamp}{label}"
    for n in range(2, 100):  # two runs started in the same second
        if not out.exists():
            break
        out = work / "runs" / f"{stamp}{label}-{n}"
    out.mkdir(parents=True)
    limit = int(a.samples * 0.15) + 120  # the probe runs samples x 100 ms, plus start-up and the report
    meta = {"date": stamp, "host": a.host, "free_mb_before": int(free.group(1)), "heap_mib": a.heap_mib,
            "mode": a.mode, "key_space": a.key_space, "samples": a.samples, "burst": list(a.burst), "reps": a.reps,
            "limit_s": limit,
            "fork": fork_state(), "probe_pe_sha256": sha256(pe), "mscorlib_pe_sha256": sha256(a.corelib / "mscorlib.pe"),
            "configs": [{"name": c["name"], "build": str(c["build"]), "env": c["env"],
                         "build_options": build_options(c["build"]), "runner_sha256": sha256(c["runner"]),
                         "lib_sha256": sha256(c["lib"])} for c in configs]}
    (out / "run.json").write_text(json.dumps(meta, indent=1), encoding="utf-8")
    print(f"results: {out}", flush=True)

    for rep in range(1, a.reps + 1):
        for c in configs:
            env = " ".join([f"NANOCLR_HEAP_SIZE={a.heap_mib << 20}", f"LD_LIBRARY_PATH={c['sub']}", *c["env"]])
            script = out / "run.sh"
            # `on` sets the priority and waits for timeout, whose direct child is the runner, so the KILL reaches
            # nanoCLR itself; on passes the exit status through (137 when killed).
            script.write_text(f"cd {remote} || exit 1\nrm -f out.txt\n"
                              f"{env} on -p 9 timeout -s KILL {limit} ./{c['sub']}/{RUNNER} "
                              "mscorlib.pe gcstress.pe > out.txt 2>&1\n"
                              "rc=$?\necho >> out.txt\necho \"[exit $rc]\" >> out.txt\n",  # output may end mid-line
                              encoding="utf-8", newline="\n")
            scp([script], f"{REMOTE}/run.sh")
            name = f"{c['name']}-{rep}"
            text = None
            started = time.monotonic()
            try:
                # A runner left over from an earlier run would compete for CPU and memory with this one.
                if RUNNER in sh("pidin -f n").stdout:
                    fail(f"a {RUNNER} is already running on the target; stop it first")
                print(f"{name}: running (up to {limit} s)", flush=True)
                sh(f"nohup sh {remote}/run.sh < /dev/null > /dev/null 2>&1 &")
                while time.monotonic() - started < limit + 120:
                    time.sleep(5)
                    try:
                        r = sh(f"tail -n 2 {remote}/out.txt", timeout=30)
                    except subprocess.TimeoutExpired:
                        continue  # the target can be sluggish while the probe saturates it
                    if "[exit " in r.stdout:
                        r = sh(f"cat {remote}/out.txt", timeout=120)
                        text = r.stdout if r.returncode == 0 else None
                        break
            except subprocess.TimeoutExpired:
                pass
            if text is None:
                text = "[nf_gcbench] the run did not finish, or its output could not be fetched\n"
            # Late by up to one poll interval plus the fetch.
            text += f"[nf_gcbench] elapsed_s={int(time.monotonic() - started)}\n"
            (out / f"{name}.txt").write_text(text, encoding="utf-8")
            print(f"{name}: {line_summary(parse(text))}", flush=True)
    return summarise_dir(out)


def parse(text):
    lines = [l.rstrip("\r") for l in text.splitlines()]
    kv = lambda l: {k: int(v) for k, v in KV.findall(l)}
    stress = next((kv(l) for l in reversed(lines) if l.startswith("[STRESS] summary")), None)
    codes = re.findall(r"^\[exit (\d+)\]$", "\n".join(lines), re.M)
    gct = [kv(l) for l in lines if l.startswith("[GCT] gc ")]
    compact = [kv(l) for l in lines if l.startswith("[GCT] compact ")]
    gcc = [kv(l) for l in lines if l.startswith("[GCC] cycle=") and "aborted" not in l]
    aborts = sum(1 for l in lines if l.startswith("[GCC] cycle=") and "aborted" in l)
    forced = [m[1] for l in lines if l.startswith("[GCC] cycle=") and (m := re.search(r" forced=(\w+)", l))
              and m[1] != "none"]
    swept_used = {c["run"]: c["used_bytes"] for c in gcc if c.get("used_bytes")}
    problems = [l for l in lines if PROBLEM.search(l)]
    elapsed = re.findall(r"^\[nf_gcbench\] elapsed_s=(\d+)$", "\n".join(lines), re.M)

    def dist(rows, key, scale):
        v = sorted(r[key] for r in rows if key in r)
        if not v:
            return None
        return {"n": len(v), "median": statistics.median(v) / scale, "p99": v[min(len(v) - 1, int(len(v) * .99))] / scale,
                "max": v[-1] / scale}

    medians = lambda rows, keys, scale=1: {k: statistics.median(r[k] for r in rows) / scale
                                           for k in keys if rows and all(k in r for r in rows)}
    return {
        "exit": int(codes[-1]) if codes else None,
        "elapsed_s": int(elapsed[-1]) if elapsed else None,
        "probe": stress,
        "pause_us": dist(gct, "total_ns", 1000),
        "phases_us": medians(gct, ("mark_ns", "sweep_ns", "ratio_ns"), 1000),
        # A final pause whose sweep ran on after it prints the previous collection's used bytes; its [GCC] line has the
        # value at the end of the sweep.
        "used_bytes_median": statistics.median(used) if (used := [
            swept_used.get(g.get("run"), g["used_bytes"]) for g in gct if "used_bytes" in g]) else None,
        "compactions": {"n": len(compact), "max_ms": max((c["total_ns"] for c in compact), default=0) / 1e6},
        "cycles": {"n": len(gcc), "aborted": aborts, "bitmap_sweeps": sum(c.get("bitmap_sweep", 0) for c in gcc),
                   "slice_max_us_max": max((c["slice_max_us"] for c in gcc if "slice_max_us" in c), default=None),
                   "step_max_us_max": max((c["step_max_us"] for c in gcc if "step_max_us" in c), default=None),
                   "pace_max_us_max": max((c["pace_max_us"] for c in gcc if "pace_max_us" in c), default=None),
                   "swept_on_alloc": sum(c.get("swept_on_alloc", 0) for c in gcc),
                   "forced": len(forced), "forced_by": dict(sorted(Counter(forced).items())),
                   # Cycles whose successor's trigger fired mid-sweep: time from that trigger to the sweep's end.
                   "waited": dist([c for c in gcc if c.get("catchup_steps")], "trigger_wait_us", 1000),
                   "catchup_steps": sum(c.get("catchup_steps", 0) for c in gcc),
                   # Boundaries ended by a deadline whose GC work waited for the next boundary.
                   "deferred": sum(c.get("deferred", 0) for c in gcc),
                   # Boundary shares run while no thread was ready, and their time (less shares that ended a sweep or
                   # started a cycle).
                   "idle": sum(c.get("idle", 0) for c in gcc),
                   "idle_ms": sum(c.get("idle_us", 0) for c in gcc) / 1000,
                   **medians(gcc, ("slices", "slice_max_us", "final_mark_us", "sweep_us", "heap_us",
                                   "mask_us", "apply_us", "free_runs", "dead_objects", "total_ms",
                                   "sweep_steps", "step_max_us", "sweep_span_ms", "pace_steps", "pace_max_us"))},
        "problems": len(problems),
        "first_problems": problems[:5],
    }


def line_summary(s):
    p, probe = s["pause_us"], s["probe"] or {}
    # Below 100 collections the p99 is just the maximum, so it is not printed.
    pause = (f"gc={p['n']} pause_us med={p['median']:.0f}" + (f" p99={p['p99']:.0f}" if p["n"] >= 100 else "")
             + f" max={p['max']:.0f}") if p else "no [GCT] lines"
    cyc = s["cycles"]
    timings = "".join(f" {k}={cyc[k]:.0f}" for k in ("mask_us", "apply_us") if k in cyc)
    slices = f" slice_us med={cyc['slice_max_us']:.0f} max={cyc['slice_max_us_max']}" if "slice_max_us" in cyc else ""
    # Allocation-paced mark steps: per-cycle medians, and the longest step over the run.
    slices += (f" pace_steps={cyc['pace_steps']:.0f} pace_us med={cyc['pace_max_us']:.0f} max={cyc['pace_max_us_max']}"
               if "pace_steps" in cyc and cyc["pace_max_us_max"] is not None else "")
    # Medians over finished cycles; a sweep step's longest is also given over the run. forced counts cycles whose sweep
    # had to finish at once, by reason.
    sweep = (f" sweep steps={cyc['sweep_steps']:.0f} step_us med={cyc['step_max_us']:.0f} "
             f"max={cyc['step_max_us_max']} span_ms={cyc['sweep_span_ms']:.0f} on_alloc={cyc['swept_on_alloc']} "
             f"forced={cyc['forced']}" + "".join(f" {k}={v}" for k, v in cyc["forced_by"].items())
             + (f" waited={w['n']} wait_ms med={w['median']:.1f} max={w['max']:.1f} catchup={cyc['catchup_steps']}"
                if (w := cyc.get("waited")) else "")
             ) if "sweep_steps" in cyc else ""
    sweep += f" deferred={cyc['deferred']}" if cyc["deferred"] else ""
    sweep += f" idle={cyc['idle']} idle_ms={cyc['idle_ms']:.0f}" if cyc.get("idle") else ""
    cycles = (f" | finished={cyc['n']} aborted={cyc['aborted']} bitmap={cyc['bitmap_sweeps']}{slices}{timings}{sweep}"
              if cyc["n"] or cyc["aborted"] else "")
    late = (f" | ops={probe.get('ops')} late_us med={probe.get('median_us')} p99={probe.get('p99_us')} "
            f"max={probe.get('max_us')}") if probe else " | no [STRESS] summary"
    used = f" used_mb={s['used_bytes_median'] / 2**20:.0f}" if s["used_bytes_median"] else ""
    return f"exit={s['exit']} elapsed_s={s['elapsed_s']} {pause}{used}{cycles}{late} problems={s['problems']}"


def summarise_dir(out):
    meta_file = out / "run.json"
    if not meta_file.is_file():
        fail(f"{out} has no run.json")
    meta = json.loads(meta_file.read_text(encoding="utf-8"))
    results, lines, ok = {}, [], True
    burst = meta.get("burst") or [0, 0]
    lines.append(f"{meta['heap_mib']} MiB heap, {meta['mode']}, {meta['key_space']} keys, {meta['samples']} samples, "
                 + (f"Hammer sleeps {burst[1]} ms every {burst[0]} ops, " if burst[0] else "")
                 + f"{meta['reps']} reps, fork {(meta['fork']['head'] or '?')[:9]}"
                 f"{' + uncommitted changes' if meta['fork']['uncommitted_changes'] else ''}")
    for c in meta["configs"]:
        lines.append(f"{c['name']}: {Path(c['build']).name} {' '.join(c['env']) or '(no settings)'}")
        for rep in range(1, meta["reps"] + 1):
            f = out / f"{c['name']}-{rep}.txt"
            if not f.is_file():
                ok = False
                lines.append(f"  rep {rep}: missing")
                continue
            s = parse(f.read_text(encoding="utf-8", errors="replace"))
            results[f.stem] = s
            ok = ok and s["exit"] == 0 and s["probe"] is not None and s["problems"] == 0
            lines.append(f"  rep {rep}: {line_summary(s)}")
            lines += [f"    problem: {l[:200]}" for l in s["first_problems"]]
    (out / "summary.json").write_text(json.dumps(results, indent=1), encoding="utf-8")
    (out / "summary.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))
    return 0 if ok else 1


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    r = sub.add_parser("run")
    r.add_argument("--host", required=True)
    r.add_argument("--known-hosts", type=Path, required=True)
    r.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    r.add_argument("--corelib", type=Path, required=True)
    r.add_argument("--mdp", type=Path, default=DEFAULT_MDP)
    r.add_argument("--work", type=Path, default=DEFAULT_WORK)
    r.add_argument("--preset", choices=sorted(PRESETS))
    r.add_argument("--heap-mib", type=int)
    r.add_argument("--mode", choices=sorted(MODES))
    r.add_argument("--key-space", type=int)
    r.add_argument("--samples", type=int, help="timer samples of 100 ms each")
    r.add_argument("--reps", type=int)
    r.add_argument("--burst", metavar="OPS,MS", help="the Hammer sleeps MS ms after every OPS operations (default 0,0)")
    r.add_argument("--config", action="append", nargs="+", metavar="ARG",
                   help="NAME BUILD [NANOCLR_NAME=VALUE ...] (repeatable; replaces the preset's configs)")
    r.add_argument("--label", help="appended to the run folder's name")
    s = sub.add_parser("summarise")
    s.add_argument("run_dir", type=Path)
    a = ap.parse_args()
    if a.cmd == "summarise":
        sys.exit(summarise_dir(a.run_dir))
    if not PROBE.is_file():
        fail(f"{PROBE} not found")
    sys.exit(run(a))


if __name__ == "__main__":
    main()
