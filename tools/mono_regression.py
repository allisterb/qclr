"""Build Mono's JIT/interpreter regression tests (ext/runtime/src/mono/mono/mini/*.cs) and run them with
mono-sgen --regression on a QNX target, for each runtime build (SGen, Boehm) and execution mode (JIT, interpreter).

Usage: python -I tools/mono_regression.py --host HOST --known-hosts FILE --pack DIR --libs-pack DIR
                                          [--libs-rid RID] [--arch x86_64|aarch64] [--build NAME ...] [--mode jit|interp|main ...] [--test NAME ...] [--label L]

Modes jit and interp use --regression, which runs every static test_<expected>_<name>() method of an assembly and
compares its result with <expected>: the JIT under each optimization combination, the interpreter under each of its
option sets. Mode main runs the assembly itself, so its TestDriver runs the tests once with the JIT's default
optimizations. On .NET 10's CoreLib the JIT's first --regression set (no optimizations, so no intrinsics) can crash
the process (on QNX with SIGDOOM); main is the mode to judge the JIT by. A run passes only if tests ran, none failed
and the process exited 0. Each test
file is built as its own assembly together with TestDriver.cs and TestHelpers.cs (upstream mono's Makefile did the
same; dotnet/runtime no longer builds them). Debug builds keep the IL patterns the tests were written for. The IL
files are assembled with ilasm from the vetted package tests/monoregression/ILAsm.csproj restores (locked mode):
generics-variant-types.il and MemoryIntrinsics.il as libraries for generics.cs and unaligned.cs, and iltests.il as a
test assembly calling a separately built TestDriver.dll. Results, with run.json, go to
<out>/regression/<timestamp>/; exits 1 if any test failed, crashed or did not build.
"""
import argparse, datetime, json, re, subprocess, sys
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the imports below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import mono_gcbench  # noqa: E402
import mono_eintr  # noqa: E402

MINI = mono_gcbench.REPO / "ext" / "runtime" / "src" / "mono" / "mono" / "mini"
SUPPORT = ["TestDriver.cs", "TestHelpers.cs"]
# bench.cs is a benchmark, not a test; test.cs has no test_ methods outside __MOBILE__.
DEFAULT_TESTS = ["basic", "basic-calls", "basic-float", "basic-long", "basic-math", "basic-vectors", "arrays",
                 "objects", "exceptions", "generics", "gshared", "devirtualization", "unaligned", "gc-test", "mixed",
                 "ratests", "aot-tests", "s390-abi", "iltests"]
# ilasm comes from the vetted, lock-pinned package this project restores (CLAUDE.md "Adding a NuGet package").
ILASM_PROJECT = mono_gcbench.REPO / "tests" / "monoregression" / "ILAsm.csproj"
ILASM_PACKAGE = "runtime.win-x64.Microsoft.NETCore.ILAsm"
# Helper assemblies written in IL, and the C# tests that reference them.
IL_LIBRARIES = {"generics-variant-types": ["generics"], "MemoryIntrinsics": ["unaligned"]}
# Test assemblies written in IL. They call TestDriver as a separate assembly, which is built for them.
IL_TESTS = ["iltests"]
# Mono-ilasm-only forms that assemble() rewrites in a copy, as (pattern, replacement, expected count). Mono's ilasm
# - took a bare nested type in a parameter list as a class (Microsoft's rejects it);
# - emitted a value type written `class X` as a value type (Microsoft's encodes a class, which Mono fails to load);
# - gave small methods a tiny header, which implies maxstack 8, so return_1_noinline's too-small `.maxstack 0` was
#   never encoded (Microsoft's keeps it, and Mono's JIT rejects the method as invalid IL).
IL_REWRITES = {"iltests": [(r"\((Tests/R1_class\b)", r"(class \1", 2),
                           (r"\bclass (FLSharedKeys\b)", r"valuetype \1", 3),
                           (r"(\bint32 return_1_noinline \(\)[^{]*\{\s*)\.maxstack 0\b", r"\1.maxstack 1", 1)]}
MARKER = "<!-- written by qflat tools/mono_regression.py -->"
CSPROJ = """<Project Sdk="Microsoft.NET.Sdk">
  {marker}
  <PropertyGroup>
    <OutputType>{kind}</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>{name}</AssemblyName>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <Optimize>false</Optimize>
    <LangVersion>latest</LangVersion>
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
    <NoWarn>$(NoWarn);CS0108;CS0162;CS0164;CS0168;CS0169;CS0219;CS0414;CS0429;CS0618;CS0649;CS0659;CS0660;CS0661;CS0665;CS1717;CS1718;CS8500;CS8981;SYSLIB0050;SYSLIB0051</NoWarn>
    <InvariantGlobalization>true</InvariantGlobalization>
    <UseAppHost>false</UseAppHost>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <GenerateDocumentationFile>false</GenerateDocumentationFile>
  </PropertyGroup>
  <ItemGroup>{items}</ItemGroup>
</Project>
"""
NUGET_CONFIG = mono_gcbench.NUGET_CONFIG.replace(mono_gcbench.MARKER, MARKER)
OVERALL = re.compile(r"Overall results: tests: (\d+), (?:failed: (\d+)|100% pass)")
# TestDriver.RunTests, when the assembly runs as a program (mode main)
MAIN_RESULT = re.compile(r"Regression tests: (\d+) ran, (?:\d+ skipped, )?(\d+) failed")
MAIN_FAILED = re.compile(r"^(test_\w+) failed: got", re.M)
FAILED_TEST = re.compile(r"Test '([^']+)' failed (result|compilation)")


def find_ilasm():
    """Restores ILASM_PROJECT in locked mode (so only the vetted package and hash are accepted) and returns ilasm.exe."""
    r = subprocess.run(["dotnet", "restore", str(ILASM_PROJECT), "-p:RestoreLockedMode=true", "-nologo"],
                       env=mono_gcbench.CHILD_ENV, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode:
        mono_gcbench.fail(f"locked restore of {ILASM_PROJECT} failed:\n{(r.stdout + r.stderr)[-800:]}")
    try:
        assets = json.loads((ILASM_PROJECT.parent / "obj" / "project.assets.json").read_text(encoding="utf-8"))
        libraries, folders = assets["libraries"], assets["packageFolders"]
    except (OSError, ValueError, KeyError) as e:
        mono_gcbench.fail(f"cannot read the restore of {ILASM_PROJECT}: {e}")
    lib = next((v for k, v in libraries.items() if k.split("/")[0].lower() == ILASM_PACKAGE.lower()), None)
    if lib is None:
        mono_gcbench.fail(f"{ILASM_PROJECT} restored no {ILASM_PACKAGE}")
    for folder in folders:
        exe = Path(folder) / lib["path"] / "runtimes" / "win-x64" / "native" / "ilasm.exe"
        if exe.is_file():
            return exe
    mono_gcbench.fail(f"ilasm.exe not found in the restored {ILASM_PACKAGE}")


def assemble(ilasm, work, name, library):
    """Assembles MINI/<name>.il into work/<name>.dll; returns (dll, None) or (None, the errors). A copy gets the
    IL_REWRITES for <name> first, each of which must match exactly its expected number of times."""
    work.mkdir(parents=True, exist_ok=True)
    source = work / f"{name}.il"
    text = (MINI / f"{name}.il").read_text(encoding="utf-8")
    for pattern, replacement, expected in IL_REWRITES.get(name, []):
        text, count = re.subn(pattern, replacement, text)
        if count != expected:
            return None, [f"expected {expected} matches of {pattern} in {name}.il, found {count}: the upstream file "
                          "changed, so check each use and update IL_REWRITES"]
    # Anything else in the bare Tests/ form would have to be checked by hand: a value type needs valuetype, not class.
    if re.search(r"[(,]\s*Tests/", text):
        return None, [f"{name}.il has an unhandled bare Tests/ parameter type: add it to IL_REWRITES"]
    source.write_text(text, encoding="utf-8")
    dll = work / f"{name}.dll"
    r = subprocess.run([str(ilasm), "-nologo", "-quiet", *(["-dll"] if library else []), f"-output={dll}", str(source)],
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode or not dll.is_file():
        return None, [l for l in (r.stdout + r.stderr).splitlines() if "error" in l.lower()][:5] or ["ilasm failed"]
    return dll, None


def build(work, name, kind="Exe", sources=None, references=()):
    """Writes and builds the project for test <name>; returns (dll, None) or (None, the compiler errors)."""
    work = work.resolve()
    if work == mono_gcbench.REPO or mono_gcbench.REPO in work.parents:
        mono_gcbench.fail(f"--out must be outside the repository ({work})")
    work.mkdir(parents=True, exist_ok=True)
    items = "".join(f'<Compile Include="{mono_gcbench.msbuild_path(MINI / f)}" />'
                    for f in (sources or [f"{name}.cs", *SUPPORT]))
    items += "".join(f'<Reference Include="{mono_gcbench.msbuild_path(r)}" />' for r in references)
    for file, text in ((f"{name}.csproj", CSPROJ.format(marker=MARKER, name=name, items=items, kind=kind)),
                       ("nuget.config", NUGET_CONFIG)):
        f = work / file
        if f.exists() and MARKER not in f.read_text(encoding="utf-8", errors="replace"):
            mono_gcbench.fail(f"{f} exists and was not written by this tool")
        f.write_text(text, encoding="utf-8")
    r = subprocess.run(["dotnet", "build", "-c", "Debug", "-o", str(work / "out"), "-nologo", "-v", "q",
                        "-noAutoResponse", "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                        "-p:ImportDirectoryPackagesProps=false"], cwd=work, env=mono_gcbench.CHILD_ENV,
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode:
        errors = sorted({m.group(0) for m in re.finditer(r"error [A-Z]+\d+: [^\[\r\n]*", r.stdout + r.stderr)})
        return None, errors or [(r.stdout + r.stderr).strip()[-400:]]
    return work / "out" / f"{name}.dll", None


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--pack", required=True, type=Path)
    ap.add_argument("--libs-pack", required=True, type=Path)
    ap.add_argument("--libs-rid", choices=("linux-x64", "linux-arm64"),
                    help="the --libs-pack's RID (default: the target's; see mono_qnx_run.py)")
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--build", action="append", help="runtime build folder under --out (repeatable)")
    ap.add_argument("--mode", action="append", choices=("jit", "interp", "main"),
                    help="jit/interp: --regression; main: run the assembly (default JIT optimizations); repeatable")
    ap.add_argument("--test", action="append", help="test file name without .cs (repeatable)")
    ap.add_argument("--timeout", type=int, default=900, help="seconds per test assembly")
    ap.add_argument("--label", default="")
    ap.add_argument("--verbose", action="store_true",
                    help="mono-sgen -v -v: with --regression, names each test as it runs (and logs JIT detail)")
    a = ap.parse_args()
    builds = a.build or [f"mono-qnx-{a.arch}-release", f"mono-qnx-{a.arch}-boehm-release"]
    modes = a.mode or ["jit", "interp"]
    tests = a.test or DEFAULT_TESTS
    if any(not re.fullmatch(r"mono-qnx-[a-z0-9_-]+", b) for b in builds):
        mono_gcbench.fail("--build: a mono-qnx-... folder name")
    if any(not re.match(rf"mono-qnx-{a.arch}(-|$)", b) for b in builds):
        mono_gcbench.fail(f"--build: a mono-qnx-{a.arch}... folder (pass --arch for another architecture)")
    if any(not re.fullmatch(r"[a-z0-9-]+", t) or not (MINI / (f"{t}.il" if t in IL_TESTS else f"{t}.cs")).is_file()
           for t in tests):
        mono_gcbench.fail(f"--test: a test file in {MINI} (without .cs), or one of {IL_TESTS}")
    if not re.fullmatch(r"[a-z0-9-]*", a.label):
        mono_gcbench.fail("--label: lower-case letters, digits and -")

    out = a.out.resolve()
    if out == mono_gcbench.REPO or mono_gcbench.REPO in out.parents:
        mono_gcbench.fail(f"--out must be outside the repository ({out})")
    run_dir = a.out / "regression" / (datetime.datetime.now().strftime("%Y%m%d-%H%M%S") + (f"-{a.label}" if a.label else ""))
    run_dir.mkdir(parents=True, exist_ok=True)
    dlls, helpers, build_errors = {}, [], {}
    work = a.out / "regression-build"
    needs_il = [lib for lib, users in IL_LIBRARIES.items() if any(u in tests for u in users)]
    ilasm = find_ilasm() if needs_il or any(t in IL_TESTS for t in tests) else None
    il_libs = {}
    for lib in needs_il:
        dll, errors = assemble(ilasm, work / "il", lib, library=True)
        if dll:
            il_libs[lib] = dll
            helpers.append(dll)
        else:
            build_errors[lib] = errors
            print(f"assemble {lib}: FAILED\n  " + "\n  ".join(errors), flush=True)
    if any(t in IL_TESTS for t in tests):
        dll, errors = build(work / "TestDriver", "TestDriver", kind="Library", sources=SUPPORT)
        if dll:
            helpers.append(dll)
        else:
            build_errors["TestDriver"] = errors
            print("build TestDriver: FAILED\n  " + "\n  ".join(errors[:5]), flush=True)
    for t in tests:
        if t in IL_TESTS:
            dll, errors = assemble(ilasm, work / "il", t, library=False)
        else:
            refs = [il_libs[lib] for lib, users in IL_LIBRARIES.items() if t in users and lib in il_libs]
            dll, errors = build(work / t, t, references=refs)
        if dll:
            dlls[t] = dll
        else:
            build_errors[t] = errors
            print(f"build {t}: FAILED\n  " + "\n  ".join(errors[:5]), flush=True)
    rev = subprocess.run(["git", "-C", str(mono_gcbench.REPO / "ext" / "runtime"), "rev-parse", "HEAD"],
                         capture_output=True, text=True).stdout.strip()
    files = [a.out / b / "out" / "bin" / "mono-sgen" for b in builds]
    files.append(a.out / f"native-qnx-{a.arch}" / "System.Native" / "libSystem.Native.so")
    rid = {"x86_64": "x64", "aarch64": "arm64"}[a.arch]
    files.append(a.pack / "runtimes" / f"android-{rid}" / "native" / "System.Private.CoreLib.dll")
    dirty = subprocess.run(["git", "-C", str(mono_gcbench.REPO / "ext" / "runtime"), "status", "--porcelain"],
                           capture_output=True, text=True).stdout.strip() != ""
    files += list(dlls.values()) + helpers + ([ilasm] if ilasm else [])
    meta = dict(host=a.host, arch=a.arch, libs_rid=a.libs_rid or f"linux-{rid}", builds=builds, modes=modes,
                tests=tests, runtime_rev=rev, runtime_dirty=dirty, build_errors=build_errors,
                hashes={str(p.relative_to(a.out) if a.out.resolve() in p.resolve().parents else p.name):
                        mono_gcbench.sha256(p) for p in files if p.is_file()})

    rows, failed = [], len(build_errors)
    for b in builds:
        staged = False
        for mode in modes:
            opts = ((["--interpreter"] if mode == "interp" else []) + (["-v", "-v"] if a.verbose else [])
                    + ([] if mode == "main" else ["--regression"]))
            for t, dll in dlls.items():
                cmd = [sys.executable, "-I", str(mono_gcbench.REPO / "tools" / "mono_qnx_run.py"), "--host", a.host,
                       "--known-hosts", str(a.known_hosts), "--pack", str(a.pack), "--libs-pack", str(a.libs_pack),
                       *(["--libs-rid", a.libs_rid] if a.libs_rid else []), "--arch", a.arch,
                       "--out", str(a.out), "--build", b, *(f"--exclude={g}" for g in mono_eintr.EXCLUDE),
                       "--app", str(dll), *(f"--app-file={d}" for d in [*dlls.values(), *helpers] if d != dll),
                       "--timeout", str(a.timeout), *(f"--env={e}" for e in mono_eintr.RUN_ENV),
                       *(["--no-stage"] if staged else []), "--", *opts]
                r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
                text = r.stdout + r.stderr
                staged = staged or "[exit=" in text
                tag = f"{b}-{mode}-{t}"
                (run_dir / f"{tag}.txt").write_text(text, encoding="utf-8")
                exit_code = re.search(r"\[exit=(\d+)\]", text)
                if mode == "main":
                    m = MAIN_RESULT.search(text)
                    counts = (int(m.group(1)), int(m.group(2))) if m else None
                    bad = sorted(set(MAIN_FAILED.findall(text)))
                else:
                    m = OVERALL.search(text)
                    counts = (int(m.group(1)), int(m.group(2) or 0)) if m else None
                    bad = sorted({f"{n} ({kind})" for n, kind in FAILED_TEST.findall(text)})
                row = dict(build=b, mode=mode, test=t, exit=int(exit_code.group(1)) if exit_code else None,
                           tests=counts[0] if counts else None, failed=counts[1] if counts else None, failures=bad)
                rows.append(row)
                # A pass needs tests that ran, none failed, and a clean exit (a crash at shutdown fails it too).
                ok = counts is not None and row["tests"] > 0 and row["failed"] == 0 and row["exit"] == 0
                failed += not ok
                status = (f"{row['tests']} test runs, " + ("all pass" if ok else f"{row['failed']} failed, exit {row['exit']}")
                          if counts else f"no results (exit {row['exit']}): " + " | ".join(text.strip().splitlines()[-3:]))
                print(f"{tag}: {status}" + ("".join(f"\n    {x}" for x in bad[:10]) if bad else ""), flush=True)
    (run_dir / "run.json").write_text(json.dumps(dict(meta, rows=rows), indent=1), encoding="utf-8")
    print(f"results in {run_dir}")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
