"""Check QCLR's MSBuild project SDK, src/QClr.Sdk (ADR 0005 stage 0), by building fixture projects against it.

Usage: python -I tools/qclr_sdk_test.py [--corelib DIR] [--mdp DIR] [--interpreter-build DIR] [--work DIR]

  --corelib            mscorlib.dll, .pe and .pdbx (tools/nf_corelib_build.py's output)
  --mdp                the .NET 10 MetadataProcessor build folder, packed into the SDK
  --interpreter-build  the nf-interpreter build folder whose native_assemblies.json is packed into the SDK (the one
                       QCLR ships, with QClr.Qnx and QClr.Device; default build/posix-qnx-x86_64-ipc)
  --work               scratch folder outside the repository; emptied first (only if this tool created it)

Setup, all in --work and from a local feed only (nuget.config clears every source; nothing comes from nuget.org):
packs QClr.Sdk at a unique version (0.1.0-test.<timestamp>), so no cached SDK is used; packs a CoreLibrary-like
package (lib/netnano1.0/mscorlib.*), a meta package depending on it for netnano1.0, a "net472 too" variant shaped
like nanoFramework.CoreLibrary, and a package whose lib/netnano1.0 has a .dll and no .pe; pins the SDK in global.json
(fixtures say Sdk="QClr.Sdk"); builds a baseline nfdebug.pe from tests/nfdebug/DebugTarget.cs the way
tools/nf_debug_test.py does (net10.0 + NoStdLib, MDP by hand).

Checks, one "[SDK] check <name>: ok|FAIL ..." line each:
  pack             the package holds the SDK files, MDP (no .exe apphost) and the interpreter's native_assemblies.json;
                   licence expression "MIT AND Unlicense"; every MDP file matches a NOTICE.md table row
  pack-refused     packing with a manifest that lacks QClr.Qnx fails with the SDK's message
  pack-dev-version packing with no -p:Version gives QClr.Sdk.<x.y.z>-dev.<UTC yyyyMMddHHmmss>.nupkg
  nano             netnano1.0 Exe: no warnings; nfdebug.pe identical to the baseline; .pdbx; mscorlib.pe/.pdbx beside it
  both             netnano1.0;net10.0 with the CoreLibrary reference conditioned on QClrRuntime: no warnings; the .pe
                   identical to the baseline; net10.0 has nfdebug.dll and runtimeconfig.json and no .pe
  deployfiles-outer  QClrGetDeployFiles on the two-framework project's outer build returns its netnano1.0 .pe files
  deployfiles-mono QClrGetDeployFiles on a net10.0-only project fails with QCLR1002
  root-props       nano and both under a copy of the repo's Directory.Build.props: no warnings, lock files written,
                   .pe identical; LangVersion 13.0 and Nullable disable for both frameworks despite preview/enable
  symbols          NETNANOFRAMEWORK and NANOFRAMEWORK_1_0 defined for netnano1.0 only
  capability       ProjectCapability QClr for both frameworks
  errors.*         builds that must fail with exactly one error code: QCLR1000 (net472), QCLR1001 (QClrRuntime=mono in
                   a two-framework project), NU1701 (the net472-too package unconditional), QCLR1010 (missing
                   QClrMetadataProcessor), QCLR1011 (a QClrMetadataProcessor that isn't MDP), QCLR1012 (a package
                   .dll without a .pe), QCLR1030 (missing QClrNativeManifest), QCLR1031 (a manifest naming an assembly
                   twice with different hashes), QCLR1032/1033/1034/1035 (crafted .pe headers, and a QClrDeployFile
                   that doesn't exist); QCLR1012 again with QClrSkipInterpreterCheck=true (it doesn't skip that);
                   these must succeed: a crafted QClr.Device.pe with the manifest's hash, the NFMRK1 fixture with
                   QClrSkipInterpreterCheck=true, and the NU1701 project with QClrAllowNetFrameworkPackages=true
                   (NU1701 back to a warning)
  projectref       App -> Lib ProjectReference: Lib's .pe/.pdbx in App's output; QClrGetDeployFiles returns exactly
                   mscorlib.pe, SpikeLib.pe and SpikeApp.pe there
  release          the same in Release, with Debug.WriteLine kept (DEBUG defined by the App)
  deployfiles-outer-projectref  a netnano1.0;net10.0 App with a nanoCLR-only ProjectReference to the Lib:
                   Build;QClrGetDeployFiles on the outer build returns mscorlib.pe, SpikeLib.pe and SpikeBothApp.pe from
                   bin/Debug/netnano1.0; Lib's QClrMetadataProcessor appears once in the log (not built twice); no
                   _QClrDeployFilesFromOuterBuild
  incremental      a rebuild skips QClrMetadataProcessor for both projects and still runs QClrCheckInterpreter; after
                   deleting SpikeApp.pe, or only SpikeApp.pdbx, MDP runs for the App only and the file comes back
  clean            -t:Clean removes the App's .pe and .pdbx

Every dotnet command's output is saved under --work/logs. Exits 1 unless every check passed.
"""
import argparse, datetime, fnmatch, json, os, re, shutil, stat, struct, subprocess, sys, tempfile, time, zipfile
import xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
SDK_DIR = REPO / "src" / "QClr.Sdk"
SDK_PROJ = SDK_DIR / "QClr.Sdk.csproj"
NOTICE = SDK_DIR / "NOTICE.md"
ROOT_PROPS = REPO / "Directory.Build.props"
TEST = REPO / "tests" / "nfdebug" / "DebugTarget.cs"
DEFAULT_CORELIB = Path(tempfile.gettempdir()) / "qclr-corelib"  # tools/nf_corelib_build.py's output
DEFAULT_MDP = REPO / "ext" / "metadata-processor" / "MetadataProcessor.Console.Net" / "bin" / "Release" / "net10.0"
DEFAULT_INTERPRETER = REPO / "ext" / "nf-interpreter" / "build" / "posix-qnx-x86_64-ipc"
DEFAULT_WORK = Path(tempfile.gettempdir()) / "qclr-sdktest"
MDP_DLL = "nanoFramework.Tools.MetadataProcessor.dll"
MDP_IN_PACKAGE = "Sdk/tools/MetadataProcessor/"
MARKER_FILE = ".qclr-sdktest"  # --work is emptied only when it holds this (or is empty)
NANO, NET = "netnano1.0", "net10.0"
PKG_VERSION = "0.0.1"
CORELIB_PKG, META_PKG, NET472_PKG, NOPE_PKG = ("QClr.Test.CoreLibrary", "QClr.Test.Meta", "QClr.Test.CoreLibraryNet472",
                                              "QClr.Test.NoPe")
NOPE_ASSEMBLY = "QClr.SdkTest.NoPe"
NANOCLR_ONLY = "'$(QClrRuntime)' == 'nanoclr'"
LICENSE = "MIT AND Unlicense"
REFUSED_TEXT = "lacks QClr.Qnx or QClr.Device"
# CLR_RECORD_ASSEMBLY (nanoCLR_Types.h): marker[8] at 0, nativeContractHash u32 at 0x14, stringTableVersion u16 at 0x22
PE_MARKER, PE_HASH, PE_STRINGS = 0, 0x14, 0x22
WARNING = re.compile(r":\s*warning\s*([A-Za-z]*[0-9]*)\s*:")
ERROR_CODE = re.compile(r":\s*error\s*([A-Za-z]*[0-9]*)\s*:")
EXPECTED = 33  # 3 pack, nano, both, 2 deployfiles, root-props, symbols, capability, 18 errors.*, projectref, release,
#                deployfiles-outer-projectref, incremental, clean

MAIN_CS = """namespace QClr.SdkTest
{
    public static class Program
    {
        public static void Main() { }
    }
}
"""
SYMBOLS_NANO_CS = """#if !NETNANOFRAMEWORK
#error NETNANOFRAMEWORK is not defined for netnano1.0
#endif
#if !NANOFRAMEWORK_1_0
#error NANOFRAMEWORK_1_0 is not defined for netnano1.0
#endif
""" + MAIN_CS
SYMBOLS_NET_CS = """#if NETNANOFRAMEWORK
#error NETNANOFRAMEWORK is defined for net10.0
#endif
#if NANOFRAMEWORK_1_0
#error NANOFRAMEWORK_1_0 is defined for net10.0
#endif
""" + MAIN_CS
NOPE_CS = """namespace QClr.SdkTest
{
    public static class NoPe
    {
        public static int Answer() => 42;
    }
}
"""
LIB_CS = """namespace SpikeLib
{
    public static class Greeter
    {
        public static string Greet(string name) => "hello " + name;
    }
}
"""
APP_TEXT = "[SPIKE] "
APP_CS = """using System.Diagnostics;

namespace SpikeApp
{
    public static class Program
    {
        public static void Main() => Debug.WriteLine("%s" + SpikeLib.Greeter.Greet("qnx"));
    }
}
""" % APP_TEXT
BOTH_APP_CS = """using System.Diagnostics;

namespace SpikeBothApp
{
    public static class Program
    {
        public static void Main()
        {
#if NETNANOFRAMEWORK
            Debug.WriteLine("%s" + SpikeLib.Greeter.Greet("qnx"));
#endif
        }
    }
}
""" % APP_TEXT


def fail(msg):
    sys.exit(f"qclr_sdk_test: {msg}")


class Checks:
    def __init__(self):
        self.results = []

    def __call__(self, name, problems):
        ok = not problems
        self.results.append((name, ok))
        print(f"[SDK] check {name}: " + ("ok" if ok else "FAIL " + "; ".join(problems)), flush=True)
        return ok


class Result:
    def __init__(self, rc, out, log):
        self.rc, self.out, self.log = rc, out, log
        self.warnings = sorted({re.sub(r"\s*\[[^\]]*\]\s*$", "", line.strip()) for line in out.splitlines()
                                if WARNING.search(line)})
        self.warning_codes = sorted(set(WARNING.findall(out)))
        self.errors = sorted(set(ERROR_CODE.findall(out)))

    def json(self):
        """The -getProperty/-getItem/-getTargetResult document: the last one, since a -v:d log before it has braces."""
        starts = [m.start() for m in re.finditer(r'^\{\s*\n\s*"(TargetResults|Properties|Items)"', self.out, re.M)]
        if not starts:
            raise ValueError(f"no JSON in the output (log {self.log})")
        return json.JSONDecoder().raw_decode(self.out[starts[-1]:])[0]

    def built(self, problems, what, warnings=True):
        """Adds a problem unless the build succeeded (and, if warnings, gave none)."""
        if self.rc:
            problems.append(f"{what} failed (exit {self.rc}, errors {self.errors or 'none parsed'}, log {self.log})")
        elif warnings and self.warnings:
            problems.append(f"{what} gave {len(self.warnings)} warning(s): {self.warnings[0][-300:]} (log {self.log})")
        return not self.rc


class Context:
    def __init__(self, a, work):
        self.a, self.work = a, work
        self.feed, self.packages, self.logs = work / "feed", work / "packages", work / "logs"
        self.plain, self.root, self.errors, self.crafted = work / "plain", work / "root", work / "errors", work / "crafted"
        # English output: the "Skipping target" lines and error texts are parsed
        english = {"DOTNET_CLI_UI_LANGUAGE": "en"}
        # the pack uses the repo's own NuGet settings; the SDK project has no packages (its lock file is empty)
        self.pack_env = {**os.environ, **english}
        self.env = {**{k: v for k, v in os.environ.items() if k not in ("CI", "TF_BUILD", "GITHUB_ACTIONS")},
                    **english, "NUGET_PACKAGES": str(self.packages)}
        self.runs = 0
        self.version = self.baseline = self.manifest = None

    def run(self, label, args, cwd, env=None):
        self.runs += 1
        log = self.logs / f"{self.runs:02d}-{label}.txt"
        r = subprocess.run(args, cwd=cwd, env=env or self.env, capture_output=True, text=True, encoding="utf-8",
                           errors="replace", timeout=900)
        out = r.stdout + r.stderr
        log.write_text(subprocess.list2cmdline(args) + f"\n[exit {r.returncode}]\n\n" + out, encoding="utf-8")
        return Result(r.returncode, out, log)

    def build(self, label, proj, *extra, verbosity="m"):
        return self.run(label, ["dotnet", "build", str(proj), "-nologo", "-tl:off", "-nodeReuse:false",
                                f"-v:{verbosity}", *extra], proj.parent)

    def msbuild(self, label, proj, *extra):
        return self.run(label, ["dotnet", "msbuild", str(proj), "-nologo", "-nodeReuse:false", *extra], proj.parent)

    def pack(self, label, out, interpreter_build, *extra):
        """Packs src/QClr.Sdk into out; the nuspec goes to work, not src/QClr.Sdk/obj."""
        return self.run(label, ["dotnet", "pack", str(SDK_PROJ), "-nologo", "-tl:off", "-nodeReuse:false", "-o",
                                str(out), "-p:RestoreLockedMode=true",
                                f"-p:QClrMetadataProcessorDir={self.a.mdp}{os.sep}",
                                f"-p:QClrInterpreterBuild={interpreter_build}{os.sep}",
                                f"-p:NuspecOutputPath={self.work / 'pack-obj' / label}{os.sep}", *extra],
                        REPO, env=self.pack_env)


def xml(element):
    """The document as UTF-8 text (ET's own declaration would name the locale's encoding)."""
    return '<?xml version="1.0" encoding="utf-8"?>\n' + ET.tostring(element, encoding="unicode") + "\n"


def write_project(folder, name, props, groups=(), files=None, sdk="QClr.Sdk"):
    """A project: props in one PropertyGroup; groups are (Condition or None, [(item, attrs)])."""
    folder.mkdir(parents=True, exist_ok=True)
    proj = ET.Element("Project", Sdk=sdk)
    group = ET.SubElement(proj, "PropertyGroup")
    for k, v in props.items():
        ET.SubElement(group, k).text = v
    for condition, items in groups:
        ig = ET.SubElement(proj, "ItemGroup", {"Condition": condition} if condition else {})
        for tag, attrs in items:
            ET.SubElement(ig, tag, attrs)
    ET.indent(proj)
    path = folder / f"{name}.csproj"
    path.write_text(ET.tostring(proj, encoding="unicode") + "\n", encoding="utf-8")
    for fname, text in (files or {}).items():
        (folder / fname).write_text(text, encoding="utf-8")
    return path


def pkg(pid):
    return ("PackageReference", {"Include": pid, "Version": PKG_VERSION})


def debug_target_project(folder, name, frameworks):
    """DebugTarget.cs as nfdebug: netnano1.0 alone, or both frameworks with the CoreLibrary reference for nanoCLR only."""
    props = dict(OutputType="Exe", AssemblyName="nfdebug", EnableDefaultCompileItems="false")
    props["TargetFrameworks" if ";" in frameworks else "TargetFramework"] = frameworks
    compile_ = ("Compile", {"Include": str(TEST), "Link": TEST.name})
    if ";" in frameworks:
        return write_project(folder, name, props, [(None, [compile_]), (NANOCLR_ONLY, [pkg(META_PKG)])])
    return write_project(folder, name, props, [(None, [compile_, pkg(META_PKG)])])


def same(a, b):
    return a.is_file() and b.is_file() and a.read_bytes() == b.read_bytes()


def norm(p):
    return os.path.normcase(str(Path(p).resolve()))


def deploy_files(r):
    """The Identity of each item QClrGetDeployFiles returned (-getTargetResult)."""
    return [i["Identity"] for i in r.json()["TargetResults"]["QClrGetDeployFiles"].get("Items", [])]


def target_runs(out, target):
    """{project file name: ["skipped" | "ran", ...]} for a target, from a -v:d -m:1 build log. A target skipped for a
    false condition has no 'Target "X" in file ... from project' line, so it doesn't appear."""
    runs = {}
    head = re.compile(rf'^Target "{re.escape(target)}"[^\n]*? project "([^"]+)"[^\n]*$', re.M)
    for m in head.finditer(out):
        end = out.find(f'Done building target "{target}"', m.end())
        segment = out[m.end():end if end >= 0 else len(out)]
        skipped = f'Skipping target "{target}" because all output files are up-to-date' in segment
        runs.setdefault(Path(m[1]).name, []).append("skipped" if skipped else "ran")
    return runs


# --- setup -------------------------------------------------------------------------------------------------------

def prepare_work(work):
    if work == REPO or REPO in work.parents:
        fail("--work must be outside the repository")
    for d in work.parents:  # MSBuild would import these into every fixture
        for f in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
            if (d / f).exists():
                fail(f"{d / f} would be imported by the fixtures: use a --work elsewhere")
    if work.exists():
        if not work.is_dir() or (any(work.iterdir()) and not (work / MARKER_FILE).is_file()):
            fail(f"{work} exists and was not made by this tool: remove it or choose another --work")

        def writable(func, path, _):
            os.chmod(path, stat.S_IWRITE)
            func(path)
        shutil.rmtree(work, **({"onexc": writable} if sys.version_info >= (3, 12) else {"onerror": writable}))
    work.mkdir(parents=True)
    (work / MARKER_FILE).write_text("made by tools/qclr_sdk_test.py; emptied on each run\n", encoding="utf-8")
    for d in ("feed", "packages", "logs", "crafted"):
        (work / d).mkdir()


def pack_sdk(ctx):
    ctx.version = "0.1.0-test." + time.strftime("%Y%m%d%H%M%S")
    r = ctx.pack("pack-sdk", ctx.feed, ctx.a.interpreter_build, f"-p:Version={ctx.version}")
    path = ctx.feed / f"QClr.Sdk.{ctx.version}.nupkg"
    if r.rc or not path.is_file():
        fail(f"dotnet pack of {SDK_PROJ} failed (exit {r.rc}): {r.out.strip()[-800:]} (log {r.log})")
    return path


def nupkg(feed, pid, metadata_extra, files):
    """A .nupkg with a generated nuspec; files maps package paths to local files."""
    package = ET.Element("package", xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd")
    metadata = ET.SubElement(package, "metadata")
    for k, v in (("id", pid), ("version", PKG_VERSION), ("authors", "qclr-sdktest"),
                 ("description", "QCLR SDK test package")):
        ET.SubElement(metadata, k).text = v
    metadata.extend(metadata_extra)
    types = ET.Element("Types", xmlns="http://schemas.openxmlformats.org/package/2006/content-types")
    for ext in ("nuspec", "dll", "pe", "pdbx"):
        ET.SubElement(types, "Default", Extension=ext, ContentType="application/octet")
    with zipfile.ZipFile(feed / f"{pid}.{PKG_VERSION}.nupkg", "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr(f"{pid}.nuspec", xml(package))
        z.writestr("[Content_Types].xml", xml(types))
        for name, path in files.items():
            z.write(path, name)


def dependencies(group_deps):
    deps = ET.Element("dependencies")
    group = ET.SubElement(deps, "group", targetFramework=NANO)
    for pid in group_deps:
        ET.SubElement(group, "dependency", id=pid, version=PKG_VERSION)
    return deps


def pack_test_packages(ctx):
    mscorlib = {f"lib/{NANO}/mscorlib.{ext}": ctx.a.corelib / f"mscorlib.{ext}" for ext in ("dll", "pe", "pdbx")}
    nupkg(ctx.feed, CORELIB_PKG, [dependencies([])], mscorlib)
    nupkg(ctx.feed, META_PKG, [dependencies([CORELIB_PKG])], {})
    # as nanoFramework.CoreLibrary ships (ext/CoreLibrary/nanoFramework.CoreLibrary.nuspec): lib/netnano1.0 and lib/net472
    nupkg(ctx.feed, NET472_PKG, [], {**mscorlib, **{k.replace(NANO, "net472"): v for k, v in mscorlib.items()}})


def write_config(ctx):
    config = ET.Element("configuration")
    for section, extra in (("packageSources", {"local": str(ctx.feed)}), ("fallbackPackageFolders", {}),
                           ("auditSources", {})):
        s = ET.SubElement(config, section)
        ET.SubElement(s, "clear")
        for k, v in extra.items():
            ET.SubElement(s, "add", key=k, value=v)
    ET.SubElement(ET.SubElement(config, "config"), "add", key="globalPackagesFolder", value=str(ctx.packages))
    ET.indent(config)
    (ctx.work / "nuget.config").write_text(xml(config), encoding="utf-8")
    (ctx.work / "global.json").write_text(json.dumps({"msbuild-sdks": {"QClr.Sdk": ctx.version}}, indent=2) + "\n",
                                          encoding="utf-8")


def nostdlib_build(ctx, folder, label, output_type, assembly, compile_, defines):
    """A netnano-style assembly built as tools/nf_debug_test.py's compile_target does (net10.0, NoStdLib, mscorlib
    by HintPath), outside every QCLR SDK. Returns the .dll."""
    mscorlib = ctx.a.corelib / "mscorlib.dll"
    props = dict(OutputType=output_type, TargetFramework="net10.0", AssemblyName=assembly, NoStdLib="true",
                 NoConfig="true", DisableImplicitFrameworkReferences="true", GenerateAssemblyInfo="false",
                 GenerateTargetFrameworkAttribute="false", RuntimeMetadataVersion="v4.0.30319",
                 ImplicitUsings="disable", Nullable="disable", Optimize="false", DebugType="portable",
                 UseAppHost="false", DefineConstants=defines, GenerateRuntimeConfigurationFiles="false",
                 EnableDefaultCompileItems="false", OutDir="bin/")
    csproj = write_project(folder, assembly, props,
                           [(None, [("Compile", {"Include": str(compile_), "Link": compile_.name})])],
                           sdk="Microsoft.NET.Sdk")
    root = ET.parse(csproj).getroot()  # the mscorlib reference needs a HintPath child
    ET.SubElement(ET.SubElement(root.find("ItemGroup"), "Reference", Include="mscorlib"), "HintPath").text = str(mscorlib)
    ET.indent(root)
    csproj.write_text(ET.tostring(root, encoding="unicode") + "\n", encoding="utf-8")
    r = ctx.run(label, ["dotnet", "build", str(csproj), "-nologo", "-tl:off", "-nodeReuse:false", "-v:q", "-c", "Debug",
                        "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                        "-p:ImportDirectoryPackagesProps=false"], folder)
    dll = folder / "bin" / f"{assembly}.dll"
    if r.rc or not dll.is_file():
        fail(f"{assembly} did not compile (log {r.log})")
    return dll


def build_baseline(ctx):
    """nfdebug.pe as tools/nf_debug_test.py's compile_target and mdp make it."""
    folder = ctx.work / "baseline"
    dll = nostdlib_build(ctx, folder, "baseline-build", "Exe", "nfdebug", TEST, "DEBUG")
    pe = folder / "nfdebug.pe"
    r = ctx.run("baseline-mdp", ["dotnet", str(ctx.a.mdp / MDP_DLL), "-loadHints", "mscorlib",
                                 str(ctx.a.corelib / "mscorlib.dll"), "-parse", str(dll), "-compile", str(pe), "false"],
                folder)
    if r.rc or not pe.is_file():
        fail(f"MetadataProcessor failed on the baseline (exit {r.rc}, log {r.log})")
    head = pe.read_bytes()[:0x24]
    if (len(head) < 0x24 or head[:7] != b"NFMRK2\0" or struct.unpack_from("<I", head, PE_HASH)[0]
            or struct.unpack_from("<H", head, PE_STRINGS)[0] != 2):
        fail(f"{pe}: expected an NFMRK2 header, string table 2 and no natives; the crafted .pe files start from it")
    ctx.baseline = pe


def pack_nope(ctx):
    """A netnano1.0 package with a .dll and no .pe (QCLR1012)."""
    folder = ctx.work / "nope"
    folder.mkdir()
    (folder / "NoPe.cs").write_text(NOPE_CS, encoding="utf-8")
    dll = nostdlib_build(ctx, folder, "nope-build", "Library", NOPE_ASSEMBLY, folder / "NoPe.cs", "")
    nupkg(ctx.feed, NOPE_PKG, [dependencies([CORELIB_PKG])], {f"lib/{NANO}/{NOPE_ASSEMBLY}.dll": dll})


def read_manifest(path):
    data = json.loads(path.read_text(encoding="utf-8"))
    return {e["name"]: int(e["contractHash"], 16) for e in data.get("nativeAssemblies", [])}


def crafted_manifest(ctx, name, change):
    """A copy of --interpreter-build's manifest, its nativeAssemblies list passed through change; returns its folder."""
    data = json.loads((ctx.a.interpreter_build / "native_assemblies.json").read_text(encoding="utf-8"))
    data["nativeAssemblies"] = change(data["nativeAssemblies"])
    folder = ctx.crafted / name
    folder.mkdir(parents=True)
    (folder / "native_assemblies.json").write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    return folder


# --- checks ------------------------------------------------------------------------------------------------------

def notice_patterns(text):
    """File patterns from NOTICE.md's table (Files column, `...` each). A pattern starting with "." continues the
    previous one's base name: `nanoFramework.Tools.MetadataProcessor*.dll`, `.deps.json`."""
    patterns = []
    for line in text.splitlines():
        if not line.startswith("|"):
            continue
        cells = line.strip().strip("|").split("|")
        base = None
        for p in re.findall(r"`([^`]+)`", cells[1] if len(cells) > 1 else ""):
            if p.startswith(".") and base:
                p = base + p
            else:
                base = p.split("*")[0] if "*" in p else p.rsplit(".", 1)[0]
            patterns.append(p)
    return patterns


def check_pack(ctx, nupkg_path):
    problems = []
    with zipfile.ZipFile(nupkg_path) as z:
        names = {n for n in z.namelist() if not n.endswith("/")}
        need = ["Sdk/Sdk.props", "Sdk/Sdk.targets", "Sdk/QClr.NanoClr.targets", "Sdk/native_assemblies.json",
                MDP_IN_PACKAGE + MDP_DLL, "Sdk/ref/.NETnanoFramework/v1.0/RedistList/FrameworkList.xml", "NOTICE.md"]
        problems += [f"{n} missing from the package" for n in need if n not in names]
        if "Sdk/native_assemblies.json" in names and \
                z.read("Sdk/native_assemblies.json") != (ctx.a.interpreter_build / "native_assemblies.json").read_bytes():
            problems.append("Sdk/native_assemblies.json differs from --interpreter-build's")
        if MDP_IN_PACKAGE + MDP_DLL in names and z.read(MDP_IN_PACKAGE + MDP_DLL) != (ctx.a.mdp / MDP_DLL).read_bytes():
            problems.append(f"{MDP_DLL} differs from --mdp's")
        if pdbs := sorted(n for n in names if n.endswith(".pdb")):
            problems.append(f"the package carries .pdb files: {pdbs}")
        if exes := sorted(n for n in names if n.startswith("Sdk/tools/") and n.lower().endswith(".exe")):
            problems.append(f"the package carries .exe files under Sdk/tools: {exes}")
        spec = next((n for n in names if n.endswith(".nuspec") and "/" not in n), None)
        meta = {e.tag.rsplit("}", 1)[-1]: e for e in ET.fromstring(z.read(spec)).iter()} if spec else {}
        types = [e.get("name") for e in ET.fromstring(z.read(spec)).iter() if e.tag.endswith("packageType")] if spec else []
        if "MSBuildSdk" not in types:
            problems.append("the nuspec has no MSBuildSdk package type")
        lic = meta.get("license")
        if lic is None or lic.get("type") != "expression" or (lic.text or "").strip() != LICENSE:
            problems.append(f"the nuspec licence is {None if lic is None else (lic.get('type'), lic.text)}, "
                            f"expected expression {LICENSE!r}")
        notice = z.read("NOTICE.md").decode("utf-8") if "NOTICE.md" in names else ""
    if notice.replace("\r\n", "\n") != NOTICE.read_text(encoding="utf-8").replace("\r\n", "\n"):
        problems.append("the package's NOTICE.md differs from src/QClr.Sdk/NOTICE.md")
    patterns = notice_patterns(notice)
    tools = sorted(n[len(MDP_IN_PACKAGE):] for n in names if n.startswith(MDP_IN_PACKAGE))
    uncovered = [t for t in tools if not any(fnmatch.fnmatchcase(t if "/" in p else t.rsplit("/", 1)[-1], p)
                                             for p in patterns)]
    if not patterns:
        problems.append("no file patterns found in NOTICE.md's table")
    elif uncovered:
        problems.append(f"MDP files with no NOTICE.md row: {uncovered}")
    return problems


def check_pack_refused(ctx):
    """A manifest without QClr.Qnx (a copy of --interpreter-build's with that entry removed) must stop the pack."""
    folder = crafted_manifest(ctx, "no-qnx-manifest", lambda entries: [e for e in entries if e["name"] != "QClr.Qnx"])
    out = ctx.work / "feed-refused"
    r = ctx.pack("pack-refused", out, folder, "-p:Version=0.1.0-refused.1")
    problems = []
    if not r.rc:
        problems.append(f"the pack succeeded (log {r.log})")
    elif REFUSED_TEXT not in r.out:
        problems.append(f"the pack failed without {REFUSED_TEXT!r} (log {r.log})")
    if out.is_dir() and (made := sorted(p.name for p in out.glob("*.nupkg"))):
        problems.append(f"a package was still written: {made}")
    return problems


def check_pack_dev_version(ctx):
    out = ctx.work / "feed-dev"
    before = datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0)
    r = ctx.pack("pack-dev-version", out, ctx.a.interpreter_build)
    after = datetime.datetime.now(datetime.timezone.utc)
    if r.rc:
        return [f"the pack failed (exit {r.rc}, log {r.log})"]
    made = sorted(p.name for p in out.glob("*.nupkg"))
    m = re.fullmatch(r"QClr\.Sdk\.([0-9]+\.[0-9]+\.[0-9]+)-dev\.([0-9]{14})\.nupkg", made[0]) if len(made) == 1 else None
    if not m:
        return [f"packed {made}, expected one QClr.Sdk.<x.y.z>-dev.<14 digits>.nupkg"]
    stamp = datetime.datetime.strptime(m[2], "%Y%m%d%H%M%S").replace(tzinfo=datetime.timezone.utc)
    if not before - datetime.timedelta(seconds=1) <= stamp <= after:
        return [f"-dev.{m[2]} is not the UTC time of the pack ({before:%Y%m%d%H%M%S}-{after:%Y%m%d%H%M%S})"]
    return []


def check_nano(ctx):
    problems = []
    proj = debug_target_project(ctx.plain / "Nano", "Nano", NANO)
    if ctx.build("nano", proj).built(problems, "the netnano1.0 build"):
        out = proj.parent / "bin" / "Debug" / NANO
        problems += pe_problems(ctx, out)
        if not (out / "nfdebug.pdbx").is_file():
            problems.append("no nfdebug.pdbx")
        problems += [f"no {f} beside nfdebug.pe" for f in ("mscorlib.pe", "mscorlib.pdbx") if not (out / f).is_file()]
        if not same(out / "mscorlib.pe", ctx.a.corelib / "mscorlib.pe"):
            problems.append("mscorlib.pe differs from --corelib's")
    return problems


def pe_problems(ctx, out):
    return [] if same(out / "nfdebug.pe", ctx.baseline) else [f"{out / 'nfdebug.pe'} is missing or differs from the baseline"]


def check_both(ctx):
    problems = []
    proj = debug_target_project(ctx.plain / "Both", "Both", f"{NANO};{NET}")
    if ctx.build("both", proj).built(problems, "the two-framework build"):
        problems += both_outputs(ctx, proj)
    return problems


def both_outputs(ctx, proj):
    problems = pe_problems(ctx, proj.parent / "bin" / "Debug" / NANO)
    net = proj.parent / "bin" / "Debug" / NET
    problems += [f"no {f} in the net10.0 output" for f in ("nfdebug.dll", "nfdebug.runtimeconfig.json")
                 if not (net / f).is_file()]
    if pes := sorted(p.name for p in net.glob("*.pe")):
        problems.append(f"the net10.0 output has .pe files: {pes}")
    return problems


def check_deployfiles_outer(ctx):
    proj = ctx.plain / "Both" / "Both.csproj"
    r = ctx.msbuild("deployfiles-outer", proj, "-t:QClrGetDeployFiles", "-getTargetResult:QClrGetDeployFiles")
    if r.rc:
        return [f"QClrGetDeployFiles on the outer build failed (exit {r.rc}, errors {r.errors}, log {r.log})"]
    got = deploy_files(r)
    out = proj.parent / "bin" / "Debug" / NANO
    if sorted(map(norm, got)) != sorted(norm(out / f) for f in ("mscorlib.pe", "nfdebug.pe")):
        return [f"returned {got}, expected mscorlib.pe and nfdebug.pe in {out} (log {r.log})"]
    return []


def check_deployfiles_mono(ctx):
    """A net10.0-only project, as TargetFramework (SymNet) and as a one-item TargetFrameworks."""
    problems = []
    plural = write_project(ctx.plain / "MonoOnly", "MonoOnly", dict(OutputType="Exe", TargetFrameworks=NET), [],
                           {"Program.cs": MAIN_CS})
    for label, proj in (("TargetFramework=net10.0", ctx.plain / "SymNet" / "SymNet.csproj"),
                        ("TargetFrameworks=net10.0", plural)):
        if not proj.is_file():
            problems.append(f"{label}: no fixture")
            continue
        r = ctx.msbuild("deployfiles-mono", proj, "-restore", "-t:QClrGetDeployFiles",
                        "-getTargetResult:QClrGetDeployFiles")
        if not r.rc:
            try:
                got = deploy_files(r)
            except (ValueError, KeyError) as e:
                got = repr(e)
            problems.append(f"{label}: QClrGetDeployFiles succeeded, returning {got} (log {r.log})")
        elif r.errors != ["QCLR1002"]:
            problems.append(f"{label}: error codes {r.errors}, expected [QCLR1002] (log {r.log})")
    return problems


def check_root_props(ctx):
    problems = []
    ctx.root.mkdir(exist_ok=True)
    shutil.copyfile(ROOT_PROPS, ctx.root / "Directory.Build.props")
    nano = debug_target_project(ctx.root / "Nano", "Nano", NANO)
    both = debug_target_project(ctx.root / "Both", "Both", f"{NANO};{NET}")
    if ctx.build("root-nano", nano).built(problems, "the netnano1.0 build under the root props"):
        problems += pe_problems(ctx, nano.parent / "bin" / "Debug" / NANO)
    if ctx.build("root-both", both).built(problems, "the two-framework build under the root props"):
        problems += both_outputs(ctx, both)
    for proj in (nano, both):
        lock = proj.parent / "packages.lock.json"
        if not lock.is_file():
            problems.append(f"no packages.lock.json for {proj.name}")
        elif META_PKG not in (text := lock.read_text(encoding="utf-8")) or CORELIB_PKG not in text:
            problems.append(f"{proj.name}'s packages.lock.json doesn't record {META_PKG} and {CORELIB_PKG}")
    for tf in (NANO, NET):
        r = ctx.msbuild(f"root-props-{tf}", both, f"-p:TargetFramework={tf}", "-getProperty:LangVersion",
                        "-getProperty:Nullable", "-getProperty:RepoRoot")
        if r.rc:
            problems.append(f"-getProperty for {tf} failed (log {r.log})")
            continue
        p = r.json()["Properties"]
        if norm(p.get("RepoRoot") or ".") != norm(ctx.root):  # the copied props really were imported
            problems.append(f"{tf}: RepoRoot is {p.get('RepoRoot')!r}, not the root props' folder")
        if p.get("LangVersion") != "13.0" or p.get("Nullable") != "disable":
            problems.append(f"{tf}: LangVersion {p.get('LangVersion')!r}, Nullable {p.get('Nullable')!r} "
                            "(expected 13.0, disable)")
    return problems


def check_symbols(ctx):
    problems = []
    nano = write_project(ctx.plain / "SymNano", "SymNano", dict(OutputType="Exe", TargetFramework=NANO),
                         [(None, [pkg(META_PKG)])], {"Program.cs": SYMBOLS_NANO_CS})
    net = write_project(ctx.plain / "SymNet", "SymNet", dict(OutputType="Exe", TargetFramework=NET), [],
                        {"Program.cs": SYMBOLS_NET_CS})
    ctx.build("symbols-nano", nano).built(problems, "the netnano1.0 symbols fixture", warnings=False)
    ctx.build("symbols-net", net).built(problems, "the net10.0 symbols fixture", warnings=False)
    return problems


def check_capability(ctx):
    problems = []
    for tf in (NANO, NET):
        r = ctx.msbuild(f"capability-{tf}", ctx.plain / "Both" / "Both.csproj", f"-p:TargetFramework={tf}",
                        "-getItem:ProjectCapability")
        if r.rc:
            problems.append(f"-getItem for {tf} failed (log {r.log})")
        elif "QClr" not in {i.get("Identity") for i in r.json()["Items"].get("ProjectCapability", [])}:
            problems.append(f"{tf}: no QClr ProjectCapability (log {r.log})")
    return problems


def expect_error(ctx, label, proj, code, texts=(), *extra):
    r = ctx.build(f"errors-{label}", proj, *extra)
    problems = []
    if not r.rc:
        problems.append(f"the build succeeded (log {r.log})")
    elif r.errors != [code]:
        problems.append(f"error codes {r.errors}, expected [{code}] (log {r.log})")
    else:
        problems += [f"{code} without {t!r} in its message (log {r.log})" for t in texts if t not in r.out]
    return problems, r


def nano_fixture(ctx, name, props=None, items=(), packages=(META_PKG,)):
    return write_project(ctx.errors / name, name, dict(OutputType="Exe", TargetFramework=NANO, **(props or {})),
                         [(None, [*map(pkg, packages), *items])], {"Program.cs": MAIN_CS})


def craft_pe(ctx, case, name, marker=None, hash_=None, strings=None):
    b = bytearray(ctx.baseline.read_bytes())
    if marker is not None:
        b[PE_MARKER:PE_MARKER + 8] = marker.ljust(8, b"\0")
    if hash_ is not None:
        struct.pack_into("<I", b, PE_HASH, hash_)
    if strings is not None:
        struct.pack_into("<H", b, PE_STRINGS, strings)
    pe = ctx.crafted / case / f"{name}.pe"
    pe.parent.mkdir(parents=True)
    pe.write_bytes(bytes(b))
    return pe


def mdp_output_lines(out):
    """MetadataProcessor's output in QCLR1011's message: the console logger repeats 'error QCLR1011:' on each line of
    a multi-line message, so these are the lines after the '(exit N):' one, in the first copy (before the summary)."""
    first = out.split("Build FAILED.", 1)[0]
    texts = [re.sub(r"\s*\[[^\]]*\]\s*$", "", t).strip() for t in re.findall(r"error QCLR1011: ([^\n]*)", first)]
    if not texts or not re.search(r"\(exit -?[0-9]+\):$", texts[0]):
        return []
    return [t for t in texts[1:] if t]


def error_cases(ctx):
    """(check name, function returning its problems)."""
    math, device = ctx.manifest["System.Math"], ctx.manifest["QClr.Device"]

    def only(problems_result):
        return problems_result[0]

    def crafted(case, name, code, text, **header):
        def run():
            pe = craft_pe(ctx, case, name, **header)
            proj = nano_fixture(ctx, case, items=[("QClrDeployFile", {"Include": str(pe)})])
            return only(expect_error(ctx, case, proj, code, [text]))
        return run

    def net472():
        proj = write_project(ctx.errors / "Net472", "Net472", dict(OutputType="Library", TargetFramework="net472"))
        return only(expect_error(ctx, "qclr1000", proj, "QCLR1000"))

    def mismatch():
        proj = write_project(ctx.errors / "Mismatch", "Mismatch",
                             dict(OutputType="Exe", TargetFrameworks=f"{NANO};{NET}", QClrRuntime="mono"), [],
                             {"Program.cs": MAIN_CS})
        return only(expect_error(ctx, "qclr1001", proj, "QCLR1001"))

    def leak_project(name, props=None):
        return write_project(ctx.errors / name, name,
                             dict(OutputType="Exe", TargetFrameworks=f"{NANO};{NET}", **(props or {})),
                             [(None, [pkg(NET472_PKG)])], {"Program.cs": MAIN_CS})

    def leak():
        return only(expect_error(ctx, "nu1701", leak_project("Leak"), "NU1701"))

    def leak_allowed():
        r = ctx.build("errors-nu1701-allowed", leak_project("LeakAllowed", dict(QClrAllowNetFrameworkPackages="true")))
        problems = []
        if r.built(problems, "the NU1701 project with QClrAllowNetFrameworkPackages=true", warnings=False) and \
                "NU1701" not in r.warning_codes:
            problems.append(f"no NU1701 warning (warnings {r.warning_codes}, log {r.log})")
        return problems

    def device_ok():
        pe = craft_pe(ctx, "DeviceOk", "QClr.Device", hash_=device)
        proj = nano_fixture(ctx, "DeviceOk", items=[("QClrDeployFile", {"Include": str(pe)})])
        problems = []
        ctx.build("errors-device-ok", proj).built(problems, f"the build with QClr.Device.pe (0x{device:08X})",
                                                  warnings=False)
        return problems

    def missing_pe():
        ghost = ctx.crafted / "Missing" / "QClr.SdkTest.Ghost.pe"
        proj = nano_fixture(ctx, "MissingPe", items=[("QClrDeployFile", {"Include": str(ghost)})])
        return only(expect_error(ctx, "qclr1032-missing", proj, "QCLR1032", ["QClr.SdkTest.Ghost.pe doesn't exist"]))

    def no_manifest():
        proj = nano_fixture(ctx, "NoManifest", dict(QClrNativeManifest=str(ctx.work / "missing" / "native_assemblies.json")))
        return only(expect_error(ctx, "qclr1030", proj, "QCLR1030"))

    def twice_manifest():
        folder = crafted_manifest(ctx, "twice-manifest", lambda entries: entries + [
            {"contractHash": f"0x{math ^ 0xFFFFFFFF:08X}", "name": "System.Math"}])
        proj = nano_fixture(ctx, "TwiceManifest", dict(QClrNativeManifest=str(folder / "native_assemblies.json")))
        return only(expect_error(ctx, "qclr1031", proj, "QCLR1031", ["lists System.Math twice"]))

    def no_mdp():
        proj = nano_fixture(ctx, "NoMdp", dict(QClrMetadataProcessor=str(ctx.work / "missing" / MDP_DLL)))
        return only(expect_error(ctx, "qclr1010", proj, "QCLR1010"))

    def not_mdp():
        fake = ctx.crafted / "NotMdp" / "NotMetadataProcessor.dll"
        fake.parent.mkdir(parents=True)
        shutil.copyfile(ctx.baseline.parent / "bin" / "nfdebug.dll", fake)
        proj = nano_fixture(ctx, "NotMdp", dict(QClrMetadataProcessor=str(fake)))
        problems, r = expect_error(ctx, "qclr1011", proj, "QCLR1011", ["MetadataProcessor failed on"])
        if not problems and not mdp_output_lines(r.out):
            problems.append(f"QCLR1011 carries no MetadataProcessor output (log {r.log})")
        return problems

    def no_pe_package():
        proj = nano_fixture(ctx, "NoPePackage", packages=(META_PKG, NOPE_PKG))
        return only(expect_error(ctx, "qclr1012", proj, "QCLR1012", [f"{NOPE_ASSEMBLY}.dll"]))

    def no_pe_package_skip_check():
        """QClrSkipInterpreterCheck skips the .pe format and hash checks, not the deploy set's (QCLR1012)."""
        proj = ctx.errors / "NoPePackage" / "NoPePackage.csproj"
        if not proj.is_file():
            return ["the errors.qclr1012 fixture was not written"]
        return only(expect_error(ctx, "qclr1012-skip-check", proj, "QCLR1012", [f"{NOPE_ASSEMBLY}.dll"],
                                 "-p:QClrSkipInterpreterCheck=true"))

    def skip_check():
        problems = []
        proj = ctx.errors / "OldFormat" / "OldFormat.csproj"
        if not proj.is_file():
            return ["the errors.qclr1032-nfmrk1 fixture was not written"]
        ctx.build("errors-skip-check", proj, "-p:QClrSkipInterpreterCheck=true").built(
            problems, "the NFMRK1 fixture with QClrSkipInterpreterCheck=true", warnings=False)
        return problems

    return [
        ("errors.qclr1000", net472),
        ("errors.qclr1001", mismatch),
        ("errors.nu1701", leak),
        ("errors.nu1701-allowed", leak_allowed),
        ("errors.qclr1010", no_mdp),
        ("errors.qclr1011", not_mdp),
        ("errors.qclr1012", no_pe_package),
        ("errors.qclr1012-skip-check", no_pe_package_skip_check),
        ("errors.qclr1030", no_manifest),
        ("errors.qclr1031", twice_manifest),
        ("errors.qclr1032-nfmrk1", crafted("OldFormat", "OldFormat", "QCLR1032", "older nanoCLR format", marker=b"NFMRK1")),
        ("errors.qclr1032-garbage", crafted("NotPe", "NotPe", "QCLR1032", "not a nanoCLR assembly", marker=b"GARBAGE!")),
        ("errors.qclr1032-missing", missing_pe),
        ("errors.qclr1033", crafted("OldStrings", "OldStrings", "QCLR1033", "string table version 1", strings=1)),
        ("errors.qclr1034", crafted("NoNatives", "QClr.SdkTest.NoNatives", "QCLR1034", "doesn't include",
                                    hash_=0x12345678)),
        ("errors.qclr1035", crafted("WrongHash", "System.Math", "QCLR1035", f"0x{math:08X}", hash_=math ^ 0xFFFFFFFF)),
        ("errors.device-ok", device_ok),
        ("errors.skip-check", skip_check),
    ]


def app_projects(ctx):
    lib = write_project(ctx.root / "Lib", "Lib", dict(TargetFramework=NANO, AssemblyName="SpikeLib"),
                        [(None, [pkg(META_PKG)])], {"Greeter.cs": LIB_CS})
    app = write_project(ctx.root / "App", "App", dict(OutputType="Exe", TargetFramework=NANO, AssemblyName="SpikeApp",
                                                      DefineConstants="$(DefineConstants);DEBUG"),
                        [(None, [pkg(META_PKG), ("ProjectReference", {"Include": str(lib)})])], {"Program.cs": APP_CS})
    return lib, app


def app_outputs(ctx, lib, app, config):
    problems = []
    out, lib_out = app.parent / "bin" / config / NANO, lib.parent / "bin" / config / NANO
    problems += [f"no {f} in the App's {config} output" for f in
                 ("SpikeApp.pe", "SpikeApp.pdbx", "SpikeLib.pe", "SpikeLib.pdbx", "mscorlib.pe") if not (out / f).is_file()]
    if (out / "SpikeLib.pe").is_file() and not same(out / "SpikeLib.pe", lib_out / "SpikeLib.pe"):
        problems.append("the App's SpikeLib.pe differs from the Lib's")
    if (out / "SpikeApp.pe").is_file() and APP_TEXT.encode() not in (out / "SpikeApp.pe").read_bytes():
        problems.append(f"SpikeApp.pe ({config}) lacks the Debug.WriteLine text: DEBUG not defined?")
    r = ctx.msbuild(f"deployfiles-{config}", app, f"-p:Configuration={config}", "-t:QClrGetDeployFiles",
                    "-getTargetResult:QClrGetDeployFiles")
    if r.rc:
        return problems + [f"QClrGetDeployFiles failed (log {r.log})"]
    got = deploy_files(r)
    if sorted(map(norm, got)) != sorted(norm(out / f) for f in ("mscorlib.pe", "SpikeLib.pe", "SpikeApp.pe")):
        problems.append(f"QClrGetDeployFiles returned {got}, expected mscorlib.pe, SpikeLib.pe and SpikeApp.pe in {out}")
    return problems


def check_projectref(ctx, lib, app):
    problems = []
    if ctx.build("projectref", app, "-c", "Debug").built(problems, "the App (Debug) build"):
        problems += app_outputs(ctx, lib, app, "Debug")
    return problems


def check_release(ctx, lib, app):
    problems = []
    if ctx.build("release", app, "-c", "Release").built(problems, "the App (Release) build"):
        problems += app_outputs(ctx, lib, app, "Release")
    return problems


def check_deployfiles_outer_projectref(ctx, lib):
    """A two-framework App with a ProjectReference (nanoCLR only) to the netnano1.0 Lib: Build;QClrGetDeployFiles on
    the outer build returns the netnano1.0 deploy set, and Lib is built once (no second build configuration)."""
    app = write_project(ctx.root / "AppBoth", "AppBoth",
                        dict(OutputType="Exe", TargetFrameworks=f"{NANO};{NET}", AssemblyName="SpikeBothApp"),
                        [(NANOCLR_ONLY, [pkg(META_PKG), ("ProjectReference", {"Include": str(lib)})])],
                        {"Program.cs": BOTH_APP_CS})
    # -getTargetResult leaves only the JSON on the console (-v:d is dropped there): the detailed log goes to a file
    detailed = ctx.logs / "deployfiles-outer-projectref-detailed.txt"
    r = ctx.msbuild("deployfiles-outer-projectref", app, "-restore", "-t:Build;QClrGetDeployFiles",
                    "-getTargetResult:QClrGetDeployFiles", "-m:1", "-fl",
                    f"-flp:Verbosity=detailed;Encoding=UTF-8;LogFile={detailed}")
    if r.rc:
        return [f"Build;QClrGetDeployFiles failed (exit {r.rc}, errors {r.errors}, log {r.log}, {detailed})"]
    if not detailed.is_file():
        return [f"no detailed log at {detailed}"]
    log = detailed.read_text(encoding="utf-8", errors="replace")
    problems = []
    out = app.parent / "bin" / "Debug" / NANO
    got = deploy_files(r)
    if sorted(map(norm, got)) != sorted(norm(out / f) for f in ("mscorlib.pe", "SpikeLib.pe", "SpikeBothApp.pe")):
        problems.append(f"returned {got}, expected mscorlib.pe, SpikeLib.pe and SpikeBothApp.pe in {out} (log {r.log})")
    if (runs := target_runs(log, "QClrMetadataProcessor")).get("AppBoth.csproj") != ["ran"]:  # the log is complete
        problems.append(f"the App's QClrMetadataProcessor isn't in the detailed log once: {runs} ({detailed})")
    if len(lib_runs := runs.get("Lib.csproj", [])) != 1:
        problems.append(f"Lib's QClrMetadataProcessor appears {len(lib_runs)} times ({lib_runs}), expected once "
                        f"({detailed})")
    if "_QClrDeployFilesFromOuterBuild" in log + r.out:
        problems.append(f"the log mentions _QClrDeployFilesFromOuterBuild ({detailed})")
    return problems


def check_incremental(ctx, lib, app):
    problems = []
    out = app.parent / "bin" / "Debug" / NANO
    pe, pdbx = out / "SpikeApp.pe", out / "SpikeApp.pdbx"
    if not pe.is_file() or not pdbx.is_file():
        return ["no Debug SpikeApp.pe and .pdbx from the projectref check to start from"]
    first = {f: f.read_bytes() for f in (pe, pdbx)}
    r = ctx.build("incremental-again", app, "-c", "Debug", "-m:1", verbosity="d")
    if r.built(problems, "the second App build"):
        if (runs := target_runs(r.out, "QClrMetadataProcessor")) != {"Lib.csproj": ["skipped"], "App.csproj": ["skipped"]}:
            problems.append(f"second build: QClrMetadataProcessor {runs}, expected skipped for Lib and App (log {r.log})")
        if (runs := target_runs(r.out, "QClrCheckInterpreter")) != {"Lib.csproj": ["ran"], "App.csproj": ["ran"]}:
            problems.append(f"second build: QClrCheckInterpreter {runs}, expected ran for Lib and App (log {r.log})")
    for gone in (pe, pdbx):
        gone.unlink()
        r = ctx.build(f"incremental-no-{gone.suffix[1:]}", app, "-c", "Debug", "-m:1", verbosity="d")
        if r.built(problems, f"the build after deleting {gone.name}"):
            if (runs := target_runs(r.out, "QClrMetadataProcessor")) != {"Lib.csproj": ["skipped"], "App.csproj": ["ran"]}:
                problems.append(f"after deleting {gone.name}: QClrMetadataProcessor {runs}, expected ran for the App "
                                f"only (log {r.log})")
            for f in (pe, pdbx):
                if not f.is_file():
                    problems.append(f"after deleting {gone.name}: no {f.name}")
                elif f == pe and f.read_bytes() != first[f]:
                    problems.append(f"after deleting {gone.name}: the rebuilt {f.name} differs from the first one")
    return problems


def check_clean(ctx, lib, app):
    out = app.parent / "bin" / "Debug" / NANO
    files = [out / "SpikeApp.pe", out / "SpikeApp.pdbx"]
    if missing := [f.name for f in files if not f.is_file()]:
        return [f"nothing to clean: {missing} already missing"]
    r = ctx.msbuild("clean", app, "-t:Clean", "-p:Configuration=Debug")
    if r.rc:
        return [f"-t:Clean failed (exit {r.rc}, log {r.log})"]
    return [f"-t:Clean left {f.name}" for f in files if f.exists()]


def main():
    started = time.monotonic()
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--corelib", type=Path, default=DEFAULT_CORELIB)
    ap.add_argument("--mdp", type=Path, default=DEFAULT_MDP)
    ap.add_argument("--interpreter-build", type=Path, default=DEFAULT_INTERPRETER)
    ap.add_argument("--work", type=Path, default=DEFAULT_WORK)
    a = ap.parse_args()
    a.corelib, a.mdp, a.interpreter_build = a.corelib.resolve(), a.mdp.resolve(), a.interpreter_build.resolve()
    for f in [*(a.corelib / f"mscorlib.{e}" for e in ("dll", "pe", "pdbx")), a.mdp / MDP_DLL,
              a.interpreter_build / "native_assemblies.json", TEST, SDK_PROJ, NOTICE, ROOT_PROPS]:
        if not f.is_file():
            fail(f"missing {f}")
    if shutil.which("dotnet") is None:
        fail("dotnet is not on PATH")
    work = a.work.resolve()
    prepare_work(work)
    ctx = Context(a, work)

    ctx.manifest = read_manifest(a.interpreter_build / "native_assemblies.json")
    for name in ("System.Math", "QClr.Device", "QClr.Qnx"):
        if not ctx.manifest.get(name):
            fail(f"{a.interpreter_build / 'native_assemblies.json'} has no {name} entry with a hash")
    sdk = pack_sdk(ctx)
    pack_test_packages(ctx)
    write_config(ctx)
    build_baseline(ctx)
    pack_nope(ctx)
    print(f"setup: QClr.Sdk {ctx.version}, baseline {ctx.baseline} ({ctx.baseline.stat().st_size} bytes), "
          f"{time.monotonic() - started:.0f} s", flush=True)

    check = Checks()

    def run(name, func, *args):
        try:
            check(name, func(*args))
        except Exception as e:  # a crashed check fails; the others still run
            check(name, [f"crashed: {e!r}"])

    run("pack", check_pack, ctx, sdk)
    run("pack-refused", check_pack_refused, ctx)
    run("pack-dev-version", check_pack_dev_version, ctx)
    run("nano", check_nano, ctx)
    run("both", check_both, ctx)
    run("deployfiles-outer", check_deployfiles_outer, ctx)
    run("root-props", check_root_props, ctx)
    run("symbols", check_symbols, ctx)
    run("deployfiles-mono", check_deployfiles_mono, ctx)  # uses the symbols check's net10.0 project
    run("capability", check_capability, ctx)
    for name, func in error_cases(ctx):
        run(name, func)
    lib, app = app_projects(ctx)
    run("projectref", check_projectref, ctx, lib, app)
    run("release", check_release, ctx, lib, app)
    run("deployfiles-outer-projectref", check_deployfiles_outer_projectref, ctx, lib)
    run("incremental", check_incremental, ctx, lib, app)
    run("clean", check_clean, ctx, lib, app)

    passed = sum(ok for _, ok in check.results)
    print(f"[SDK] summary pass={passed} fail={len(check.results) - passed} expected={EXPECTED} "
          f"time={time.monotonic() - started:.0f}s")
    print(f"output: {work}")
    sys.exit(0 if passed == len(check.results) == EXPECTED else 1)


if __name__ == "__main__":
    main()
