"""Build tests/monogc/MonoGcStress.cs and run it on Mono (SGen, or Boehm for a -boehm build) on a QNX target under
several MONO_GC_PARAMS settings, to compare their pauses with nanoCLR's (tools/nf_gcbench.py).

Usage: python -I tools/mono_gcbench.py --host HOST --known-hosts FILE --pack DIR --libs-pack DIR [--build NAME]
                                      [--config NAME=PARAMS ...] [--shape MODE,KEYS,SAMPLES[,OPS,MS]] [--reps N]
                                      [--mono-opt=OPT ...] [--arch x86_64|aarch64 [--libs-rid RID]]

--arch and --libs-rid are passed to mono_qnx_run.py with the other target options; --build and --pack must match
--arch. linux-x64's class libraries serve aarch64 too (--libs-rid linux-x64).

Each config runs twice per rep:
- plain, for the Timer thread's wake-up lateness (the figure to compare);
- with the GC log (MONO_LOG_MASK=gc), for the stop-the-world time of every pause: SGen's "stw" field, or the
  GC_BOEHM_STW lines QCLR's Boehm glue logs. Its lateness is perturbed by the logging.
PARAMS is a MONO_GC_PARAMS value, or "-" for none. On a Boehm build (--build name containing "boehm") only "-" and
incremental[=<budget us>] are accepted, and an incremental run must print the glue's [MONO_BOEHM] confirmation. A run
fails if SGen warns about MONO_GC_PARAMS (it would silently use a default) or the probe's integrity check fails.
Results, with run.json, go to <out>/gcbench/<timestamp>/. Default shape 2,140000,300 is nf_gcbench's probe40
(linked, 140,000 keys, 300 samples of 100 ms).

Thread priorities: QCLR's Mono maps ThreadPriority around the process's priority on QNX (Normal = that priority,
normally 10; Highest = +2), so the Timer (Highest) runs at 12 and the Hammer (Normal) and Mono's own threads at 10.
Results from before 2026-11-17 used upstream's mapping (Timer 253, Hammer 127; see ADR 0001). On SGen, gen1 and gen2 both count major collections. Under Boehm, GC signals cut
Thread.Sleep short on QNX (no SA_RESTART), so lateness can be negative and only p99 and max are meaningful.
"""
import argparse, datetime, hashlib, json, os, re, subprocess, sys
from pathlib import Path
from xml.sax.saxutils import escape

REPO = Path(__file__).resolve().parent.parent
SOURCE = REPO / "tests" / "monogc" / "MonoGcStress.cs"
MARKER = "<!-- written by QCLR tools/mono_gcbench.py -->"
DEFAULT_CONFIGS = ["default=-", "serial=major=marksweep", "conc=major=marksweep-conc",
                   "conc-par=major=marksweep-conc-par", "balanced=mode=balanced", "pause5=mode=pause:5"]
DEFAULT_BOEHM_CONFIGS = ["stw=-", "inc500=incremental=500"]
BOEHM_PARAMS = re.compile(r"-|incremental(=[1-9][0-9]*)?")
# QCLR's Boehm glue: one line per stop-the-world pause, suspend to restart (comparable to SGen's "stw").
BOEHM_STW = re.compile(r"GC_BOEHM_STW: \((stw|incremental)-mode\) stw ([0-9.]+)ms")
INTEGRITY_OK = "[STRESS] integrity ok"
# Large class libraries the probe does not use: the QEMU guest's /tmp (61 MB) cannot hold the whole set.
EXCLUDE = ["System.Private.Xml*", "System.Linq.Expressions.dll", "System.Data.*", "System.Security.*",
           "System.Private.DataContractSerialization.dll", "System.Text.Json.dll", "System.Net.*",
           "System.Linq.AsyncEnumerable.dll", "Microsoft.VisualBasic*", "Microsoft.CSharp.dll",
           "System.Reflection.Metadata.dll", "System.IO.Compression*"]
CSPROJ = """<Project Sdk="Microsoft.NET.Sdk">
  {marker}
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <AssemblyName>{name}</AssemblyName>
    <InvariantGlobalization>true</InvariantGlobalization>
    <UseAppHost>false</UseAppHost>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup><Compile Include="{source}" /></ItemGroup>
</Project>
"""
NUGET_CONFIG = f"""<?xml version="1.0" encoding="utf-8"?>
{MARKER}
<configuration>
  <packageSources>
    <clear />
  </packageSources>
</configuration>
"""
CHILD_ENV = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1",
                 DOTNET_NOLOGO="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")
SUMMARY = re.compile(r"\[STRESS\] summary (.*)")
GCLINE = re.compile(r"\[STRESS\] gc (.*)")
# sgen-memory-governor.c sgen_output_log_entry: "GC_<KIND>: (<reason>) time X.XXms, stw Y.YYms ..." ("stw" only for
# a non-overflow entry of the pause's own generation).
LOGLINE = re.compile(r"(GC_[A-Z_]+): \(([^)]*)\)(?: time [0-9.]+ms, (?:stw ([0-9.]+)ms)?)?")


def fail(msg):
    sys.exit(f"mono_gcbench: {msg}")


def written_by(path, marker):
    """Whether path carries marker, or its form from before the rename (task 0009), when it said qflat."""
    text = path.read_text(encoding="utf-8", errors="replace")
    return marker in text or marker.replace("QCLR", "qflat") in text


def msbuild_path(p):
    return escape(str(p)).replace("%", "%25").replace(";", "%3B").replace("$", "%24").replace("@", "%40")


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def build(work, source=SOURCE, name="gcstress", config="Release"):
    """Writes a project for source into work (outside the repo, no package sources) and builds it in config; returns
    the app path (its portable PDB is next to it)."""
    work = work.resolve()
    if work == REPO or REPO in work.parents:
        fail(f"--out must be outside the repository ({work})")
    work.mkdir(parents=True, exist_ok=True)
    for file, text in ((f"{name}.csproj", CSPROJ.format(marker=MARKER, source=msbuild_path(source), name=name)),
                       ("nuget.config", NUGET_CONFIG)):
        f = work / file
        if f.exists() and not written_by(f, MARKER):
            fail(f"{f} exists and was not written by this tool")
        f.write_text(text, encoding="utf-8")
    r = subprocess.run(["dotnet", "build", "-c", config, "-o", str(work / "out"), "-nologo", "-v", "q",
                        "-noAutoResponse", "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                        "-p:ImportDirectoryPackagesProps=false"], cwd=work, env=CHILD_ENV)
    if r.returncode:
        fail("dotnet build failed")
    return work / "out" / f"{name}.dll"


def kv(text):
    return {k: v for k, v in (p.split("=", 1) for p in text.split())}


def pct(values, p):
    s = sorted(values)
    return s[min(len(s) - 1, len(s) * p // 100)] if s else 0.0


def pauses(text):
    """Classifies each stop-the-world pause in SGen's log as minor, conc_start (a minor that also starts concurrent
    marking and scans its roots), major, or overflow (unmeasured: SGen logs no stw for it). Each pause logs one entry
    with stw, except a forced-serial finish of concurrent marking, which logs GC_MAJOR_CONCURRENT_FINISH and then
    GC_MAJOR with the same stw: that pair counts once."""
    out = dict(minor=[], conc_start=[], major=[], overflow=0)
    last = None
    for kind, reason, stw in LOGLINE.findall(text):
        if kind == "GC_MAJOR_OVERFLOW":
            out["overflow"] += 1
            last = None
            continue
        if not stw:
            continue
        if kind == "GC_MAJOR" and last == ("GC_MAJOR_CONCURRENT_FINISH", stw):
            last = None
            continue
        cls = "major" if kind.startswith("GC_MAJOR") else "conc_start" if reason == "Concurrent start" else "minor"
        out[cls].append(float(stw))
        last = (kind, stw)
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--pack", required=True, type=Path)
    ap.add_argument("--libs-pack", required=True, type=Path)
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--config", action="append", help="NAME=MONO_GC_PARAMS, or NAME=- for none (repeatable)")
    ap.add_argument("--shape", default="2,140000,300")
    ap.add_argument("--reps", type=int, default=1)
    ap.add_argument("--label", default="")
    ap.add_argument("--build", help="runtime build folder under --out (default mono-qnx-<arch>-release)")
    ap.add_argument("--mono-opt", action="append", default=[], help="mono-sgen option, e.g. --mono-opt=--interpreter")
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--libs-rid", choices=("linux-x64", "linux-arm64"),
                    help="the --libs-pack's RID (see mono_qnx_run.py)")
    a = ap.parse_args()
    a.build = a.build or f"mono-qnx-{a.arch}-release"
    if not re.fullmatch(r"mono-qnx-[a-z0-9_-]+", a.build):
        fail("--build: a mono-qnx-... folder name")
    if not re.match(rf"mono-qnx-{a.arch}(-|$)", a.build):
        fail(f"--build: a mono-qnx-{a.arch}... folder (pass --arch for another architecture)")
    m = re.fullmatch(r"([0-3]),([1-9][0-9]*),([1-9][0-9]*)(,[0-9]+,[0-9]+)?", a.shape)
    if not m:
        fail("--shape is MODE(0-3),KEYS,SAMPLES[,OPS,MS], with KEYS and SAMPLES positive")
    boehm = "boehm" in a.build
    configs = [c.split("=", 1) for c in (a.config or (DEFAULT_BOEHM_CONFIGS if boehm else DEFAULT_CONFIGS))]
    if any(len(c) != 2 or not re.fullmatch(r"[a-z0-9-]+", c[0]) for c in configs):
        fail("--config is NAME=PARAMS")
    # Boehm ignores MONO_GC_PARAMS it does not know, so a typo would quietly measure the default collector.
    if boehm and any(not BOEHM_PARAMS.fullmatch(p) for _, p in configs):
        fail("a Boehm build takes only - or incremental[=<budget us>] as PARAMS")
    if not boehm and any(p.startswith("incremental") for _, p in configs):
        fail("incremental is a Boehm option; use a -boehm --build")
    if boehm and "--interpreter" not in a.mono_opt and any(p.startswith("incremental") for _, p in configs):
        fail("Boehm's incremental mode needs --mono-opt=--interpreter (the JIT emits no barriers for it)")
    if not re.fullmatch(r"[a-z0-9-]*", a.label):
        fail("--label: lower-case letters, digits and -")

    app = build(a.out / "gcstress")
    run_dir = a.out / "gcbench" / (datetime.datetime.now().strftime("%Y%m%d-%H%M%S") + (f"-{a.label}" if a.label else ""))
    run_dir.mkdir(parents=True)
    samples = int(m.group(3))
    mono = a.out / a.build / "out" / "bin" / "mono-sgen"
    if not mono.is_file():
        fail(f"missing {mono}; build it with tools/mono_qnx_build.py")
    native = a.out / f"native-qnx-{a.arch}" / "System.Native" / "libSystem.Native.so"
    rev = subprocess.run(["git", "-C", str(REPO / "ext" / "runtime"), "rev-parse", "HEAD"], capture_output=True,
                         text=True).stdout.strip()
    rid = "x64" if a.arch == "x86_64" else "arm64"
    corelib = a.pack / "runtimes" / f"android-{rid}" / "native" / "System.Private.CoreLib.dll"
    meta = dict(host=a.host, arch=a.arch, libs_rid=a.libs_rid or f"linux-{rid}", shape=a.shape, reps=a.reps,
                configs=dict(configs), runtime_rev=rev, build=a.build, mono_opts=a.mono_opt,
                hashes={p.name: sha256(p) for p in (mono, native, corelib, app, SOURCE) if p.is_file()})
    staged, failed, rows = False, 0, []
    for name, params in configs:
        for rep in range(a.reps):
            for logged in (False, True):
                env = [f"QCLR_PROBE={a.shape}"] + ([f"MONO_GC_PARAMS={params}"] if params != "-" else [])
                if logged:
                    env += ["MONO_LOG_LEVEL=debug", "MONO_LOG_MASK=gc"]
                cmd = [sys.executable, "-I", str(REPO / "tools" / "mono_qnx_run.py"), "--host", a.host,
                       "--known-hosts", str(a.known_hosts), "--pack", str(a.pack), "--libs-pack", str(a.libs_pack),
                       "--out", str(a.out), "--build", a.build, "--arch", a.arch,
                       *(["--libs-rid", a.libs_rid] if a.libs_rid else []), *(f"--exclude={g}" for g in EXCLUDE),
                       "--app", str(app), "--timeout", str(samples // 10 + 180), *(f"--env={e}" for e in env),
                       *(["--no-stage"] if staged else []), "--", *a.mono_opt]
                r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
                text = r.stdout + r.stderr
                staged = staged or "[exit=" in text  # mono_qnx_run got past staging
                tag = f"{name}-r{rep}-{'log' if logged else 'plain'}"
                (run_dir / f"{tag}.txt").write_text(text, encoding="utf-8")
                s, g = SUMMARY.search(text), GCLINE.search(text)
                bad_params = ("Warning: In environment variable `MONO_GC_PARAMS'" in text
                              or (boehm and params.startswith("incremental") and "[MONO_BOEHM] incremental" not in text))
                broken = s is not None and INTEGRITY_OK not in text
                if not s or not g or "[exit=0]" not in text or bad_params or broken:
                    failed += 1
                    why = ("MONO_GC_PARAMS rejected or not applied" if bad_params else
                           "integrity check FAILED (the GC freed live objects?)" if broken else
                           "no summary or nonzero exit")
                    print(f"{tag}: FAILED, {why} (see {run_dir / (tag + '.txt')})", flush=True)
                    continue
                row = dict(config=name, params=params, rep=rep, logged=logged, **kv(s.group(1)), **kv(g.group(1)))
                line = (f"{tag}: late med/p99/max {row['median_us']}/{row['p99_us']}/{row['max_us']} us"
                        f"{' (perturbed by logging)' if logged else ''}, ops {row['ops']}, "
                        f"minors {row['gen0']}, majors {row['gen2']}")
                if logged and boehm:
                    stw = [float(ms) for _, ms in BOEHM_STW.findall(text)]
                    row.update(stw_n=len(stw), stw_med=pct(stw, 50), stw_p99=pct(stw, 99), stw_max=max(stw, default=0.0),
                               stw_total=round(sum(stw), 1))
                    line += (f", stw med/p99/max {row['stw_med']}/{row['stw_p99']}/{row['stw_max']} ms ({len(stw)} "
                             f"pauses, {row['stw_total']} ms in all)")
                    # GC.CollectionCount is GC_get_gc_no: every collection stops the world at least once (the last
                    # one's line may come after the probe read the count, hence the 1).
                    if len(stw) < int(row["gen0"]) - 1:
                        failed += 1
                        line += f", FAILED: {len(stw)} GC_BOEHM_STW lines for {row['gen0']} collections (logging off?)"
                elif logged:
                    p = pauses(text)
                    for k in ("minor", "conc_start", "major"):
                        row.update({f"{k}_n": len(p[k]), f"{k}_med": pct(p[k], 50), f"{k}_p99": pct(p[k], 99),
                                    f"{k}_max": max(p[k], default=0.0)})
                    row["overflow_n"] = p["overflow"]
                    line += "".join(f", stw {k} med/p99/max {row[k + '_med']}/{row[k + '_p99']}/{row[k + '_max']} ms "
                                    f"({row[k + '_n']})" for k in ("minor", "conc_start", "major") if p[k])
                    line += f", overflow pauses (unmeasured) {p['overflow']}" if p["overflow"] else ""
                    # Every nursery collection logs one GC_MINOR: with stw, or without it inside a major pause.
                    minors_logged = len(re.findall(r"GC_MINOR(?:_OVERFLOW)?: \(", text))
                    if minors_logged != int(row["gen0"]):
                        line += f", WARNING: {minors_logged} GC_MINOR lines but gen0={row['gen0']}"
                rows.append(row)
                print(line, flush=True)
    (run_dir / "run.json").write_text(json.dumps(dict(meta, rows=rows), indent=1), encoding="utf-8")
    print(f"results in {run_dir}")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
