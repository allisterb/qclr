"""Run dotnet/runtime's library unit tests (xunit) on Mono on a QNX target, with CoreCLR on this machine as the
reference.

Usage: python -I tools/mono_libtests.py [--suite NAME ...] [--out DIR] [--build-only] [--no-coreclr]
                                         [--host HOST --known-hosts FILE --pack DIR --libs-pack DIR [--identity KEY]
                                          [--build NAME ...] [--mode jit|interp ...]] [--timeout S] [--label L]

Runtime's own test build needs the Arcade SDK and four Microsoft.DotNet.* packages that are only on Microsoft's dnceng
feeds, so this tool builds the tests itself, from nuget.org packages and source:
  - xunit 2.9.3 comes from tests/monolibtests/LibTestRunner.csproj (vetted, pinned by its packages.lock.json), which
    also builds the in-process runner the tests run under;
  - Microsoft.DotNet.XUnitExtensions (ConditionalFact, ActiveIssue, PlatformSpecific, ...) and
    Microsoft.DotNet.RemoteExecutor are compiled from dotnet/arcade source (MIT), fetched once (sparse, blobless) from
    dotnet/dotnet at the commit ext/runtime's eng/Version.Details.xml pins for them, into <out>/arcade-src, unmodified;
  - TestUtilities and each test suite are runtime's own projects: `dotnet msbuild -getItem` evaluates them with
    tests/monolibtests/LibTests.Eval.props standing in for runtime's Directory.Build.props, and the SDK's csc compiles
    the evaluated sources against the .NET 10 reference pack (with its source generators).
Microsoft.DotNet.XUnitAssert (runtime's fork) is replaced by stock xunit.assert. Microsoft.DotNet.RemoteExecutor is
compiled from the same arcade source, with tests/monolibtests/remoteexecutor/DiagnosticsStubs.cs in place of the ClrMD
packages it uses for timeout dumps. It is switched off (DOTNET_REMOTEEXECUTOR_SUPPORTED=0) on both sides: on QNX it
would be off anyway (it sees Android), so the tests that need a child process skip, or fail, on both alike.

Tests run as runtime's inner loop does: without the OuterLoop and failing categories. Each suite runs first on this
machine's CoreCLR (with the QNX runs' invariant globalization and time zone), then under mono-sgen on the target; a
test failing on QNX but passing on CoreCLR is "qnx-only". The Mono CoreLib comes from the android-x64 pack, so on QNX
the tests see Android (RuntimeInformation, PlatformDetection, [PlatformSpecific]/[SkipOnPlatform]); the runner's
[PLATFORM] line records what they saw.
Builds go to <out>/libtests-build, results to <out>/libtests/<timestamp>/.
"""
import argparse, concurrent.futures, datetime, json, re, shutil, subprocess, sys
import xml.etree.ElementTree as ET
from fnmatch import fnmatch
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the imports below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import mono_gcbench  # noqa: E402
import mono_eintr  # noqa: E402

REPO = mono_gcbench.REPO
RUNTIME = REPO / "ext" / "runtime"
LIBS = RUNTIME / "src" / "libraries"
HARNESS = REPO / "tests" / "monolibtests"
EVAL_PROPS = HARNESS / "LibTests.Eval.props"
VMR = "https://github.com/dotnet/dotnet.git"
ARCADE = "src/arcade/src/"
ARCADE_DIRS = ["Microsoft.DotNet.XUnitExtensions", "Microsoft.DotNet.XUnitExtensions.Shared",
               "Microsoft.DotNet.RemoteExecutor"]
SUITES = {  # name: test project, relative to src/libraries
    "System.Linq": "System.Linq/tests/System.Linq.Tests.csproj",
    "System.Collections.Immutable": "System.Collections.Immutable/tests/System.Collections.Immutable.Tests.csproj",
    "System.Threading.Channels": "System.Threading.Channels/tests/System.Threading.Channels.Tests.csproj",
    "System.Numerics.Vectors": "System.Numerics.Vectors/tests/System.Numerics.Vectors.Tests.csproj",
    # Threading, tasks and timers: the runtime services a realtime application leans on.
    "System.Threading": "System.Threading/tests/System.Threading.Tests.csproj",
    "System.Threading.Thread": "System.Threading.Thread/tests/System.Threading.Thread.Tests.csproj",
    "System.Threading.ThreadPool": "System.Threading.ThreadPool/tests/System.Threading.ThreadPool.Tests.csproj",
    "System.Threading.Timer": "System.Runtime/tests/System.Threading.Timer.Tests/System.Threading.Timer.Tests.csproj",
    "System.Threading.Tasks": "System.Runtime/tests/System.Threading.Tasks.Tests/System.Threading.Tasks.Tests.csproj",
    "System.Threading.Tasks.Parallel": "System.Threading.Tasks.Parallel/tests/System.Threading.Tasks.Parallel.Tests.csproj",
    "System.Threading.Tasks.Dataflow": "System.Threading.Tasks.Dataflow/tests/System.Threading.Tasks.Dataflow.Tests.csproj",
    "System.Linq.Parallel": "System.Linq.Parallel/tests/System.Linq.Parallel.Tests.csproj",
    "System.Collections": "System.Collections/tests/System.Collections.Tests.csproj",
    "System.Collections.Concurrent": "System.Collections.Concurrent/tests/System.Collections.Concurrent.Tests.csproj",
    "System.Collections.NonGeneric": "System.Collections.NonGeneric/tests/System.Collections.NonGeneric.Tests.csproj",
    "System.Collections.Specialized": "System.Collections.Specialized/tests/System.Collections.Specialized.Tests.csproj",
    "System.ObjectModel": "System.ObjectModel/tests/System.ObjectModel.Tests.csproj",
    "System.Memory": "System.Memory/tests/System.Memory.Tests.csproj",
    "System.Buffers": "System.Runtime/tests/System.Buffers.Tests/System.Buffers.Tests.csproj",
    "System.Runtime.Extensions": "System.Runtime/tests/System.Runtime.Extensions.Tests/System.Runtime.Extensions.Tests.csproj",
    "System.Runtime.Intrinsics": "System.Runtime.Intrinsics/tests/System.Runtime.Intrinsics.Tests.csproj",
    "System.Runtime.CompilerServices.Unsafe":
        "System.Runtime/tests/System.Runtime.CompilerServices.Unsafe.Tests/System.Runtime.CompilerServices.Unsafe.Tests.csproj",
    "System.Reflection.Emit.Lightweight":
        "System.Reflection.Emit.Lightweight/tests/System.Reflection.Emit.Lightweight.Tests.csproj",
}
WITHOUT_CATEGORIES = ["OuterLoop", "failing"]  # eng/testing/tests.targets, inner loop
# The settings the QNX runs have (mono_qnx_run.py sets invariant globalization: QNX has no ICU), applied to the
# CoreCLR reference runs too, so a culture or time-zone test fails on both rather than showing up as qnx-only.
RUN_ENV = [*mono_eintr.RUN_ENV, "DOTNET_REMOTEEXECUTOR_SUPPORTED=0"]  # both sides; see the module docstring
QNX_RUN_ENV = dict(DOTNET_SYSTEM_GLOBALIZATION_INVARIANT="1", **dict(e.split("=", 1) for e in RUN_ENV))
DOTNET = Path("C:/Program Files/dotnet")
# Implicit defines the SDK adds for net10.0 at build time (evaluation alone does not produce them).
TFM_DEFINES = ["NET", "NET10_0", "NETCOREAPP"] + [f"NET{v}_OR_GREATER" for v in ("5_0", "6_0", "7_0", "8_0", "9_0",
                                                                               "10_0")] \
              + [f"NETCOREAPP{v}_OR_GREATER" for v in ("1_0", "1_1", "2_0", "2_1", "2_2", "3_0", "3_1")]
NOWARN = "CS0618,CS0649,CS0169,CS0414,CS0162,CS0168,CS0219,CS8500,CS8969,CS1591,SYSLIB0011,SYSLIB0050,SYSLIB0051"


def newest(folder, prefix):
    """The highest release (no prerelease suffix) version folder under <folder> starting with <prefix>."""
    found = sorted((p for p in folder.glob(f"{prefix}*") if p.is_dir() and re.fullmatch(r"[\d.]+", p.name)),
                   key=lambda p: [int(x) for x in re.findall(r"\d+", p.name)])
    if not found:
        mono_gcbench.fail(f"no {prefix}* under {folder}")
    return found[-1]


def run(cmd, **kw):
    return subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace", **kw)


def arcade_commit():
    """The dotnet/dotnet commit runtime takes Microsoft.DotNet.XUnitExtensions and RemoteExecutor from (both, per
    eng/Version.Details.xml)."""
    pins = {d.get("Name"): (d.findtext("Uri"), d.findtext("Sha"))
            for d in ET.parse(RUNTIME / "eng" / "Version.Details.xml").getroot().iter("Dependency")}
    wanted = [pins.get(n) for n in ("Microsoft.DotNet.XUnitExtensions", "Microsoft.DotNet.RemoteExecutor")]
    if len(set(wanted)) != 1 or not wanted[0] or wanted[0][0] != "https://github.com/dotnet/dotnet" \
            or not re.fullmatch(r"[0-9a-f]{40}", wanted[0][1] or ""):
        mono_gcbench.fail(f"XUnitExtensions and RemoteExecutor are not both pinned to one dotnet/dotnet commit: {wanted}")
    return wanted[0][1]


def fetch_arcade(out):
    """Sparse, blobless checkout of the arcade test helpers at runtime's pinned commit; returns its src/arcade/src."""
    sha, dest = arcade_commit(), out / "arcade-src"
    git = ["git", "-C", str(dest)]

    def step(*cmd, timeout=120):
        r = run(git + list(cmd), timeout=timeout)
        if r.returncode:
            mono_gcbench.fail(f"git {' '.join(cmd)} failed in {dest}: {r.stderr.strip()[-500:]}")
        return r.stdout.strip()

    # Every step is checked on every run, so a half-initialised folder or a changed ARCADE_DIRS repairs itself.
    dest.mkdir(parents=True, exist_ok=True)
    if not (dest / ".git").is_dir():
        step("init", "-q")
    remote = run(git + ["remote", "get-url", "origin"])
    if remote.returncode:
        step("remote", "add", "origin", VMR)
    elif remote.stdout.strip() != VMR:
        step("remote", "set-url", "origin", VMR)
    step("sparse-checkout", "init", "--cone")  # not `set --cone`: git before 2.35 takes that as a path
    step("sparse-checkout", "set", *(ARCADE + d for d in ARCADE_DIRS))
    if run(git + ["rev-parse", "HEAD"]).stdout.strip() != sha:
        print(f"fetching arcade test helpers from {VMR} at {sha}", flush=True)
        step("fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", sha, timeout=1800)
        step("checkout", "-q", "-f", "FETCH_HEAD", timeout=1800)
    step("checkout", "-q", "-f", "--", ".")  # discard local edits: the build reads the pinned commit's files
    step("clean", "-fdxq")  # and untracked ones: RemoteExecutor's sources are globbed
    return dest / ARCADE


def evaluate(project, scratch, properties=()):
    """Evaluates an SDK project with LibTests.Eval.props (plus NAME=VALUE <properties>); returns ({item: [paths]},
    {property: value})."""
    result = scratch / (project.stem + ".eval.json")
    # From the scratch folder: ext/runtime's global.json pins an SDK this machine may not have.
    r = run(["dotnet", "msbuild", str(project), "-getItem:Compile", "-getItem:ProjectReference",
             "-getItem:EmbeddedResource", "-getItem:Analyzer", "-getProperty:AssemblyName",  # Analyzer: refused below
             "-getProperty:DefineConstants", "-getProperty:AllowUnsafeBlocks", "-getProperty:NoWarn",
             f"-p:DirectoryBuildPropsPath={EVAL_PROPS}", "-p:TargetFramework=net10.0", *(f"-p:{p}" for p in properties),
             f"-getResultOutputFile:{result}"],
            cwd=scratch, env=mono_gcbench.CHILD_ENV)
    if r.returncode or not result.is_file():
        mono_gcbench.fail(f"evaluating {project} failed:\n{r.stdout[-2000:]}{r.stderr[-1000:]}")
    data = json.loads(result.read_text(encoding="utf-8-sig"))
    items = {k: [i["FullPath"] if "FullPath" in i else i["Identity"] for i in v] for k, v in data["Items"].items()}
    return items, data["Properties"]


class Compiler:
    def __init__(self, xunit_dir):
        self.csc = newest(DOTNET / "sdk", "10.") / "Roslyn" / "bincore" / "csc.dll"
        pack = newest(DOTNET / "packs" / "Microsoft.NETCore.App.Ref", "10.")
        self.refs = sorted((pack / "ref" / "net10.0").glob("*.dll"))
        self.analyzers = sorted((pack / "analyzers" / "dotnet" / "cs").glob("*.dll"))
        self.xunit = [xunit_dir / f"{n}.dll" for n in ("xunit.abstractions", "xunit.assert", "xunit.core",
                                                        "xunit.execution.dotnet")]

    def compile(self, name, sources, out_dir, refs=(), defines="", unsafe=False, nowarn="", resources=()):
        """Compiles <sources> into out_dir/<name>.dll; returns (dll or None, error lines)."""
        dll = out_dir / f"{name}.dll"
        rsp = out_dir / f"{name}.rsp"
        args = ["-nologo", "-noconfig", "-nostdlib", "-target:library", "-deterministic", "-debug:portable",
                "-optimize+", "-langversion:preview", "-nullable:annotations", f"-out:{dll}",
                f"-define:{';'.join(filter(None, [*TFM_DEFINES, *defines.split(';')]))}",
                f"-nowarn:{NOWARN}{',' + nowarn.replace(';', ',') if nowarn else ''}",
                *(["-unsafe"] if unsafe else []),
                *(f"-r:{r}" for r in [*self.refs, *self.xunit, *refs]),
                *(f"-analyzer:{a}" for a in self.analyzers),
                *(f"-resource:{r}" for r in resources), *map(str, sources)]
        # Quoted one per line; csc reads response files with Windows command-line rules, under which a '"' or a
        # trailing '\' would split or join arguments.
        bad = [x for x in args if '"' in x or "\n" in x or "\r" in x or x.endswith("\\")]
        if bad:
            mono_gcbench.fail(f"cannot quote compiler arguments {bad[:3]}")
        rsp.write_text("\n".join(f'"{a}"' for a in args), encoding="utf-8")
        dll.unlink(missing_ok=True)
        r = run(["dotnet", str(self.csc), f"@{rsp}"], env=mono_gcbench.CHILD_ENV)
        errors = [l for l in r.stdout.splitlines() if ": error " in l]
        return (dll if not r.returncode and dll.is_file() else None), errors or ([] if not r.returncode
                                                                                 else [r.stdout.strip()[-500:]])


def build_project(compiler, project, out_dir, scratch, refs=(), name=None, extra_sources=(), properties=()):
    items, props = evaluate(project, scratch, properties)
    unknown = [p for p in items.get("ProjectReference", []) if not re.search(r"[\\/]TestUtilities\.csproj$", p)]
    if not items.get("Compile"):
        return None, [f"{project.name} evaluates to no sources"]
    sources = [Path(p) for p in items["Compile"]] + list(extra_sources)
    missing = [s for s in sources if not s.is_file()]
    if missing:
        return None, [f"missing source {m}" for m in missing[:5]]
    if items.get("EmbeddedResource"):
        return None, [f"embedded resources not supported yet ({len(items['EmbeddedResource'])})"]
    # The ref pack's generators are always passed and the SDK's own code-quality analyzers only warn; a project's own
    # analyzers or generators would be silently lost, so refuse those.
    own = [x for x in items.get("Analyzer", []) if DOTNET.resolve() not in Path(x).resolve().parents]
    if own:
        return None, [f"project analyzers not supported yet: {', '.join(Path(x).name for x in own)}"]
    dll, errors = compiler.compile(name or props.get("AssemblyName") or project.stem, sources, out_dir, refs=refs,
                                   defines=props.get("DefineConstants", ""),
                                   unsafe=props.get("AllowUnsafeBlocks", "").lower() == "true",
                                   nowarn=props.get("NoWarn", ""))
    if unknown:
        # Not built; a suite that still compiles may load them at run time, failing those tests on both sides.
        note = f"project references not built: {', '.join(Path(u).name for u in unknown)}"
        errors = [note, *errors] if not dll else [note]
    return dll, errors


def build_runner():
    proj = HARNESS / "LibTestRunner.csproj"
    r = run(["dotnet", "build", str(proj), "-c", "Release", "-p:RestoreLockedMode=true", "-nologo", "-v:q"],
            env=mono_gcbench.CHILD_ENV)
    out = HARNESS / "bin" / "Release" / "net10.0"
    if r.returncode or not (out / "LibTestRunner.dll").is_file():
        mono_gcbench.fail(f"building {proj} failed:\n{r.stdout[-3000:]}")
    return out


def build_all(out, suites):
    """Builds the runner, XUnitExtensions, TestUtilities and the suites into <out>/libtests-build/bin."""
    work = out / "libtests-build"
    bin_dir, scratch = work / "bin", work / "eval"
    for d in (bin_dir, scratch):
        d.mkdir(parents=True, exist_ok=True)
    runner = build_runner()
    for f in runner.iterdir():
        if f.suffix in (".dll", ".json", ".pdb"):
            shutil.copy2(f, bin_dir / f.name)
    arcade = fetch_arcade(out)
    compiler = Compiler(bin_dir)

    ext, errors = build_project(compiler, arcade / ARCADE_DIRS[0] / "src" / f"{ARCADE_DIRS[0]}.csproj", bin_dir,
                                scratch)
    if not ext:
        mono_gcbench.fail("Microsoft.DotNet.XUnitExtensions does not build:\n" + "\n".join(errors[:20]))
    utils, errors = build_project(compiler, LIBS / "Common" / "tests" / "TestUtilities" / "TestUtilities.csproj",
                                  bin_dir, scratch, refs=[ext])
    if not utils:
        mono_gcbench.fail("TestUtilities does not build:\n" + "\n".join(errors[:20]))
    remote, errors = build_project(compiler, arcade / ARCADE_DIRS[2] / "src" / f"{ARCADE_DIRS[2]}.csproj", bin_dir,
                                   scratch, extra_sources=[HARNESS / "remoteexecutor" / "DiagnosticsStubs.cs"],
                                   properties=["EnableDefaultItems=true"])  # arcade globs its sources; runtime lists them
    if not remote:
        mono_gcbench.fail("Microsoft.DotNet.RemoteExecutor does not build:\n" + "\n".join(errors[:20]))

    def one(name):
        return name, *build_project(compiler, LIBS / SUITES[name], bin_dir, scratch, refs=[ext, utils, remote],
                                    name=f"{name}.Tests")

    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        results = list(pool.map(one, suites))
    return (bin_dir, {n: d for n, d, _ in results if d}, {n: e for n, d, e in results if not d},
            {n: e for n, d, e in results if d and e}, compiler)


SUMMARY = re.compile(r"\[SUMMARY\] total=(\d+) failed=(\d+) skipped=(\d+) errors=(\d+)")
# Not anchored to a line start: xunit v2 does not capture Console output, so a test's unterminated Console.Write can
# share the line with the runner's next [FAIL].
FAIL = re.compile(r"\[FAIL\] (.+)$", re.M)
PLATFORM = re.compile(r"\[PLATFORM\] \.NET ([0-9][^;]*);")


def parse(text):
    """Returns (summary counts or None, failed test display names in output order, with repeats)."""
    m = SUMMARY.search(text)
    totals = dict(zip(("total", "failed", "skipped", "errors"), map(int, m.groups()))) if m else None
    return totals, FAIL.findall(text)


def platform_version(text):
    m = PLATFORM.search(text)
    return m.group(1).strip() if m else None


def runner_args(dll):
    return [dll.name, *(a for c in WITHOUT_CATEGORIES for a in ("-notrait", f"category={c}"))]


def run_coreclr(bin_dir, name, dll, timeout, run_dir):
    tmp = run_dir / "coreclr-temp" / name
    tmp.mkdir(parents=True, exist_ok=True)
    code = None
    try:
        r = run(["dotnet", "LibTestRunner.dll", *runner_args(dll)], cwd=bin_dir, timeout=timeout,
                env=dict(mono_gcbench.CHILD_ENV, **QNX_RUN_ENV, TEMP=str(tmp), TMP=str(tmp)), stdin=subprocess.DEVNULL)
        text, code = r.stdout + r.stderr, r.returncode
    except subprocess.TimeoutExpired as e:
        partial = e.stdout or ""
        text = (partial.decode("utf-8", "replace") if isinstance(partial, bytes) else partial) \
            + f"\ntimed out after {timeout} s"
    (run_dir / f"coreclr-{name}.txt").write_text(text, encoding="utf-8")
    shutil.rmtree(tmp, ignore_errors=True)
    totals, failed = parse(text)
    ok = bool(totals) and totals["total"] > 0 and code == (1 if totals["failed"] or totals["errors"] else 0) \
        and len(failed) == totals["failed"]
    return dict(totals=totals, failed=sorted(failed), exit=code, ok=ok, version=platform_version(text))


START = re.compile(r"\[START\] (.+)$", re.M)  # not anchored, as FAIL
EXIT_LINE = re.compile(r"\[exit=(\d+)\]")


def app_files(bin_dir, dll):
    """What one suite's run stages next to the runner: the helpers, xunit and that suite's test assembly. One suite at
    a time, because all of them with the libraries they need do not fit the guest's /tmp (61 MB)."""
    return [f for f in sorted(bin_dir.glob("*.dll")) if f.name != "LibTestRunner.dll"
            and (f == dll or not f.name.endswith(".Tests.dll"))]


def staging_excludes(a, bin_dir, files):
    """Class libraries to leave off the target: mono_eintr's list minus every library the runner and <files>
    reference, directly or transitively."""
    libs = a.libs_pack / "runtimes" / "linux-x64" / "lib" / "net10.0"
    r = run(["dotnet", "LibTestRunner.dll", "--references", str(libs), "LibTestRunner.dll", *(f.name for f in files)],
            cwd=bin_dir, env=mono_gcbench.CHILD_ENV)
    if r.returncode:
        mono_gcbench.fail(f"LibTestRunner --references failed:\n{r.stdout}{r.stderr}")
    needed = {f"{n}.dll".lower() for n in r.stdout.split()}
    return sorted(f.name for f in libs.glob("*.dll") if f.name.lower() not in needed
                  and any(fnmatch(f.name, g) for g in mono_eintr.EXCLUDE))


def run_qnx(a, build, mode, dll, bin_dir, staged):
    """Runs one suite under mono-sgen on the target via mono_qnx_run.py, staging it first unless <staged>; returns
    (output, exit code or None)."""
    files = [] if staged else app_files(bin_dir, dll)
    excludes = [] if staged else staging_excludes(a, bin_dir, files)
    cmd = [sys.executable, "-I", str(REPO / "tools" / "mono_qnx_run.py"), "--host", a.host,
           "--known-hosts", str(a.known_hosts), "--identity", str(a.identity), "--pack", str(a.pack),
           "--libs-pack", str(a.libs_pack), "--out", str(a.out), "--build", build,
           *(f"--exclude={g}" for g in excludes), "--app", str(bin_dir / "LibTestRunner.dll"),
           *(f"--app-file={f}" for f in files), *(f"--app-arg={x}" for x in runner_args(dll)),
           "--timeout", str(a.timeout), *(f"--env={e}" for e in RUN_ENV),
           *(["--no-stage"] if staged else []), "--", *(["--interpreter"] if mode == "interp" else [])]
    r = run(cmd)
    text = r.stdout + r.stderr
    found = EXIT_LINE.findall(text)
    return text, int(found[-1]) if found else None


def classify(text, code, coreclr):
    """Compares a QNX run with the CoreCLR run of the same suite. "error" whenever the run cannot be trusted: no
    summary (crash, hang: names the test that was running), no tests, an exit code that does not match the summary
    (e.g. a crash after it), or [FAIL] lines that do not add up to the summary's count."""
    totals, failed = parse(text)
    started = START.findall(text)
    base = dict(exit=code, totals=totals, timeout="timed out after" in text, version=platform_version(text),
                last_test=started[-1] if started else None, completed=len(started))
    problem = ("no summary" if not totals else "no tests ran" if totals["total"] == 0
               else "exit code does not match the summary" if code != (1 if totals["failed"] or totals["errors"] else 0)
               else "[FAIL] lines do not match the failed count" if len(failed) != totals["failed"] else None)
    if problem:
        return dict(base, result="error", problem=problem)
    # Theory display names carry their arguments; the suites run here use deterministic data.
    ref = set(coreclr["failed"]) if coreclr and coreclr.get("ok") else None
    names = set(failed)
    qnx_only = sorted(names - ref) if ref is not None else sorted(names)
    new_errors = totals["errors"] if ref is None else max(0, totals["errors"] - coreclr["totals"]["errors"])
    return dict(base, result="pass" if not names and not totals["errors"]
                else "qnx-only" if qnx_only or new_errors else "shared",
                failed=sorted(failed), qnx_only=qnx_only, runner_errors=totals["errors"],
                fixed_on_qnx=sorted(ref - names) if ref is not None else [],
                # Platform filtering legitimately changes the count a little; a large gap means lost tests.
                total_minus_coreclr=totals["total"] - coreclr["totals"]["total"] if ref is not None else None)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--suite", action="append", choices=sorted(SUITES), help="default all")
    ap.add_argument("--host")
    ap.add_argument("--known-hosts", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--pack", type=Path)
    ap.add_argument("--libs-pack", type=Path)
    ap.add_argument("--build", action="append", help="runtime build folder under --out (repeatable)")
    ap.add_argument("--mode", action="append", choices=("jit", "interp"), help="default jit")
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--build-only", action="store_true")
    ap.add_argument("--no-coreclr", action="store_true")
    ap.add_argument("--timeout", type=int, default=1800, help="seconds per suite")
    ap.add_argument("--label", default="")
    a = ap.parse_args()
    if not re.fullmatch(r"[a-z0-9-]*", a.label):
        mono_gcbench.fail("--label: lower-case letters, digits and -")
    out = a.out.resolve()
    if out == REPO or REPO in out.parents:
        mono_gcbench.fail(f"--out must be outside the repository ({out})")
    suites = a.suite or list(SUITES)
    builds = a.build or ["mono-qnx-x86_64-release", "mono-qnx-x86_64-boehm-release"]
    modes = a.mode or ["jit"]
    if a.host and (not re.fullmatch(r"[A-Za-z0-9.-]+", a.host) or not (a.known_hosts and a.pack and a.libs_pack)):
        mono_gcbench.fail("--host needs a host name or address, --known-hosts, --pack and --libs-pack")

    bin_dir, dlls, build_errors, build_notes, compiler = build_all(out, suites)
    print(f"built {len(dlls)} of {len(suites)} suites into {bin_dir}", flush=True)
    for n, e in build_errors.items():
        print(f"  no-build {n}:\n    " + "\n    ".join(e[:10]), flush=True)
    for n, e in build_notes.items():
        print(f"  note {n}: {'; '.join(e)}", flush=True)
    if a.build_only:
        sys.exit(1 if build_errors else 0)

    stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S") + (f"-{a.label}" if a.label else "")
    run_dir = next(p for i in range(100) if not (p := out / "libtests" / (stamp + (f"-{i}" if i else ""))).exists())
    run_dir.mkdir(parents=True)
    results = dict(build_errors=build_errors, build_notes=build_notes, coreclr={}, toolchain=dict(csc=str(compiler.csc),
                                                                        ref_pack=str(compiler.refs[0].parent)))
    if not a.no_coreclr:
        for name, dll in dlls.items():
            results["coreclr"][name] = r = run_coreclr(bin_dir, name, dll, a.timeout, run_dir)
            print(f"CoreCLR {name}: {r['totals']}", flush=True)
            (run_dir / "run.json").write_text(json.dumps(results, indent=1), encoding="utf-8")
    shutil.rmtree(run_dir / "coreclr-temp", ignore_errors=True)

    rows = []
    if a.host:
        ssh = ["ssh", "-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}",
               "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", f"root@{a.host}"]
        rev = run(["git", "-C", str(RUNTIME), "rev-parse", "HEAD"]).stdout.strip()
        dirty = run(["git", "-C", str(RUNTIME), "status", "--porcelain"]).stdout.strip() != ""
        hashed = [*(out / b / "out" / "bin" / "mono-sgen" for b in builds),
                  out / "native-qnx-x86_64" / "System.Native" / "libSystem.Native.so",
                  a.pack / "runtimes" / "android-x64" / "native" / "System.Private.CoreLib.dll",
                  *sorted(bin_dir.glob("*.dll"))]
        results.update(host=a.host, runtime_rev=rev, runtime_dirty=dirty, arcade=arcade_commit(),
                       hashes={str(p): mono_gcbench.sha256(p) for p in hashed if p.is_file()})
        for b in builds:
            for name, dll in dlls.items():
                staged = False  # each suite stages its own files, once per build
                for mode in modes:
                    text, code = run_qnx(a, b, mode, dll, bin_dir, staged)
                    (run_dir / f"{b}-{mode}-{name}.txt").write_text(text, encoding="utf-8")
                    staged = staged or code is not None
                    if code is None or code >= 128:  # a crash may leave a core dump on the guest's small /data
                        try:
                            run([*ssh, "rm -f /data/var/dumper/*.core*; sync"], timeout=60)
                        except subprocess.TimeoutExpired:
                            pass
                    ref = results["coreclr"].get(name)
                    row = dict(build=b, mode=mode, suite=name, **classify(text, code, ref))
                    rows.append(row)
                    if ref and ref.get("version") and row["version"] and ref["version"] != row["version"]:
                        results.setdefault("version_mismatch", sorted({ref["version"], row["version"]}))
                    print(f"{b}-{mode} {name}: {row['result']} {row.get('problem') or row.get('totals')}"
                          + (f" (gap vs CoreCLR {row['total_minus_coreclr']:+d})" if row.get("total_minus_coreclr") else "")
                          + (f", last test {row['last_test']}" if row["result"] == "error" else "")
                          + (f"\n  qnx-only: {row['qnx_only'][:10]}" if row.get("qnx_only") else ""), flush=True)
                results["rows"] = rows
                (run_dir / "run.json").write_text(json.dumps(results, indent=1), encoding="utf-8")
    if results.get("version_mismatch"):
        print(f"WARNING: the CoreCLR reference and Mono on QNX are different .NET versions "
              f"({' vs '.join(results['version_mismatch'])}); a behaviour fixed between them shows as shared or "
              f"fixed_on_qnx", flush=True)
    bad_ref = sorted(n for n, r in results["coreclr"].items() if not r["ok"])
    if bad_ref:
        print(f"WARNING: CoreCLR reference runs without a usable result: {bad_ref}", flush=True)
    print(f"results in {run_dir}")
    sys.exit(1 if build_errors or bad_ref or any(r["result"] in ("qnx-only", "error") for r in rows) else 0)


if __name__ == "__main__":
    main()
