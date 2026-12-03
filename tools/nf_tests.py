"""Build nanoFramework CoreLibrary's unit-test suites from source and run them on a QNX target over SSH.

Usage:
  python -I tools/nf_tests.py build --corelib DIR [--work DIR] [--mdp DLL] [--suite NAME ...]
  python -I tools/nf_tests.py run --host IP --known-hosts FILE [--identity KEY] [--work DIR] [--nanoclr DIR]
                                  [--timeout S] [--heap BYTES] [--env NANOCLR_NAME=VALUE ...] [--baseline JSON]
                                  [--suite NAME ...]

build: reads each .nfproj under ext/CoreLibrary/Tests (pinned submodule) and compiles the same sources with the
  .NET SDK's Roslyn against the shipped mscorlib.dll (--corelib: a nanoFramework.CoreLibrary package's
  lib/netnano1.0 folder holding mscorlib.dll and mscorlib.pe), then converts each assembly with the .NET 10
  MetadataProcessor (--mdp, default: the Release build in ext/metadata-processor). The .nfproj format needs
  nanoFramework's Visual Studio project system, so SDK-style projects are generated instead, as XML trees with
  every value validated or escaped: nothing from the third-party project files is evaluated as MSBuild.
  Unknown items, properties or imports stop the build. Parent-folder Directory.Build.* files are not imported
  and nothing is restored from NuGet. Compiled as Debug with DEBUG;TRACE and C# 13 where a project names no
  version (or names default/latest), matching CoreLibrary's own language version.
run: copies the runner (--nanoclr: a posix nanoCLR build dir with bin/ and lib/) and the .pe files to
  /tmp/qclr-nftests on the target (SSH key --identity, default ~/.ssh/qflat_qnx_vm; host keys pinned by
  --known-hosts), runs each suite as mscorlib + TestFramework + suite + launcher, killed after --timeout
  seconds (--heap and --env set NANOCLR_* environment variables for the runner), and parses the launcher's "Test passed|failed|skipped,<name>,<detail>" lines. Per-suite logs and
  results.json go to <work>/results, with the run's runner, --heap and --env in run.json beside it; with
  --suite, results are merged into an existing results.json.
  Suite status: ran (exit 0 and an "Exiting." line), no-results (ran, but printed no test lines; upstream's
  NFUnitTestRecords has none), incomplete (non-zero exit or no exit marker), timeout, or ssh-error (ssh
  exit 255 with no exit marker). --baseline must be a saved copy, not the results.json being written.
Exit codes: 2 for setup errors. Without --baseline, 0 only when no test failed and every suite ran (so a full
  run that includes NFUnitTestRecords exits 1). With --baseline, 0 unless something regressed against it: a
  test newly failing or missing, or a suite whose status got worse.
"""
import argparse, json, os, re, shlex, shutil, subprocess, sys, tempfile
import xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
TESTS = REPO / "ext" / "CoreLibrary" / "Tests"
DEFAULT_MDP = (REPO / "ext" / "metadata-processor" / "MetadataProcessor.Console.Net" / "bin" / "Release" / "net10.0"
               / "nanoFramework.Tools.MetadataProcessor.dll")
DEFAULT_NANOCLR = REPO / "ext" / "nf-interpreter" / "build" / "posix-qnx-x86_64"
DEFAULT_WORK = Path(tempfile.gettempdir()) / "qclr-nftests"
NS = "{http://schemas.microsoft.com/developer/msbuild/2003}"
FRAMEWORK = ("TestFramework", "UnitTestLauncher")  # built first, in this order
ALLOWED_ITEMS = {"Compile", "ProjectReference", "ProjectCapability", "None"}
ALLOWED_PROPS = {"AppDesignerFolder", "AssemblyName", "AssemblyOriginatorKeyFile", "Configuration", "DelaySign",
                 "FileAlignment", "IsCodedUITest", "IsTestProject", "LangVersion", "NanoFrameworkProjectSystemPath",
                 "OutputType", "Platform", "ProjectGuid", "ProjectTypeGuids", "RootNamespace", "SignAssembly",
                 "SonarQubeExclude", "TargetFrameworkVersion", "TestProjectType"}
NF_IMPORTS = {f"$(NanoFrameworkProjectSystemPath){n}" for n in
              ("NFProjectSystem.Default.props", "NFProjectSystem.props", "NFProjectSystem.CSharp.targets")}
SHARED_PROPS = {"MSBuildAllProjects", "HasSharedItems", "SharedGUID", "Import_RootNamespace"}  # in .projitems
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.-]*")  # suite folders, assembly names, references; no leading '-'
LANG = re.compile(r"\d+(\.\d+)?")
LANG_VERSION = "13.0"
RESULT = re.compile(r"^Test (passed|failed|skipped),([^,]*),(.*)$")
REMOTE = "/tmp/qclr-nftests"
WORK_MARKER = "<!-- written by QCLR tools/nf_tests.py -->"
STATUS_RANK = {"ran": 0, "no-results": 1, "incomplete": 2, "timeout": 3, "ssh-error": 4, None: 5}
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


def parse_xml(path):
    try:
        return ET.parse(path).getroot()
    except ET.ParseError as e:
        fail(f"{path}: {e}")


def win_path(base, include, where):
    if not include:
        fail(f"{where}: item without Include")
    return (base / include.replace("\\", "/")).resolve()


def read_project(nfproj):
    """Validated assembly name, output type, language version, key file, sources and referenced projects."""
    root, base, where = parse_xml(nfproj), nfproj.parent, nfproj.name
    props = {}
    for group in root.iter(NS + "PropertyGroup"):
        for p in group:
            tag = p.tag.replace(NS, "")
            if tag not in ALLOWED_PROPS:
                fail(f"{where}: unsupported property <{tag}>")
            if tag in props:  # MSBuild would take the last, under Conditions we don't evaluate
                fail(f"{where}: property <{tag}> set more than once")
            props[tag] = (p.text or "").strip()
    sources, refs = [], []
    for item in (i for g in root.iter(NS + "ItemGroup") for i in g):
        tag, inc = item.tag.replace(NS, ""), item.get("Include")
        if tag not in ALLOWED_ITEMS:
            fail(f"{where}: unsupported item <{tag} Include={inc!r}>")
        if tag == "Compile":
            sources.append(win_path(base, inc, where))
        elif tag == "ProjectReference":
            refs.append(checked_name(Path((inc or "").replace("\\", "/")).stem, f"{where}: project reference"))
    for imp in root.iter(NS + "Import"):
        proj = imp.get("Project") or ""
        if proj in NF_IMPORTS:
            continue
        if not proj.endswith(".projitems") or "$(" in proj:
            fail(f"{where}: unsupported import {proj!r}")
        sources += read_shared_items(win_path(base, proj, where))
    assembly = checked_name(props.get("AssemblyName"), f"{where}: AssemblyName")
    lang = props.get("LangVersion") or LANG_VERSION
    lang = LANG_VERSION if lang in ("default", "latest") else lang
    if not LANG.fullmatch(lang):
        fail(f"{where}: LangVersion {lang!r}")
    key = None
    if props.get("SignAssembly") == "true":
        if not props.get("AssemblyOriginatorKeyFile"):
            fail(f"{where}: SignAssembly without a key file")
        key = win_path(base, props["AssemblyOriginatorKeyFile"], where)
    missing = [s for s in sources + ([key] if key else []) if not s.is_file()]
    if missing:
        fail(f"{where}: missing {missing[0]}")
    return dict(name=nfproj.parent.name, assembly=assembly, exe=props.get("OutputType") == "Exe", lang=lang,
                key=key, sources=sources, refs=[r for r in refs if r != "CoreLibrary"],
                test=props.get("IsTestProject", "").lower() == "true")


def read_shared_items(projitems):
    root, sources = parse_xml(projitems), []
    for group in root.iter(NS + "PropertyGroup"):
        for p in group:
            if p.tag.replace(NS, "") not in SHARED_PROPS:
                fail(f"{projitems.name}: unsupported property <{p.tag.replace(NS, '')}>")
    for item in (i for g in root.iter(NS + "ItemGroup") for i in g):
        tag, inc = item.tag.replace(NS, ""), item.get("Include") or ""
        if tag != "Compile" or not inc.startswith("$(MSBuildThisFileDirectory)") or "$(" in inc[2:]:
            fail(f"{projitems.name}: unsupported item <{tag} Include={inc!r}>")
        sources.append(win_path(projitems.parent, inc.replace("$(MSBuildThisFileDirectory)", "", 1), projitems.name))
    return sources


def csproj(p, refs):
    """The generated project as an XML tree; every path is MSBuild-escaped and ElementTree escapes the XML."""
    proj = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    group = ET.SubElement(proj, "PropertyGroup")
    props = dict(OutputType="Exe" if p["exe"] else "Library", TargetFramework="net10.0", AssemblyName=p["assembly"],
                 LangVersion=p["lang"], NoStdLib="true", NoConfig="true", DisableImplicitFrameworkReferences="true",
                 GenerateAssemblyInfo="false", GenerateTargetFrameworkAttribute="false",
                 RuntimeMetadataVersion="v4.0.30319", ImplicitUsings="disable", Nullable="disable",
                 DefineConstants="DEBUG;TRACE", Optimize="false", UseAppHost="false",
                 GenerateRuntimeConfigurationFiles="false", EnableDefaultCompileItems="false", Deterministic="true",
                 OutDir="bin/")
    if p["key"]:
        props.update(SignAssembly="true", AssemblyOriginatorKeyFile=msbuild_escape(str(p["key"])))
    for k, v in props.items():
        ET.SubElement(group, k).text = v
    items = ET.SubElement(proj, "ItemGroup")
    for s in p["sources"]:
        ET.SubElement(items, "Compile", Include=msbuild_escape(str(s)), Link=msbuild_escape(s.name))
    for name, dll in refs.items():
        ET.SubElement(ET.SubElement(items, "Reference", Include=name), "HintPath").text = msbuild_escape(str(dll))
    ET.indent(proj)
    return ET.tostring(proj, encoding="unicode") + "\n"


def run_tool(args, cwd):
    return subprocess.run(args, cwd=cwd, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          env=CHILD_ENV)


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


def build(a):
    work = check_work(a.work)
    for f in ("mscorlib.dll", "mscorlib.pe"):
        if not (a.corelib / f).is_file():
            fail(f"--corelib has no {f}")
    if not a.mdp.is_file():
        fail(f"MetadataProcessor not found: {a.mdp}")
    head = run_tool(["git", "-C", str(TESTS.parent), "rev-parse", "HEAD"], REPO).stdout.strip()
    print(f"CoreLibrary sources at {head or '?'}")
    projects = {checked_name(p.parent.name, "suite folder"): p for p in sorted(TESTS.glob("*/*.nfproj"))}
    info = {n: read_project(p) for n, p in projects.items()}
    for n, p in info.items():
        if missing := [r for r in p["refs"] if r not in projects]:
            fail(f"{n}: references unknown project {missing[0]}")
    # Helpers are the non-test libraries suites reference (e.g. a second assembly for reflection tests). They are
    # built before their users into pe/helpers, so run's NFUnitTest*.pe glob never takes one for a suite.
    all_suites = [n for n in projects if n not in FRAMEWORK and info[n]["test"]]
    unknown = set(a.suite or ()) - set(all_suites)
    if unknown:
        fail(f"unknown suite(s): {', '.join(sorted(unknown))}")
    suites = [n for n in all_suites if not a.suite or n in a.suite]

    def helpers_of(name, seen=()):
        """The helper projects a project needs, dependencies first."""
        if name in seen:
            fail(f"project reference cycle through {name}")
        out = []
        for r in info[name]["refs"]:
            if r not in FRAMEWORK and not info[r]["test"]:
                out += [h for h in helpers_of(r, (*seen, name)) + [r] if h not in out]
        return out

    deps = {n: helpers_of(n) for n in suites}
    helpers = [h for n in suites for h in deps[n]]
    helpers = [h for i, h in enumerate(helpers) if h not in helpers[:i]]
    pe_dir = work / "pe"
    (pe_dir / "helpers").mkdir(parents=True, exist_ok=True)
    if not a.suite:  # a full build leaves no suite from an earlier build behind
        for old in [*pe_dir.glob("NFUnitTest*.p*"), *(pe_dir / "helpers").glob("*.p*")]:
            old.unlink()
    (work / "nuget.config").write_text(f'<?xml version="1.0" encoding="utf-8"?>\n{WORK_MARKER}\n<configuration>\n'
                                       '  <packageSources>\n    <clear />\n  </packageSources>\n</configuration>\n',
                                       encoding="utf-8")
    shutil.copy(a.corelib / "mscorlib.pe", pe_dir / "mscorlib.pe")
    dlls = {"mscorlib": a.corelib / "mscorlib.dll"}  # assembly name -> built dll, for references and load hints
    failed = []
    for name in list(FRAMEWORK) + helpers + suites:
        p = info[name]
        ref_names = [info[r]["assembly"] for r in p["refs"]]
        if absent := [r for r in ref_names if r not in dlls]:
            print(f"FAIL {name}: its reference {absent[0]} did not build")
            failed.append(name)
            continue
        refs = {"mscorlib": dlls["mscorlib"], **{n: dlls[n] for n in ref_names}}
        target = (pe_dir / f"{p['assembly']}.pe" if name in FRAMEWORK else
                  pe_dir / "helpers" / f"{p['assembly']}.pe" if name in helpers else pe_dir / f"{name}.pe")
        for old in (target, target.with_suffix(".pdbx")):  # never leave a stale .pe for run to pick up
            old.unlink(missing_ok=True)
        out = work / "build" / name
        shutil.rmtree(out, ignore_errors=True)
        out.mkdir(parents=True)
        (out / f"{name}.csproj").write_text(csproj(p, refs), encoding="utf-8")
        r = run_tool(["dotnet", "build", str(out / f"{name}.csproj"), "-nologo", "-v", "q", "-c", "Debug",
                      "-noAutoResponse", "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                      "-p:ImportDirectoryPackagesProps=false"], work)
        dll = out / "bin" / f"{p['assembly']}.dll"
        if r.returncode or not dll.is_file():
            errors = sorted({l.strip() for l in r.stdout.splitlines() if ": error " in l})
            print(f"FAIL compile {name}: {len(errors)} error(s)\n  " + "\n  ".join(e[-220:] for e in errors[:5]))
            failed.append(name)
        else:
            hints = [x for n, d in refs.items() for x in ("-loadHints", n, str(d))]
            r = run_tool(["dotnet", str(a.mdp), *hints, "-parse", str(dll), "-compile", str(target), "false"], work)
            if r.returncode or not target.is_file():
                print(f"FAIL metadata-processor {name} (exit {r.returncode}): {(r.stdout + r.stderr).strip()[-400:]}")
                failed.append(name)
            else:
                dlls[p["assembly"]] = dll
                print(f"ok   {name} -> {target.name} ({target.stat().st_size} bytes)")
        if name in FRAMEWORK and name in failed:
            fail("the test framework itself did not build")
    # the helper .pe files each suite loads before itself, read by run
    manifest = pe_dir / "helpers.json"
    known = load_json(manifest) if a.suite and manifest.exists() else {}
    known.update({n: [f"{info[h]['assembly']}.pe" for h in deps[n]] for n in suites})
    manifest.write_text(json.dumps(known, indent=1), encoding="utf-8")
    built = [n for n in suites if n not in failed]
    print(f"built {len(built)}/{len(suites)} suites ({len(helpers)} helper libraries) into {pe_dir}")
    return 1 if failed else 0


def run(a):
    work = check_work(a.work)
    pe_dir = work / "pe"
    framework = [pe_dir / "mscorlib.pe", pe_dir / "nanoFramework.TestFramework.pe", pe_dir / "UnitTestLauncher.pe"]
    available = {checked_name(p.stem, "suite"): p for p in sorted(pe_dir.glob("NFUnitTest*.pe"))}
    unknown = set(a.suite or ()) - set(available)
    if unknown:
        fail(f"no built suite {', '.join(sorted(unknown))}; run build first")
    suites = [p for n, p in available.items() if not a.suite or n in a.suite]
    manifest = pe_dir / "helpers.json"
    suite_helpers = load_json(manifest) if manifest.exists() else {}
    helper_names = sorted({checked_name(h, "helper") for s in suites for h in suite_helpers.get(s.stem, [])})
    helper_pes = [pe_dir / "helpers" / h for h in helper_names]
    runner, lib = a.nanoclr / "bin" / "nanoFramework.nanoCLR.test", a.nanoclr / "lib" / "nanoFramework.nanoCLR.so"
    missing = [p for p in framework + helper_pes + [runner, lib, a.identity, a.known_hosts] if not p.is_file()]
    if missing or not suites:
        fail(f"missing {missing[0] if missing else 'suites; run build first'}")
    if re.search(r"\s", a.known_hosts.as_posix()):  # ssh splits UserKnownHostsFile on whitespace; quotes are refused
        fail("--known-hosts path must not contain whitespace")
    ssh = ["-F", "/dev/null", "-i", str(a.identity), "-o", "IdentitiesOnly=yes",
           "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o", "StrictHostKeyChecking=yes",
           "-o", "ConnectTimeout=10", "-o", "BatchMode=yes"]

    def sh(cmd, timeout=60):
        return subprocess.run(["ssh", *ssh, "-l", "root", "--", a.host, cmd], capture_output=True, text=True,
                              encoding="utf-8", errors="replace", timeout=timeout)

    remote = shlex.quote(REMOTE)
    try:
        r = sh(f"rm -rf {remote} && mkdir {remote}")  # our own scratch folder on the target
        if r.returncode:
            fail(f"ssh setup failed (exit {r.returncode}): {r.stderr.strip()[-300:]}")
        r = subprocess.run(["scp", "-q", *ssh, "--",
                            *(p.as_posix() for p in [runner, lib, *framework, *helper_pes, *suites]),
                            "root" + "@" + f"{a.host}:{REMOTE}/"], capture_output=True, text=True, encoding="utf-8",
                           errors="replace")
        if r.returncode:
            fail(f"scp failed (exit {r.returncode}): {r.stderr.strip()[-300:]}")
        if sh(f"chmod +x {remote}/nanoFramework.nanoCLR.test").returncode:
            fail("chmod on the target failed")
    except subprocess.TimeoutExpired:
        fail("ssh setup timed out")
    results_dir = work / "results"
    results_dir.mkdir(parents=True, exist_ok=True)
    results_file = results_dir / "results.json"
    baseline = None
    if a.baseline:  # read before the run: results.json is rewritten after every suite
        if a.baseline.resolve() == results_file.resolve():
            fail("--baseline must not be the results.json this run writes; save a copy first")
        baseline = load_json(a.baseline)
    results = load_json(results_file) if a.suite and results_file.exists() else {}
    env = f"NANOCLR_HEAP_SIZE={int(a.heap)} " if a.heap else ""
    for item in a.env or ():
        name, sep, value = item.partition("=")
        if not sep or not re.fullmatch(r"NANOCLR_[A-Z0-9_]+", name):
            fail(f"--env {item!r}: expected NANOCLR_<NAME>=VALUE")
        env += f"{name}={shlex.quote(value)} "
    # Recorded beside results.json so a stress or experimental run is never mistaken for a plain one.
    (results_dir / "run.json").write_text(json.dumps(
        {"nanoclr": str(a.nanoclr.resolve()), "heap": a.heap, "env": a.env or [], "suites": a.suite or "all"},
        indent=1), encoding="utf-8")
    for suite in suites:
        pes = " ".join(shlex.quote(n) for n in ("mscorlib.pe", "nanoFramework.TestFramework.pe",
                                               *suite_helpers.get(suite.stem, []), suite.name, "UnitTestLauncher.pe"))
        cmd = (f"cd {remote} && {env}LD_LIBRARY_PATH=. timeout -s KILL {int(a.timeout)} ./nanoFramework.nanoCLR.test "
               f"{pes} 2>&1; rc=$?; echo; echo \"[exit $rc]\"")  # newline first: output may end mid-line
        try:
            r = sh(cmd, a.timeout + 60)
            out, rc = r.stdout, r.returncode
        except subprocess.TimeoutExpired as e:  # e.stdout is bytes even with text=True
            partial = e.stdout or b""
            out, rc = partial.decode("utf-8", "replace") if isinstance(partial, bytes) else partial, None
        (results_dir / f"{suite.stem}.log").write_text(out, encoding="utf-8")
        lines = [l.rstrip("\r") for l in out.splitlines()]
        tests = {m.group(2): {"result": m.group(1), "detail": m.group(3)} for m in map(RESULT.match, lines) if m}
        codes = re.findall(r"^\[exit (\d+)\]$", "\n".join(lines), re.M)
        exit_code = int(codes[-1]) if codes else None
        if exit_code is None:
            status = "timeout" if rc is None else "ssh-error" if rc == 255 else "incomplete"
        elif exit_code == 137:
            status = "timeout"
        elif exit_code != 0 or "Exiting." not in lines:
            status = "incomplete"
        else:
            status = "ran" if tests else "no-results"
        results[suite.stem] = {"status": status, "exit": exit_code, "tests": tests}
        results_file.write_text(json.dumps(results, indent=1), encoding="utf-8")  # after every suite
        counts = {k: sum(t["result"] == k for t in tests.values()) for k in ("passed", "failed", "skipped")}
        print(f"{suite.stem:32} {status:10} passed={counts['passed']:4} failed={counts['failed']:3} "
              f"skipped={counts['skipped']:3}", flush=True)
    ran = {s.stem: results[s.stem] for s in suites}
    total = {k: sum(t["result"] == k for s in ran.values() for t in s["tests"].values())
             for k in ("passed", "failed", "skipped")}
    bad = [s for s, v in ran.items() if v["status"] != "ran"]
    print(f"total: {total}, suites not completing: {bad or 'none'}; results in {results_file}")
    if baseline is not None:
        return 1 if compare({s: baseline.get(s, {}) for s in ran}, ran) else 0
    return 0 if total["failed"] == 0 and not bad else 1


def load_json(path):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as e:
        fail(f"cannot read {path}: {e}")


def compare(old, new):
    """Print differences; return the regressions: a test that now fails or has gone missing (unless it already
    failed), and a suite whose status got worse. A suite absent from the baseline is compared as if it had run."""
    changes, regressions = [], []
    for suite in sorted(new):
        o, n = old.get(suite, {}), new[suite]
        if o.get("status") != n.get("status"):
            line = f"{suite}: {o.get('status')} -> {n.get('status')}"
            changes.append(line)
            if STATUS_RANK.get(n.get("status"), 5) > STATUS_RANK.get(o.get("status") or "ran", 5):
                regressions.append(line)
        ot, nt = o.get("tests", {}), n.get("tests", {})
        for t in sorted(set(ot) | set(nt)):
            before, after = ot.get(t, {}).get("result"), nt.get(t, {}).get("result")
            if before != after:
                line = f"{suite} {t}: {before} -> {after}"
                changes.append(line)
                if after in ("failed", None) and before != "failed":
                    regressions.append(line)
    print("changes against baseline:", *(changes or ["none"]), sep="\n  ")
    print(f"regressions: {len(regressions)}")
    return regressions


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    b = sub.add_parser("build")
    b.add_argument("--corelib", type=Path, required=True)
    b.add_argument("--mdp", type=Path, default=DEFAULT_MDP)
    r = sub.add_parser("run")
    r.add_argument("--host", required=True)
    r.add_argument("--known-hosts", type=Path, required=True)
    r.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    r.add_argument("--nanoclr", type=Path, default=DEFAULT_NANOCLR)
    r.add_argument("--timeout", type=int, default=600, help="seconds per suite (NFUnitTestThread needs ~4 min)")
    r.add_argument("--heap", type=int, help="NANOCLR_HEAP_SIZE in bytes")
    r.add_argument("--env", action="append", metavar="NANOCLR_NAME=VALUE",
                   help="extra environment variable for the runner (repeatable), e.g. NANOCLR_GC_BARRIER_STRESS=1")
    r.add_argument("--baseline", type=Path)
    for p in (b, r):
        p.add_argument("--work", type=Path, default=DEFAULT_WORK)
        p.add_argument("--suite", action="append", help="limit to this suite (repeatable)")
    a = ap.parse_args()
    if not TESTS.is_dir():
        fail(f"{TESTS} not found; run: git submodule update --init --recursive ext/CoreLibrary")
    sys.exit(build(a) if a.cmd == "build" else run(a))


if __name__ == "__main__":
    main()
