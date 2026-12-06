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
like nanoFramework.CoreLibrary, a package whose lib/netnano1.0 has a .dll and no .pe, and a net10.0 package with
portable, runtimes/unix/lib and runtimes/win/lib variants of one assembly (dotnet pack of a nuspec); pins the SDK in
global.json (fixtures say Sdk="QClr.Sdk"); builds a baseline nfdebug.pe from tests/nfdebug/DebugTarget.cs the way
tools/nf_debug_test.py does (net10.0 + NoStdLib, MDP by hand).

Nothing here connects to a QNX target: the run and deploy checks stop at the response file or an MSBuild error.

Checks, one "[SDK] check <name>: ok|FAIL ..." line each:
  pack             the package holds the SDK files, MDP (no .exe apphost), qclr-run and the interpreter's
                   native_assemblies.json; licence expression "MIT AND Unlicense"; every MDP file and every third-party
                   qclr-run file matches a NOTICE.md table row
  pack-refused     packing with a manifest that lacks QClr.Qnx fails with the SDK's message
  pack-dev-version packing with no -p:Version gives QClr.Sdk.<x.y.z>-dev.<UTC yyyyMMddHHmmss>.nupkg
  nano             netnano1.0 Exe: no warnings; nfdebug.pe identical to the baseline; .pdbx; mscorlib.pe/.pdbx beside it
  both             netnano1.0;net10.0 with the CoreLibrary reference conditioned on QClrRuntime: no warnings; the .pe
                   identical to the baseline; net10.0 has nfdebug.dll and runtimeconfig.json and no .pe
  deployfiles-outer  QClrGetDeployFiles on the two-framework project's outer build merges both legs: the netnano1.0
                   .pe files (TargetFramework netnano1.0, QClrRuntime nanoclr) and the net10.0 .dll and .pdb (net10.0,
                   mono), each with its QClrRelativePath
  deployfiles-mono QClrGetDeployFiles on a net10.0-only project (TargetFramework, and a one-item TargetFrameworks) returns
                   the .dll, and the .pdb when built, tagged net10.0/mono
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
                   (NU1701 back to a warning);
                   run and deploy (task 0011): QCLR1041 (QClrRunLocal=true on netnano1.0, -t:ComputeRunArguments),
                   QCLR1045 (-t:QClrDeploy with a QClrRunTool that isn't an assembly, so `dotnet exec` fails without
                   a canonical error line; no MSB3073; the deploy rsp starts deploy ... --deploy-dir), QCLR1046 (QClrDeployDir on a two-framework -t:QClrDeploy without -f), QCLR1047 (a QClrRunTool that
                   doesn't exist, from -t:ComputeRunArguments and from -t:QClrDeploy)
  deployfiles-mono-set  a netnano1.0;net10.0 App's net10.0 QClrGetDeployFiles: the app .dll/.pdb, a ProjectReference
                   library's .dll, the app's own satellite (de/<App>.resources.dll), a CopyToOutputDirectory file at
                   data/settings.txt, exactly one UnixAsset.dll (the runtimes/unix one, at the root; not the portable or
                   win one), no .deps.json or .runtimeconfig.json, nothing else (the library's .pdb and satellite are
                   allowed), every file existing and tagged net10.0/mono
  deployfiles-mono-references  the library's .pdb and satellite (de/MonoLib.resources.dll), which the build copies,
                   are in the set from QClrGetDeployFiles alone (what dotnet run's ComputeRunArguments sees) and from
                   Build;QClrGetDeployFiles (what QClrDeploy sees), and the two sets are equal
  run-arguments    -t:ComputeRunArguments on a netnano1.0 App (default QClrRunTool, the packed qclr-run.dll):
                   RunCommand the dotnet host, RunArguments exec "<tool>" "@<rsp>" --; the rsp in obj/Debug/<tfm>/
                   holds one argument per line (UTF-8, no BOM, LF): run, --runtime, --app-name, --target,
                   --interpreter ({arch} kept), --targets-file, --env NAME=value with ';', '$', quotes and '\' verbatim,
                   then each deploy file as <full path>|<relative path>
  run-arguments-artifacts  the same under UseArtifactsOutput (absolute IntermediateOutputPath): the rsp is
                   artifacts/obj/<project>/debug/qclr-run.rsp and lists artifacts/bin/<project>/debug/'s files
  run-arguments-multi  the same on the two-framework App with -p:TargetFramework=netnano1.0 (QClrRunTool set to another
                   existing file, --arch and -v added, QClrMonoRuntime set to a folder with ';' and {arch}): the
                   netnano1.0 rsp has --interpreter and no --mono-runtime; with net10.0 the rsp says mono, has
                   --mono-runtime <value> verbatim after --arch and no --interpreter, and lists the Mono set; with
                   net10.0 and QClrRunLocal=true RunArguments doesn't name qclr-run
  run-arguments-unicode  run-arguments for an App in a folder named "Prüf Ordner" (a space and a non-ASCII letter)
  deploy-unicode   -t:QClrDeploy of that App with the packed qclr-run: _QClrDeployOne's Exec passes the rsp's path, and
                   qclr-run finds every deploy file it names, stopping at a local target whose known_hosts file is
                   empty ("has no key in"; nothing connects), with no "doesn't exist", QCLR1045 or MSB3073
  clean-response-files  dotnet clean of that App deletes obj/Debug/netnano1.0/qclr-run.rsp and qclr-deploy.rsp
  native-*         QClrNativeLibrary (task 0012), with tests/QClr.Run.Tests/Fixtures' probe libraries copied under that
                   folder; dotnet run uses a QClrRunTool that dotnet exec rejects, so nothing runs or connects:
                   native-rsp: a net10.0 App's items (a relative wildcard for x86_64, two aarch64 items, one with
                   TargetName) become --native-file ARCH|<full path>[|TargetName] lines in dotnet run's rsp, the
                   name only where set; the build copies none of them into bin/.
                   native-qclr1050: an item without Arch and one with Arch="arm" give one QCLR1050 naming both
                   ('<Include> (Arch "<value>")'), from dotnet build and from dotnet run, before anything is compiled
                   (no obj/**/<App>.dll).
                   native-arch-case: Arch="X86_64" is refused the same way (Arch is matched case-sensitively), alone
                   and beside a good x86_64 item in either order, naming only the bad item.
                   native-multi: a netnano1.0;net10.0 App with unconditional items builds; the netnano1.0 leg's rsps
                   (dotnet run's and QClrDeploy's qclr-deploy.rsp) have no --native-file, net10.0's have both items.
                   native-no-build: dotnet run --no-build after native-rsp's build, with an item edited to
                   Arch="arm": the response-file task's QCLR1050, one per bad item (logged against the rsp, not
                   QClr.Mono.targets), stops it, and the old rsp isn't rewritten
  debug-*          (task 0013) debug-rsp: -p:QClrDebugPort=0 -p:QClrStopOnStdin=true put "--debug 0" and
                   "--stop-on-stdin" in a net10.0 App's run rsp, and neither is there without them; debug-rsp-nano
                   (task 0014): with QClrDebugTokenFile and QClrDebugInterpreterBuild too, the two-framework App's
                   netnano1.0 rsp has --debug 0, --debug-token-file and --debug-interpreter, its net10.0 rsp only
                   --debug 0; debug-qclr1052: QClrDebugPort 70000 or "abc", and any value with QClrRunLocal=true
                   are QCLR1052 from dotnet run; an App whose Mono leg has a ProjectReference gets exactly one
  projectref       App -> Lib ProjectReference: Lib's .pe/.pdbx in App's output; QClrGetDeployFiles returns exactly
                   mscorlib.pe, SpikeLib.pe and SpikeApp.pe there
  release          the same in Release, with Debug.WriteLine kept (DEBUG defined by the App)
  publish          dotnet publish -c Release of that App: the publish folder holds every deploy file (SpikeApp.pe,
                   SpikeLib.pe, mscorlib.pe) and SpikeApp.pdbx
  deployfiles-outer-projectref  a netnano1.0;net10.0 App with a nanoCLR-only ProjectReference to the Lib:
                   Build;QClrGetDeployFiles on the outer build returns mscorlib.pe, SpikeLib.pe and SpikeBothApp.pe from
                   bin/Debug/netnano1.0 (netnano1.0/nanoclr) and SpikeBothApp.dll and .pdb from bin/Debug/net10.0
                   (net10.0/mono); Lib's QClrMetadataProcessor appears once in the log (not built twice); no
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
RUN_DLL = "qclr-run.dll"
RUN_IN_PACKAGE = "Sdk/tools/QClr.Run/"
MARKER_FILE = ".qclr-sdktest"  # --work is emptied only when it holds this (or is empty)
NANO, NET = "netnano1.0", "net10.0"
PKG_VERSION = "0.0.1"
CORELIB_PKG, META_PKG, NET472_PKG, NOPE_PKG = ("QClr.Test.CoreLibrary", "QClr.Test.Meta", "QClr.Test.CoreLibraryNet472",
                                              "QClr.Test.NoPe")
NOPE_ASSEMBLY = "QClr.SdkTest.NoPe"
UNIX_PKG, UNIX_ASSEMBLY = "QClr.Test.UnixAsset", "UnixAsset"
# the package's three UnixAsset.dll variants: the classlib's bytes plus a suffix, so each is recognisable
UNIX_SUFFIX = {"lib": b"", "unix": b"QCLR-UNIX-ASSET", "win": b"QCLR-WIN-ASSET"}
NANOCLR_ONLY = "'$(QClrRuntime)' == 'nanoclr'"
MONO_ONLY = "'$(QClrRuntime)' == 'mono'"
# a QClrRunEnvironment value that MSBuild or a shell would mangle: ';' (item separator), '$', both quotes, '\'
ENV_NAME, ENV_VALUE = "QCLR_SDKTEST_ENV", "semi;colon $HOME 'single' \"double\" back\\slash"
RUN_TARGET = "sdktest-target"
UNICODE_FOLDER = "Prüf Ordner"  # a space and a non-ASCII letter, for the rsp writer, RunArguments and Exec
NATIVE_FIXTURES = REPO / "tests" / "QClr.Run.Tests" / "Fixtures"  # <arch>/*.so.1: tiny QNX probe libraries (task 0012)
NATIVE_ARCHS = ("x86_64", "aarch64")
MONO_REFERENCE_RELATED = ("MonoLib.pdb", "de/MonoLib.resources.dll")  # the ProjectReference's related files
LICENSE = "MIT AND Unlicense"
REFUSED_TEXT = "lacks QClr.Qnx or QClr.Device"
# CLR_RECORD_ASSEMBLY (nanoCLR_Types.h): marker[8] at 0, nativeContractHash u32 at 0x14, stringTableVersion u16 at 0x22
PE_MARKER, PE_HASH, PE_STRINGS = 0, 0x14, 0x22
WARNING = re.compile(r":\s*warning\s*([A-Za-z]*[0-9]*)\s*:")
ERROR_CODE = re.compile(r":\s*error\s*([A-Za-z]*[0-9]*)\s*:")
EXPECTED = 55  # 3 pack, nano, both, 2 deployfiles, root-props, symbols, capability, 23 errors.*, deployfiles-mono-set,
#                deployfiles-mono-references, 4 run-arguments, deploy-unicode, clean-response-files, 5 native-*,
#                3 debug-*, projectref, release, publish, deployfiles-outer-projectref, incremental, clean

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
UNIX_ASSET_CS = """namespace UnixAsset
{
    public static class Asset
    {
        public static string Which => "portable";
    }
}
"""
MONO_LIB_CS = """namespace MonoLib
{
    public static class Greeter
    {
        public static string Greet(string name) => "hello " + name;
    }
}
"""
MULTI_CS = """namespace Multi
{
    public static class Program
    {
#if NETNANOFRAMEWORK
        public static void Main() => System.Diagnostics.Debug.WriteLine("multi on nanoCLR");
#else
        public static void Main() => System.Console.WriteLine(MonoLib.Greeter.Greet("mono") + " " + UnixAsset.Asset.Which);
#endif
    }
}
"""
RESX = """<?xml version="1.0" encoding="utf-8"?>
<root>
  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
  <resheader name="version"><value>2.0</value></resheader>
  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
  <data name="Hello" xml:space="preserve"><value>%s</value></data>
</root>
"""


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
        self.unix = self.mono_set = None  # UnixAsset.dll variants; the deployfiles-mono-set check's set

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


def deploy_items(r):
    """(normalised path, QClrRelativePath with '/', TargetFramework, QClrRuntime) of each QClrGetDeployFiles item,
    sorted."""
    return sorted((norm(i["Identity"]), i.get("QClrRelativePath", "").replace("\\", "/"), i.get("TargetFramework"),
                   i.get("QClrRuntime")) for i in r.json()["TargetResults"]["QClrGetDeployFiles"].get("Items", []))


def leg(folder, framework, names):
    """The deploy_items entries expected for names in one framework's output folder."""
    runtime = "nanoclr" if framework == NANO else "mono"
    return [(norm(folder / n), n, framework, runtime) for n in names]


def built_pdb(folder, name):
    """[name.pdb] if the build left one: the Mono set holds the .pdb only when it exists."""
    return [f"{name}.pdb"] if (folder / f"{name}.pdb").is_file() else []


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


def pack_unix_asset(ctx):
    """A net10.0 package with lib/, runtimes/unix/lib/ and runtimes/win/lib/ variants of UnixAsset.dll (the classlib's
    bytes plus UNIX_SUFFIX's), packed by dotnet pack from a nuspec. Returns {variant: bytes}."""
    lib = write_project(ctx.work / "unixasset", UNIX_ASSEMBLY, dict(TargetFramework=NET, ImplicitUsings="disable"),
                        files={"Asset.cs": UNIX_ASSET_CS}, sdk="Microsoft.NET.Sdk")
    r = ctx.build("unixasset-build", lib, "-c", "Release", verbosity="q")
    dll = lib.parent / "bin" / "Release" / NET / f"{UNIX_ASSEMBLY}.dll"
    if r.rc or not dll.is_file():
        fail(f"{UNIX_ASSEMBLY} did not compile (log {r.log})")
    folder = ctx.work / "unixasset-pkg"
    variants = {k: dll.read_bytes() + suffix for k, suffix in UNIX_SUFFIX.items()}
    for k, where in (("lib", f"lib/{NET}"), ("unix", f"runtimes/unix/lib/{NET}"), ("win", f"runtimes/win/lib/{NET}")):
        (folder / where).mkdir(parents=True)
        (folder / where / f"{UNIX_ASSEMBLY}.dll").write_bytes(variants[k])
    package = ET.Element("package")
    metadata = ET.SubElement(package, "metadata")
    for k, v in (("id", UNIX_PKG), ("version", PKG_VERSION), ("authors", "qclr-sdktest"),
                 ("description", "portable, runtimes/unix and runtimes/win variants of one assembly")):
        ET.SubElement(metadata, k).text = v
    files = ET.SubElement(package, "files")
    for d in ("lib", "runtimes"):
        ET.SubElement(files, "file", src=f"{d}\\**", target=d)
    ET.indent(package)
    (folder / f"{UNIX_PKG}.nuspec").write_text(xml(package), encoding="utf-8")
    # NU5128: the nuspec has no dependency groups for lib/net10.0
    pack = write_project(folder, "pack", dict(TargetFramework=NET, IncludeBuildOutput="false",
                                              NuspecFile=f"{UNIX_PKG}.nuspec",
                                              NuspecBasePath="$(MSBuildThisFileDirectory)", NoWarn="NU5128"),
                         sdk="Microsoft.NET.Sdk")
    r = ctx.run("unixasset-pack", ["dotnet", "pack", str(pack), "-nologo", "-tl:off", "-nodeReuse:false", "-o",
                                   str(ctx.feed)], folder)
    if r.rc or not (ctx.feed / f"{UNIX_PKG}.{PKG_VERSION}.nupkg").is_file():
        fail(f"dotnet pack of {UNIX_PKG} failed (exit {r.rc}, log {r.log})")
    return variants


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
                MDP_IN_PACKAGE + MDP_DLL, "Sdk/ref/.NETnanoFramework/v1.0/RedistList/FrameworkList.xml", "NOTICE.md",
                "Sdk/QClr.Mono.targets", RUN_IN_PACKAGE + RUN_DLL]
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

    def uncovered(prefix, own=()):
        """Files under prefix, other than QCLR's own (glob patterns), that match no NOTICE.md pattern."""
        tools = sorted(n[len(prefix):] for n in names if n.startswith(prefix))
        return [t for t in tools if not any(fnmatch.fnmatchcase(t, o) for o in own) and
                not any(fnmatch.fnmatchcase(t if "/" in p else t.rsplit("/", 1)[-1], p) for p in patterns)]
    if not patterns:
        problems.append("no file patterns found in NOTICE.md's table")
    else:
        if mdp := uncovered(MDP_IN_PACKAGE):
            problems.append(f"MDP files with no NOTICE.md row: {mdp}")
        # qclr-run.dll and its .deps.json/.runtimeconfig.json are QCLR's own (NOTICE.md's opening paragraph)
        if run := uncovered(RUN_IN_PACKAGE, own=("qclr-run.*",)):
            problems.append(f"qclr-run files with no NOTICE.md row: {run}")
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
    """The outer build merges both legs' sets, each item tagged with its framework and runtime (both check built it)."""
    proj = ctx.plain / "Both" / "Both.csproj"
    r = ctx.msbuild("deployfiles-outer", proj, "-t:QClrGetDeployFiles", "-getTargetResult:QClrGetDeployFiles")
    if r.rc:
        return [f"QClrGetDeployFiles on the outer build failed (exit {r.rc}, errors {r.errors}, log {r.log})"]
    bin_ = proj.parent / "bin" / "Debug"
    want = sorted(leg(bin_ / NANO, NANO, ["mscorlib.pe", "nfdebug.pe"]) +
                  leg(bin_ / NET, NET, ["nfdebug.dll", "nfdebug.pdb"]))
    if (got := deploy_items(r)) != want:
        return [f"returned {got}, expected {want} (log {r.log})"]
    return []


def check_deployfiles_mono(ctx):
    """A net10.0-only project, as TargetFramework (SymNet, built by the symbols check) and as a one-item
    TargetFrameworks (MonoOnly, not built): the app's .dll, and its .pdb when the build left one."""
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
        if r.rc:
            problems.append(f"{label}: QClrGetDeployFiles failed (exit {r.rc}, errors {r.errors}, log {r.log})")
            continue
        out, name = proj.parent / "bin" / "Debug" / NET, proj.stem
        want = sorted(leg(out, NET, [f"{name}.dll", *built_pdb(out, name)]))
        if (got := deploy_items(r)) != want:
            problems.append(f"{label}: returned {got}, expected {want} (log {r.log})")
    if not (ctx.plain / "SymNet" / "bin" / "Debug" / NET / "SymNet.pdb").is_file():
        problems.append("SymNet has no .pdb: the symbols check's build should have left one")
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

    # run and deploy (task 0011): MSBuild's own errors, all before qclr-run would start. A qclr-run that doesn't exist
    # and a targets file that doesn't exist keep any regression from reaching a real target.
    no_tool = f"-p:QClrRunTool={ctx.work / 'missing' / RUN_DLL}"
    no_targets = f"-p:QClrTargetsFile={ctx.work / 'missing' / 'targets.json'}"

    def response_files(proj):
        return sorted(str(p) for p in (proj.parent / "obj").rglob("qclr-*.rsp"))

    def written_nothing(problems, proj):
        if not problems and (rsp := response_files(proj)):
            problems.append(f"a response file was written: {rsp}")
        return problems

    def run_local_nano():
        proj = nano_fixture(ctx, "RunLocalNano")
        return only(expect_error(ctx, "qclr1041", proj, "QCLR1041", ["QClrRunLocal"], "-t:ComputeRunArguments",
                                 "-p:QClrRunLocal=true", no_targets))

    def deploy_dir_multi():
        proj = write_project(ctx.errors / "DeployDirMulti", "DeployDirMulti",
                             dict(OutputType="Exe", TargetFrameworks=f"{NANO};{NET}"),
                             [(NANOCLR_ONLY, [pkg(META_PKG)])], {"Program.cs": MAIN_CS})
        return written_nothing(only(expect_error(ctx, "qclr1046", proj, "QCLR1046", ["pick one with -f"], "-t:QClrDeploy",
                                                 "-p:QClrDeployDir=/tmp/qclr-sdktest", f"-p:QClrTarget={RUN_TARGET}",
                                                 no_tool, no_targets)), proj)

    def deploy_failed():
        """A qclr-run that exits nonzero without a canonical error line (dotnet exec of a non-assembly): QCLR1045
        alone, no MSB3073; the deploy rsp was written first."""
        proj = nano_fixture(ctx, "DeployFailed")
        targets = str(ctx.work / "missing" / "targets.json")
        problems, r = expect_error(ctx, "qclr1045", proj, "QCLR1045", ["qclr-run deploy failed (exit"], "-t:QClrDeploy",
                                   f"-p:QClrRunTool={fake_tool(ctx)}", f"-p:QClrTarget={RUN_TARGET}",
                                   "-p:QClrDeployDir=/tmp/qclr-sdktest", f"-p:QClrTargetsFile={targets}")
        rsp = proj.parent / "obj" / "Debug" / NANO / "qclr-deploy.rsp"
        header = ["deploy", "--runtime", "nanoclr", "--app-name", "DeployFailed", "--target", RUN_TARGET,
                  "--targets-file", targets, "--deploy-dir", "/tmp/qclr-sdktest"]
        if not rsp.is_file():
            problems.append(f"no {rsp}")
        elif (lines := rsp.read_text(encoding="utf-8").split("\n"))[:len(header)] != header:
            problems.append(f"the deploy rsp starts {lines[:len(header)]}, expected {header}")
        return problems

    def missing_tool(label, target):
        def run():
            proj = nano_fixture(ctx, "MissingRunTool")
            return written_nothing(only(expect_error(ctx, label, proj, "QCLR1047", ["qclr-run not found at"], target,
                                                     f"-p:QClrTarget={RUN_TARGET}", no_tool, no_targets)), proj)
        return run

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
        ("errors.qclr1041", run_local_nano),
        ("errors.qclr1045", deploy_failed),
        ("errors.qclr1046", deploy_dir_multi),
        ("errors.qclr1047", missing_tool("qclr1047", "-t:ComputeRunArguments")),
        ("errors.qclr1047-deploy", missing_tool("qclr1047-deploy", "-t:QClrDeploy")),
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
    the outer build returns both legs' deploy sets, and Lib is built once (no second build configuration)."""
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
    bin_ = app.parent / "bin" / "Debug"
    want = sorted(leg(bin_ / NANO, NANO, ["mscorlib.pe", "SpikeLib.pe", "SpikeBothApp.pe"]) +
                  leg(bin_ / NET, NET, ["SpikeBothApp.dll", "SpikeBothApp.pdb"]))
    if (got := deploy_items(r)) != want:
        problems.append(f"returned {got}, expected {want} (log {r.log})")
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


def check_publish(ctx, app):
    """dotnet publish of the nanoCLR App holds the full deploy set and the App's .pdbx (the release check built it)."""
    out, bin_ = ctx.work / "publish" / "App", app.parent / "bin" / "Release" / NANO
    r = ctx.run("publish", ["dotnet", "publish", str(app), "-nologo", "-tl:off", "-nodeReuse:false", "-v:m", "-c",
                            "Release", "-o", str(out)], app.parent)
    problems = []
    if not r.built(problems, "dotnet publish -c Release of the App"):
        return problems
    names = sorted(p.relative_to(out).as_posix() for p in out.rglob("*") if p.is_file())
    for n in ("SpikeApp.pe", "SpikeApp.pdbx", "SpikeLib.pe", "mscorlib.pe"):
        if n not in names:
            problems.append(f"no {n} in the publish folder (it has {names}, log {r.log})")
        elif not same(out / n, bin_ / n):
            problems.append(f"the published {n} differs from bin/Release/{NANO}'s")
    return problems


def fake_tool(ctx):
    """An existing QClrRunTool that isn't an assembly: the hook checks only that it exists (QCLR1047), and
    `dotnet exec` of it fails at once, before anything could connect to a target."""
    tool = ctx.work / "fake-tool" / "qclr-run-fake.dll"
    tool.parent.mkdir(exist_ok=True)
    tool.write_bytes(b"not a real qclr-run\n")
    return tool


def env_item():
    return ("QClrRunEnvironment", {"Include": ENV_NAME, "Value": ENV_VALUE})


def multi_project(ctx):
    """A netnano1.0;net10.0 App. Its Mono leg has a ProjectReference to a plain net10.0 library, the UnixAsset
    package, a neutral and a German resx (a satellite) and a CopyToOutputDirectory file in a subfolder; both legs
    have a QClrRunEnvironment item."""
    lib = write_project(ctx.plain / "MonoLib", "MonoLib", dict(TargetFramework=NET, ImplicitUsings="disable"),
                        files={"Greeter.cs": MONO_LIB_CS, "LibStrings.resx": RESX % "Hello",
                               "LibStrings.de.resx": RESX % "Hallo"}, sdk="Microsoft.NET.Sdk")
    folder = ctx.plain / "Multi"
    (folder / "data").mkdir(parents=True)
    (folder / "data" / "settings.txt").write_text("setting=1\n", encoding="utf-8")
    return write_project(folder, "Multi", dict(OutputType="Exe", TargetFrameworks=f"{NANO};{NET}"), [
        (None, [env_item()]),
        (NANOCLR_ONLY, [pkg(META_PKG), ("EmbeddedResource", {"Remove": "*.resx"})]),
        (MONO_ONLY, [pkg(UNIX_PKG), ("ProjectReference", {"Include": str(lib)}),
                     ("None", {"Update": "data\\settings.txt", "CopyToOutputDirectory": "PreserveNewest"})])],
        {"Program.cs": MULTI_CS, "Strings.resx": RESX % "Hello", "Strings.de.resx": RESX % "Hallo"})


def check_deployfiles_mono_set(ctx, proj):
    """The Mono leg's QClrGetDeployFiles after a build: exactly the files Mono needs, laid out as the app folder."""
    problems = []
    if not ctx.build("multi", proj).built(problems, "the two-framework App with the Mono extras"):
        return problems
    r = ctx.msbuild("deployfiles-mono-set", proj, f"-p:TargetFramework={NET}", "-t:QClrGetDeployFiles",
                    "-getTargetResult:QClrGetDeployFiles")
    if r.rc:
        return [f"QClrGetDeployFiles for {NET} failed (exit {r.rc}, errors {r.errors}, log {r.log})"]
    items = r.json()["TargetResults"]["QClrGetDeployFiles"].get("Items", [])
    rel = sorted(i.get("QClrRelativePath", "").replace("\\", "/") for i in items)
    out = proj.parent / "bin" / "Debug" / NET
    # MonoLib's .pdb and satellite are deployfiles-mono-references' subject: allowed here, not required
    want = sorted(["Multi.dll", "Multi.pdb", "MonoLib.dll", "de/Multi.resources.dll", "data/settings.txt",
                   f"{UNIX_ASSEMBLY}.dll", *(n for n in MONO_REFERENCE_RELATED if n in rel)])
    if rel != want:
        problems.append(f"relative paths {rel}, expected {want} (log {r.log})")
    if leaked := [n for n in rel if n.endswith((".deps.json", ".runtimeconfig.json"))]:
        problems.append(f"the set holds {leaked}, which Mono doesn't read")
    if untagged := [(i.get("QClrRelativePath"), i.get("TargetFramework"), i.get("QClrRuntime")) for i in items
                    if (i.get("TargetFramework"), i.get("QClrRuntime")) != (NET, "mono")]:
        problems.append(f"items not tagged {NET}/mono: {untagged}")
    if missing := [i["Identity"] for i in items if not Path(i["Identity"]).is_file()]:
        problems.append(f"files that don't exist: {missing}")
    for i in items:  # the app's own files come from its output folder
        r_path = i.get("QClrRelativePath", "").replace("\\", "/")
        if r_path in ("Multi.dll", "Multi.pdb", "de/Multi.resources.dll") and norm(i["Identity"]) != norm(out / r_path):
            problems.append(f"{r_path} comes from {i['Identity']}, not {out}")
    assets = [i for i in items if Path(i["Identity"]).name.lower() == f"{UNIX_ASSEMBLY}.dll".lower()]
    paths = [i["Identity"] for i in assets]
    if len(assets) != 1:
        problems.append(f"{len(assets)} {UNIX_ASSEMBLY}.dll items, expected one (the unix asset): {paths}")
    for i in assets:
        data = Path(i["Identity"]).read_bytes() if Path(i["Identity"]).is_file() else b""
        which = next((k for k, v in ctx.unix.items() if v == data), "unknown")
        if which != "unix":
            problems.append(f"{UNIX_ASSEMBLY}.dll is the {which} variant ({i['Identity']}), expected runtimes/unix's")
    if win := [i["Identity"] for i in items if "/runtimes/win/" in i["Identity"].replace("\\", "/").lower()]:
        problems.append(f"runtimes/win assets in the set: {win}")
    ctx.mono_set = sorted((norm(i["Identity"]), i.get("QClrRelativePath", "").replace("\\", "/")) for i in items)
    return problems


def check_deployfiles_mono_references(ctx, proj):
    """A ProjectReference's .pdb and satellite (ReferenceCopyLocalPaths files, which the build copies) are in the Mono
    set when QClrGetDeployFiles runs on its own, as dotnet run's ComputeRunArguments and the VS extension run it, and
    that set equals the one from Build;QClrGetDeployFiles in one invocation, as QClrDeploy runs it. ResolveAssembly-
    References finds related files and satellites only when BuildingProject is true (Microsoft.Common's
    ResolveAssemblyReferencesFindRelatedFiles/-Satellites default), i.e. inside a Build."""
    out = proj.parent / "bin" / "Debug" / NET
    problems = [f"the build left no {n} in {out}" for n in MONO_REFERENCE_RELATED if not (out / n).is_file()]
    sets = {}
    for label, targets in (("alone", "QClrGetDeployFiles"), ("with-build", "Build;QClrGetDeployFiles")):
        r = ctx.msbuild(f"deployfiles-mono-references-{label}", proj, f"-p:TargetFramework={NET}", f"-t:{targets}",
                        "-getTargetResult:QClrGetDeployFiles")
        if r.rc:
            return problems + [f"-t:{targets} failed (exit {r.rc}, errors {r.errors}, log {r.log})"]
        sets[label] = deploy_items(r)
        rel = [item[1] for item in sets[label]]
        if missing := [n for n in MONO_REFERENCE_RELATED if n not in rel]:
            problems.append(f"-t:{targets}: {missing} missing from the set (log {r.log})")
    if sets["alone"] != sets["with-build"]:
        only = sorted(set(sets["with-build"]) ^ set(sets["alone"]))
        problems.append(f"QClrGetDeployFiles alone and after Build differ: {only}")
    return problems


def run_hook_problems(ctx, label, proj, framework, tool, header, files, *extra, rsp=None):
    """-t:ComputeRunArguments (nothing runs): RunCommand is the dotnet host, RunArguments is exec "<tool>" "@<rsp>" --,
    and the rsp (default obj/Debug/<framework>/qclr-run.rsp) is UTF-8 without BOM, one argument per LF-ended line:
    header, then a <full path>|<relative path> line for each of files ((normalised path, relative path) pairs, in any
    order)."""
    r = ctx.msbuild(label, proj, "-restore", "-t:ComputeRunArguments", "-getProperty:RunCommand",
                    "-getProperty:RunArguments", "-getProperty:RunWorkingDirectory", *extra)
    if r.rc:
        return [f"{label}: -t:ComputeRunArguments failed (exit {r.rc}, errors {r.errors}, log {r.log})"]
    problems = []
    p = r.json()["Properties"]
    rsp = rsp or proj.parent / "obj" / "Debug" / framework / "qclr-run.rsp"
    if Path(p.get("RunCommand") or "x").stem.lower() != "dotnet":
        problems.append(f"{label}: RunCommand is {p.get('RunCommand')!r}, not the dotnet host")
    if not (m := re.fullmatch(r'exec "([^"]+)" "@([^"]+)" --', p.get("RunArguments") or "")):
        problems.append(f'{label}: RunArguments is {p.get("RunArguments")!r}, expected exec "<tool>" "@<rsp>" --')
    elif norm(m[1]) != norm(tool) or norm(m[2]) != norm(rsp):
        problems.append(f"{label}: RunArguments names {m[1]} and {m[2]}, expected {tool} and {rsp}")
    if norm(p.get("RunWorkingDirectory") or "x") != norm(proj.parent):
        problems.append(f"{label}: RunWorkingDirectory is {p.get('RunWorkingDirectory')!r}, not the project's folder")
    if not rsp.is_file():
        return problems + [f"{label}: no {rsp}"]
    raw = rsp.read_bytes()
    if raw.startswith(b"\xef\xbb\xbf") or b"\r" in raw or not raw.endswith(b"\n"):
        problems.append(f"{label}: {rsp} is not BOM-less text with LF line ends")
    lines = raw.decode("utf-8", errors="replace").replace("\r", "")[:-1].split("\n")
    if lines[:len(header)] != header:
        problems.append(f"{label}: the rsp starts {lines[:len(header)]}, expected {header} ({rsp})")
    file_lines = lines[len(header):]
    if bare := [line for line in file_lines if "|" not in line]:
        problems.append(f"{label}: file lines without |<relative path>: {bare}")
    got = sorted((norm(path), relative.replace("\\", "/")) for path, _, relative in
                 (line.partition("|") for line in file_lines))
    if got != sorted(files):
        problems.append(f"{label}: the rsp lists {got}, expected {sorted(files)} ({rsp})")
    return problems


def run_options(ctx):
    """The -p: options every run-hook check passes, and the rsp lines they give (after --target)."""
    interpreter = f"{ctx.work / 'interpreter' / 'posix-qnx-{arch}-ipc'}{os.sep}"
    targets = str(ctx.work / "missing" / "targets.json")
    return ([f"-p:QClrTarget={RUN_TARGET}", f"-p:QClrInterpreterBuild={interpreter}", f"-p:QClrTargetsFile={targets}"],
            ["--interpreter", interpreter, "--targets-file", targets])


def check_run_arguments(ctx):
    """A single-targeted netnano1.0 App with the SDK's own qclr-run."""
    proj = write_project(ctx.plain / "RunNano", "RunNano", dict(OutputType="Exe", TargetFramework=NANO),
                         [(None, [pkg(META_PKG), env_item()])], {"Program.cs": MAIN_CS})
    tool = ctx.packages / "qclr.sdk" / ctx.version.lower() / "Sdk" / "tools" / "QClr.Run" / RUN_DLL
    options, lines = run_options(ctx)
    header = ["run", "--runtime", "nanoclr", "--app-name", "RunNano", "--target", RUN_TARGET, *lines,
              "--env", f"{ENV_NAME}={ENV_VALUE}"]
    out = proj.parent / "bin" / "Debug" / NANO
    files = [(norm(out / n), n) for n in ("mscorlib.pe", "RunNano.pe")]
    problems = run_hook_problems(ctx, "run-arguments", proj, NANO, tool, header, files, *options)
    if not tool.is_file():
        problems.append(f"the default QClrRunTool, {tool}, isn't in the restored SDK")
    return problems


def check_run_arguments_artifacts(ctx):
    """A netnano1.0 App under UseArtifactsOutput (a Directory.Build.props beside it), where IntermediateOutputPath is
    absolute: the rsp goes to artifacts/obj/<project>/debug/."""
    folder = ctx.plain / "RunArtifacts"
    folder.mkdir(parents=True)
    (folder / "Directory.Build.props").write_text(
        "<Project>\n  <PropertyGroup>\n    <UseArtifactsOutput>true</UseArtifactsOutput>\n  </PropertyGroup>\n"
        "</Project>\n", encoding="utf-8")
    proj = write_project(folder, "RunArtifacts", dict(OutputType="Exe", TargetFramework=NANO),
                         [(None, [pkg(META_PKG), env_item()])], {"Program.cs": MAIN_CS})
    tool = ctx.packages / "qclr.sdk" / ctx.version.lower() / "Sdk" / "tools" / "QClr.Run" / RUN_DLL
    options, lines = run_options(ctx)
    header = ["run", "--runtime", "nanoclr", "--app-name", "RunArtifacts", "--target", RUN_TARGET, *lines,
              "--env", f"{ENV_NAME}={ENV_VALUE}"]
    out = folder / "artifacts" / "bin" / "RunArtifacts" / "debug"
    return run_hook_problems(ctx, "run-arguments-artifacts", proj, NANO, tool, header,
                             [(norm(out / n), n) for n in ("mscorlib.pe", "RunArtifacts.pe")], *options,
                             rsp=folder / "artifacts" / "obj" / "RunArtifacts" / "debug" / "qclr-run.rsp")


def check_run_arguments_multi(ctx, proj):
    """The two-framework App with -p:TargetFramework, QClrRunTool set to another existing file, QClrArch,
    QClrRunVerbose and QClrMonoRuntime (both runtime folders set): each rsp names only its own runtime's folder,
    --interpreter for nanoclr and --mono-runtime for mono, verbatim; then QClrRunLocal=true on net10.0 keeps the
    SDK's own run."""
    tool = fake_tool(ctx)
    options, lines = run_options(ctx)
    interpreter_lines, targets_lines = lines[:2], lines[2:]
    mono_runtime = f"{ctx.work / 'mono;runtime' / 'qnx-{arch}'}{os.sep}"  # ';' as %3B: -p: splits on a bare one
    options += [f"-p:QClrRunTool={tool}", "-p:QClrArch=aarch64", "-p:QClrRunVerbose=true",
                f"-p:QClrMonoRuntime={mono_runtime.replace(';', '%3B')}"]

    def header(runtime, folder_lines):
        return ["run", "--runtime", runtime, "--app-name", "Multi", "--target", RUN_TARGET, "--arch", "aarch64",
                *folder_lines, *targets_lines, "-v", "--env", f"{ENV_NAME}={ENV_VALUE}"]

    def other_runtime(label, rsp, present, absent):
        """The rsp's own runtime folder option is there and the other one isn't, anywhere in the file."""
        if not rsp.is_file():
            return []  # run_hook_problems reports it
        got = rsp.read_text(encoding="utf-8").split("\n")
        return ([f"{label}: no {present} line in {rsp}"] if present not in got else []) + \
               ([f"{label}: {absent} in {rsp}, which only the other runtime takes"] if absent in got else [])
    out = proj.parent / "bin" / "Debug" / NANO
    problems = run_hook_problems(ctx, f"run-arguments-{NANO}", proj, NANO, tool,
                                 header("nanoclr", interpreter_lines),
                                 [(norm(out / n), n) for n in ("mscorlib.pe", "Multi.pe")],
                                 f"-p:TargetFramework={NANO}", *options)
    problems += other_runtime(f"run-arguments-{NANO}", proj.parent / "obj" / "Debug" / NANO / "qclr-run.rsp",
                              "--interpreter", "--mono-runtime")
    if ctx.mono_set is None:
        problems.append("no Mono deploy set from the deployfiles-mono-set check to compare with")
    else:
        problems += run_hook_problems(ctx, f"run-arguments-{NET}", proj, NET, tool,
                                      header("mono", ["--mono-runtime", mono_runtime]), ctx.mono_set,
                                      f"-p:TargetFramework={NET}", *options)
        problems += other_runtime(f"run-arguments-{NET}", proj.parent / "obj" / "Debug" / NET / "qclr-run.rsp",
                                  "--mono-runtime", "--interpreter")
    r = ctx.msbuild("run-arguments-local", proj, "-restore", "-t:ComputeRunArguments", "-getProperty:RunCommand",
                    "-getProperty:RunArguments", f"-p:TargetFramework={NET}", "-p:QClrRunLocal=true", *options)
    if r.rc:
        problems.append(f"QClrRunLocal=true on {NET} failed (exit {r.rc}, errors {r.errors}, log {r.log})")
    else:
        p = r.json()["Properties"]
        text = f"{p.get('RunCommand')} {p.get('RunArguments')}"
        if "qclr-run.rsp" in text or tool.name in text:
            problems.append(f"QClrRunLocal=true on {NET} still runs qclr-run: {text} (log {r.log})")
    return problems


def unicode_project(ctx):
    """A netnano1.0 App in a folder whose name has a space and a non-ASCII letter (UNICODE_FOLDER)."""
    return write_project(ctx.plain / UNICODE_FOLDER / "RunUnicode", "RunUnicode",
                         dict(OutputType="Exe", TargetFramework=NANO), [(None, [pkg(META_PKG), env_item()])],
                         {"Program.cs": MAIN_CS})


def check_run_arguments_unicode(ctx, proj):
    """The response-file writer and RunArguments' quoting for a project under UNICODE_FOLDER: the rsp path in
    RunArguments, and each deploy file's path in the rsp (UTF-8), are the real ones."""
    tool = ctx.packages / "qclr.sdk" / ctx.version.lower() / "Sdk" / "tools" / "QClr.Run" / RUN_DLL
    options, lines = run_options(ctx)
    header = ["run", "--runtime", "nanoclr", "--app-name", "RunUnicode", "--target", RUN_TARGET, *lines,
              "--env", f"{ENV_NAME}={ENV_VALUE}"]
    out = proj.parent / "bin" / "Debug" / NANO
    return run_hook_problems(ctx, "run-arguments-unicode", proj, NANO, tool, header,
                             [(norm(out / n), n) for n in ("mscorlib.pe", "RunUnicode.pe")], *options)


def check_deploy_unicode(ctx, proj):
    """-t:QClrDeploy of the UNICODE_FOLDER App with the packed qclr-run: _QClrDeployOne's Exec (cmd.exe) passes the
    rsp's path, and qclr-run then finds every deploy file the rsp names, as far as a target whose known_hosts file is
    empty, where it stops before any network use ("has no key in"). A path mangled by a code page would end at "response
    file ... doesn't exist" or "deploy file ... doesn't exist" instead."""
    interpreter = ctx.work / "unicode-interpreter" / "posix-qnx-x86_64-ipc"  # only checked to exist
    for f in ("bin/nanoFramework.nanoCLR.test", "lib/nanoFramework.nanoCLR.so"):
        (interpreter / f).parent.mkdir(parents=True, exist_ok=True)
        (interpreter / f).write_bytes(b"not a runner\n")
    known, targets = ctx.work / "unicode-known_hosts", ctx.work / "unicode-targets.json"
    known.write_text("", encoding="utf-8")
    targets.write_text(json.dumps({"version": 1, "targets": [dict(
        name="local", host="127.0.0.1", port=22, user="root", identity=str(ctx.work / "no-key"),
        knownHosts=str(known), arch="x86_64", root="/tmp/qclr-sdktest-none", default=True)]}, indent=2),
        encoding="utf-8")
    r = ctx.build("deploy-unicode", proj, "-t:QClrDeploy", "-p:QClrTarget=local", f"-p:QClrTargetsFile={targets}",
                  f"-p:QClrInterpreterBuild={ctx.work / 'unicode-interpreter' / 'posix-qnx-{arch}-ipc'}{os.sep}")
    rsp = proj.parent / "obj" / "Debug" / NANO / "qclr-deploy.rsp"
    problems = [] if rsp.is_file() else [f"no {rsp}"]
    if r.rc == 0 or "has no key in" not in r.out:
        problems.append(f"the deploy didn't stop at the empty known_hosts (exit {r.rc}, log {r.log})")
    if bad := [t for t in ("doesn't exist", "QCLR1045", "MSB3073") if t in r.out]:
        problems.append(f"the deploy output has {bad} (log {r.log})")
    return problems


def copy_native_fixtures(ctx):
    """The QNX probe libraries (tests/QClr.Run.Tests/Fixtures/<arch>/*.so.1) under UNICODE_FOLDER/natives; returns it."""
    folder = ctx.plain / UNICODE_FOLDER / "natives"
    for arch in NATIVE_ARCHS:
        (folder / arch).mkdir(parents=True, exist_ok=True)
        for f in sorted((NATIVE_FIXTURES / arch).glob("*.so.1")):
            shutil.copyfile(f, folder / arch / f.name)
    return folder


def native_item(include, arch=None, name=None):
    return ("QClrNativeLibrary", {"Include": include, **({"Arch": arch} if arch is not None else {}),
                                  **({"TargetName": name} if name else {})})


def native_lines(rsp):
    """The rsp's --native-file values as (arch, normalised path, name or None) in file order, and problems with their
    form (an option line with no value after it, or a value that isn't ARCH|PATH[|NAME])."""
    lines = rsp.read_text(encoding="utf-8").split("\n") if rsp.is_file() else []
    values, problems = [], []
    for i, line in enumerate(lines):
        if line != "--native-file":
            continue
        value = lines[i + 1] if i + 1 < len(lines) else ""
        parts = value.split("|")
        if len(parts) not in (2, 3) or not all(parts):
            problems.append(f"--native-file value {value!r} isn't ARCH|PATH or ARCH|PATH|NAME")
            continue
        values.append((parts[0], norm(parts[1]), parts[2] if len(parts) == 3 else None))
    return values, problems


def dotnet_run(ctx, label, proj, *extra):
    """dotnet run with QClrRunTool a file dotnet exec rejects at once: the hook writes the rsp, nothing connects."""
    return ctx.run(label, ["dotnet", "run", "--project", str(proj), f"-p:QClrRunTool={fake_tool(ctx)}",
                           *run_options(ctx)[0], *extra], proj.parent)


def native_app(ctx, name, items, frameworks=NET):
    """A Mono (or two-framework) App in UNICODE_FOLDER with QClrNativeLibrary items."""
    props = dict(OutputType="Exe")
    props["TargetFrameworks" if ";" in frameworks else "TargetFramework"] = frameworks
    groups = [(None, items)] + ([(NANOCLR_ONLY, [pkg(META_PKG)])] if NANO in frameworks else [])
    return write_project(ctx.plain / UNICODE_FOLDER / name, name, props, groups, {"Program.cs": MAIN_CS})


def check_native_rsp(ctx, natives):
    """A net10.0 App's QClrNativeLibrary items become --native-file ARCH|<full path>[|TargetName] lines in dotnet run's
    rsp: a relative wildcard item expanded to each x86_64 library, two aarch64 items, TargetName only where it is set;
    every path under UNICODE_FOLDER. The build doesn't copy them into bin/."""
    x86 = sorted((natives / "x86_64").glob("*.so.1"))
    proj = native_app(ctx, "NativeApp", [
        native_item("..\\natives\\x86_64\\*.so.1", "x86_64"),
        native_item("..\\natives\\aarch64\\libqclra-plain.so.1", "aarch64", "libqclra.so"),
        native_item("..\\natives\\aarch64\\libqclrb.so.1", "aarch64")])
    ctx.native_app = proj
    r = dotnet_run(ctx, "native-rsp", proj)
    rsp = proj.parent / "obj" / "Debug" / NET / "qclr-run.rsp"
    got, problems = native_lines(rsp)
    want = sorted([("x86_64", norm(f), None) for f in x86] +
                  [("aarch64", norm(natives / "aarch64" / "libqclra-plain.so.1"), "libqclra.so"),
                   ("aarch64", norm(natives / "aarch64" / "libqclrb.so.1"), None)])
    if not rsp.is_file() or re.search(r"error\s+(QCLR|CS|MSB)", r.out):
        return [f"dotnet run didn't get as far as the rsp (exit {r.rc}, errors {r.errors}, log {r.log})"]
    if sorted(got) != want or len(x86) != 5:
        problems.append(f"--native-file values {got}, expected {want} (rsp {rsp})")
    bin_ = proj.parent / "bin" / "Debug" / NET
    if copied := sorted(p.name for p in bin_.rglob("*.so*")):
        problems.append(f"the build copied native libraries into bin/: {copied}")
    return problems


def check_debug_rsp(ctx):
    """dotnet run -p:QClrDebugPort=0 -p:QClrStopOnStdin=true on a net10.0 App: the rsp has '--debug' then '0', and
    '--stop-on-stdin' (task 0013); without them, neither."""
    proj = native_app(ctx, "DebugApp", [])
    rsp = proj.parent / "obj" / "Debug" / NET / "qclr-run.rsp"
    problems = []
    for label, extra, want in (("debug-rsp-on", ["-p:QClrDebugPort=0", "-p:QClrStopOnStdin=true"], True),
                               ("debug-rsp-off", [], False)):
        r = dotnet_run(ctx, label, proj, *extra)
        lines = rsp.read_text(encoding="utf-8").split("\n") if rsp.is_file() else []
        if not rsp.is_file() or re.search(r"error\s+(QCLR|CS|MSB)", r.out):
            problems.append(f"{label}: dotnet run didn't get as far as the rsp (exit {r.rc}, errors {r.errors}, log {r.log})")
            continue
        has_debug = any(a == "--debug" and b == "0" for a, b in zip(lines, lines[1:]))
        if has_debug != want or ("--stop-on-stdin" in lines) != want:
            problems.append(f"{label}: --debug 0 {'missing' if want else 'present'} or --stop-on-stdin wrong in {rsp}: {lines[:12]}")
    return problems


def check_debug_rsp_nano(ctx, multi):
    """(task 0014) dotnet run -p:QClrDebugPort=0 with QClrDebugTokenFile and QClrDebugInterpreterBuild on the
    two-framework App: the netnano1.0 leg's rsp has '--debug 0', '--debug-token-file <file>' and '--debug-interpreter
    <folder>'; the net10.0 leg's has '--debug 0' and neither of the others (a debug adapter passes them on every
    launch, before it knows the runtime)."""
    token = ctx.work / "debug-token.txt"
    token.write_text("t" * 64, encoding="ascii")
    interpreter = ctx.work / "dbg-{arch}"
    props = ["-p:QClrDebugPort=0", f"-p:QClrDebugTokenFile={token}", f"-p:QClrDebugInterpreterBuild={interpreter}"]
    problems = []
    # the last: the netnano1.0 leg with the token and debugger build but no QClrDebugPort gets none of the three
    for label, framework, nano, extra in (("debug-rsp-nano", NANO, True, props),
                                          ("debug-rsp-mono-token", NET, False, props),
                                          ("debug-rsp-nano-no-port", NANO, False, props[1:])):
        rsp = multi.parent / "obj" / "Debug" / framework / "qclr-run.rsp"
        r = dotnet_run(ctx, label, multi, "-f", framework, *extra)
        lines = rsp.read_text(encoding="utf-8").split("\n") if rsp.is_file() else []
        if not rsp.is_file() or re.search(r"error\s+(QCLR|CS|MSB)", r.out):
            problems.append(f"{label}: dotnet run didn't get as far as the rsp (exit {r.rc}, errors {r.errors}, log {r.log})")
            continue
        pairs = set(zip(lines, lines[1:]))
        has_port = extra is props
        want = ({("--debug", "0")} if has_port else set()) | \
            ({("--debug-token-file", str(token)), ("--debug-interpreter", str(interpreter))} if nano else set())
        unwanted = set() if nano else {p for p in pairs if p[0] in ("--debug-token-file", "--debug-interpreter")}
        unwanted |= set() if has_port else {p for p in pairs if p[0] == "--debug"}
        if not want <= pairs or unwanted:
            problems.append(f"{label}: expected {sorted(want)} and nothing else of the debugger's in {rsp}: {lines[:16]}")
    return problems


def check_debug_qclr1052(ctx, multi):
    """QClrDebugPort is QCLR1052 from dotnet run for a value outside 0 and 1024-65535 (Mono leg) and with
    QClrRunLocal=true. It comes from the response-file task, not a build target, since -p: also reaches referenced
    projects: the two-framework App's Mono leg, which has a ProjectReference, gets exactly one distinct QCLR1052, logged
    against its own rsp. (The netnano1.0 leg is no longer refused since task 0014: check_debug_rsp_nano.)"""
    mono = ctx.plain / UNICODE_FOLDER / "DebugApp" / "DebugApp.csproj"
    problems = []
    for label, proj, extra in (("debug-1052-range", mono, ["-p:QClrDebugPort=70000"]),
                               ("debug-1052-text", mono, ["-p:QClrDebugPort=abc"]),
                               ("debug-1052-run-local", mono, ["-p:QClrDebugPort=0", "-p:QClrRunLocal=true"]),
                               ("debug-1052-projectref", multi, ["-f", NET, "-p:QClrDebugPort=abc"])):
        r = dotnet_run(ctx, label, proj, *extra)
        if r.rc == 0 or "QCLR1052" not in r.errors:
            problems.append(f"{label}: exit {r.rc}, errors {r.errors}, expected QCLR1052 (log {r.log})")
        elif label == "debug-1052-projectref":
            # MSBuild repeats an error in its summary: the distinct messages
            lines = {l.strip() for l in r.out.splitlines() if "error QCLR1052:" in l}
            if len(lines) != 1 or "MonoLib" in next(iter(lines)):
                problems.append(f"{label}: QCLR1052 messages {sorted(lines)}, expected one, from {multi.name} (log {r.log})")
    return problems


def native_bad_problems(ctx, label, items, bad, good=()):
    """A net10.0 App whose items include bad ones: dotnet build and dotnet run each fail with one QCLR1050, from
    _QClrCheckNativeLibraries (BeforeBuild), whose message names every bad item as '<Include> (Arch "<value>")'
    (bad: (Include, Arch) pairs) and no good one, before anything compiles (no obj/**/<App>.dll)."""
    proj = native_app(ctx, label, items)
    problems = []
    for how, r in (("dotnet build", ctx.build(f"{label}-build", proj)),
                   ("dotnet run", dotnet_run(ctx, f"{label}-run", proj))):
        # MSBuild repeats an error in its summary: the distinct messages
        messages = sorted(set(re.findall(r"error QCLR1050: (QClrNativeLibrary items need [^\[\n]*?)\s*(?:\[|$)",
                                         r.out, re.M)))
        named = [f'{include} (Arch "{arch}")' for include, arch in bad]
        unnamed = [f'{include} (Arch "{arch}")' for include, arch in good]
        if r.rc == 0 or r.errors != ["QCLR1050"] or len(messages) != 1 or \
                not all(n in messages[0] for n in named) or any(n in messages[0] for n in unnamed):
            problems.append(f"{how}: exit {r.rc}, errors {r.errors}, QCLR1050 messages {messages}; expected one naming "
                            f"{named} and not {unnamed} (log {r.log})")
        if compiled := [str(p) for p in proj.parent.glob(f"obj/**/{proj.stem}.dll")]:
            problems.append(f"{how}: compiled before QCLR1050: {compiled}")
    return problems


def check_native_qclr1050(ctx, natives):
    """An item without Arch and one with Arch="arm" (beside a good one): one QCLR1050 naming both."""
    no_arch, arm = "..\\natives\\x86_64\\libqclrb.so.1", "..\\natives\\aarch64\\libqclrb.so.1"
    return native_bad_problems(ctx, "NativeBad", [native_item(no_arch), native_item(arm, "arm"),
                                                  native_item("..\\natives\\aarch64\\libqclra-plain.so.1", "aarch64")],
                               [(no_arch, ""), (arm, "arm")])


def check_native_arch_case(ctx, natives):
    """Arch="X86_64" is refused before the build too (the check is a case-sensitive regex, as qclr-run's, not a
    condition's case-insensitive !=), alone and beside a good x86_64 item in either order: batching on %(Arch) alone
    would group the two spellings and judge both by the first; only the bad item is named."""
    item = "..\\natives\\x86_64\\libqclrb.so.1"
    other = "..\\natives\\x86_64\\libqclra-plain.so.1"
    good, bad = native_item(other, "x86_64"), native_item(item, "X86_64")
    return (native_bad_problems(ctx, "NativeCase", [bad], [(item, "X86_64")]) +
            native_bad_problems(ctx, "NativeCaseAfter", [good, bad], [(item, "X86_64")], [(other, "x86_64")]) +
            native_bad_problems(ctx, "NativeCaseBefore", [bad, good], [(item, "X86_64")], [(other, "x86_64")]))


def check_native_multi(ctx, natives):
    """A netnano1.0;net10.0 App with unconditional QClrNativeLibrary items: both legs build, the netnano1.0 leg's rsps
    (dotnet run's and QClrDeploy's) have no --native-file and the net10.0 leg's have both items."""
    proj = native_app(ctx, "NativeMulti", [native_item("..\\natives\\x86_64\\libqclrb.so.1", "x86_64"),
                                           native_item("..\\natives\\aarch64\\libqclrb.so.1", "aarch64")],
                      f"{NANO};{NET}")
    problems = []
    if not ctx.build("native-multi-build", proj).built(problems, "the two-framework App with native items"):
        return problems
    for fw, want in ((NANO, []), (NET, sorted([("x86_64", norm(natives / "x86_64" / "libqclrb.so.1"), None),
                                                 ("aarch64", norm(natives / "aarch64" / "libqclrb.so.1"), None)]))):
        r = dotnet_run(ctx, f"native-multi-{fw}", proj, "-f", fw)
        rsp = proj.parent / "obj" / "Debug" / fw / "qclr-run.rsp"
        got, bad = native_lines(rsp)
        if not rsp.is_file() or re.search(r"error\s+(QCLR|CS|MSB)", r.out):
            problems.append(f"{fw}: dotnet run didn't get as far as the rsp (exit {r.rc}, log {r.log})")
        elif sorted(got) != want or bad:
            problems.append(f"{fw}: --native-file values {got} {bad}, expected {want} ({rsp})")
        # QClrDeploy's rsp, from the same task: the fake tool fails after writing it
        r = ctx.build(f"native-multi-deploy-{fw}", proj, "-t:QClrDeploy", "-f", fw, f"-p:QClrRunTool={fake_tool(ctx)}",
                      "-p:QClrDeployDir=/tmp/qclr-sdktest", *run_options(ctx)[0])
        rsp = proj.parent / "obj" / "Debug" / fw / "qclr-deploy.rsp"
        got, bad = native_lines(rsp)
        if not rsp.is_file() or re.search(r"error\s+(CS|MSB)", r.out):
            problems.append(f"{fw}: QClrDeploy didn't get as far as the rsp (exit {r.rc}, log {r.log})")
        elif sorted(got) != want or bad:
            problems.append(f"{fw}: QClrDeploy's --native-file values {got} {bad}, expected {want} ({rsp})")
    return problems


def check_native_no_build(ctx):
    """dotnet run --no-build after native-rsp's good build, with an item edited to Arch="arm": BeforeBuild doesn't run,
    so the response-file task's own QCLR1050 stops the run (logged against the rsp), and the old rsp isn't rewritten."""
    proj = getattr(ctx, "native_app", None)
    rsp = proj.parent / "obj" / "Debug" / NET / "qclr-run.rsp" if proj else None
    if not proj or not rsp.is_file() or not list(proj.parent.glob(f"bin/Debug/{NET}/{proj.stem}.dll")):
        return ["no build from the native-rsp check to run without building"]
    before = rsp.read_bytes()
    text = proj.read_text(encoding="utf-8")
    proj.write_text(text.replace('Arch="aarch64" TargetName="libqclra.so"', 'Arch="arm" TargetName="libqclra.so"'),
                    encoding="utf-8")
    if proj.read_text(encoding="utf-8") == text:
        return [f"couldn't edit an item's Arch in {proj}"]
    r = dotnet_run(ctx, "native-no-build", proj, "--no-build")
    lines = [l for l in r.out.splitlines() if "error QCLR1050" in l]
    distinct = {l.split("error QCLR1050:", 1)[1].strip() for l in lines}  # MSBuild repeats it in its summary
    problems = []
    if r.rc == 0 or len(distinct) != 1 or not all("qclr-run.rsp" in l and "not 'arm'" in l for l in lines):
        problems.append(f"exit {r.rc}, QCLR1050 lines {lines[:2]}: expected the rsp task's, for Arch 'arm' "
                        f"(log {r.log})")
    if any("QClr.Mono.targets" in l for l in lines):  # where _QClrCheckNativeLibraries (BeforeBuild) logs its error
        problems.append(f"the BeforeBuild check ran under --no-build: {lines[:2]}")
    if rsp.read_bytes() != before:
        problems.append(f"{rsp} was rewritten despite the error")
    return problems


def check_clean_response_files(ctx, proj):
    """dotnet clean deletes obj/.../qclr-run.rsp and qclr-deploy.rsp (_QClrCleanResponseFiles)."""
    rsps = [proj.parent / "obj" / "Debug" / NANO / n for n in ("qclr-run.rsp", "qclr-deploy.rsp")]
    if missing := [f.name for f in rsps if not f.is_file()]:
        return [f"nothing to clean: {missing} missing (the two checks before make them)"]
    r = ctx.run("clean-response-files", ["dotnet", "clean", str(proj), "-nologo", "-tl:off", "-nodeReuse:false",
                                         "-v:m"], proj.parent)
    if r.rc:
        return [f"dotnet clean failed (exit {r.rc}, log {r.log})"]
    return [f"dotnet clean left {f}" for f in rsps if f.exists()]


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
    ctx.unix = pack_unix_asset(ctx)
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
    multi = multi_project(ctx)
    run("deployfiles-mono-set", check_deployfiles_mono_set, ctx, multi)
    run("deployfiles-mono-references", check_deployfiles_mono_references, ctx, multi)  # after the build above
    run("run-arguments", check_run_arguments, ctx)
    run("run-arguments-artifacts", check_run_arguments_artifacts, ctx)
    run("run-arguments-multi", check_run_arguments_multi, ctx, multi)  # uses deployfiles-mono-set's set
    unicode = unicode_project(ctx)
    run("run-arguments-unicode", check_run_arguments_unicode, ctx, unicode)
    run("deploy-unicode", check_deploy_unicode, ctx, unicode)
    run("clean-response-files", check_clean_response_files, ctx, unicode)  # the two checks above made them
    natives = copy_native_fixtures(ctx)
    run("native-rsp", check_native_rsp, ctx, natives)
    run("native-qclr1050", check_native_qclr1050, ctx, natives)
    run("native-arch-case", check_native_arch_case, ctx, natives)
    run("native-multi", check_native_multi, ctx, natives)
    run("native-no-build", check_native_no_build, ctx)  # edits native-rsp's App: after it
    run("debug-rsp", check_debug_rsp, ctx)
    run("debug-rsp-nano", check_debug_rsp_nano, ctx, multi)
    run("debug-qclr1052", check_debug_qclr1052, ctx, multi)  # uses debug-rsp's App
    lib, app = app_projects(ctx)
    run("projectref", check_projectref, ctx, lib, app)
    run("release", check_release, ctx, lib, app)
    run("publish", check_publish, ctx, app)  # uses the release check's build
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
