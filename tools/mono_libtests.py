"""Run dotnet/runtime's library unit tests (xunit) on Mono on a QNX target, with CoreCLR on this machine as the
reference.

Usage: python -I tools/mono_libtests.py [--suite NAME ...] [--out DIR] [--build-only] [--no-coreclr]
                                         [--host HOST --known-hosts FILE --pack DIR --libs-pack DIR [--identity KEY]
                                          [--libs-rid RID] [--arch x86_64|aarch64] [--sdp DIR] [--build NAME ...]
                                          [--mode jit|interp ...]] [--timeout S]
                                         [--label L]

Runtime's own test build needs the Arcade SDK and four Microsoft.DotNet.* packages that are only on Microsoft's dnceng
feeds, so this tool builds the tests itself, from nuget.org packages and source:
  - xunit 2.9.3 comes from tests/monolibtests/LibTestRunner.csproj (vetted, pinned by its packages.lock.json), which
    also builds the in-process runner the tests run under;
  - Microsoft.DotNet.XUnitExtensions (ConditionalFact, ActiveIssue, PlatformSpecific, ...) and
    Microsoft.DotNet.RemoteExecutor are compiled from dotnet/arcade source (MIT), fetched once (sparse, blobless) from
    dotnet/dotnet at the commit ext/runtime's eng/Version.Details.xml pins for them, into <out>/arcade-src, unmodified;
  - the test-data packages the suites reference (TESTDATA; dnceng-only, and unsigned or without nuget.org's
    signature) are replaced by their source, dotnet/runtime-assets (MIT) at the commit Version.Details.xml pins for
    them, fetched the same way into <out>/runtime-assets-src: every file is checked against its git blob, and the files
    taken are the package's content files. A CoreCLR run gets a copy in its app folder. On QNX they go on a RAM disk
    for the run (a qnx6 file system, made with the SDP's mkqnx6fs, hence --sdp, on a /dev/shmem file served by
    devb-loopback, mounted at /qflat-testdata), linked into the app folder; those suites' TMPDIR is on it too;
  - TestUtilities and each test suite are runtime's own projects: `dotnet msbuild -getItem` evaluates them with
    tests/monolibtests/LibTests.Eval.props standing in for runtime's Directory.Build.props, and the SDK's csc compiles
    the evaluated sources against the .NET 10 reference pack (with its source generators). A project that targets
    -linux or -unix is evaluated as that, as for Linux. Test projects a suite references (apps it loads or executes) are built
    the same way, next to it, and staged with it, or embedded in it when the reference has
    OutputItemType="EmbeddedResource".
Embedded resources go through the SDK's own PrepareResourceNames and CoreResGen targets (manifest names, cultures,
.resx compiled to .resources under <out>/libtests-build/eval/obj); csc embeds them, satellite assemblies are compiled
into <culture>/ folders and staged in them, and for runtime's SR strings (eng/resources.targets, which
LibTests.Eval.targets imports) the SR class Arcade's GenerateResxSource would write is generated. Non-string .resx
resources need System.Resources.Extensions, a package, so such projects do not build. Under invariant globalization
(both sides) satellite assemblies are built and staged but not used.
Microsoft.DotNet.XUnitAssert (runtime's fork) is replaced by stock xunit.assert. Microsoft.DotNet.RemoteExecutor is
compiled from the same arcade source, with tests/monolibtests/remoteexecutor/DiagnosticsStubs.cs in place of the ClrMD
packages it uses for timeout dumps. It is switched off (DOTNET_REMOTEEXECUTOR_SUPPORTED=0) on both sides: on QNX it
would be off anyway (it sees Android), so the tests that need a child process skip, or fail, on both alike.

Tests run as runtime's inner loop does: without the OuterLoop and failing categories. Each suite runs first on this
machine's CoreCLR (with the QNX runs' invariant globalization and time zone), then under mono-sgen on the target; a
test failing on QNX but passing on CoreCLR is "qnx-only", unless KNOWN explains it ("known"). CoreCLR runs on Windows,
so a Unix-only test that P/Invokes libSystem.Native fails there and counts as shared, while one marked
[PlatformSpecific(AnyUnix)] does not run there, so a failure of it on QNX counts as qnx-only. Test names compare with
path separators made '/' and xunit's truncated arguments matched by prefix (Windows' escaped backslashes move the cut). The Mono CoreLib comes from the
android-x64 (or, with --arch aarch64, android-arm64) pack, so on QNX
the tests see Android (RuntimeInformation, PlatformDetection, [PlatformSpecific]/[SkipOnPlatform]); the runner's
[PLATFORM] line records what they saw.
Builds go to <out>/libtests-build, results to <out>/libtests/<timestamp>/.
"""
import argparse, concurrent.futures, datetime, hashlib, io, json, re, shutil, subprocess, sys, tarfile, threading
import xml.etree.ElementTree as ET
from fnmatch import fnmatch
from pathlib import Path
from types import SimpleNamespace

sys.dont_write_bytecode = True  # no tools/__pycache__ from the imports below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import mono_gcbench  # noqa: E402
import mono_eintr  # noqa: E402
import mono_qnx_run  # noqa: E402

REPO = mono_gcbench.REPO
RUNTIME = REPO / "ext" / "runtime"
LIBS = RUNTIME / "src" / "libraries"
HARNESS = REPO / "tests" / "monolibtests"
EVAL_PROPS = HARNESS / "LibTests.Eval.props"
VMR = "https://github.com/dotnet/dotnet.git"
ARCADE = "src/arcade/src/"
ARCADE_DIRS = ["Microsoft.DotNet.XUnitExtensions", "Microsoft.DotNet.XUnitExtensions.Shared",
               "Microsoft.DotNet.RemoteExecutor"]
ASSETS = "https://github.com/dotnet/runtime-assets"
# Test-data packages (dnceng-only, unsigned or without a nuget.org signature) taken from their source instead:
# runtime-assets' src/<id> at the commit eng/Version.Details.xml pins. Its files, less the project file and those it
# marks Pack="False", are the package's content files (checked file by file against both packages, 2026-11-25).
TESTDATA = ("System.IO.Compression.TestData", "System.Formats.Tar.TestData")
# On the QNX guest the data lives on a RAM disk (its /tmp partition is too small): a /dev/shmem file served by
# devb-loopback as /dev/<GUEST_DEV>0, formatted qnx6 with the SDP's mkqnx6fs, mounted at GUEST_DATA for the run.
GUEST_DATA, GUEST_IMAGE, GUEST_DEV = "/qflat-testdata", "/dev/shmem/qflat-testdata.img", "qflattd"
GUEST_MKFS = "/tmp/qflat-mkqnx6fs"  # /dev/shmem cannot execute
GUEST_TMP = f"{GUEST_DATA}/tmp"  # TMPDIR for suites with data, which extract archives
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
    # These embed resources: .resx with satellite assemblies (Loader), runtime's SR strings (Console, the regex unit
    # tests, which compile product sources) and plain files (Reflection). System.Private.Uri.Unit builds too but is
    # left out: 18 of its 19 tests need cultures that invariant mode lacks.
    "System.Reflection": "System.Runtime/tests/System.Reflection.Tests/System.Reflection.Tests.csproj",
    "System.Runtime.Loader": "System.Runtime.Loader/tests/System.Runtime.Loader.Tests.csproj",
    "System.Console": "System.Console/tests/System.Console.Tests.csproj",
    "System.Text.RegularExpressions.Unit":
        "System.Text.RegularExpressions/tests/UnitTests/System.Text.RegularExpressions.Unit.Tests.csproj",
    # libSystem.IO.Compression.Native (zlib-ng, Brotli). Their data files come from runtime-assets (TESTDATA). Tar runs
    # fewer tests on QNX: Windows-only theory data (NameRoundtrips' "C:/" paths, WriteEntry_TooLong, hard-link
    # extraction).
    "System.IO.Compression": "System.IO.Compression/tests/System.IO.Compression.Tests.csproj",
    "System.IO.Compression.Brotli": "System.IO.Compression.Brotli/tests/System.IO.Compression.Brotli.Tests.csproj",
    "System.IO.Compression.ZipFile": "System.IO.Compression.ZipFile/tests/System.IO.Compression.ZipFile.Tests.csproj",
    "System.Formats.Tar": "System.Formats.Tar/tests/System.Formats.Tar.Tests.csproj",
    # Interop: Marshal, GCHandle, SafeHandle, NativeLibrary, NativeMemory, ComWrappers. No native test library (the
    # LibraryImportGenerator suite needs NativeExports, a DNNE-built one that hosts CoreCLR).
    "System.Runtime.InteropServices":
        "System.Runtime.InteropServices/tests/System.Runtime.InteropServices.UnitTests/System.Runtime.InteropServices.Tests.csproj",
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
# QNX-only failures whose cause is understood and outside Mono's port (its JIT, interpreter, GCs, threading), or that
# are QNX-only only because the reference runs on Windows (a Unix-only test that fails for a reason both sides share):
# reported as "known" with the reason, not "qnx-only". Keys are test names (a theory's every case); a failure counts as known
# only if its exception line (the one after [FAIL]) starts with the entry's prefix, so another failure of the same
# test still shows. Remove an entry when its cause is fixed, so a regression shows again.
KNOWN = {
    "System.Threading.Tests.MutexTests.NameOptionsApiCompatibilityTest": (
        "Xunit.Sdk.FalseException:",
        "version skew: the shipped 10.0.15 CoreLib (servicing build 8e0f8ed2, not in the public repo) scopes a named "
        "mutex created without options to the current user (Mutex.CalculateUserScope); the public v10.0.15 test "
        "expects it to match CurrentUserOnly=false"),
    "System.Tests.EnvironmentTests.WorkingSet_Valid": (
        "Xunit.Sdk.TrueException: Expected positive WorkingSet value",
        "the Android CoreLib reads VmRSS from /proc/self/status, which QNX does not have"),
    "System.Tests.OperatingSystemTests.TestIsOSVersionAtLeast_Android_21": (
        "Xunit.Sdk.TrueException:",
        "the Android CoreLib takes the Android version from uname, which on QNX is 8.0.0"),
    "CancelKeyPressTests.CanAddAndRemoveHandler": (
        "System.PlatformNotSupportedException:",
        "the Android CoreLib is built mobile-like, without PosixSignalRegistration (SIGINT, SIGQUIT, SIGTERM "
        "handlers), which Console.CancelKeyPress uses"),
}
FAIL_DETAIL = re.compile(r"\[FAIL\] (.+)\n[ \t]*(.*)")


def known_reasons(text, tests):
    """{test: reason} for those of <tests> whose every failure in <text> matches a KNOWN entry."""
    details = {}
    for name, line in FAIL_DETAIL.findall(text):
        details.setdefault(name, []).append(line.strip())
    out = {}
    for t in tests:
        entry = KNOWN.get(t.split("(", 1)[0])
        if entry and details.get(t) and all(d.startswith(entry[0]) for d in details[t]):
            out[t] = entry[1]
    return out


def newest(folder, prefix):
    """The highest release (no prerelease suffix) version folder under <folder> starting with <prefix>."""
    found = sorted((p for p in folder.glob(f"{prefix}*") if p.is_dir() and re.fullmatch(r"[\d.]+", p.name)),
                   key=lambda p: [int(x) for x in re.findall(r"\d+", p.name)])
    if not found:
        mono_gcbench.fail(f"no {prefix}* under {folder}")
    return found[-1]


def run(cmd, **kw):
    return subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace", **kw)


def pinned_commit(names, uri):
    """The commit of <uri> eng/Version.Details.xml pins all of the dependencies <names> to (one, or fail)."""
    pins = {d.get("Name"): (d.findtext("Uri"), d.findtext("Sha"))
            for d in ET.parse(RUNTIME / "eng" / "Version.Details.xml").getroot().iter("Dependency")}
    wanted = [pins.get(n) for n in names]
    if len(set(wanted)) != 1 or not wanted[0] or wanted[0][0] != uri \
            or not re.fullmatch(r"[0-9a-f]{40}", wanted[0][1] or ""):
        mono_gcbench.fail(f"{', '.join(names)} are not all pinned to one {uri} commit: {wanted}")
    return wanted[0][1]


def arcade_commit():
    """The dotnet/dotnet commit runtime takes Microsoft.DotNet.XUnitExtensions and RemoteExecutor from."""
    return pinned_commit(("Microsoft.DotNet.XUnitExtensions", "Microsoft.DotNet.RemoteExecutor"),
                         "https://github.com/dotnet/dotnet")


def sparse_checkout(dest, url, sha, paths, what):
    """Sparse, blobless, depth-1 checkout of <paths> of <url> at <sha> into <dest>, exactly as committed: line endings
    and symbolic links are not converted (a link is checked out as a file holding its target), and local edits and
    untracked files are discarded. Returns a git runner for <dest>."""
    git = ["git", "-C", str(dest), "-c", "core.autocrlf=false", "-c", "core.symlinks=false"]

    def step(*cmd, timeout=120):
        r = run(git + list(cmd), timeout=timeout)
        if r.returncode:
            mono_gcbench.fail(f"git {' '.join(cmd)} failed in {dest}: {r.stderr.strip()[-500:]}")
        return r.stdout

    # Every step is checked on every run, so a half-initialised folder or changed <paths> repair themselves.
    dest.mkdir(parents=True, exist_ok=True)
    if not (dest / ".git").is_dir():
        step("init", "-q")
    for key, value in (("core.autocrlf", "false"), ("core.symlinks", "false")):  # kept for git commands run by hand
        step("config", key, value)
    # Over the repository's own .gitattributes (text=auto, eol=...), which would still convert line endings.
    attributes = dest / ".git" / "info" / "attributes"
    if not attributes.is_file() or attributes.read_text(encoding="ascii", errors="replace") != "* -text\n":
        # Once, for a checkout made before: delete its files that have a CR LF, which the checkout -f below restores
        # unconverted (it, like checkout-index -f, skips a file whose stat matches the index). The attributes go last,
        # so an interrupted run does this again. Never an index-wide command (checkout-index -a, ls-files --eol): in
        # this blobless clone each would fetch, one by one, the blob of every file outside the sparse set.
        for f in [f for p in paths if (dest / p).is_dir() for f in (dest / p).rglob("*")
                  if f.is_file() and b"\r\n" in f.read_bytes()]:
            f.unlink()
        attributes.parent.mkdir(exist_ok=True)
        attributes.write_text("* -text\n", encoding="ascii")
    remote = run(git + ["remote", "get-url", "origin"])
    if remote.returncode:
        step("remote", "add", "origin", url)
    elif remote.stdout.strip() != url:
        step("remote", "set-url", "origin", url)
    step("sparse-checkout", "init", "--cone")  # not `set --cone`: git before 2.35 takes that as a path
    step("sparse-checkout", "set", *paths)
    if run(git + ["rev-parse", "HEAD"]).stdout.strip() != sha:
        print(f"fetching {what} from {url} at {sha}", flush=True)
        step("fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", sha, timeout=1800)
        step("checkout", "-q", "-f", "FETCH_HEAD", timeout=1800)
    step("checkout", "-q", "-f", "--", ".")  # discard local edits: the build reads the pinned commit's files
    step("clean", "-fdxq")  # and untracked ones: RemoteExecutor's sources are globbed
    return step


def fetch_arcade(out):
    """The arcade test helpers at runtime's pinned commit; returns their src/arcade/src."""
    dest = out / "arcade-src"
    sparse_checkout(dest, VMR, arcade_commit(), [ARCADE + d for d in ARCADE_DIRS], "arcade test helpers")
    return dest / ARCADE


def fetch_testdata(out):
    """The TESTDATA packages' files from runtime-assets at runtime's pinned commit, each checked byte for byte against
    its git blob. Returns {package id: (folder, [content file paths relative to it, '/'-separated])}."""
    dest = out / "runtime-assets-src"
    step = sparse_checkout(dest, ASSETS, pinned_commit(TESTDATA, ASSETS), [f"src/{p}" for p in TESTDATA], "test data")
    found = {p: (dest / "src" / p, []) for p in TESTDATA}
    # The NoTargets project packs every file of its folder but itself and its <None Update="..." Pack="False" />s.
    unpacked = {p: {f"{p}.csproj", *(n.get("Update") for n in ET.parse(dest / "src" / p / f"{p}.csproj").iter("None")
                                     if (n.get("Pack") or "").lower() == "false")} for p in TESTDATA}
    tracked = set()
    for entry in step("ls-tree", "-r", "-z", "HEAD", "--", *(f"src/{p}" for p in TESTDATA)).split("\0"):
        if not entry:
            continue
        meta, path = entry.split("\t", 1)
        mode, kind, blob = meta.split()
        # A symbolic link (120000) is data too: the package holds it as a file with the link's target, as checked out.
        if kind != "blob" or mode not in ("100644", "100755", "120000"):
            mono_gcbench.fail(f"{dest / path}: unexpected {kind} (mode {mode}) in test data")
        data = (dest / path).read_bytes()
        if hashlib.sha1(b"blob %d\0" % len(data) + data).hexdigest() != blob:
            mono_gcbench.fail(f"{dest / path} is not the pinned commit's blob {blob}")
        package, rel = path.split("/", 2)[1:]
        tracked.add((package, rel))
        if rel not in unpacked[package]:
            found[package][1].append(rel)
    # Update values are matched as plain paths: a glob or another spelling would silently ship the file.
    unmatched = [f"{p}/{u}" for p in TESTDATA for u in unpacked[p] if (p, u) not in tracked]
    if unmatched or not all(files for _, files in found.values()):
        mono_gcbench.fail(f"test data under {dest / 'src'}: no files, or Pack=\"False\" items matching no file: "
                          f"{unmatched}")
    return found


def project_key(project):
    """A file-name stem unique to the project path: suites build in parallel, and test apps share names across
    folders."""
    return f"{project.stem}-{hashlib.sha256(str(project).encode()).hexdigest()[:8]}"


def evaluate(project, scratch, properties=()):
    """Evaluates an SDK project with LibTests.Eval.props (plus NAME=VALUE <properties>); returns ({item: [paths]},
    {property: value}, the properties it was evaluated with, [ProjectReference items with their metadata]). A
    project with a -linux or else -unix target framework
    is evaluated as that one, as runtime's build would for Linux: its TargetFramework stays net10.0, but
    TargetPlatformIdentifier selects its platform's sources and defines."""
    result = scratch / f"{project_key(project)}.eval.json"
    # From the scratch folder: ext/runtime's global.json pins an SDK this machine may not have.
    r = run(["dotnet", "msbuild", str(project), "-getItem:Compile", "-getItem:ProjectReference",
             "-getItem:EmbeddedResource", "-getItem:PackageReference",
             "-getItem:Analyzer", "-getProperty:AssemblyName",  # Analyzer: refused below
             "-getProperty:DefineConstants", "-getProperty:AllowUnsafeBlocks", "-getProperty:NoWarn",
             "-getProperty:OutputType", "-getProperty:TargetFrameworks", "-getProperty:RootNamespace",
             f"-p:DirectoryBuildPropsPath={EVAL_PROPS}", "-p:TargetFramework=net10.0", *(f"-p:{p}" for p in properties),
             f"-getResultOutputFile:{result}"],
            cwd=scratch, env=mono_gcbench.CHILD_ENV)
    if r.returncode or not result.is_file():
        mono_gcbench.fail(f"evaluating {project} failed:\n{r.stdout[-2000:]}{r.stderr[-1000:]}")
    data = json.loads(result.read_text(encoding="utf-8-sig"))
    tfms = data["Properties"].get("TargetFrameworks", "").split(";")
    platform = next((p for p in ("linux", "unix") if f"net10.0-{p}" in tfms), None)
    if platform and not any(p.startswith("TargetPlatformIdentifier=") for p in properties):
        return evaluate(project, scratch, [*properties, f"TargetPlatformIdentifier={platform}"])
    # Files by full path; a PackageReference (which MSBuild also gives a FullPath) by its package id.
    items = {k: [i["FullPath"] if "FullPath" in i and k != "PackageReference" else i["Identity"] for i in v]
             for k, v in data["Items"].items()}
    return items, data["Properties"], list(properties), data["Items"].get("ProjectReference", [])


def resource_items(project, scratch, properties):
    """Runs the SDK's own resource steps on <project>, evaluated as evaluate() did with <properties>:
    PrepareResourceNames (manifest names, cultures) and CoreResGen (.resx to .resources, in a folder under <scratch>).
    Returns ([EmbeddedResource items with their metadata], error lines)."""
    key = project_key(project)
    obj, result = scratch / "obj" / key, scratch / f"{key}.res.json"
    obj.mkdir(parents=True, exist_ok=True)  # PrepareForBuild would make it; it is not run
    result.unlink(missing_ok=True)
    r = run(["dotnet", "msbuild", str(project), "-t:PrepareResourceNames;CoreResGen", "-getItem:EmbeddedResource",
             f"-p:DirectoryBuildPropsPath={EVAL_PROPS}", "-p:TargetFramework=net10.0", *(f"-p:{p}" for p in properties),
             f"-p:BaseIntermediateOutputPath={obj.as_posix()}/", f"-p:IntermediateOutputPath={obj.as_posix()}/",
             # CoreResGen's own dependency resolves references, which needs a NuGet restore; GenerateResource needs
             # them only for non-string resources, which fail either way (below).
             "-p:CoreResGenDependsOn=SplitResourcesByCulture",
             # An Exe's AssignTargetPaths asks for the apphost path, which also resolves packages; no apphost is built.
             "-p:UseAppHost=false",
             # Non-string resources need System.Resources.Extensions (a package, not in the shared framework); this
             # makes GenerateResource say so (MSB3822) rather than ask for this property.
             "-p:GenerateResourceUsePreserializedResources=true",
             f"-getResultOutputFile:{result}"], cwd=scratch, env=mono_gcbench.CHILD_ENV)
    if r.returncode or not result.is_file():
        errors = list(dict.fromkeys(l.strip() for l in r.stdout.splitlines() if ": error " in l))
        return [], errors or [f"resource steps failed: {r.stdout.strip()[-500:]}"]
    return json.loads(result.read_text(encoding="utf-8-sig"))["Items"].get("EmbeddedResource", []), []


def resource_inputs(items, gen_dir):
    """What the SDK hands the compiler for <items> (from resource_items): ([(file, manifest name)] for the assembly,
    {culture: [(file, manifest name)]} for its satellite assemblies, [generated sources], [errors])."""
    main, satellites, generated, errors = [], {}, [], []
    for i in items:
        resx = i.get("Type") == "Resx"
        file = Path(i.get("OutputResource", "") if resx else i["FullPath"])
        # The SDK sets LogicalName on non-resx items; a compiled .resx is named after its file, <manifest name>.resources.
        name = i.get("LogicalName") or (file.name if resx else i.get("ManifestResourceName", ""))
        if not file.is_file() or not name:
            errors.append(f"resource {i['Identity']} not found" + ("" if resx else " (from a package?)"))
            continue
        culture = i.get("Culture", "") if i.get("WithCulture") == "true" else ""
        if culture and not re.fullmatch(r"[A-Za-z0-9-]+", culture):
            errors.append(f"resource {i['Identity']}: unexpected culture {culture!r}")
            continue
        (satellites.setdefault(culture, []) if culture else main).append((file, name))
        if i.get("GenerateSource") == "true":
            try:
                generated.append(sr_source(Path(i["FullPath"]), i["ManifestResourceName"], i["ClassName"], gen_dir))
            except (KeyError, TypeError, ET.ParseError) as e:  # an error for this suite, not the whole run
                errors.append(f"resource {i['Identity']}: cannot generate its strings class ({e!r})")
    return main, satellites, generated, errors


def sr_source(resx, resource_name, class_name, gen_dir):
    """The strings class runtime's resources.targets has Arcade's GenerateResxSource write (without GetResourceString,
    which Common/src/System/SR.cs defines): a property per string in <resx>, read through a ResourceManager on the
    <resource_name> resource, which an empty class of that full name anchors."""
    keys = [d.get("name") for d in ET.parse(resx).getroot().iter("data")
            if d.get("type") is None and d.get("mimetype") is None]
    ns, _, cls = class_name.rpartition(".")
    anchor_ns, _, anchor = resource_name.rpartition(".")
    ident = lambda k: re.sub(r"\W", "_", k if re.match(r"[A-Za-z_]", k) else f"_{k}")
    text = "\n".join([
        f"// <auto-generated/> by tools/mono_libtests.py from {resx.name}",
        f"namespace {anchor_ns} {{ internal static class {anchor} {{ }} }}",
        f"namespace {ns}", "{", f"    internal static partial class {cls}", "    {",
        "        private static global::System.Resources.ResourceManager s_resourceManager;",
        "        internal static global::System.Resources.ResourceManager ResourceManager => s_resourceManager ??= "
        f"new global::System.Resources.ResourceManager(typeof(global::{resource_name}));",
        *(f"        internal static string @{ident(k)} => GetResourceString({json.dumps(k)});" for k in keys),
        "    }", "}", ""])
    path = gen_dir / f"{class_name}.g.cs"
    path.write_text(text, encoding="utf-8")
    return path


class Compiler:
    def __init__(self, xunit_dir):
        self.csc = newest(DOTNET / "sdk", "10.") / "Roslyn" / "bincore" / "csc.dll"
        pack = newest(DOTNET / "packs" / "Microsoft.NETCore.App.Ref", "10.")
        self.refs = sorted((pack / "ref" / "net10.0").glob("*.dll"))
        self.analyzers = sorted((pack / "analyzers" / "dotnet" / "cs").glob("*.dll"))
        self.xunit = [xunit_dir / f"{n}.dll" for n in ("xunit.abstractions", "xunit.assert", "xunit.core",
                                                        "xunit.execution.dotnet")]

    def compile(self, name, sources, out_dir, refs=(), defines="", unsafe=False, nowarn="", resources=(), exe=False):
        """Compiles <sources> into out_dir/<name>.dll (an executable one if <exe>), embedding <resources> ((file,
        manifest name) pairs); returns (dll or None, error lines)."""
        dll = out_dir / f"{name}.dll"
        rsp = out_dir / f"{name}.rsp"
        if any("," in str(f) or "," in n for f, n in resources):  # csc's -resource separator
            mono_gcbench.fail(f"cannot pass resources with commas: {list(resources)[:3]}")
        args = ["-nologo", "-noconfig", "-nostdlib", f"-target:{'exe' if exe else 'library'}", "-deterministic",
                "-debug:portable",
                "-optimize+", "-langversion:preview", "-nullable:annotations", f"-out:{dll}",
                f"-define:{';'.join(filter(None, [*TFM_DEFINES, *defines.split(';')]))}",
                f"-nowarn:{NOWARN}{',' + nowarn.replace(';', ',') if nowarn else ''}",
                *(["-unsafe"] if unsafe else []),
                *(f"-r:{r}" for r in [*self.refs, *self.xunit, *refs]),
                *(f"-analyzer:{a}" for a in self.analyzers),
                *(f"-resource:{f},{n}" for f, n in resources), *map(str, sources)]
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


class TestApps:
    """Builds the test projects a suite references (apps it loads or executes at run time, e.g. System.Runtime.Extensions'
    AssemblyResolveTestApp) once each, shared by the suites, into the bin folder next to the suites."""

    def __init__(self, compiler, bin_dir, scratch, refs):
        # <refs>: the helpers (XUnitExtensions, TestUtilities, RemoteExecutor), which test libraries may use too.
        self.compiler, self.bin_dir, self.scratch, self.refs = compiler, bin_dir, scratch, refs
        self.built = {}  # project path: (dll or None, errors, [app dlls it needs, its own included])
        self.owner = {}  # dll name (lower case): project path that produced it
        self.lock = threading.RLock()  # re-entrant: an app's own app references build under the same lock

    @staticmethod
    def is_test_app(project):
        """A reference to another C# test project; product projects (src/) are in the shared framework already, and
        IL ones (.ilproj) are not built."""
        try:
            return project.suffix == ".csproj" and "tests" in project.resolve().relative_to(LIBS.resolve()).parts[:-1]
        except ValueError:
            return False

    def build(self, project):
        project = project.resolve()
        with self.lock:
            if project not in self.built:
                self.built[project] = None, ["project reference cycle"], []  # until built
                # Compiled on its own first, so a second app with the same assembly name cannot overwrite the first.
                private = self.scratch / "apps" / hashlib.sha256(str(project).encode()).hexdigest()[:12]
                private.mkdir(parents=True, exist_ok=True)
                dll, errors, deps, _ = build_project(self.compiler, project, private, self.scratch, refs=self.refs,
                                                     apps=self)  # an app's own test data is not staged
                if dll:
                    other = self.owner.setdefault(dll.name.lower(), project)
                    if other != project:
                        dll, errors = None, [f"{dll.name} is also built from {other}"]
                    else:
                        # The app and its satellite assemblies (<culture>/<name>.resources.dll) move next to the
                        # suites; its own app references are there already.
                        moved = []
                        for f in (dll, *deps):
                            if private in f.parents:
                                rel = f.relative_to(private)
                                for g in (f, f.with_suffix(".pdb")):
                                    if g.is_file():
                                        (self.bin_dir / rel.parent).mkdir(parents=True, exist_ok=True)
                                        shutil.copy2(g, self.bin_dir / rel.parent / g.name)
                                f = self.bin_dir / rel
                            moved.append(f)
                        dll, deps = moved[0], moved[1:]
                self.built[project] = dll, errors, ([dll, *deps] if dll else [])
            return self.built[project]


def build_project(compiler, project, out_dir, scratch, refs=(), name=None, extra_sources=(), properties=(), apps=None):
    """Compiles one project; returns (dll or None, error and note lines, [other files it needs at run time: test-app
    dlls and satellite assemblies, under out_dir], [the TESTDATA packages it references]). With <apps> (a TestApps),
    its references to other test projects are built first and, as their metadata says, referenced, or embedded as
    resources instead."""
    evaluated = evaluate(project, scratch, properties)
    packages = {p.lower() for p in evaluated[0].get("PackageReference", [])}  # NuGet ids ignore case
    # Test-data packages not taken from source: the tests reading them fail on both sides.
    untaken = sorted(p for p in packages if p.endswith(".testdata") and p not in {t.lower() for t in TESTDATA})
    dll, notes, needed = compile_project(compiler, project, out_dir, scratch, evaluated, refs, name, extra_sources, apps)
    return dll, [*notes, *([f"test data packages not fetched: {', '.join(untaken)}"] if untaken and dll else [])], \
        needed, [p for p in TESTDATA if p.lower() in packages]


def compile_project(compiler, project, out_dir, scratch, evaluated, refs, name, extra_sources, apps):
    """build_project's compilation of <project>, as evaluate() returned it (<evaluated>)."""
    items, props, evaluated_with, project_refs = evaluated
    references = [(Path(r["FullPath"]), r) for r in project_refs
                  if not re.search(r"[\\/]TestUtilities\.csproj$", r["FullPath"])]
    app_dlls, unreferenced, embedded, notes = [], set(), [], []
    for ref, meta in ((p, m) for p, m in references if apps and TestApps.is_test_app(p)):
        dll, errors, needed = apps.build(ref)
        if not dll:
            notes.append(f"test project {ref.name} not built: {errors[0] if errors else 'no output'}")
        elif meta.get("OutputItemType", "").lower() == "embeddedresource":
            # As the SDK does: the app's assembly becomes an EmbeddedResource of this project, named
            # <RootNamespace>.<Link or file name> (outside the project folder, a resource is named by its file), and
            # is neither referenced nor staged.
            link = (meta.get("Link") or dll.name).replace("\\", ".").replace("/", ".")
            embedded.append((dll, f"{props.get('RootNamespace') or project.stem}.{link}"))
        else:
            app_dlls += [d for d in needed if d not in app_dlls]
            if meta.get("ReferenceOutputAssembly", "").lower() == "false":
                unreferenced.add(dll)
    unknown = [r for r, _ in references if not (apps and TestApps.is_test_app(r))]
    if unknown:
        # Not built; a suite that still compiles may load them at run time, failing those tests on both sides.
        notes.append(f"project references not built: {', '.join(u.name for u in unknown)}")
    if not items.get("Compile"):
        return None, [f"{project.name} evaluates to no sources"], []
    sources = [Path(p) for p in items["Compile"]] + list(extra_sources)
    missing = [s for s in sources if not s.is_file()]
    if missing:
        return None, [f"missing source {m}" for m in missing[:5]], []
    # The ref pack's generators are always passed and the SDK's own code-quality analyzers only warn; a project's own
    # analyzers or generators would be silently lost, so refuse those.
    own = [x for x in items.get("Analyzer", []) if DOTNET.resolve() not in Path(x).resolve().parents]
    if own:
        return None, [f"project analyzers not supported yet: {', '.join(Path(x).name for x in own)}"], []
    resources, satellites = list(embedded), {}
    if items.get("EmbeddedResource"):
        res, errors = resource_items(project, scratch, evaluated_with)
        if errors:
            return None, errors, []
        gen_dir = scratch / "obj" / project_key(project)
        own, satellites, generated, errors = resource_inputs(res, gen_dir)
        if errors:
            return None, errors, []
        resources += own
        sources += generated
    asm = name or props.get("AssemblyName") or project.stem
    dll, errors = compiler.compile(asm, sources, out_dir,
                                   refs=[*refs, *(d for d in app_dlls if not is_satellite(d) and d not in unreferenced)],
                                   defines=props.get("DefineConstants", ""),
                                   unsafe=props.get("AllowUnsafeBlocks", "").lower() == "true",
                                   nowarn=props.get("NoWarn", ""), resources=resources,
                                   exe=props.get("OutputType", "").lower() in ("exe", "winexe"))
    if not dll:
        return None, [*notes, *errors], []
    # Satellite assemblies, as the SDK's GenerateSatelliteAssemblies: <culture>/<assembly>.resources.dll, holding
    # only that culture's resources; unsigned and unversioned like the assembly, so the resource manager accepts them.
    for culture, files in sorted(satellites.items()):
        (out_dir / culture).mkdir(exist_ok=True)
        attr = scratch / "obj" / project_key(project) / f"AssemblyCulture.{culture}.cs"
        attr.write_text(f'[assembly: System.Reflection.AssemblyCulture("{culture}")]\n', encoding="utf-8")
        sat, errors = compiler.compile(f"{asm}.resources", [attr], out_dir / culture, resources=files)
        if not sat:
            return None, [*notes, f"satellite assembly {culture} not built:", *errors], []
        app_dlls.append(sat)
    return dll, notes, app_dlls


def is_satellite(dll):
    return dll.name.lower().endswith(".resources.dll")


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
    runner_dlls = []
    for f in runner.iterdir():
        if f.suffix in (".dll", ".json", ".pdb"):
            shutil.copy2(f, bin_dir / f.name)
            if f.suffix == ".dll" and f.name != "LibTestRunner.dll":
                runner_dlls.append(bin_dir / f.name)
    arcade = fetch_arcade(out)
    compiler = Compiler(bin_dir)

    ext, errors, _, _ = build_project(compiler, arcade / ARCADE_DIRS[0] / "src" / f"{ARCADE_DIRS[0]}.csproj",
                                      bin_dir, scratch)
    if not ext:
        mono_gcbench.fail("Microsoft.DotNet.XUnitExtensions does not build:\n" + "\n".join(errors[:20]))
    utils, errors, _, _ = build_project(compiler, LIBS / "Common" / "tests" / "TestUtilities" / "TestUtilities.csproj",
                                        bin_dir, scratch, refs=[ext])
    if not utils:
        mono_gcbench.fail("TestUtilities does not build:\n" + "\n".join(errors[:20]))
    remote, errors, _, _ = build_project(compiler, arcade / ARCADE_DIRS[2] / "src" / f"{ARCADE_DIRS[2]}.csproj",
                                         bin_dir, scratch,
                                         extra_sources=[HARNESS / "remoteexecutor" / "DiagnosticsStubs.cs"],
                                         properties=["EnableDefaultItems=true"])  # arcade globs its sources
    if not remote:
        mono_gcbench.fail("Microsoft.DotNet.RemoteExecutor does not build:\n" + "\n".join(errors[:20]))

    apps = TestApps(compiler, bin_dir, scratch, refs=[ext, utils, remote])

    def one(name):
        return name, *build_project(compiler, LIBS / SUITES[name], bin_dir, scratch, refs=[ext, utils, remote],
                                    name=f"{name}.Tests", apps=apps)

    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        results = list(pool.map(one, suites))
    data = {n: p for n, d, _, _, p in results if d and p}
    return SimpleNamespace(
        bin_dir=bin_dir, compiler=compiler,
        dlls={n: d for n, d, _, _, _ in results if d},
        errors={n: e for n, d, e, _, _ in results if not d},
        notes={n: e for n, d, e, _, _ in results if d and e},
        # Staged with every suite: xunit and the runner's other dependencies, and the three helpers.
        helpers=[*runner_dlls, ext, utils, remote],
        apps={n: a for n, d, _, a, _ in results if d},
        data=data,  # {suite: [the TESTDATA packages it reads]}
        testdata=fetch_testdata(out) if data else {})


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


def run_coreclr(build, name, timeout, run_dir):
    """Runs one suite on this machine's CoreCLR from a fresh folder holding the runner and exactly the files a QNX run
    stages (app_files), so stale or other suites' test apps in the bin folder cannot change the reference."""
    tmp, app = run_dir / "coreclr-temp" / name, run_dir / "coreclr-app" / name
    tmp.mkdir(parents=True, exist_ok=True)
    app.mkdir(parents=True)
    for f in [*build.bin_dir.glob("LibTestRunner.*"), *app_files(build, name)]:
        rel = f.relative_to(build.bin_dir)  # satellite assemblies keep their culture folder
        (app / rel.parent).mkdir(parents=True, exist_ok=True)
        for g in (f, f.with_suffix(".pdb")):
            if g.is_file():
                shutil.copy2(g, app / rel.parent / g.name)
    for src, rel in data_files(build, name):  # where the package's content files would be: the tests' working folder
        (app / rel).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(src, app / rel)
    code = None
    try:
        # Its own hidden console: System.Console's TestValidEncodings sets the console's code page to ASCII and does
        # not restore it, which would otherwise outlast the run in the console this tool was started from.
        r = run(["dotnet", "LibTestRunner.dll", *runner_args(build.dlls[name])], cwd=app, timeout=timeout,
                env=dict(mono_gcbench.CHILD_ENV, **QNX_RUN_ENV, TEMP=str(tmp), TMP=str(tmp)), stdin=subprocess.DEVNULL,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        text, code = r.stdout + r.stderr, r.returncode
    except subprocess.TimeoutExpired as e:
        partial = e.stdout or ""
        text = (partial.decode("utf-8", "replace") if isinstance(partial, bytes) else partial) \
            + f"\ntimed out after {timeout} s"
    (run_dir / f"coreclr-{name}.txt").write_text(text, encoding="utf-8")
    for d in (tmp, app):
        shutil.rmtree(d, ignore_errors=True)
    totals, failed = parse(text)
    ok = bool(totals) and totals["total"] > 0 and code == (1 if totals["failed"] or totals["errors"] else 0) \
        and len(failed) == totals["failed"]
    return dict(totals=totals, failed=sorted(failed), exit=code, ok=ok, version=platform_version(text))


START = re.compile(r"\[START\] (.+)$", re.M)  # not anchored, as FAIL
EXIT_LINE = re.compile(r"\[exit=(\d+)\]")


def app_files(build, name):
    """What one suite's run stages next to the runner (all under the bin folder; satellite assemblies in their
    culture folders): xunit, the helpers, that suite's test assembly, its test apps and satellite assemblies. One
    suite at a time, because all of them with the libraries they need do not fit the guest's /tmp (61 MB)."""
    return [*build.helpers, build.dlls[name], *build.apps[name]]


def data_files(build, name):
    """[(file, path relative to the app folder)] of the test data suite <name> reads, as its packages' content files
    would be copied to the output folder."""
    files = [(build.testdata[p][0] / rel, rel) for p in build.data.get(name, []) for rel in build.testdata[p][1]]
    clash = len({rel.lower() for _, rel in files}) != len(files)  # lower: Windows' case-insensitive app folder
    if clash:
        mono_gcbench.fail(f"{name}: its test data packages have files with the same path")
    return files


def data_links(build, name):
    """{top-level name in the app folder: its path on the guest's RAM disk} for suite <name>'s test data."""
    owner = {}
    for p in build.data.get(name, []):
        for rel in build.testdata[p][1]:
            if owner.setdefault(rel.split("/", 1)[0], p) != p:
                mono_gcbench.fail(f"{name}: two of its test data packages have a top-level {rel.split('/', 1)[0]}")
    return {top: f"{GUEST_DATA}/{p}/{top}" for top, p in owner.items()}


def staging_excludes(a, bin_dir, files):
    """Class libraries to leave off the target: mono_eintr's list minus every library the runner and <files>
    reference, directly or transitively."""
    libs = a.libs_pack / "runtimes" / a.libs_rid / "lib" / "net10.0"
    r = run(["dotnet", "LibTestRunner.dll", "--references", str(libs), "LibTestRunner.dll",
             # Not satellites: names are looked up in the bin folder, and they reference only System.Runtime.
             *(f.name for f in files if not is_satellite(f))],
            cwd=bin_dir, env=mono_gcbench.CHILD_ENV)
    if r.returncode:
        mono_gcbench.fail(f"LibTestRunner --references failed:\n{r.stdout}{r.stderr}")
    needed = {f"{n}.dll".lower() for n in r.stdout.split()}
    return sorted(f.name for f in libs.glob("*.dll") if f.name.lower() not in needed
                  and any(fnmatch(f.name, g) for g in mono_eintr.EXCLUDE))


def remove_guest_data(ssh):
    """Unmounts and removes the guest's test-data RAM disk (this run's, or one an interrupted run left), waiting until
    its devb-loopback has exited and its device is gone."""
    r = run([*ssh, "pidin -p devb-loopback arg"], timeout=60)
    pids = " ".join(l.split()[0] for l in r.stdout.splitlines() if f"fd={GUEST_IMAGE}" in l and l.split()[0].isdigit())
    alive = f"[ -e /dev/{GUEST_DEV}0 ] || pidin -p devb-loopback arg | grep -q 'fd={GUEST_IMAGE}'"
    wait = f"i=0; while [ $i -lt 10 ] && {{ {alive}; }}; do sleep 1; i=$((i+1)); done"
    kill = f"kill {pids} 2>/dev/null; {wait}; {{ {alive}; }} && kill -9 {pids} 2>/dev/null; {wait}; " if pids else ""
    r = run([*ssh, f"umount {GUEST_DATA} 2>/dev/null; {kill}rm -f {GUEST_IMAGE} {GUEST_MKFS}; "
                   f"{alive} || echo [removed]"], timeout=120)
    if "[removed]" not in r.stdout:
        mono_gcbench.fail(f"could not remove the guest's test data RAM disk (devb-loopback {pids or '?'}): "
                          f"{r.stdout}{r.stderr}")


def guest_mkfs(a):
    """The SDP's mkqnx6fs for the guest (the guest image has none)."""
    if not a.sdp:
        mono_gcbench.fail("--sdp (the QNX SDP root) is required for suites with test data: the guest's RAM disk is "
                          "formatted with its mkqnx6fs")
    mkfs = a.sdp / "target" / "qnx" / {"x86_64": "x86_64", "aarch64": "aarch64le"}[a.arch] / "sbin" / "mkqnx6fs"
    if not mkfs.is_file():
        mono_gcbench.fail(f"--sdp: no {mkfs}")
    return mkfs


def setup_guest_data(a, ssh, build):
    """Makes the guest's test-data RAM disk (GUEST_DATA) and copies every staged suite's test data onto it, at
    GUEST_DATA/<package id>/, checking each file's SHA-1 there; data_links() links a suite's app folder to its
    packages' folders."""
    packages = sorted({p for ps in build.data.values() for p in ps})
    files = [(build.testdata[p][0] / rel, f"{p}/{rel}") for p in packages for rel in build.testdata[p][1]]
    mkfs = guest_mkfs(a)
    size_mb = sum(f.stat().st_size for f, _ in files) * 5 // 4 // 2 ** 20 + 192  # the files, qnx6's own, TMPDIR's
    remove_guest_data(ssh)
    # A relative source: scp would read the "D:" of a Windows path as a host name.
    r = run(["scp", "-q", *ssh[1:-1], mkfs.name, f"{ssh[-1]}:{GUEST_MKFS}"], cwd=mkfs.parent, timeout=120)
    if r.returncode:
        mono_gcbench.fail(f"scp of {mkfs} failed: {r.stderr.strip()}")
    # devb-loopback's own output is redirected, or ssh waits for the driver to exit. qnx6 refuses a read-write mount
    # on a device without a hardware sync (E30 in slog2info) unless told to ignore it: nothing here needs to survive
    # a power cut.
    r = run([*ssh, f"chmod +x {GUEST_MKFS} && truncate -s {size_mb}m {GUEST_IMAGE} && "
                   f"devb-loopback loopback async,prefix={GUEST_DEV},fd={GUEST_IMAGE} </dev/null >/dev/null 2>&1 && "
                   f"waitfor /dev/{GUEST_DEV}0 10 && {GUEST_MKFS} -q /dev/{GUEST_DEV}0 && rm -f {GUEST_MKFS} && "
                   f"mount -t qnx6 -o sync=ignore /dev/{GUEST_DEV}0 {GUEST_DATA} && mkdir {GUEST_TMP} && echo [mounted]"],
            timeout=120)
    if "[mounted]" not in r.stdout:
        mono_gcbench.fail(f"could not make the guest's test data RAM disk ({size_mb} MB): {r.stdout}{r.stderr}")
    # One USTAR archive (UTF-8 names, as QNX's tar extracts them) rather than scp -r, which would carry the names
    # through Windows' code page. Built in memory (about 80 MB) so communicate() can write it while draining ssh's
    # output: a stream written by hand would stall once the remote tar's errors fill the stderr pipe.
    buf = io.BytesIO()
    with tarfile.open(fileobj=buf, mode="w", format=tarfile.USTAR_FORMAT, encoding="utf-8") as tar:
        for f, rel in files:
            info = tarfile.TarInfo(rel)
            info.size, info.mode, info.mtime = f.stat().st_size, 0o644, int(f.stat().st_mtime)
            with f.open("rb") as data:
                tar.addfile(info, data)
    p = subprocess.Popen([*ssh, f"cd {GUEST_DATA} && tar -xf - && find {' '.join(packages)} -type f -exec sha1sum {{}} +"],
                         stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    try:
        out, err = p.communicate(buf.getvalue(), timeout=600)
    except subprocess.TimeoutExpired:
        p.kill()
        out, err = p.communicate()
    there = dict((m.group(2), m.group(1)) for m in re.finditer(r"^([0-9a-f]{40}) +\*?(.+)$",
                                                               out.decode("utf-8", "replace"), re.M))
    wrong = [rel for f, rel in files if there.get(rel) != hashlib.sha1(f.read_bytes()).hexdigest()]
    if p.returncode or wrong or len(there) != len(files):
        mono_gcbench.fail(f"copying the test data to the guest failed (exit {p.returncode}; {len(there)} files there, "
                          f"{len(files)} sent; differing or missing: {wrong[:5]}): {err.decode(errors='replace')[-1000:]}")
    print(f"test data on the guest: {len(files)} files of {', '.join(packages)} (SHA-1 checked) in a {size_mb} MB RAM "
          f"disk at {GUEST_DATA}", flush=True)


def run_qnx(a, runtime, mode, build, name, staged):
    """Runs one suite under the <runtime> build's mono-sgen on the target via mono_qnx_run.py, staging it first unless
    <staged>; returns (output, exit code or None)."""
    files = [] if staged else app_files(build, name)
    excludes = [] if staged else staging_excludes(a, build.bin_dir, files)
    cmd = [sys.executable, "-I", str(REPO / "tools" / "mono_qnx_run.py"), "--host", a.host,
           "--known-hosts", str(a.known_hosts), "--identity", str(a.identity), "--pack", str(a.pack),
           "--libs-pack", str(a.libs_pack), "--libs-rid", a.libs_rid, "--arch", a.arch, "--out", str(a.out),
           "--build", runtime,
           *(f"--exclude={g}" for g in excludes), "--app", str(build.bin_dir / "LibTestRunner.dll"),
           *(f"--app-file={f}" if f.parent == build.bin_dir else f"--app-file-in={f.parent.name}={f}" for f in files),
           *(f"--app-link={n}={p}" for n, p in data_links(build, name).items()),
           *(f"--app-arg={x}" for x in runner_args(build.dlls[name])),
           "--timeout", str(a.timeout), *(f"--env={e}" for e in RUN_ENV),
           # Suites with test data extract archives: their temporary files go on the RAM disk too.
           *([f"--env=TMPDIR={GUEST_TMP}"] if build.data.get(name) else []),
           *(["--no-stage"] if staged else []), "--", *(["--interpreter"] if mode == "interp" else [])]
    r = run(cmd)
    text = r.stdout + r.stderr
    found = EXIT_LINE.findall(text)
    return text, int(found[-1]) if found else None


# xunit cuts a string argument after 50 characters and marks it "··· (the runner writes UTF-8 on both sides).
TRUNCATED = re.compile("\"···")


def name_key(test_name):
    """(<test_name> with path separators made '/', or its part before a truncation mark; whether it was truncated).
    A display name escapes a backslash as \\\\, which also moves where Windows truncates a path argument."""
    n = test_name.replace("\\\\", "/").replace("\\", "/")
    return (n[:m.start()], True) if (m := TRUNCATED.search(n)) else (n, False)


def name_matcher(test_names):
    """A test for whether a test name is one of <test_names>, by name_key: a truncated name matches the names it is a
    prefix of."""
    keys = {name_key(n) for n in test_names}
    whole, cut = {k for k, t in keys if not t}, [k for k, t in keys if t]

    def matches(name):
        k, t = name_key(name)
        return (k in whole or any(k.startswith(c) for c in cut) if not t
                else any(w.startswith(k) for w in whole) or any(k.startswith(c) or c.startswith(k) for c in cut))
    return matches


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
    # Theory display names carry their arguments; the suites run here use deterministic data. A path argument built
    # with Path.Combine shows Windows separators on the CoreCLR side ("Files\\a.txt"), so names compare by name_key.
    ref = set(coreclr["failed"]) if coreclr and coreclr.get("ok") else None
    names = set(failed)
    in_ref, in_names = name_matcher(ref or ()), name_matcher(names)
    unexpected = sorted(n for n in names if not in_ref(n))
    known = known_reasons(text, unexpected)
    qnx_only = [t for t in unexpected if t not in known]
    new_errors = totals["errors"] if ref is None else max(0, totals["errors"] - coreclr["totals"]["errors"])
    return dict(base, result="pass" if not names and not totals["errors"]
                else "qnx-only" if qnx_only or new_errors else "known" if known else "shared",
                failed=sorted(failed), qnx_only=qnx_only, known=known, runner_errors=totals["errors"],
                fixed_on_qnx=sorted(n for n in ref if not in_names(n)) if ref is not None else [],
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
    ap.add_argument("--libs-rid", choices=("linux-x64", "linux-arm64"),
                    help="the --libs-pack's RID (default: the target's; see mono_qnx_run.py)")
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"),
                    help="the target's; --pack and the --build names must match it")
    ap.add_argument("--build", action="append", help="runtime build folder under --out (repeatable)")
    ap.add_argument("--mode", action="append", choices=("jit", "interp"), help="default jit")
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--sdp", type=Path, help="QNX SDP root, for its mkqnx6fs (suites with test data on --host)")
    ap.add_argument("--build-only", action="store_true")
    ap.add_argument("--no-coreclr", action="store_true")
    ap.add_argument("--timeout", type=int, default=1800, help="seconds per suite")
    ap.add_argument("--label", default="")
    a = ap.parse_args()
    # Test apps can have non-ASCII names (System.Reflection's Hello工程123); a redirected stdout is the ANSI code page.
    sys.stdout.reconfigure(errors="backslashreplace")
    if not re.fullmatch(r"[a-z0-9-]*", a.label):
        mono_gcbench.fail("--label: lower-case letters, digits and -")
    out = a.out.resolve()
    if out == REPO or REPO in out.parents:
        mono_gcbench.fail(f"--out must be outside the repository ({out})")
    suites = a.suite or list(SUITES)
    builds = a.build or [f"mono-qnx-{a.arch}-release", f"mono-qnx-{a.arch}-boehm-release"]
    if any(not re.fullmatch(r"mono-qnx-[a-z0-9_-]+", b) or not re.match(rf"mono-qnx-{a.arch}(-|$)", b)
           for b in builds):
        mono_gcbench.fail(f"--build: a mono-qnx-{a.arch}... folder (pass --arch for another architecture)")
    rid = {"x86_64": "x64", "aarch64": "arm64"}[a.arch]
    a.libs_rid = a.libs_rid or f"linux-{rid}"
    modes = a.mode or ["jit"]
    if a.host and (not re.fullmatch(r"[A-Za-z0-9.-]+", a.host) or not (a.known_hosts and a.pack and a.libs_pack)):
        mono_gcbench.fail("--host needs a host name or address, --known-hosts, --pack and --libs-pack")

    build = build_all(out, suites)
    bin_dir, dlls, build_errors, build_notes, compiler = build.bin_dir, build.dlls, build.errors, build.notes, \
        build.compiler
    if a.host and build.data and not a.build_only:
        guest_mkfs(a)  # before the reference runs, not after them
    if a.host and not a.build_only and not (libs := a.libs_pack / "runtimes" / a.libs_rid / "lib" / "net10.0").is_dir():
        mono_gcbench.fail(f"--libs-pack: no {libs} (pass --libs-rid linux-x64 to use x64 class libraries on aarch64)")
    print(f"built {len(dlls)} of {len(suites)} suites into {bin_dir}", flush=True)
    for n, e in build_errors.items():
        print(f"  no-build {n}:\n    " + "\n    ".join(e[:10]), flush=True)
    for n, e in build_notes.items():
        print(f"  note {n}: {'; '.join(e)}", flush=True)
    for n, apps in build.apps.items():
        if apps:
            print(f"  test apps {n}: {', '.join(d.relative_to(bin_dir).as_posix() for d in apps)}", flush=True)
    if a.build_only:
        sys.exit(1 if build_errors else 0)

    stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S") + (f"-{a.label}" if a.label else "")
    run_dir = next(p for i in range(100) if not (p := out / "libtests" / (stamp + (f"-{i}" if i else ""))).exists())
    run_dir.mkdir(parents=True)
    results = dict(build_errors=build_errors, build_notes=build_notes, coreclr={}, toolchain=dict(csc=str(compiler.csc),
                                                                        ref_pack=str(compiler.refs[0].parent)),
                   runtime_assets=pinned_commit(TESTDATA, ASSETS) if build.data else None)
    if not a.no_coreclr:
        for name, dll in dlls.items():
            results["coreclr"][name] = r = run_coreclr(build, name, a.timeout, run_dir)
            print(f"CoreCLR {name}: {r['totals']}", flush=True)
            (run_dir / "run.json").write_text(json.dumps(results, indent=1), encoding="utf-8")
    for d in ("coreclr-temp", "coreclr-app"):
        shutil.rmtree(run_dir / d, ignore_errors=True)

    rows, cleanup_failed = [], False
    if a.host:
        ssh = ["ssh", "-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}",
               "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", f"root@{a.host}"]
        rev = run(["git", "-C", str(RUNTIME), "rev-parse", "HEAD"]).stdout.strip()
        dirty = run(["git", "-C", str(RUNTIME), "status", "--porcelain"]).stdout.strip() != ""
        hashed = [*(out / b / "out" / "bin" / "mono-sgen" for b in builds),
                  *mono_qnx_run.native_files(out, a.arch),
                  a.pack / "runtimes" / f"android-{rid}" / "native" / "System.Private.CoreLib.dll",
                  *sorted(bin_dir.glob("*.dll")), *sorted(bin_dir.glob("*/*.resources.dll"))]
        results.update(host=a.host, arch=a.arch, libs_rid=a.libs_rid, runtime_rev=rev, runtime_dirty=dirty,
                       arcade=arcade_commit(), hashes={str(p): mono_gcbench.sha256(p) for p in hashed if p.is_file()})
    try:
        if a.host and build.data:
            setup_guest_data(a, ssh, build)
        elif a.host:  # only a RAM disk an interrupted run left, which these suites do not need: warn, and go on
            try:
                remove_guest_data(ssh)
            except (SystemExit, subprocess.TimeoutExpired, OSError) as e:
                print(f"WARNING: a test data RAM disk left on the guest could not be removed ({e})", flush=True)
        for b in builds if a.host else []:
            for name, dll in dlls.items():
                staged = False  # each suite stages its own files, once per build
                if build.data.get(name):  # an empty TMPDIR for each suite's runs
                    r = run([*ssh, f"rm -rf {GUEST_TMP} && mkdir {GUEST_TMP} && echo [tmp]"], timeout=120)
                    if "[tmp]" not in r.stdout:
                        mono_gcbench.fail(f"could not empty {GUEST_TMP} on the guest: {r.stdout}{r.stderr}")
                for mode in modes:
                    text, code = run_qnx(a, b, mode, build, name, staged)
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
                          + (f"\n  qnx-only: {row['qnx_only'][:10]}" if row.get("qnx_only") else "")
                          + (f"\n  known: {len(row['known'])} ({'; '.join(sorted(set(row['known'].values())))})"
                             if row.get("known") else ""), flush=True)
                results["rows"] = rows
                (run_dir / "run.json").write_text(json.dumps(results, indent=1), encoding="utf-8")
    finally:
        if a.host and build.data:  # the guest as it was: its RAM back
            try:
                remove_guest_data(ssh)
            except (SystemExit, subprocess.TimeoutExpired, OSError) as e:  # not in place of the run's own error
                cleanup_failed = True
                print(f"WARNING: the guest's test data RAM disk may still be there ({e}); the next run removes it",
                      flush=True)
    if results.get("version_mismatch"):
        print(f"WARNING: the CoreCLR reference and Mono on QNX are different .NET versions "
              f"({' vs '.join(results['version_mismatch'])}); a behaviour fixed between them shows as shared or "
              f"fixed_on_qnx", flush=True)
    bad_ref = sorted(n for n, r in results["coreclr"].items() if not r["ok"])
    if bad_ref:
        print(f"WARNING: CoreCLR reference runs without a usable result: {bad_ref}", flush=True)
    print(f"results in {run_dir}")
    sys.exit(1 if build_errors or bad_ref or cleanup_failed or any(r["result"] in ("qnx-only", "error") for r in rows)
             else 0)


if __name__ == "__main__":
    main()
