"""Check QCLR's MSBuild project SDK, src/QClr.Sdk (ADR 0005 stage 0), by building fixture projects against it.

Usage: python -I tools/qclr_sdk_test.py [--corelib DIR] [--mdp DIR] [--interpreter-build DIR] [--work DIR] [--sdp DIR]
                                        [--only tier0]

  --corelib            mscorlib.dll, .pe and .pdbx (tools/nf_corelib_build.py's output)
  --mdp                the .NET 10 MetadataProcessor build folder, packed into the SDK
  --interpreter-build  the nf-interpreter build folder whose native_assemblies.json is packed into the SDK (the one
                       QCLR ships, with QClr.Qnx and QClr.Device; default build/posix-qnx-x86_64-ipc)
  --work               scratch folder outside the repository; emptied first (only if this tool created it)

Setup, all in --work and from a local feed only (nuget.config clears every source; nothing comes from nuget.org):
packs QClr.Sdk at a unique version (0.1.0-test.<timestamp>), so no cached SDK is used; packs a stand-in
nanoFramework.CoreLibrary at the version the SDK references implicitly (lib/netnano1.0/mscorlib.*), a meta package depending on it for netnano1.0, a "net472 too" variant shaped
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
  symbols          NETNANOFRAMEWORK and NANOFRAMEWORK_1_0 defined for netnano1.0 only; NETRT, NETRT1_0 and QCLR_TIER0
                   for neither netnano1.0 nor net10.0
  capability       ProjectCapability QClr for both frameworks
  corelib-implicit a netnano1.0 Exe with no packages builds (mscorlib.pe beside it) on the SDK's implicit
                   nanoFramework.CoreLibrary (the Sdk.targets version, IsImplicitlyDefined); a project's own reference
                   replaces it (built; in other letter case, evaluated only), as does one in a Directory.Build.targets
                   (built without warnings: no NETSDK1023), QClrImplicitCoreLibrary=false drops it, and net10.0 never
                   has it
  runtime-packages a program's restore downloads the runtime package of the SDK's version (stand-ins in the feed):
                   QClr.Runtime.NanoClr.Qnx for netnano1.0 and QClr.Runtime.Mono.Qnx for net10.0, and QClrInterpreterBuild,
                   QClrDebugInterpreterBuild and QClrMonoRuntime point into them; a library downloads nothing, nor a
                   program that sets QClrMonoRuntime (which is kept); with the package folder gone, ComputeRunArguments
                   is QCLR1042 asking for dotnet restore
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
  gc-trace         (task 0027) QClrGcTrace on that net10.0 App: true gives "--gc-trace <output folder>/DebugApp.gc.json"
                   in the run rsp, a relative path is the project folder's, false or unset gives none (no warning);
                   the two-framework App's netnano1.0 leg gets QCLR1056 and no line; QClrRunLocal=true gets QCLR1056
                   (and none with QClrGcTrace=false)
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
  tier0-*          Tier 0 (TargetFramework netrt1.0, task 0017), built from the packed SDK, so QClr.Rt.dll comes by HintPath
                   from Sdk/tools/QClr.Rt and its native layer from the package; programs are tests/tier0/<name>/Program.cs.
                   Needs ilc.exe of runtime.win-x64.Microsoft.DotNet.ILCompiler 10.0.15 in this user's NuGet cache (passed
                   as QClrIlc, since the fixtures restore into --work/packages) and the SDP at --sdp (default D:/qnx800,
                   as QClrQnxSdp); without either, tier0-pack still runs and the other 42 are reported as skipped.
                   tier0-pack: Sdk/QClr.Native.targets, QClr.Rt.dll and native/*.c, *.S, *.h (byte-identical to
                   src/QClr.Rt/native) in the package, and netrt1.0's reference layout, only
                   Sdk/ref/netrt/v1.0/RedistList/FrameworkList.xml (byte-identical to src/QClr.Sdk's).
                   tier0-build: Loop builds without warnings into bin/Debug/netrt1.0/qnx/<arch>/T0Loop, an ELF64
                   executable for x86_64 and for aarch64, and the IL assembly bin/Debug/netrt1.0/T0Loop.dll (no .exe
                   anywhere in bin/: TargetExt is .dll for netrt1.0); QClrRtDir is
                   the restored package's and there is no
                   ProjectReference; UpToDateCheckInput has the native sources and ilc, UpToDateCheckBuilt the
                   executables. tier0-spaced-path: the same under a folder named "Tier0 Prüf é" (qcc takes no path
                   with a space). tier0-arch: QClrArch=aarch64 builds only the aarch64 one, and dotnet run's rsp has
                   --arch aarch64 and only that --executable. tier0-rsp: dotnet run's rsp is run --runtime native
                   --app-name T0Loop --target --targets-file, an --executable ARCH|<path> per architecture, a
                   CopyToOutputDirectory item's <path>|data/settings.txt, and no --interpreter, --mono-runtime,
                   --native-file or --debug although QClrInterpreterBuild and QClrMonoRuntime are set. These dotnet runs
                   are --no-build after a build: every Tier 0 build runs QClrRunTool for QCLR1065, and they set it to a
                   file dotnet exec rejects.
                   tier0-qclr1001 (QClrRuntime native on netnano1.0), tier0-qclr1001-net (the old form, net10.0 with
                   QClrRuntime native; nothing compiled), each naming netrt1.0; tier0-qclr1060 (QClrArch=arm, a
                   QClrIlc that doesn't exist, and a QClrRtDir with the native layer but no QClr.Rt.dll; nothing
                   compiled), tier0-qclr1061 (no QClrQnxSdp, QNX_HOST and QNX_TARGET removed from the child's
                   environment), tier0-qclr1063 (Alloc with QClrTier0Analyzer=false: names RhpNew and the map; no
                   executable left). The Tier 0 analyzer (task 0020): tier0-analyzer (a program with boxing, a run-time
                   array and a throw fails with exactly QCLR2003, QCLR2002 and QCLR2005 at their file(line,col) and
                   nothing compiled; with VS 2022's MSBuild.exe too, if installed), tier0-analyzer-clean (Hello and
                   Checks build without warnings), tier0-analyzer-design-time (DesignTimeBuild=true has the package's
                   Sdk/tools/QClr.Analyzers/QClr.Analyzers.dll as its one Analyzer item; none with
                   QClrTier0Analyzer=false), tier0-qclr1071 (a missing QClrAnalyzerPath: the build succeeds with that
                   one warning), tier0-suppression (task 0022: #pragma, NoWarn and .editorconfig severity don't silence
                   the rules; [SuppressMessage] of one is QCLR1078 at its line, with SARIF 1.0 and 2.1 logs),
                   tier0-qclr1077 (RunAnalyzers=false: the build succeeds with that one warning). tier0-pack also checks the package's Sdk/tools/QClr.Analyzers holds only
                   QClr.Analyzers.dll, defining the rules.
                   tier0-qclr1041 (QClrRunLocal=true), tier0-nu1202 (a PackageReference to the local feed's net10.0
                   UnixAsset package: "is not compatible with netrt10 (netrt,Version=v1.0)"; nothing compiled),
                   tier0-nu1201 (a ProjectReference to a net10.0 class library; nothing compiled), tier0-qclr1065 (a raw
                   Reference HintPath to the net10.0 UnixAsset.dll: one error naming it and System.Runtime, not
                   QClr.Rt.dll and with no "(project reference)" label; no IL assembly or executable;
                   obj/Debug/netrt1.0/qclr-references.rsp is check-references, QClr.Rt.dll and UnixAsset.dll): each
                   exactly that error code.
                   tier0-library: a netrt1.0 Library builds without warnings with QClrIlc missing and no SDP
                   (bin/Debug/netrt1.0/T0Lib.dll, no qnx/ folder); a program with a ProjectReference to it builds both
                   executables, its qclr-references.rsp has '<T0Lib.dll>|project reference', and dotnet run's rsp an
                   --executable per architecture and no library line. tier0-defines: NETRT, NETRT1_0 and QCLR_TIER0
                   are defined for netrt1.0 and NETNANOFRAMEWORK, NANOFRAMEWORK_1_0, NETCOREAPP and NET aren't (the
                   symbols check also requires the Tier 0 symbols to be undefined for netnano1.0 and net10.0).
                   tier0-transitive: App -> ChainA -> ChainB (ChainA's API returns ChainB's type, the App references
                   ChainA only) builds both executables, and the App's qclr-references.rsp lists both libraries as
                   project references. tier0-guard-qclr1047: a QClrRunTool stub exiting 3 is QCLR1047 (tool, exit code,
                   its output), as is a QClrRunTool that doesn't exist; nothing compiled, no stamp.
                   tier0-guard-incremental: qclr-references.ok is written by a passing build, left alone by an unchanged
                   rebuild, written again once deleted; then a raw Reference to a DLL older than it gives QCLR1065.
                   tier0-guard-design-time: DesignTimeBuild=true skips the check on tier0-qclr1065's project (without
                   it, QCLR1065). tier0-qclr1066: an analyzers-only PackageReference builds with the one warning
                   QCLR1066 naming it (none without packages). tier0-restore-log: a program with an ordinary
                   PackageReference (the local feed's UnixAsset): -t:Restore fails with NU1202, then build --no-restore
                   reports '<project> : error NU1202: ...' again from the assets file (the message on one line) and
                   QCLR1068, those codes alone, with no IL assembly or qnx/ output, and -t:Clean succeeds without them;
                   a design-time build reports NU1202 without QCLR1068; a library with no packages builds without
                   starting qclr-run restore-log (_QClrReportRestoreLog runs no task in its -v:d log); with VS 2022's
                   MSBuild.exe, if installed, the same restore, build and clean behave alike.
                   tier0-qclr1067: dotnet publish of a program is QCLR1067 alone, with no publish output.
                   tier0-eager: Checks builds and prints one "T0Checks: static constructors that run at start-up" line
                   naming EagerReference. tier0-debug-info (QClrNativeDebug, task 0018): tier0-build's Debug
                   executables have .debug_info and .debug_line (section headers parsed here), the line table naming
                   Program.cs (ilc -g) and qclr_rt.c (qcc -g), and obj/Debug/netrt1.0/qnx/flags.txt's ilc= and qcc=
                   lines have -g; a Release build of that project has no .debug_* section naming either (the SDP's
                   crt1/crti/crtn.o bring DWARF of their own to every build) and no -g in flags.txt.
                   tier0-debug-toggle: Debug, then -p:QClrNativeDebug=false (both executables rebuilt, no debug info
                   for the program, no -g in flags.txt),
                   the same again (QClrNativeCompile skipped
                   for both, timestamps kept), then the default (rebuilt, DWARF again). tier0-release-unchanged: a
                   -t:Rebuild -c Release -p:QClrNativeDebug=false recompiles to executables byte-identical to a
                   default Release build's. tier0-incremental: a rebuild leaves the executables' and ilc.log's
                   timestamps alone; after touching Program.cs they all change. tier0-gdb-options (task 0019):
                   -t:QClrWriteNativeDebugOptions on that Debug build, against a targets file whose aarch64 target has
                   qconnPort 8123, writes qclr-gdb.rsp (gdb-options with --relay, --qnx-host, --qnx-target, --out,
                   --source-root and both --executable lines) and qclr-gdb.xml (MIEngine options for the aarch64
                   executable, arm64, the relay, ntoaarch64-gdb, qconn at :8123), prints the Debug.MIDebugLaunch line,
                   and rebuilds nothing (with QClrDebugArgumentsFile relative to the project reaching -exec-arguments); tier0-gdb-options-release: -c Release is QCLR1069 alone, nothing written; tier0-gdb-clean-refused: -t:QClrRemoveNativeDebugUpload with a path that isn't an upload is QCLR1043 alone, and without one QCLR1069.
                   QClrNativeSource (task 0022 step 1): tier0-native-source: a program with two called modules (one
                   with Libraries usbdi, its C calling usbd_disconnect from a function C# calls) and an uncalled one
                   (Libraries "screen;usbdi") builds both executables without warnings; each one's NEEDED
                   (.dynamic/.dynstr parsed here) has libusbdi.so.2 and no libscreen or libm (--as-needed); flags.txt
                   is two lines, with the three --directpinvoke:<Module>s, -Wl,--as-needed, -lusbdi once, -lscreen
                   and <Module>=<source full path> each; the editorconfig, parsed with Roslyn's property regex (a
                   value ends at ';' or '#'), gives the three modules; the sources are UpToDateCheckInput; an
                   unchanged rebuild relinks nothing; touching a called .c relinks both (IL assembly untouched);
                   adding "socket" to its Libraries, then pointing it at an older copy of the file (the project's
                   timestamp kept each time) rewrites flags.txt and relinks both, libsocket unneeded; -t:Clean
                   removes obj/.../qnx/<arch>/native's files. tier0-native-source-qclr1074: a missing file, a Module
                   "bad-name", libraries "lib/evil", "usbd*" (a file usbdi_fake beside the project) and "usb?di",
                   and two sources for one Module give QCLR1074 alone, each problem on its own line; nothing
                   compiled. tier0-native-source-library: a library declaring qclr_ntest builds with its DllImport
                   (no ilc, no SDP, no qnx/ folder); a DllImport("qclr_other") beside it is QCLR2009 for that one
                   only. tier0-native-source-compile-error: a syntax error is QCLR1064 alone naming
                   native/compile.log and quoting gcc; no executable. tier0-native-source-warning: an unused variable
                   is a QCLR1076 warning per architecture quoting gcc, and the build succeeds.
                   tier0-native-source-warning-arch: unused_x86 under __x86_64__, unused_arm otherwise: each
                   architecture's QCLR1076 quotes its own variable only (no batch leaks into the next).
                   tier0-unsafe-default: an unsafe block builds by default (AllowUnsafeBlocks is a default for
                   netrt1.0) and with AllowUnsafeBlocks=false is CS0227 alone, nothing compiled.
                   tier0-clean: -t:Clean removes the
                   executables, obj/.../qnx/flags.txt and obj/.../qnx/<arch>'s program.o, program, the copied
                   qclr_rt.c and .S, .map.xml, ilc.log and link.log.

--only tier0 runs the setup and then the tier0-* checks alone (45 expected).

Every dotnet command's output is saved under --work/logs. Exits 1 unless every check passed (or was skipped as above).
"""
import argparse, datetime, fnmatch, json, os, re, shutil, stat, struct, subprocess, sys, tempfile, time, zipfile, zlib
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
NANO, NET, RT = "netnano1.0", "net10.0", "netrt1.0"  # RT: Tier 0 (task 0017)
PKG_VERSION = "0.0.1"
# the CoreLibrary stand-in has the real id at the version the SDK references implicitly, so fixtures get it as users
# do (from the isolated --work/packages, never the user's cache)
CORELIB_PKG, META_PKG, NET472_PKG, NOPE_PKG = ("nanoFramework.CoreLibrary", "QClr.Test.Meta",
                                              "QClr.Test.CoreLibraryNet472", "QClr.Test.NoPe")
CORELIB_VERSION = re.search(r"<_QClrCoreLibraryVersion>([^<]+)</",
                            (REPO / "src" / "QClr.Sdk" / "Sdk" / "Sdk.targets").read_text(encoding="utf-8"))[1]
NOPE_ASSEMBLY = "QClr.SdkTest.NoPe"
MONO_RUNTIME_PKG, NANOCLR_RUNTIME_PKG = "QClr.Runtime.Mono.Qnx", "QClr.Runtime.NanoClr.Qnx"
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
TIER0_TESTS = REPO / "tests" / "tier0"  # <name>/Program.cs: Tier 0 programs (task 0017)
TIER0_NATIVE = REPO / "src" / "QClr.Rt" / "native"
TIER0_IN_PACKAGE = "Sdk/tools/QClr.Rt/"
TIER0_REF = "Sdk/ref/netrt/v1.0/RedistList/FrameworkList.xml"  # netrt1.0's empty reference layout (TargetFrameworkRootPath)
# NU1201's and NU1202's text: NuGet names a framework by its own short name, which for netrt 1.0 is netrt10
TIER0_NU12 = "is not compatible with netrt10 (netrt,Version=v1.0)"
TIER0_OUTSIDE = "isn't a Tier 0 assembly: it references"  # QCLR1065's text for a .NET assembly
TIER0_ARCHS = {"x86_64": 62, "aarch64": 183}  # ELF e_machine: EM_X86_64, EM_AARCH64
TIER0_STUBS = {"x86_64": "qclr_rt_x64.S", "aarch64": "qclr_rt_arm64.S"}  # copied into obj/.../qnx/<arch>/ to link
TIER0_SPACED = "Tier0 Prüf é"  # qcc can't take a path with a space: the targets link in obj/ with relative names
# the build host (task 0024 step 1L): Windows or Linux x64, each with its own ILCompiler host package and SDP host tools
ON_WINDOWS = os.name == "nt"
HOST_RID, SDP_HOST, EXE = ("win-x64", "win64", ".exe") if ON_WINDOWS else ("linux-x64", "linux", "")
ILC_PACKAGE, ILC_VERSION = f"runtime.{HOST_RID}.microsoft.dotnet.ilcompiler", "10.0.15"  # tests/tier0/Ilc.csproj's
# checks of Visual Studio's Tier 0 debugging (qclr-gdb, MIEngine: task 0019), which is Windows only
WINDOWS_ONLY_CHECKS = {"tier0-gdb-options", "tier0-gdb-options-release", "tier0-gdb-clean-refused"}  # checked below
DEFAULT_SDP = Path("D:/qnx800")
EXPECTED = 104  #3 pack, nano, both, 2 deployfiles, root-props, symbols, capability, corelib-implicit, runtime-packages,
#                project-targets-file, 23 errors.*, deployfiles-mono-set,
#                deployfiles-mono-references, 4 run-arguments, deploy-unicode, clean-response-files, 5 native-*,
#                3 debug-*, gc-trace, projectref, release, publish, deployfiles-outer-projectref, incremental, clean, 45 tier0-* (tier0-pack + the 44 in TIER0_CHECKS)

MAIN_CS = """namespace QClr.SdkTest
{
    public static class Program
    {
        public static void Main() { }
    }
}
"""
SYMBOLS_NO_TIER0 = """#if NETRT || NETRT1_0 || QCLR_TIER0
#error a Tier 0 symbol is defined for %s
#endif
"""
SYMBOLS_NANO_CS = """#if !NETNANOFRAMEWORK
#error NETNANOFRAMEWORK is not defined for netnano1.0
#endif
#if !NANOFRAMEWORK_1_0
#error NANOFRAMEWORK_1_0 is not defined for netnano1.0
#endif
""" + SYMBOLS_NO_TIER0 % NANO + MAIN_CS
SYMBOLS_NET_CS = """#if NETNANOFRAMEWORK
#error NETNANOFRAMEWORK is defined for net10.0
#endif
#if NANOFRAMEWORK_1_0
#error NANOFRAMEWORK_1_0 is defined for net10.0
#endif
""" + SYMBOLS_NO_TIER0 % NET + MAIN_CS
# a Tier 0 library (no ilc or SDP needed): each symbol on its own, so a missing one names itself
SYMBOLS_RT_CS = """#if !NETRT
#error NETRT is not defined for netrt1.0
#endif
#if !NETRT1_0
#error NETRT1_0 is not defined for netrt1.0
#endif
#if !QCLR_TIER0
#error QCLR_TIER0 is not defined for netrt1.0
#endif
#if NETNANOFRAMEWORK || NANOFRAMEWORK_1_0 || NETCOREAPP || NET
#error a nanoFramework or .NET symbol is defined for netrt1.0
#endif
public static class SymbolsLib
{
    public static int Answer => 42;
}
"""
T0_LIB_CS = """public static class T0Lib
{
    public static int Answer => 42;
}
"""
T0_USES_LIB_CS = """static class Program
{
    static int Main() => T0Lib.Answer;
}
"""
# App -> LibA -> LibB, where LibA's API returns LibB's type: the App's compile needs LibB too (CS0012 otherwise)
T0_CHAIN_B_CS = """namespace ChainB
{
    public struct Answer
    {
        public int Value;
    }
}
"""
T0_CHAIN_A_CS = """namespace ChainA
{
    public static class Source
    {
        public static ChainB.Answer Get() => new ChainB.Answer { Value = 42 };
    }
}
"""
T0_CHAIN_APP_CS = """static class Program
{
    static int Main() => ChainA.Source.Get().Value;
}
"""
# a console app that prints a line and exits 3: a QClrRunTool that fails some other way than exit 1 (QCLR1047)
STUB_RUN_CS = """public static class Program
{
    public static int Main(string[] args)
    {
        System.Console.Error.WriteLine("stub qclr-run failing on " + string.Join(" ", args));
        return 3;
    }
}
"""
ANALYZERS_PKG = "QClr.Test.AnalyzersOnly"  # analyzers/ only, so restore accepts it for netrt1.0 (QCLR1066)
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
        self.skipped = []

    def __call__(self, name, problems):
        ok = not problems
        self.results.append((name, ok))
        print(f"[SDK] check {name}: " + ("ok" if ok else "FAIL " + "; ".join(problems)), flush=True)
        return ok

    def skip(self, name, reason):
        self.skipped.append(name)
        print(f"[SDK] check {name}: skipped, {reason}", flush=True)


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
        if (d / "qclr.targets.json").exists():  # QClr.Sdk would make it every fixture's QClrTargetsFile
            fail(f"{d / 'qclr.targets.json'} would be every fixture's targets file: use a --work elsewhere")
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


def nupkg(feed, pid, metadata_extra, files, version=PKG_VERSION):
    """A .nupkg with a generated nuspec; files maps package paths to local files."""
    package = ET.Element("package", xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd")
    metadata = ET.SubElement(package, "metadata")
    for k, v in (("id", pid), ("version", version), ("authors", "qclr-sdktest"),
                 ("description", "QCLR SDK test package")):
        ET.SubElement(metadata, k).text = v
    metadata.extend(metadata_extra)
    types = ET.Element("Types", xmlns="http://schemas.openxmlformats.org/package/2006/content-types")
    for ext in ("nuspec", "dll", "pe", "pdbx"):
        ET.SubElement(types, "Default", Extension=ext, ContentType="application/octet")
    with zipfile.ZipFile(feed / f"{pid}.{version}.nupkg", "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr(f"{pid}.nuspec", xml(package))
        z.writestr("[Content_Types].xml", xml(types))
        for name, path in files.items():
            z.write(path, name)


def dependencies(group_deps):
    deps = ET.Element("dependencies")
    group = ET.SubElement(deps, "group", targetFramework=NANO)
    for pid in group_deps:
        ET.SubElement(group, "dependency", id=pid, version=CORELIB_VERSION if pid == CORELIB_PKG else PKG_VERSION)
    return deps


def pack_test_packages(ctx):
    mscorlib = {f"lib/{NANO}/mscorlib.{ext}": ctx.a.corelib / f"mscorlib.{ext}" for ext in ("dll", "pe", "pdbx")}
    nupkg(ctx.feed, CORELIB_PKG, [dependencies([])], mscorlib, CORELIB_VERSION)
    nupkg(ctx.feed, META_PKG, [dependencies([CORELIB_PKG])], {})
    # as nanoFramework.CoreLibrary ships (ext/CoreLibrary/nanoFramework.CoreLibrary.nuspec): lib/netnano1.0 and lib/net472
    nupkg(ctx.feed, NET472_PKG, [], {**mscorlib, **{k.replace(NANO, "net472"): v for k, v in mscorlib.items()}})
    # stand-ins for the runtime packages a packed SDK downloads for programs at its own version (task 0024 step 3R):
    # restore needs them, and nothing here runs them
    manifest = ctx.a.interpreter_build / "native_assemblies.json"
    nupkg(ctx.feed, MONO_RUNTIME_PKG, [], {f"mono/{a}/.qclr-mono-runtime": ctx.work / MARKER_FILE for a in NATIVE_ARCHS},
          ctx.version)
    nupkg(ctx.feed, NANOCLR_RUNTIME_PKG, [], {f"{f}/{a}/native_assemblies.json": manifest for a in NATIVE_ARCHS
                                              for f in ("nanoclr", "nanoclr-debug")}, ctx.version)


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


def check_corelib_implicit(ctx):
    """netnano1.0 gets nanoFramework.CoreLibrary at the SDK's version unless the project references it (any case) or
    sets QClrImplicitCoreLibrary=false; net10.0 never does."""
    problems = []
    implicit = (CORELIB_PKG, CORELIB_VERSION, "true")

    def case(name, frameworks, props, packages, want_refs, build=True, files=None):
        key = "TargetFrameworks" if ";" in frameworks else "TargetFramework"
        proj = write_project(ctx.plain / name, name, {"OutputType": "Exe", key: frameworks, **props},
                             [(None, [("PackageReference", {"Include": i, "Version": v}) for i, v in packages])],
                             {"Program.cs": MAIN_CS, **(files or {})})
        if build and ctx.build(f"corelib-{name}", proj).built(problems, name) and \
                not (proj.parent / "bin" / "Debug" / NANO / "mscorlib.pe").is_file():
            problems.append(f"{name}: no mscorlib.pe in bin/Debug/{NANO}")
        for tf, want in want_refs.items():
            r = ctx.msbuild(f"corelib-{name}-{tf}", proj, f"-p:TargetFramework={tf}", "-getItem:PackageReference")
            if r.rc:
                problems.append(f"{name} {tf}: -getItem failed (log {r.log})")
                continue
            got = sorted((i.get("Identity"), i.get("Version"), i.get("IsImplicitlyDefined") or "")
                         for i in r.json()["Items"].get("PackageReference", []))
            if got != sorted(want):
                problems.append(f"{name} {tf}: PackageReference items {got}, expected {sorted(want)} (log {r.log})")

    case("CoreImplicit", NANO, {}, [], {NANO: [implicit]})
    case("CoreExplicit", NANO, {}, [(CORELIB_PKG, CORELIB_VERSION)], {NANO: [(CORELIB_PKG, CORELIB_VERSION, "")]})
    # evaluation only: a local feed's lookup of an id in other letter case may depend on the file system
    odd = ("NanoFramework.CORELIBRARY", CORELIB_VERSION)
    case("CoreExplicitCase", NANO, {}, [odd], {NANO: [(*odd, "")]}, build=False)
    # a reference from Directory.Build.targets (imported by Microsoft.NET.Sdk's targets) counts too: one item, and no
    # NETSDK1023 from the SDK's implicit-reference backstop (the build allows no warnings)
    dbt = f"""<Project>
  <ItemGroup>
    <PackageReference Include="{CORELIB_PKG}" Version="{CORELIB_VERSION}" />
  </ItemGroup>
</Project>
"""
    case("CoreDbt", NANO, {}, [], {NANO: [(CORELIB_PKG, CORELIB_VERSION, "")]},
         files={"Directory.Build.targets": dbt})
    case("CoreOff", NANO, {"QClrImplicitCoreLibrary": "false"}, [(META_PKG, PKG_VERSION)],
         {NANO: [(META_PKG, PKG_VERSION, "")]})
    case("CoreBoth", f"{NANO};{NET}", {}, [], {NANO: [implicit], NET: []})
    return problems


def downloads(proj):
    """{framework: sorted [(package, version range)]} of the restore's PackageDownloads (project.assets.json)."""
    assets = json.loads((proj.parent / "obj" / "project.assets.json").read_text(encoding="utf-8-sig"))
    return {tf: sorted((d["name"], d["version"]) for d in f.get("downloadDependencies", []))
            for tf, f in assets["project"]["frameworks"].items()}


def check_runtime_packages(ctx):
    """A program's runtime defaults to the runtime package of the SDK's version, which its restore downloads: Mono for
    net10.0, nanoCLR (both builds) for netnano1.0, nothing for a library or when the project sets the runtime;
    QCLR1042 names dotnet restore when the package folder is missing."""
    problems = []
    exact = f"[{ctx.version}, {ctx.version}]"
    root = Path(os.path.normpath(ctx.packages))

    def folder(pid, *sub):
        return os.path.normcase(os.path.normpath(root / pid.lower() / ctx.version / Path(*sub)))

    def case(name, frameworks, props, want_downloads, want_props):
        key = "TargetFrameworks" if ";" in frameworks else "TargetFramework"
        proj = write_project(ctx.plain / name, name, {key: frameworks, **props}, [], {"Program.cs": MAIN_CS})
        r = ctx.run(f"runtime-pkg-{name}-restore", ["dotnet", "restore", str(proj), "-nologo"], proj.parent)
        if r.rc:
            problems.append(f"{name}: restore failed (log {r.log})")
            return proj
        got = downloads(proj)
        for tf, want in want_downloads.items():
            if got.get(tf) != sorted(want):
                problems.append(f"{name} {tf}: PackageDownloads {got.get(tf)}, expected {sorted(want)}")
        for tf, expected in want_props.items():
            # QClrRuntime too: with one -getProperty MSBuild prints the bare value, not JSON
            r = ctx.msbuild(f"runtime-pkg-{name}-{tf}", proj, f"-p:TargetFramework={tf}", "-getProperty:QClrRuntime",
                            *(f"-getProperty:{p}" for p in expected))
            if r.rc:
                problems.append(f"{name} {tf}: -getProperty failed (log {r.log})")
                continue
            values = r.json()["Properties"]
            for p, want in expected.items():
                value = values.get(p) or ""
                if (os.path.normcase(os.path.normpath(value)) if want and value else value) != want:
                    problems.append(f"{name} {tf}: {p} is {value!r}, expected {want!r}")
        return proj

    mono_dir = folder(MONO_RUNTIME_PKG, "mono", "{arch}")
    nano = {"QClrInterpreterBuild": folder(NANOCLR_RUNTIME_PKG, "nanoclr", "{arch}"),
            "QClrDebugInterpreterBuild": folder(NANOCLR_RUNTIME_PKG, "nanoclr-debug", "{arch}")}
    both = case("RtPkgBoth", f"{NANO};{NET}", {"OutputType": "Exe"},
                {NANO: [(NANOCLR_RUNTIME_PKG, exact)], NET: [(MONO_RUNTIME_PKG, exact)]},
                {NANO: nano, NET: {"QClrMonoRuntime": mono_dir}})
    case("RtPkgLib", NET, {"OutputType": "Library"}, {NET: []}, {})
    own = str(ctx.plain / "own-mono") + os.sep
    case("RtPkgOwn", NET, {"OutputType": "Exe", "QClrMonoRuntime": own}, {NET: []},
         {NET: {"QClrMonoRuntime": os.path.normcase(os.path.normpath(own))}})
    # the package folder gone (a restore into another cache): QCLR1042 asking for a restore, before qclr-run starts
    package = root / MONO_RUNTIME_PKG.lower() / ctx.version
    moved = package.with_name(ctx.version + ".moved")
    package.rename(moved)
    try:
        r = ctx.msbuild("runtime-pkg-missing", both, f"-p:TargetFramework={NET}", "-t:ComputeRunArguments")
        if r.errors != ["QCLR1042"] or "run dotnet restore" not in r.out:
            problems.append(f"missing package: errors {r.errors}, expected QCLR1042 asking for dotnet restore (log {r.log})")
    finally:
        moved.rename(package)
    return problems


def check_project_targets_file(ctx):
    """QClrTargetsFile defaults to the nearest qclr.targets.json in the project's folder or above it, unless
    QCLR_TARGETS_FILE is set (qclr-run reads that itself) or the project sets QClrTargetsFile."""
    problems = []
    env = {k: v for k, v in ctx.env.items() if k != "QCLR_TARGETS_FILE"}
    top = ctx.plain / "TgtFile"
    targets = '{ "version": 1, "targets": [] }\n'

    def value(label, proj, *extra, env=env):
        r = ctx.run(f"targets-file-{label}", ["dotnet", "msbuild", str(proj), "-nologo", "-nodeReuse:false",
                                              "-getProperty:QClrTargetsFile", "-getProperty:QClrRuntime", *extra],
                    proj.parent, env=env)
        if r.rc:
            problems.append(f"{label}: -getProperty failed (log {r.log})")
            return None
        return r.json()["Properties"].get("QClrTargetsFile") or ""

    def expect(label, got, want):
        norm = (lambda p: os.path.normcase(os.path.normpath(p)) if p else p)
        if got is not None and norm(got) != norm(want):
            problems.append(f"{label}: QClrTargetsFile is {got!r}, expected {want!r}")

    near = write_project(top / "Near", "Near", {"OutputType": "Exe", "TargetFramework": NET}, [], {"Program.cs": MAIN_CS})
    far = write_project(top / "Far" / "App", "Far", {"OutputType": "Exe", "TargetFramework": NET}, [], {"Program.cs": MAIN_CS})
    none = write_project(ctx.plain / "TgtNone", "TgtNone", {"OutputType": "Exe", "TargetFramework": NET}, [], {"Program.cs": MAIN_CS})
    (top / "qclr.targets.json").write_text(targets, encoding="utf-8")
    (near.parent / "qclr.targets.json").write_text(targets, encoding="utf-8")
    expect("none", value("none", none), "")
    expect("above", value("above", far), str(top / "qclr.targets.json"))
    expect("nearest", value("nearest", near), str(near.parent / "qclr.targets.json"))
    expect("env", value("env", far, env={**env, "QCLR_TARGETS_FILE": str(ctx.plain / "elsewhere.json")}), "")
    own = str(ctx.plain / "own.json")
    expect("property", value("property", far, f"-p:QClrTargetsFile={own}"), own)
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
        return only(expect_error(ctx, "qclr1000", proj, "QCLR1000", ["netrt1.0 (Tier 0), not 'net472'"]))

    def mismatch():
        proj = write_project(ctx.errors / "Mismatch", "Mismatch",
                             dict(OutputType="Exe", TargetFrameworks=f"{NANO};{NET}", QClrRuntime="mono"), [],
                             {"Program.cs": MAIN_CS})
        return only(expect_error(ctx, "qclr1001", proj, "QCLR1001"))

    def leak_project(name, props=None):  # the package stands in for CoreLibrary, so not the SDK's as well
        return write_project(ctx.errors / name, name,
                             dict(OutputType="Exe", TargetFrameworks=f"{NANO};{NET}", QClrImplicitCoreLibrary="false",
                                  **(props or {})),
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
        # --interpreter: outside the repository, the runtime package of the SDK's version (task 0024 step 3R)
        interpreter = str(ctx.packages / NANOCLR_RUNTIME_PKG.lower() / ctx.version / "nanoclr" / "{arch}") + os.sep
        header = ["deploy", "--runtime", "nanoclr", "--app-name", "DeployFailed", "--target", RUN_TARGET,
                  "--interpreter", interpreter, "--targets-file", targets, "--deploy-dir", "/tmp/qclr-sdktest"]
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


def check_gc_trace(ctx, multi):
    """(task 0027) QClrGcTrace: on debug-rsp's net10.0 App, true puts "--gc-trace" then <output folder>/DebugApp.gc.json
    in the run rsp, a relative path is taken from the project folder, and false or no property gives no line, none of
    them with a warning; the two-framework App's netnano1.0 leg gets warning QCLR1056 and no line; and with
    QClrRunLocal=true (-t:ComputeRunArguments, nothing runs) a Mono App gets QCLR1056 too, but not with QClrGcTrace=false.
    Each dotnet run case deletes the rsp first, so none can pass on an earlier one's."""
    mono = ctx.plain / UNICODE_FOLDER / "DebugApp" / "DebugApp.csproj"
    problems = []

    def gc_trace_values(rsp):
        lines = rsp.read_text(encoding="utf-8").split("\n") if rsp.is_file() else []
        return [b for a, b in zip(lines, lines[1:]) if a == "--gc-trace"]

    rsp = mono.parent / "obj" / "Debug" / NET / "qclr-run.rsp"
    for label, extra, want in (("gc-trace-true", ["-p:QClrGcTrace=true"], mono.parent / "bin" / "Debug" / NET / "DebugApp.gc.json"),
                               ("gc-trace-path", ["-p:QClrGcTrace=traces/run.json"], mono.parent / "traces" / "run.json"),
                               ("gc-trace-false", ["-p:QClrGcTrace=false"], None),
                               ("gc-trace-unset", [], None)):
        rsp.unlink(missing_ok=True)  # each case must write its own
        r = dotnet_run(ctx, label, mono, *extra)
        if not rsp.is_file() or re.search(r"error\s+(QCLR|CS|MSB)", r.out):
            problems.append(f"{label}: dotnet run didn't get as far as the rsp (exit {r.rc}, errors {r.errors}, log {r.log})")
            continue
        got = gc_trace_values(rsp)
        if [norm(v) for v in got] != ([norm(want)] if want else []):
            problems.append(f"{label}: --gc-trace values {got}, expected {[str(want)] if want else []} (rsp {rsp})")
        if "QCLR1056" in r.warning_codes:
            problems.append(f"{label}: unexpected QCLR1056 on a Mono run (log {r.log})")

    nano_rsp = multi.parent / "obj" / "Debug" / NANO / "qclr-run.rsp"
    nano_rsp.unlink(missing_ok=True)
    r = dotnet_run(ctx, "gc-trace-nano", multi, "-f", NANO, "-p:QClrGcTrace=true")
    if not nano_rsp.is_file() or re.search(r"error\s+(QCLR|CS|MSB)", r.out):
        problems.append(f"gc-trace-nano: dotnet run didn't get as far as the rsp (exit {r.rc}, errors {r.errors}, log {r.log})")
    else:
        if "QCLR1056" not in r.warning_codes:
            problems.append(f"gc-trace-nano: no QCLR1056 for QClrGcTrace on a netnano1.0 run, warnings {r.warning_codes} (log {r.log})")
        if gc_trace_values(nano_rsp):
            problems.append(f"gc-trace-nano: the netnano1.0 rsp has --gc-trace {gc_trace_values(nano_rsp)} (rsp {nano_rsp})")

    r = ctx.msbuild("gc-trace-run-local", mono, "-restore", "-t:ComputeRunArguments", "-p:QClrRunLocal=true",
                    "-p:QClrGcTrace=true")
    if r.rc or "QCLR1056" not in r.warning_codes:
        problems.append(f"gc-trace-run-local: exit {r.rc}, warnings {r.warning_codes}, expected QCLR1056 and success (log {r.log})")
    r = ctx.msbuild("gc-trace-run-local-false", mono, "-restore", "-t:ComputeRunArguments", "-p:QClrRunLocal=true",
                    "-p:QClrGcTrace=false")
    if r.rc or "QCLR1056" in r.warning_codes:
        problems.append(f"gc-trace-run-local-false: exit {r.rc}, warnings {r.warning_codes}, expected success and no QCLR1056 (log {r.log})")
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
                               [(host_path(no_arch), ""), (host_path(arm), "arm")])


def host_path(spec):
    """An item spec as MSBuild reports it on this host (it turns backslashes into slashes off Windows)."""
    return spec.replace("\\", os.sep)


def check_native_arch_case(ctx, natives):
    """Arch="X86_64" is refused before the build too (the check is a case-sensitive regex, as qclr-run's, not a
    condition's case-insensitive !=), alone and beside a good x86_64 item in either order: batching on %(Arch) alone
    would group the two spellings and judge both by the first; only the bad item is named."""
    item = "..\\natives\\x86_64\\libqclrb.so.1"
    other = "..\\natives\\x86_64\\libqclra-plain.so.1"
    good, bad = native_item(other, "x86_64"), native_item(item, "X86_64")
    item_seen, other_seen = host_path(item), host_path(other)
    return (native_bad_problems(ctx, "NativeCase", [bad], [(item_seen, "X86_64")]) +
            native_bad_problems(ctx, "NativeCaseAfter", [good, bad], [(item_seen, "X86_64")], [(other_seen, "x86_64")]) +
            native_bad_problems(ctx, "NativeCaseBefore", [bad, good], [(item_seen, "X86_64")], [(other_seen, "x86_64")]))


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


# --- Tier 0 (task 0017) ------------------------------------------------------------------------------------------

def default_ilc():
    """ilc.exe of the vetted ILCompiler host package in this user's NuGet cache (not --work's: the fixtures restore
    into their own packages folder, which never holds it)."""
    root = Path(os.environ["NUGET_PACKAGES"]) if os.environ.get("NUGET_PACKAGES") else Path.home() / ".nuget" / "packages"
    return root / ILC_PACKAGE / ILC_VERSION / "tools" / f"ilc{EXE}"


def tier0_skip_reason(a):
    if not a.ilc.is_file():
        return f"no ILCompiler at {a.ilc} (dotnet restore tests/tier0/Ilc.csproj)"
    if not (a.sdp / "host" / SDP_HOST / "x86_64" / "usr" / "bin" / f"qcc{EXE}").is_file():
        return f"no QNX SDP at {a.sdp} (--sdp)"
    return None


def tier0_props(ctx, sdp=True):
    """The -p: options every Tier 0 build passes: the ILCompiler and (unless sdp is False) the SDP."""
    return [f"-p:QClrIlc={ctx.a.ilc}"] + ([f"-p:QClrQnxSdp={ctx.a.sdp}"] if sdp else [])


def tier0_project(ctx, name, source, props=None, framework=RT, items=(), text=None):
    """A Tier 0 (netrt1.0) project in --work compiling tests/tier0/<source>/Program.cs (or text)."""
    text = text if text is not None else (TIER0_TESTS / source / "Program.cs").read_text(encoding="utf-8-sig")
    return write_project(ctx.plain / "Tier0" / name, name,
                         {**dict(OutputType="Exe", TargetFramework=framework), **(props or {})},
                         [(None, list(items))] if items else [], {"Program.cs": text})


def tier0_exe(proj, arch, config="Debug"):
    return proj.parent / "bin" / config / RT / "qnx" / arch / proj.stem


def tier0_run(ctx, label, proj, *extra):
    """dotnet_run with --no-build, after a build of its own: the reference check (QCLR1065) runs QClrRunTool in every
    build, and dotnet_run's QClrRunTool is a file dotnet exec rejects. Any old qclr-run.rsp is deleted first, so the
    one read afterwards is this run's."""
    (proj.parent / "obj" / "Debug" / RT / "qclr-run.rsp").unlink(missing_ok=True)
    return dotnet_run(ctx, label, proj, "--no-build", *extra)


def tier0_compiled(proj):
    """The IL assemblies the project's compile left in obj/ or bin/ (<name>.dll; .exe too, in case TargetExt regresses)."""
    return sorted(str(p) for pattern in (f"obj/**/{proj.stem}.exe", f"obj/**/{proj.stem}.dll",
                                         f"bin/**/{proj.stem}.exe", f"bin/**/{proj.stem}.dll")
                  for p in proj.parent.glob(pattern))


def rsp_lines(path):
    """A response file's non-empty lines (CR stripped), or None if it doesn't exist."""
    return [l for l in path.read_text(encoding="utf-8").replace("\r", "").split("\n") if l] if path.is_file() else None


def elf_machine(path):
    """e_machine of a 64-bit little-endian ELF file, or None if it isn't one."""
    head = path.read_bytes()[:20] if path.is_file() else b""
    if len(head) < 20 or head[:4] != b"\x7fELF" or head[4] != 2 or head[5] != 1:
        return None
    return struct.unpack_from("<H", head, 18)[0]


def elf_sections(path):
    """{name: contents} of a 64-bit little-endian ELF file's sections (SHF_COMPRESSED ones inflated, SHT_NOBITS
    empty), or None if it isn't one. The Tier 0 checks parse the section headers here rather than run readelf."""
    data = path.read_bytes() if path.is_file() else b""
    if len(data) < 64 or data[:4] != b"\x7fELF" or data[4] != 2 or data[5] != 1:
        return None
    shoff = struct.unpack_from("<Q", data, 0x28)[0]
    shentsize, shnum, shstrndx = struct.unpack_from("<HHH", data, 0x3A)
    # sh_name, sh_type, sh_flags, sh_addr, sh_offset, sh_size
    headers = [struct.unpack_from("<IIQQQQ", data, shoff + i * shentsize) for i in range(shnum)]
    strtab = headers[shstrndx]
    names = data[strtab[4]:strtab[4] + strtab[5]]

    def contents(h):
        raw = b"" if h[1] == 8 else data[h[4]:h[4] + h[5]]  # SHT_NOBITS
        # SHF_COMPRESSED: an Elf64_Chdr (ch_type 1 = zlib) then the stream
        return zlib.decompress(raw[24:]) if h[2] & 0x800 and struct.unpack_from("<I", raw)[0] == 1 else raw
    return {names[h[0]:names.index(b"\0", h[0])].decode("ascii", "replace"): contents(h) for h in headers}


def debug_sections(path):
    """The sorted .debug_* section names of an ELF file, or None if it isn't one."""
    sections = elf_sections(path)
    return None if sections is None else sorted(n for n in sections if n.startswith(".debug_"))


def tier0_flags(proj, config="Debug"):
    """obj/<config>/netrt1.0/qnx/flags.txt's lines (the native compile flags QClr.Native.targets records), or None."""
    return rsp_lines(proj.parent / "obj" / config / RT / "qnx" / "flags.txt")


def check_tier0_pack(ctx, nupkg_path):
    """The package carries QClr.Native.targets, QClr.Rt.dll and QClr.Rt's native layer (byte-identical to
    src/QClr.Rt/native) under Sdk/tools/QClr.Rt, and netrt1.0's reference layout (Sdk/ref/netrt/..., byte-identical
    to src/QClr.Sdk's)."""
    problems = []
    with zipfile.ZipFile(nupkg_path) as z:
        names = {n for n in z.namelist() if not n.endswith("/")}
        sources = sorted(p for p in TIER0_NATIVE.iterdir() if p.suffix in (".c", ".S", ".h"))
        need = ["Sdk/QClr.Native.targets", TIER0_IN_PACKAGE + "QClr.Rt.dll", TIER0_ANALYZER_IN_PACKAGE]
        problems += [f"{n} missing from the package" for n in need if n not in names]
        # the analyzer is one DLL (the compiler supplies Roslyn), and it's ours: its messages name the rules
        analyzer_folder = TIER0_ANALYZER_IN_PACKAGE.rsplit("/", 1)[0] + "/"
        if extra := sorted(n for n in names if n.startswith(analyzer_folder) and n != TIER0_ANALYZER_IN_PACKAGE):
            problems.append(f"{analyzer_folder} holds more than QClr.Analyzers.dll: {extra}")
        if TIER0_ANALYZER_IN_PACKAGE in names and "QCLR2009".encode("utf-16-le") not in z.read(TIER0_ANALYZER_IN_PACKAGE):
            problems.append(f"{TIER0_ANALYZER_IN_PACKAGE} doesn't define QCLR2009")
        ref_source = SDK_DIR / TIER0_REF
        if TIER0_REF not in names:
            problems.append(f"{TIER0_REF} missing from the package")
        elif z.read(TIER0_REF) != ref_source.read_bytes():
            problems.append(f"{TIER0_REF} differs from {ref_source}")
        if extra := sorted(n for n in names if n.startswith("Sdk/ref/netrt/") and n != TIER0_REF):
            problems.append(f"netrt1.0's reference layout holds more than {TIER0_REF}: {extra}")
        for src in sources:
            name = TIER0_IN_PACKAGE + "native/" + src.name
            if name not in names:
                problems.append(f"{name} missing from the package")
            elif z.read(name) != src.read_bytes():
                problems.append(f"{name} differs from {src}")
        packed = sorted(n for n in names if n.startswith(TIER0_IN_PACKAGE + "native/"))
        if len(packed) != len(sources) or "qclr_rt.c" not in {s.name for s in sources}:
            problems.append(f"the package's native layer is {packed}, expected {[s.name for s in sources]}")
    return problems


def check_tier0_build(ctx):
    """A native build of tests/tier0/Loop: no warnings; bin/Debug/netrt1.0/qnx/<arch>/T0Loop for x86_64 and aarch64,
    each an ELF executable for its machine, and the IL assembly bin/Debug/netrt1.0/T0Loop.dll with no .exe in bin/
    (netrt1.0 sets TargetExt .dll, so nothing there reads as a Windows program); QClr.Rt comes from the
    restored package (QClrRtDir under it, no ProjectReference)."""
    proj = tier0_project(ctx, "T0Loop", "Loop")
    ctx.tier0_loop = proj
    problems = []
    if not ctx.build("tier0-build", proj, *tier0_props(ctx)).built(problems, "the Tier 0 build"):
        return problems
    for arch, machine in TIER0_ARCHS.items():
        exe = tier0_exe(proj, arch)
        if (got := elf_machine(exe)) != machine:
            problems.append(f"{exe}: e_machine {got}, expected an ELF64 executable for {arch} ({machine})")
    if not (il := proj.parent / "bin" / "Debug" / RT / f"{proj.stem}.dll").is_file():
        problems.append(f"no IL assembly at {il}")
    if exes := sorted(str(p) for p in (proj.parent / "bin").rglob("*.exe")):
        problems.append(f"a netrt1.0 build left .exe files in bin/: {exes}")
    r = ctx.msbuild("tier0-rt-dir", proj, "-getProperty:QClrRtDir", "-getItem:ProjectReference",
                    "-getItem:UpToDateCheckInput", "-getItem:UpToDateCheckBuilt", *tier0_props(ctx))
    if r.rc:
        return problems + [f"evaluating QClrRtDir failed (exit {r.rc}, log {r.log})"]
    doc = r.json()
    rt_dir = doc["Properties"]["QClrRtDir"]
    packaged = ctx.packages / "qclr.sdk" / ctx.version.lower() / "Sdk" / "tools" / "QClr.Rt"
    if norm(rt_dir) != norm(packaged):
        problems.append(f"QClrRtDir is {rt_dir}, not the restored package's {packaged}")
    if refs := doc.get("Items", {}).get("ProjectReference"):
        problems.append(f"the project references {[i['Identity'] for i in refs]}, not QClr.Rt.dll by HintPath")
    # VS's fast up-to-date check: the native sources and ilc are inputs, the executables outputs
    inputs = {norm(i["Identity"]) for i in doc.get("Items", {}).get("UpToDateCheckInput", [])}
    want_in = {norm(packaged / "native" / s) for s in ("qclr_rt.c", *TIER0_STUBS.values())} | {norm(ctx.a.ilc)}
    if missing := sorted(want_in - inputs):
        problems.append(f"UpToDateCheckInput lacks {missing}")
    built = {norm(i["Identity"]) for i in doc.get("Items", {}).get("UpToDateCheckBuilt", [])}
    if missing := sorted({norm(tier0_exe(proj, a)) for a in TIER0_ARCHS} - built):
        problems.append(f"UpToDateCheckBuilt lacks {missing}")
    return problems


def check_tier0_spaced_path(ctx):
    """A Tier 0 project in a folder whose path has a space and an é (TIER0_SPACED) builds both executables: qcc takes
    no path with a space, so the targets copy the sources into obj/ and link there with relative names."""
    text = (TIER0_TESTS / "Loop" / "Program.cs").read_text(encoding="utf-8-sig")
    proj = write_project(ctx.plain / TIER0_SPACED / "T0Spaced", "T0Spaced",
                         dict(OutputType="Exe", TargetFramework=RT), [], {"Program.cs": text})
    problems = []
    if not ctx.build("tier0-spaced", proj, *tier0_props(ctx)).built(problems, f"the build under '{TIER0_SPACED}'"):
        return problems
    for arch, machine in TIER0_ARCHS.items():
        if elf_machine(exe := tier0_exe(proj, arch)) != machine:
            problems.append(f"no {arch} executable at {exe}")
    return problems


def check_tier0_arch(ctx):
    """QClrArch=aarch64 builds only qnx/aarch64/T0Arm (no qnx/x86_64 folder), and dotnet run's rsp then has
    --arch aarch64 and one --executable line, for aarch64."""
    proj = tier0_project(ctx, "T0Arm", "Loop")
    problems = []
    if not ctx.build("tier0-arch", proj, "-p:QClrArch=aarch64", *tier0_props(ctx)).built(problems, "QClrArch=aarch64"):
        return problems
    if elf_machine(tier0_exe(proj, "aarch64")) != TIER0_ARCHS["aarch64"]:
        problems.append(f"no aarch64 executable at {tier0_exe(proj, 'aarch64')}")
    if (other := tier0_exe(proj, "x86_64").parent).exists():
        problems.append(f"QClrArch=aarch64 made {other}")
    r = tier0_run(ctx, "tier0-arch-run", proj, "-p:QClrArch=aarch64", *tier0_props(ctx))
    rsp = proj.parent / "obj" / "Debug" / RT / "qclr-run.rsp"
    lines = rsp.read_text(encoding="utf-8").split("\n") if rsp.is_file() else []
    if not lines or re.search(r"error\s+(QCLR|CS|MSB)", r.out):
        return problems + [f"dotnet run didn't get as far as the rsp (exit {r.rc}, errors {r.errors}, log {r.log})"]
    pairs = list(zip(lines, lines[1:]))
    executables = [b for a, b in pairs if a == "--executable"]
    if ("--arch", "aarch64") not in pairs:
        problems.append(f"no --arch aarch64 in {rsp}")
    if executables != [f"aarch64|{tier0_exe(proj, 'aarch64')}"]:
        problems.append(f"--executable values {executables}, expected only aarch64's ({rsp})")
    return problems


def check_tier0_rsp(ctx):
    """dotnet run --no-build of the Loop build, rebuilt with a CopyToOutputDirectory item (QClrRunTool a file dotnet
    exec rejects): the rsp says --runtime native, has an
    --executable ARCH|<full path> line for each architecture's executable, a CopyToOutputDirectory item as
    <path>|data/settings.txt, and no --interpreter or --mono-runtime though both folders are set."""
    proj = getattr(ctx, "tier0_loop", None)
    if not proj or not tier0_exe(proj, "x86_64").is_file():
        return ["no build from the tier0-build check to run"]
    data = proj.parent / "settings.txt"
    data.write_text("tier0 data\n", encoding="utf-8")
    text = proj.read_text(encoding="utf-8")
    proj.write_text(text.replace("</Project>", '  <ItemGroup>\n    <None Include="settings.txt" Link="data\\settings.txt" '
                                 'CopyToOutputDirectory="PreserveNewest" />\n  </ItemGroup>\n</Project>'), encoding="utf-8")
    problems = []
    # the edited project builds first (so tier0-incremental starts from an up-to-date build), then runs without one
    if not ctx.build("tier0-rsp-build", proj, *tier0_props(ctx)).built(problems, "the build with settings.txt"):
        return problems
    targets = str(ctx.work / "missing" / "targets.json")
    mono = str(ctx.work / "mono-runtime-{arch}")
    r = tier0_run(ctx, "tier0-rsp", proj, f"-p:QClrMonoRuntime={mono}", *tier0_props(ctx), "--", "2000")
    rsp = proj.parent / "obj" / "Debug" / RT / "qclr-run.rsp"
    if not rsp.is_file() or re.search(r"error\s+(QCLR|CS|MSB)", r.out):
        return [f"dotnet run didn't get as far as the rsp (exit {r.rc}, errors {r.errors}, log {r.log})"]
    raw = rsp.read_bytes()
    lines = raw.decode("utf-8").split("\n")[:-1]
    header = ["run", "--runtime", "native", "--app-name", "T0Loop", "--target", RUN_TARGET, "--targets-file", targets]
    problems = []
    if lines[:len(header)] != header:
        problems.append(f"the rsp starts {lines[:len(header)]}, expected {header} ({rsp})")
    rest = lines[len(header):]
    executables, files, i = [], [], 0
    while i < len(rest):
        if rest[i] == "--executable" and i + 1 < len(rest):
            executables.append(rest[i + 1])
            i += 2
        else:
            files.append(rest[i])
            i += 1
    want = sorted(f"{arch}|{tier0_exe(proj, arch)}" for arch in TIER0_ARCHS)
    if sorted(executables) != want:
        problems.append(f"--executable values {executables}, expected {want}")
    # as for Mono, a CopyToOutputDirectory item is deployed from its source, at its TargetPath
    got_files = sorted((norm(p), rel.replace("\\", "/")) for p, _, rel in (f.partition("|") for f in files))
    if got_files != [(norm(data), "data/settings.txt")]:
        problems.append(f"file lines {files}, expected only data/settings.txt's ({rsp})")
    if found := [o for o in ("--interpreter", "--mono-runtime", "--native-file", "--debug") if o in lines]:
        problems.append(f"{found} in a native rsp ({rsp})")
    return problems


def tier0_error(ctx, label, proj, code, texts, *extra, env=None):
    """A Tier 0 build that must fail with exactly code, its message holding each of texts."""
    r = ctx.run(f"tier0-{label}", ["dotnet", "build", str(proj), "-nologo", "-tl:off", "-nodeReuse:false", "-v:m", *extra],
                proj.parent, env=env)
    if not r.rc:
        return [f"the build succeeded (log {r.log})"]
    if r.errors != [code]:
        return [f"error codes {r.errors}, expected [{code}] (log {r.log})"]
    return [f"{code} without {t!r} in its message (log {r.log})" for t in texts if t not in r.out]


QCLR1001_NATIVE = "QClrRuntime is native, but {tf} builds for {runtime}. A Tier 0 program targets netrt1.0"


def check_tier0_qclr1001(ctx):
    """QClrRuntime native on netnano1.0: QCLR1001, pointing at netrt1.0."""
    proj = tier0_project(ctx, "T0Nano", "Loop", dict(QClrRuntime="native"), framework=NANO)
    return tier0_error(ctx, "qclr1001", proj, "QCLR1001", [QCLR1001_NATIVE.format(tf=NANO, runtime="nanoclr")],
                       *tier0_props(ctx))


def check_tier0_qclr1001_net(ctx):
    """The old Tier 0 form, net10.0 with QClrRuntime native: QCLR1001, pointing at netrt1.0; nothing compiled."""
    proj = tier0_project(ctx, "T0OldForm", "Loop", dict(QClrRuntime="native"), framework=NET)
    problems = tier0_error(ctx, "qclr1001-net", proj, "QCLR1001", [QCLR1001_NATIVE.format(tf=NET, runtime="mono")],
                           *tier0_props(ctx))
    if compiled := tier0_compiled(proj):
        problems.append(f"compiled before QCLR1001: {compiled}")
    return problems


def check_tier0_qclr1060(ctx):
    """QClrArch=arm on a program, a program whose QClrIlc doesn't exist, and a QClrRtDir without QClr.Rt.dll: QCLR1060
    from the check before the build, nothing compiled."""
    arm = tier0_project(ctx, "T0BadArch", "Loop")
    problems = tier0_error(ctx, "qclr1060-arch", arm, "QCLR1060", ["QClrArch is 'arm'"], "-p:QClrArch=arm",
                           *tier0_props(ctx))
    noilc = tier0_project(ctx, "T0NoIlc", "Loop")
    problems += tier0_error(ctx, "qclr1060-no-ilc", noilc, "QCLR1060", ["ILCompiler not found"],
                            f"-p:QClrQnxSdp={ctx.a.sdp}", f"-p:QClrIlc={ctx.work / 'missing' / 'ilc.exe'}")
    # package mode with no QClr.Rt.dll: a QClrRtDir holding the native layer only
    no_dll = ctx.work / "rt-no-dll"
    (no_dll / "native").mkdir(parents=True, exist_ok=True)
    for src in TIER0_NATIVE.iterdir():
        shutil.copyfile(src, no_dll / "native" / src.name)
    nodll = tier0_project(ctx, "T0NoRtDll", "Loop")
    problems += tier0_error(ctx, "qclr1060-no-rt-dll", nodll, "QCLR1060", ["QClr.Rt.dll"], f"-p:QClrRtDir={no_dll}",
                            *tier0_props(ctx))
    for proj in (arm, noilc, nodll):
        if compiled := tier0_compiled(proj):
            problems.append(f"compiled before QCLR1060: {compiled}")
    return problems


def check_tier0_qclr1061(ctx):
    """No QClrQnxSdp, and QNX_HOST and QNX_TARGET cleared for the child: QCLR1061."""
    proj = tier0_project(ctx, "T0NoSdp", "Loop")
    env = {k: v for k, v in ctx.env.items() if k.upper() not in ("QNX_HOST", "QNX_TARGET")}
    return tier0_error(ctx, "qclr1061", proj, "QCLR1061", ["No QNX SDP"], *tier0_props(ctx, sdp=False), env=env)


def check_tier0_qclr1063(ctx):
    """tests/tier0/Alloc (an escaping new): QCLR1063 naming RhpNew and the map to look the method up in. The Tier 0
    analyzer is off: it would stop the build first with QCLR2001 (task 0020)."""
    proj = tier0_project(ctx, "T0Alloc", "Alloc")
    problems = tier0_error(ctx, "qclr1063", proj, "QCLR1063", ["allocates on the heap", "RhpNew", "T0Alloc.map.xml"],
                           "-p:QClrTier0Analyzer=false", *tier0_props(ctx))
    if any(tier0_exe(proj, arch).exists() for arch in TIER0_ARCHS):
        problems.append("an executable was left behind by the failed link")
    return problems


TIER0_ANALYZER_IN_PACKAGE = "Sdk/tools/QClr.Analyzers/QClr.Analyzers.dll"
# Tier 0 analyzer violations (task 0020) at known places: boxing, a run-time array, a throw
T0_VIOLATIONS_CS = """using QClr.Rt;
static class Program
{
    private static object stored;
    static int Main()
    {
        stored = Runtime.ArgumentCount;
        int[] a = new int[Runtime.ArgumentCount];
        if (a.Length > 9) throw new System.Exception();
        return stored == null ? 1 : 0;
    }
}
"""
T0_VIOLATIONS = ["Program.cs(7,18): error QCLR2003", "Program.cs(8,19): error QCLR2002", "Program.cs(9,27): error QCLR2005"]


def analyzer_problems(what, r, proj):
    """A build of T0_VIOLATIONS_CS must stop at the analyzer: exactly its three errors at their lines, and nothing
    compiled, so ILCompiler never ran."""
    problems = []
    if not r.rc:
        problems.append(f"{what} succeeded (log {r.log})")
    if r.errors != ["QCLR2002", "QCLR2003", "QCLR2005"]:
        problems.append(f"{what}: error codes {r.errors}, expected QCLR2002, QCLR2003 and QCLR2005 (log {r.log})")
    problems += [f"{what} has no '{e}' (log {r.log})" for e in T0_VIOLATIONS if e not in r.out]
    if compiled := tier0_compiled(proj):
        problems.append(f"{what} compiled {compiled}: the analyzer's errors didn't stop it before ILCompiler")
    return problems


def check_tier0_analyzer(ctx):
    """Task 0020's analyzer, from the package's Sdk/tools/QClr.Analyzers: a program with boxing, a run-time array and a
    throw fails with exactly QCLR2003, QCLR2002 and QCLR2005 at their file(line,col), before anything is compiled;
    VS 2022's MSBuild.exe, if installed, gives the same."""
    proj = tier0_project(ctx, "T0Violations", None, text=T0_VIOLATIONS_CS)
    problems = analyzer_problems("dotnet build", ctx.build("tier0-analyzer", proj, *tier0_props(ctx)), proj)
    if VS_MSBUILD.is_file():
        vs = tier0_project(ctx, "T0ViolationsVs", None, text=T0_VIOLATIONS_CS)
        r = ctx.run("tier0-analyzer-vs", [str(VS_MSBUILD), str(vs), "-restore", "-t:Build", "-nologo", "-nodeReuse:false",
                                          "-v:m", *tier0_props(ctx)], vs.parent)
        problems += analyzer_problems("VS 2022 MSBuild", r, vs)
    else:
        print(f"tier0-analyzer: no {VS_MSBUILD}, the VS 2022 MSBuild part is left out", flush=True)
    return problems


def check_tier0_analyzer_clean(ctx):
    """With the analyzer on (the default), tests/tier0's Hello and Checks build without warnings (Loop is
    tier0-build's)."""
    problems = []
    for name in ("Hello", "Checks"):
        proj = tier0_project(ctx, f"T0Clean{name}", name)
        ctx.build(f"tier0-analyzer-clean-{name.lower()}", proj, *tier0_props(ctx)).built(problems, f"{name} with the analyzer")
    return problems


def analyzer_items(r):
    return [i.get("FullPath", i.get("Identity", "")) for i in r.json().get("Items", {}).get("Analyzer", [])]


def check_tier0_analyzer_design_time(ctx):
    """A design-time build (DesignTimeBuild=true, -t:ResolveReferences) has one Analyzer item, the restored package's
    Sdk/tools/QClr.Analyzers/QClr.Analyzers.dll; with QClrTier0Analyzer=false it has none."""
    proj = tier0_project(ctx, "T0DesignTime", "Loop")
    problems = []
    r = ctx.msbuild("tier0-analyzer-design-time", proj, "-restore", "-t:ResolveReferences", "-p:DesignTimeBuild=true",
                    "-getItem:Analyzer", *tier0_props(ctx))
    items = analyzer_items(r) if not r.rc else None
    want = ctx.packages / "qclr.sdk" / ctx.version.lower() / TIER0_ANALYZER_IN_PACKAGE
    if items is None:
        problems.append(f"the design-time build failed (exit {r.rc}, errors {r.errors}, log {r.log})")
    elif [norm(i) for i in items if i.endswith("QClr.Analyzers.dll")] != [norm(want)] or not want.is_file():
        problems.append(f"the design-time Analyzer items are {items}, expected one, {want} (log {r.log})")
    r = ctx.msbuild("tier0-analyzer-design-time-off", proj, "-t:ResolveReferences", "-p:DesignTimeBuild=true",
                    "-p:QClrTier0Analyzer=false", "-getItem:Analyzer", *tier0_props(ctx))
    if r.rc or any(i.endswith("QClr.Analyzers.dll") for i in analyzer_items(r)):
        problems.append(f"with QClrTier0Analyzer=false: exit {r.rc} or the analyzer is still an item (log {r.log})")
    return problems


def check_tier0_qclr1071(ctx):
    """QClrAnalyzerPath naming a file that doesn't exist: the build still succeeds, with the one warning QCLR1071."""
    proj = tier0_project(ctx, "T0NoAnalyzer", "Loop")
    r = ctx.build("tier0-qclr1071", proj, f"-p:QClrAnalyzerPath={ctx.work / 'missing' / 'QClr.Analyzers.dll'}",
                  *tier0_props(ctx))
    problems = []
    if r.built(problems, "the build without the analyzer", warnings=False) and r.warning_codes != ["QCLR1071"]:
        problems.append(f"warning codes {r.warning_codes}, expected [QCLR1071] (log {r.log})")
    elif "The Tier 0 analyzer isn't at" not in r.out:
        problems.append(f"QCLR1071's message is missing (log {r.log})")
    return problems


# The same violations, each suppressed a different way (task 0022): none of them may silence the rule
T0_SUPPRESSED_CS = """using QClr.Rt;
static class Program
{
    private static object stored;
    static int Main()
    {
#pragma warning disable QCLR2003
        stored = Runtime.ArgumentCount;
#pragma warning restore QCLR2003
        int[] a = new int[Runtime.ArgumentCount];
        if (a.Length > 9) throw new System.Exception();
        return stored == null ? 1 : 0;
    }
}
"""
T0_SUPPRESSED_EDITORCONFIG = "root = true\n\n[*.cs]\ndotnet_diagnostic.QCLR2005.severity = none\n"
# [SuppressMessage], which Roslyn honours even for NotConfigurable rules: QClr.Rt has no such attribute, so it's declared
T0_SUPPRESS_MESSAGE_CS = """using System.Diagnostics.CodeAnalysis;

namespace System.Diagnostics.CodeAnalysis
{
    [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
    sealed class SuppressMessageAttribute : Attribute
    {
        public SuppressMessageAttribute(string category, string checkId) { }
    }
}

static class Program
{
    static int Main() => Boxed();

    [SuppressMessage("QClr.Tier0", "QCLR2003")]
    static int Boxed() { object b = QClr.Rt.Runtime.ArgumentCount; return b == null ? 1 : 0; }
}
"""


def check_tier0_suppression(ctx):
    """The Tier 0 rules can't be suppressed (task 0022): #pragma (QCLR2003), NoWarn (QCLR2002) and .editorconfig
    severity none (QCLR2005) leave the three errors at their lines; a [SuppressMessage] of QCLR2003 is QCLR1078 at the
    suppressed line, from the compiler's SARIF log, in both SARIF 1.0 (the default) and 2.1."""
    problems = []
    proj = write_project(ctx.plain / "Tier0" / "T0Suppressed", "T0Suppressed",
                         dict(OutputType="Exe", TargetFramework=RT, NoWarn="$(NoWarn);QCLR2002"), [],
                         {"Program.cs": T0_SUPPRESSED_CS, ".editorconfig": T0_SUPPRESSED_EDITORCONFIG})
    r = ctx.build("tier0-suppression", proj, *tier0_props(ctx))
    if not r.rc or r.errors != ["QCLR2002", "QCLR2003", "QCLR2005"]:
        problems.append(f"suppressed rules: exit {r.rc}, errors {r.errors}, expected QCLR2002, QCLR2003 and QCLR2005 "
                        f"(log {r.log})")
    problems += [f"suppressed rules: no '{e}' (log {r.log})" for e in
                 ("Program.cs(8,18): error QCLR2003", "Program.cs(10,19): error QCLR2002", "Program.cs(11,27): error QCLR2005")
                 if e not in r.out]
    proj = tier0_project(ctx, "T0SuppressMessage", None, text=T0_SUPPRESS_MESSAGE_CS)
    want = ["Program.cs(17,37): error QCLR1078", "QCLR2003 is suppressed here"]
    problems += tier0_error(ctx, "suppress-message", proj, "QCLR1078", want, *tier0_props(ctx))
    sarif = proj.parent / "v21.sarif"
    problems += tier0_error(ctx, "suppress-message-sarif21", proj, "QCLR1078", want, "--no-incremental",
                            f"-p:ErrorLog={sarif}%2Cversion=2.1", *tier0_props(ctx))
    if not sarif.is_file():
        problems.append(f"no SARIF 2.1 log at {sarif}")
    return problems


def check_tier0_qclr1077(ctx):
    """Analyzers switched off (RunAnalyzers=false): the build succeeds with the one warning QCLR1077."""
    proj = tier0_project(ctx, "T0AnalyzersOff", "Loop")
    r = ctx.build("tier0-qclr1077", proj, "-p:RunAnalyzers=false", *tier0_props(ctx))
    problems = []
    if r.built(problems, "the build with analyzers off", warnings=False) and r.warning_codes != ["QCLR1077"]:
        problems.append(f"warning codes {r.warning_codes}, expected [QCLR1077] (log {r.log})")
    elif "The Tier 0 analyzer is off" not in r.out:
        problems.append(f"QCLR1077's message is missing (log {r.log})")
    return problems


def check_tier0_qclr1041(ctx):
    proj = tier0_project(ctx, "T0RunLocal", "Loop")
    return tier0_error(ctx, "qclr1041", proj, "QCLR1041", ["QClrRunLocal: native programs run only on a QNX target"],
                       "-t:ComputeRunArguments", "-p:QClrRunLocal=true",
                       f"-p:QClrTargetsFile={ctx.work / 'missing' / 'targets.json'}", *tier0_props(ctx))


def check_tier0_nu1202(ctx):
    """A netrt1.0 program with a PackageReference to an ordinary .NET package (QClr.Test.UnixAsset, lib/net10.0, from the
    local feed): restore refuses it with NU1202 alone; nothing compiled, no executable."""
    proj = tier0_project(ctx, "T0Package", "Loop", items=[("PackageReference", {"Include": UNIX_PKG, "Version": PKG_VERSION})])
    problems = tier0_error(ctx, "nu1202", proj, "NU1202", [f"{UNIX_PKG} {PKG_VERSION} {TIER0_NU12}"], *tier0_props(ctx))
    if compiled := tier0_compiled(proj):
        problems.append(f"compiled despite NU1202: {compiled}")
    return problems + [f"an executable despite NU1202: {e}" for a in TIER0_ARCHS if (e := tier0_exe(proj, a)).exists()]


def check_tier0_nu1201(ctx):
    """A netrt1.0 program with a ProjectReference to a net10.0 class library: restore refuses it with NU1201 alone;
    nothing compiled."""
    net = write_project(ctx.plain / "Tier0" / "T0NetLib", "T0NetLib", dict(TargetFramework=NET, ImplicitUsings="disable"),
                        files={"Greeter.cs": LIB_CS}, sdk="Microsoft.NET.Sdk")
    proj = tier0_project(ctx, "T0NetRef", "Loop", items=[("ProjectReference", {"Include": str(net)})])
    problems = tier0_error(ctx, "nu1201", proj, "NU1201", [f"Project T0NetLib {TIER0_NU12}"], *tier0_props(ctx))
    if compiled := tier0_compiled(proj):
        problems.append(f"compiled despite NU1201: {compiled}")
    return problems


def check_tier0_qclr1065(ctx):
    """A netrt1.0 program with a raw <Reference HintPath=...> to an ordinary .NET DLL (UnixAsset.dll, built for net10.0;
    NuGet never sees it): one QCLR1065 naming it and System.Runtime, before the compiler runs (no IL assembly, no
    executable); obj/Debug/netrt1.0/qclr-references.rsp is check-references, then QClr.Rt.dll's and UnixAsset.dll's
    paths, unlabelled."""
    dll = ctx.work / "unixasset" / "bin" / "Release" / NET / f"{UNIX_ASSEMBLY}.dll"
    if not dll.is_file():
        return [f"no {dll} from the setup"]
    proj = tier0_project(ctx, "T0RawRef", "Loop")
    root = ET.parse(proj).getroot()  # the Reference needs a HintPath child
    ET.SubElement(ET.SubElement(ET.SubElement(root, "ItemGroup"), "Reference", Include=UNIX_ASSEMBLY), "HintPath").text = str(dll)
    ET.indent(root)
    proj.write_text(ET.tostring(root, encoding="unicode") + "\n", encoding="utf-8")
    r = ctx.build("tier0-qclr1065", proj, *tier0_props(ctx))
    if not r.rc:
        return [f"the build succeeded (log {r.log})"]
    if r.errors != ["QCLR1065"]:
        return [f"error codes {r.errors}, expected [QCLR1065] (log {r.log})"]
    problems = []
    lines = [l for l in r.out.splitlines() if "error QCLR1065:" in l]
    if not any(f"{UNIX_ASSEMBLY}.dll {TIER0_OUTSIDE} System.Runtime" in l for l in lines):
        problems.append(f"no QCLR1065 line naming {UNIX_ASSEMBLY}.dll and System.Runtime: {lines[:2]} (log {r.log})")
    if any("QClr.Rt.dll" in l.split("error QCLR1065:", 1)[1] for l in lines):
        problems.append(f"QCLR1065 names QClr.Rt.dll: {lines[:2]} (log {r.log})")
    if "(project reference)" in r.out:
        problems.append(f"a HintPath reference labelled as a project reference (log {r.log})")
    if compiled := tier0_compiled(proj):
        problems.append(f"compiled despite QCLR1065: {compiled}")
    problems += [f"an executable despite QCLR1065: {e}" for a in TIER0_ARCHS if (e := tier0_exe(proj, a)).exists()]
    if (stamp := proj.parent / "obj" / "Debug" / RT / "qclr-references.ok").exists():
        problems.append(f"a failed check left {stamp}")
    rsp = proj.parent / "obj" / "Debug" / RT / "qclr-references.rsp"
    got = rsp_lines(rsp)
    rt = ctx.packages / "qclr.sdk" / ctx.version.lower() / "Sdk" / "tools" / "QClr.Rt" / "QClr.Rt.dll"
    if got is None:
        problems.append(f"no {rsp}")
    elif got[:1] != ["check-references"] or sorted(map(norm, got[1:])) != sorted(map(norm, (rt, dll))):
        problems.append(f"{rsp} is {got}, expected check-references, {rt} and {dll}")
    return problems


def check_tier0_library(ctx):
    """A Tier 0 library (OutputType Library, netrt1.0) builds with no warnings and needs neither ILCompiler nor the SDP
    (QClrIlc names a missing file; no QClrQnxSdp, QNX_HOST or QNX_TARGET): bin/Debug/netrt1.0/T0Lib.dll and no qnx/
    folder. A program with a ProjectReference to it builds both executables; its qclr-references.rsp has the library as
    '<path>|project reference', and dotnet run's rsp an --executable line per architecture."""
    lib = write_project(ctx.plain / "Tier0" / "T0Lib", "T0Lib", dict(OutputType="Library", TargetFramework=RT), [],
                        {"T0Lib.cs": T0_LIB_CS})
    env = {k: v for k, v in ctx.env.items() if k.upper() not in ("QNX_HOST", "QNX_TARGET")}
    problems = []
    r = ctx.run("tier0-library", ["dotnet", "build", str(lib), "-nologo", "-tl:off", "-nodeReuse:false", "-v:m",
                                  f"-p:QClrIlc={ctx.work / 'missing' / 'ilc.exe'}"], lib.parent, env=env)
    if not r.built(problems, "the Tier 0 library build (no ilc, no SDP)"):
        return problems
    if not (dll := lib.parent / "bin" / "Debug" / RT / "T0Lib.dll").is_file():
        problems.append(f"no {dll}")
    if qnx := [str(p) for p in lib.parent.glob("**/qnx") if p.is_dir()]:
        problems.append(f"a library build made {qnx}")
    if (lines := rsp_lines(lib.parent / "obj" / "Debug" / RT / "qclr-references.rsp")) is None or len(lines) != 2:
        problems.append(f"the library's qclr-references.rsp is {lines}, expected check-references and QClr.Rt.dll")
    app = tier0_project(ctx, "T0UsesLib", None, items=[("ProjectReference", {"Include": str(lib)})], text=T0_USES_LIB_CS)
    if not ctx.build("tier0-library-app", app, *tier0_props(ctx)).built(problems, "the program using the library"):
        return problems
    for arch, machine in TIER0_ARCHS.items():
        if elf_machine(exe := tier0_exe(app, arch)) != machine:
            problems.append(f"no {arch} executable at {exe}")
    refs = rsp_lines(app.parent / "obj" / "Debug" / RT / "qclr-references.rsp") or []
    labelled = [l for l in refs if l.endswith("|project reference")]
    if len(labelled) != 1 or Path(labelled[0].rsplit("|", 1)[0]).name != "T0Lib.dll":
        problems.append(f"the program's qclr-references.rsp is {refs}, expected one '<T0Lib.dll>|project reference'")
    r = tier0_run(ctx, "tier0-library-run", app, *tier0_props(ctx))
    rsp = app.parent / "obj" / "Debug" / RT / "qclr-run.rsp"
    run = rsp_lines(rsp) or []
    if not run or re.search(r"error\s+(QCLR|CS|MSB|NU)", r.out):
        return problems + [f"dotnet run didn't get as far as the rsp (exit {r.rc}, errors {r.errors}, log {r.log})"]
    executables = sorted(b for a, b in zip(run, run[1:]) if a == "--executable")
    if executables != sorted(f"{arch}|{tier0_exe(app, arch)}" for arch in TIER0_ARCHS):
        problems.append(f"--executable values {executables} in {rsp}, expected one per architecture")
    if any("T0Lib" in l for l in run):
        problems.append(f"the run rsp deploys the library, which the executable links in: {rsp}")
    return problems


def check_tier0_defines(ctx):
    """NETRT, NETRT1_0 and QCLR_TIER0 are defined for netrt1.0 and no nanoFramework or .NET symbol is (a library, so no
    ilc or SDP is needed; #error fails the build otherwise). The symbols check covers their absence elsewhere."""
    lib = write_project(ctx.plain / "Tier0" / "T0Symbols", "T0Symbols", dict(OutputType="Library", TargetFramework=RT),
                        [], {"Symbols.cs": SYMBOLS_RT_CS})
    problems = []
    ctx.build("tier0-defines", lib, *tier0_props(ctx)).built(problems, "the netrt1.0 symbols fixture")
    return problems


def tier0_library(ctx, name, files, items=()):
    """A netrt1.0 Library in --work/plain/Tier0/<name>."""
    return write_project(ctx.plain / "Tier0" / name, name, dict(OutputType="Library", TargetFramework=RT),
                         [(None, list(items))] if items else [], files)


def check_tier0_transitive(ctx):
    """App -> ChainA -> ChainB, ChainA's API returning ChainB's type, the App referencing ChainA only: it builds both
    executables (ChainB reaches the App's compile through the SDK's own transitive walk), and the App's
    qclr-references.rsp lists ChainA.dll and ChainB.dll, each '|project reference'."""
    b = tier0_library(ctx, "ChainB", {"ChainB.cs": T0_CHAIN_B_CS})
    a = tier0_library(ctx, "ChainA", {"ChainA.cs": T0_CHAIN_A_CS}, [("ProjectReference", {"Include": str(b)})])
    app = tier0_project(ctx, "T0Chain", None, items=[("ProjectReference", {"Include": str(a)})], text=T0_CHAIN_APP_CS)
    problems = []
    if not ctx.build("tier0-transitive", app, *tier0_props(ctx)).built(problems, "App -> ChainA -> ChainB"):
        return problems
    for arch, machine in TIER0_ARCHS.items():
        if elf_machine(exe := tier0_exe(app, arch)) != machine:
            problems.append(f"no {arch} executable at {exe}")
    refs = rsp_lines(app.parent / "obj" / "Debug" / RT / "qclr-references.rsp") or []
    labelled = sorted(Path(l.rsplit("|", 1)[0]).name for l in refs if l.endswith("|project reference"))
    if labelled != ["ChainA.dll", "ChainB.dll"]:
        problems.append(f"the App's qclr-references.rsp is {refs}, expected ChainA.dll and ChainB.dll as project references")
    return problems


def stub_run_tool(ctx):
    """A net10.0 console app (dotnet exec runs it) that prints a line and exits 3, built once."""
    if not getattr(ctx, "stub_run", None):
        proj = write_project(ctx.work / "stub-run", "StubRun", dict(OutputType="Exe", TargetFramework=NET,
                                                                     ImplicitUsings="disable", UseAppHost="false"),
                             files={"Program.cs": STUB_RUN_CS}, sdk="Microsoft.NET.Sdk")
        r = ctx.build("stub-run-build", proj, verbosity="q")
        dll = proj.parent / "bin" / "Debug" / NET / "StubRun.dll"
        if r.rc or not dll.is_file():
            raise RuntimeError(f"the stub qclr-run didn't build (log {r.log})")
        ctx.stub_run = dll
    return ctx.stub_run


def check_tier0_guard_qclr1047(ctx):
    """The reference check's QClrRunTool failing other than with exit 1 (a stub exiting 3) is QCLR1047, naming the tool,
    the exit code and the tool's output, not QCLR1065; a QClrRunTool that doesn't exist is QCLR1047 too. Libraries, so
    neither ilc nor the SDP matters; nothing compiled and no qclr-references.ok stamp."""
    stub = stub_run_tool(ctx)
    lib = tier0_library(ctx, "T0StubTool", {"T0Lib.cs": T0_LIB_CS})
    problems = tier0_error(ctx, "guard-qclr1047-stub", lib, "QCLR1047",
                           [f"qclr-run at '{stub}' failed checking references (exit 3)", "stub qclr-run failing on"],
                           f"-p:QClrRunTool={stub}")
    missing = ctx.work / "missing" / "qclr-run.dll"
    nolib = tier0_library(ctx, "T0NoTool", {"T0Lib.cs": T0_LIB_CS})
    problems += tier0_error(ctx, "guard-qclr1047-missing", nolib, "QCLR1047", [f"qclr-run not found at '{missing}'"],
                            f"-p:QClrRunTool={missing}")
    for proj in (lib, nolib):
        if compiled := tier0_compiled(proj):
            problems.append(f"compiled despite QCLR1047: {compiled}")
        if stamp := list(proj.parent.glob("obj/**/qclr-references.ok")):
            problems.append(f"a failed check left {stamp}")
    return problems


def check_tier0_guard_incremental(ctx):
    """The reference check is incremental: a build writes obj/Debug/netrt1.0/qclr-references.ok, an unchanged rebuild
    leaves its timestamp alone (the check didn't run), and with the stamp deleted the next build writes it again. A raw
    Reference to a .NET DLL older than the stamp, added after that, is still checked: QCLR1065."""
    lib = tier0_library(ctx, "T0GuardStamp", {"T0Lib.cs": T0_LIB_CS})
    stamp = lib.parent / "obj" / "Debug" / RT / "qclr-references.ok"
    problems = []
    if not ctx.build("tier0-guard-stamp", lib, *tier0_props(ctx)).built(problems, "the first build"):
        return problems
    if not stamp.is_file():
        return [f"no {stamp} after a passing build"]
    before = stamp.stat().st_mtime_ns
    time.sleep(1.1)  # a rerun's Touch would then give a different timestamp on any file system
    if not ctx.build("tier0-guard-stamp-again", lib, *tier0_props(ctx)).built(problems, "the rebuild"):
        return problems
    if stamp.stat().st_mtime_ns != before:
        problems.append(f"an unchanged rebuild reran the reference check ({stamp} touched)")
    stamp.unlink()
    if not ctx.build("tier0-guard-stamp-deleted", lib, *tier0_props(ctx)).built(problems, "the build without the stamp"):
        return problems
    if not stamp.is_file():
        problems.append(f"the build after deleting {stamp} didn't write it again")
        return problems
    # a raw Reference added after that passing build, to a DLL older than the stamp (the setup's UnixAsset.dll): the
    # changed reference list must still be checked (QCLR1065), not skipped as up to date
    dll = ctx.work / "unixasset" / "bin" / "Release" / NET / f"{UNIX_ASSEMBLY}.dll"
    if not dll.is_file() or dll.stat().st_mtime_ns >= stamp.stat().st_mtime_ns:
        return problems + [f"{dll} is missing or not older than {stamp}"]
    root = ET.parse(lib).getroot()
    ET.SubElement(ET.SubElement(ET.SubElement(root, "ItemGroup"), "Reference", Include=UNIX_ASSEMBLY), "HintPath").text = str(dll)
    ET.indent(root)
    lib.write_text(ET.tostring(root, encoding="unicode") + "\n", encoding="utf-8")
    problems += tier0_error(ctx, "guard-stamp-old-dll", lib, "QCLR1065", [f"{UNIX_ASSEMBLY}.dll {TIER0_OUTSIDE} System.Runtime"],
                            *tier0_props(ctx))
    return problems


def check_tier0_guard_design_time(ctx):
    """A design-time build (DesignTimeBuild=true) skips the reference check: tier0-qclr1065's raw-reference project
    resolves its references without QCLR1065, while the same target without DesignTimeBuild gets QCLR1065 (the
    control)."""
    proj = ctx.plain / "Tier0" / "T0RawRef" / "T0RawRef.csproj"
    if not proj.is_file():
        return ["no project from the tier0-qclr1065 check"]
    problems = []
    r = ctx.msbuild("tier0-guard-design-time", proj, "-t:ResolveAssemblyReferences", "-p:DesignTimeBuild=true",
                    *tier0_props(ctx))
    if r.rc or "QCLR1065" in r.out:
        problems.append(f"the design-time build failed or ran the check (exit {r.rc}, errors {r.errors}, log {r.log})")
    r = ctx.msbuild("tier0-guard-not-design-time", proj, "-t:ResolveAssemblyReferences", *tier0_props(ctx))
    if not r.rc or r.errors != ["QCLR1065"]:
        problems.append(f"the control without DesignTimeBuild: exit {r.rc}, errors {r.errors}, expected QCLR1065 (log {r.log})")
    return problems


def pack_analyzers_only(ctx):
    """A package with only an analyzers/ folder (UnixAsset.dll's bytes as the analyzer file): restore accepts it for
    any framework, netrt1.0 included."""
    if not (ctx.feed / f"{ANALYZERS_PKG}.{PKG_VERSION}.nupkg").is_file():
        dll = ctx.work / "unixasset" / "bin" / "Release" / NET / f"{UNIX_ASSEMBLY}.dll"
        nupkg(ctx.feed, ANALYZERS_PKG, [], {"analyzers/dotnet/cs/QClr.Test.Analyzer.dll": dll})


def check_tier0_qclr1066(ctx):
    """A netrt1.0 library with a PackageReference that restore accepts (analyzers only): the build succeeds with exactly
    one warning code, QCLR1066, naming the package and saying package assets are unused."""
    pack_analyzers_only(ctx)
    lib = tier0_library(ctx, "T0Analyzers", {"T0Lib.cs": T0_LIB_CS},
                        [("PackageReference", {"Include": ANALYZERS_PKG, "Version": PKG_VERSION})])
    r = ctx.build("tier0-qclr1066", lib, *tier0_props(ctx))
    problems = []
    if not r.built(problems, "the build with an analyzers-only package", warnings=False):
        return problems
    if r.warning_codes != ["QCLR1066"]:
        problems.append(f"warning codes {r.warning_codes}, expected [QCLR1066] (log {r.log})")
    elif not any(ANALYZERS_PKG in w and "uses no package assets" in w for w in r.warnings):
        problems.append(f"QCLR1066 doesn't name {ANALYZERS_PKG} or say assets are unused: {r.warnings} (log {r.log})")
    plain = tier0_library(ctx, "T0NoPackages", {"T0Lib.cs": T0_LIB_CS})
    r = ctx.build("tier0-qclr1066-control", plain, *tier0_props(ctx))
    if "QCLR1066" in r.out:
        problems.append(f"QCLR1066 without any PackageReference (log {r.log})")
    return problems


QCLR1068_TEXT = "NuGet's restore failed (errors above)"  # _QClrReportRestoreLog's stop after replayed restore errors


def nu1202_lines(label, proj, r):
    """Problems unless r's output has '<proj> : error NU1202: Package <UnixAsset> ... is not compatible with netrt10
    ... supports: ...' on one line (qclr-run restore-log's join of NuGet's multi-line message)."""
    want = f"error NU1202: Package {UNIX_PKG} {PKG_VERSION} {TIER0_NU12}"
    lines = [l.strip() for l in r.out.splitlines() if "error NU1202:" in l]
    # a -v:d log prefixes the node ("1:7>"); the origin is the project file itself
    attributed = [l for l in lines if re.sub(r"^\d+(:\d+)?>", "", l).partition(" : ")[0].lower() == str(proj).lower()
                  and want in l]
    if not attributed:
        return [f"{label}: no '{proj} : {want}...' line: {lines[:2]} (log {r.log})"]
    if not all("supports:" in l for l in attributed):
        return [f"{label}: the NU1202 line lacks its 'supports:' part, so the message wasn't joined: {attributed[0]} "
                f"(log {r.log})"]
    return []


def tier0_outputs(proj):
    """Anything a Tier 0 compile or link left: IL assemblies and the qnx/ folders under bin/ and obj/."""
    return tier0_compiled(proj) + sorted(str(p) for p in proj.parent.glob("*/**/qnx") if p.is_dir())


def restore_log_problems(label, proj, restore, build, clean):
    """A restore of proj (an ordinary PackageReference) that failed with NU1202, then a build without a restore that must
    report it again from the assets file (_QClrReportRestoreLog) and stop: exit non-zero, error codes NU1202 and
    QCLR1068 alone, the NU1202 line attributed to the project with its message on one line, and no IL assembly or qnx/
    output (no csc, ilc or qcc). Then -t:Clean, which _QClrReportRestoreLog skips, succeeds with neither code."""
    if not restore.rc or "NU1202" not in restore.errors:
        return [f"{label}: the restore gave exit {restore.rc}, errors {restore.errors}, expected NU1202 (log {restore.log})"]
    assets = proj.parent / "obj" / "project.assets.json"
    if not assets.is_file() or '"logs"' not in assets.read_text(encoding="utf-8-sig"):
        return [f"{label}: the restore left no {assets} with a logs section"]
    problems = []
    if not build.rc:
        problems.append(f"{label}: the build without a restore succeeded (log {build.log})")
    if build.errors != ["NU1202", "QCLR1068"]:
        problems.append(f"{label}: error codes {build.errors}, expected [NU1202, QCLR1068] (log {build.log})")
    elif QCLR1068_TEXT not in build.out:
        problems.append(f"{label}: QCLR1068 without {QCLR1068_TEXT!r} (log {build.log})")
    problems += nu1202_lines(label, proj, build)
    if outputs := tier0_outputs(proj):
        problems.append(f"{label}: compiled or linked despite NU1202: {outputs}")
    if clean.rc or "NU1202" in clean.out or "QCLR1068" in clean.out:
        problems.append(f"{label}: -t:Clean after the failed build gave exit {clean.rc} or reported NU1202/QCLR1068 "
                        f"(log {clean.log})")
    return problems


VS_MSBUILD = Path("C:/Program Files/Microsoft Visual Studio/2022/Preview/MSBuild/Current/Bin/MSBuild.exe")


def target_tasks(out, target):
    """The tasks a -v:d log shows running in target (one list per run of it; a skipped task isn't logged at -v:d)."""
    runs, current = [], None
    for line in out.splitlines():
        if re.search(rf'Target "{re.escape(target)}" in file ', line):
            current = []
        elif current is not None and f'Done building target "{target}"' in line:
            runs.append(current)
            current = None
        elif current is not None and (m := re.match(r'\s*Task "([^"]+)"\s*$', line)):
            current.append(m.group(1))
    return runs


def check_tier0_restore_log(ctx):
    """Visual Studio restores apart from the build, and netrt1.0 skips the SDK's ResolvePackageAssets, so the build
    reports the restore's errors itself (qclr-run restore-log). A netrt1.0 program with an ordinary PackageReference:
    -t:Restore fails with NU1202, then dotnet build --no-restore reports '<project> : error NU1202' and QCLR1068 and
    stops before compiling (no IL assembly or qnx/ output); -t:Clean then succeeds without either. A design-time
    ResolveAssemblyReferencesDesignTime reports NU1202 but not QCLR1068, and its -v:d log shows _QClrReportRestoreLog
    running Exec (the control for the next part). A netrt1.0 library with no packages (no "logs" in its assets file)
    builds without starting restore-log: in its -v:d log _QClrReportRestoreLog runs no task. With VS 2022's
    MSBuild.exe (VS_MSBUILD), the same restore, build and clean behave alike; that part is left out, with a note, if
    it isn't installed."""
    item = [("PackageReference", {"Include": UNIX_PKG, "Version": PKG_VERSION})]
    proj = tier0_project(ctx, "T0RestoreLog", "Loop", items=item)
    restore = ctx.msbuild("tier0-restore-log-restore", proj, "-t:Restore", "-v:m", *tier0_props(ctx))
    build = ctx.run("tier0-restore-log-build", ["dotnet", "build", str(proj), "--no-restore", "-nologo", "-tl:off",
                                                "-nodeReuse:false", "-v:m", *tier0_props(ctx)], proj.parent)
    clean = ctx.msbuild("tier0-restore-log-clean-target", proj, "-t:Clean", "-v:m", *tier0_props(ctx))
    problems = restore_log_problems("dotnet", proj, restore, build, clean)
    r = ctx.msbuild("tier0-restore-log-design-time", proj, "-t:ResolveAssemblyReferencesDesignTime",
                    "-p:DesignTimeBuild=true", "-v:d", *tier0_props(ctx))
    if r.errors != ["NU1202"]:
        problems.append(f"the design-time build gave errors {r.errors}, expected [NU1202] alone (log {r.log})")
    problems += nu1202_lines("design-time", proj, r)
    if [t for run in target_tasks(r.out, "_QClrReportRestoreLog") for t in run].count("Exec") != 1:
        problems.append(f"the design-time -v:d log doesn't show _QClrReportRestoreLog running Exec once: "
                        f"{target_tasks(r.out, '_QClrReportRestoreLog')} (log {r.log})")
    if outputs := tier0_outputs(proj):
        problems.append(f"output after the design-time build: {outputs}")
    lib = tier0_library(ctx, "T0RestoreClean", {"T0Lib.cs": T0_LIB_CS})
    r = ctx.build("tier0-restore-log-no-logs", lib, *tier0_props(ctx), verbosity="d")
    if r.built(problems, "the netrt1.0 build without restore errors", warnings=False):
        assets = lib.parent / "obj" / "project.assets.json"
        if not assets.is_file() or '"logs"' in assets.read_text(encoding="utf-8-sig"):
            problems.append(f"{assets} is missing or has a logs section after a clean restore")
        runs = target_tasks(r.out, "_QClrReportRestoreLog")
        if not runs or any(runs):
            problems.append(f"_QClrReportRestoreLog's runs in the -v:d log of a build without restore errors are "
                            f"{runs}, expected it to run with no task (log {r.log})")
        if "restore-log" in r.out or "NU1202" in r.out or "QCLR1068" in r.out or r.warning_codes:
            problems.append(f"a build without restore errors mentions restore-log, NU1202 or QCLR1068, or warned "
                            f"{r.warning_codes} (log {r.log})")
    if VS_MSBUILD.is_file():
        vs = tier0_project(ctx, "T0RestoreLogVs", "Loop", items=item)
        common = ["-nologo", "-nodeReuse:false", "-v:m", *tier0_props(ctx)]
        restore = ctx.run("tier0-restore-log-vs-restore", [str(VS_MSBUILD), str(vs), "-t:Restore", *common], vs.parent)
        build = ctx.run("tier0-restore-log-vs-build", [str(VS_MSBUILD), str(vs), "-t:Build", *common], vs.parent)
        clean = ctx.run("tier0-restore-log-vs-clean", [str(VS_MSBUILD), str(vs), "-t:Clean", *common], vs.parent)
        problems += restore_log_problems("VS 2022 MSBuild", vs, restore, build, clean)
    else:
        print(f"tier0-restore-log: no {VS_MSBUILD}, the VS 2022 MSBuild part is left out", flush=True)
    return problems


def check_tier0_qclr1067(ctx):
    """dotnet publish of a netrt1.0 program: QCLR1067 alone, pointing at the executable's folder and at dotnet run and
    QClrDeploy; no publish folder with files."""
    proj = tier0_project(ctx, "T0Publish", "Loop")
    r = ctx.run("tier0-qclr1067", ["dotnet", "publish", str(proj), "-nologo", "-tl:off", "-nodeReuse:false", "-v:m",
                                   *tier0_props(ctx)], proj.parent)
    if not r.rc:
        return [f"dotnet publish succeeded (log {r.log})"]
    if r.errors != ["QCLR1067"]:
        return [f"error codes {r.errors}, expected [QCLR1067] (log {r.log})"]
    problems = [f"QCLR1067 without {t!r} (log {r.log})" for t in
                ("dotnet publish doesn't apply to Tier 0 (netrt1.0)", "qnx/<arch>/T0Publish", "dotnet run or -t:QClrDeploy")
                if t not in r.out]
    if published := [str(p) for p in proj.parent.glob("bin/**/publish/*")]:
        problems.append(f"publish output despite QCLR1067: {published}")
    return problems


def check_tier0_eager(ctx):
    """tests/tier0/Checks (a static constructor ILCompiler can't pre-initialize): the build succeeds and prints the
    start-up constructors line once, naming EagerReference."""
    proj = tier0_project(ctx, "T0Checks", "Checks")
    problems = []
    r = ctx.build("tier0-eager", proj, *tier0_props(ctx))
    if not r.built(problems, "the Checks build"):
        return problems
    lines = [l.strip() for l in r.out.splitlines() if "static constructors that run at start-up" in l]
    if len(lines) != 1 or not lines[0].startswith("T0Checks: ") or "EagerReference" not in lines[0]:
        problems.append(f"start-up constructor lines {lines}, expected one 'T0Checks: ...' naming EagerReference "
                        f"(log {r.log})")
    return problems


TIER0_DEBUG_NEEDED = (".debug_info", ".debug_line")
# the program's own sources in the line table: Program.cs from ilc -g (DWARF 4, in .debug_line), qclr_rt.c from qcc -g
# (DWARF 5, in .debug_line_str). The SDP's crt1/crti/crtn.o carry DWARF of their own, linked in with or without -g,
# so a build without QClrNativeDebug still has a few .debug_* sections naming only those startup files.
TIER0_DEBUG_SOURCES = (b"Program.cs", b"qclr_rt.c")
TIER0_NATIVE_SKIP = 'Skipping target "QClrNativeCompile" because all output files are up-to-date'


def tier0_debug_problems(proj, config, want, what):
    """Problems unless each architecture's executable has (want) .debug_info and .debug_line, the line table naming
    Program.cs and qclr_rt.c, or (not want) no .debug_* section naming either (only the SDP's startup objects' DWARF)."""
    problems = []
    for arch in TIER0_ARCHS:
        exe = tier0_exe(proj, arch, config)
        if (sections := elf_sections(exe)) is None:
            problems.append(f"{what}: {exe} is not an ELF64 file")
            continue
        found = sorted(n for n in sections if n.startswith(".debug_"))
        named = [s.decode() for s in TIER0_DEBUG_SOURCES
                 if any(s in sections[n] for n in (".debug_line", ".debug_line_str") if n in sections)]
        if not want:
            if leaked := sorted({n for n in found for s in TIER0_DEBUG_SOURCES if s in sections[n]}):
                problems.append(f"{what}: {exe} has debug info for the program ({named} in {leaked})")
            continue
        if missing := [n for n in TIER0_DEBUG_NEEDED if n not in sections]:
            problems.append(f"{what}: {exe} lacks {missing} (has {found})")
        if missing := [s.decode() for s in TIER0_DEBUG_SOURCES if s.decode() not in named]:
            problems.append(f"{what}: {exe}'s line table doesn't name {missing}")
    return problems


def tier0_flags_problems(proj, config, value, what):
    """Problems unless flags.txt is an ilc= and a qcc= line, each with -g exactly when value is "true" (the
    whitespace isn't asserted: Release's are ilc=-O and qcc=-O2, Debug's ilc=-O -g and qcc=-O2 -g)."""
    got = tier0_flags(proj, config)
    lines = dict(l.split("=", 1) for l in got or [] if "=" in l)
    want = value == "true"
    if got is None or sorted(lines) != ["ilc", "qcc"] or len(got) != 2 or \
            any(("-g" in lines[k].split()) != want for k in lines):
        return [f"{what}: flags.txt is {got}, expected an ilc= and a qcc= line {'with' if want else 'without'} -g"]
    return []


def tier0_mtimes(proj, config="Debug"):
    return {arch: tier0_exe(proj, arch, config).stat().st_mtime_ns for arch in TIER0_ARCHS
            if tier0_exe(proj, arch, config).is_file()}


def check_tier0_debug_info(ctx):
    """QClrNativeDebug's defaults (task 0018): tier0-build's Debug executables carry DWARF (.debug_info, .debug_line)
    whose line table names Program.cs and qclr_rt.c, for both architectures, and flags.txt's ilc= and qcc= lines have
    -g; a Release build of the same project has no debug info naming either, and no -g in its flags.txt."""
    proj = getattr(ctx, "tier0_loop", None)
    if not proj or not all(tier0_exe(proj, a).is_file() for a in TIER0_ARCHS):
        return ["no build from the tier0-build check to inspect"]
    problems = tier0_debug_problems(proj, "Debug", True, "Debug") + tier0_flags_problems(proj, "Debug", "true", "Debug")
    if not ctx.build("tier0-debug-info-release", proj, "-c", "Release", *tier0_props(ctx)).built(problems,
                                                                                                 "the Release build"):
        return problems
    return problems + tier0_debug_problems(proj, "Release", False, "Release") + \
        tier0_flags_problems(proj, "Release", "false", "Release")


GDB_NS = "{http://schemas.microsoft.com/vstudio/MDDDebuggerOptions/2014}"  # MIEngine's launch options (task 0019)


def gdb_options_setup(ctx):
    """A targets file with one aarch64 target (qconnPort 8123, a documentation address nothing connects to) and an
    empty file standing in for qclr-gdb.exe: gdb-options checks only that it exists."""
    folder = ctx.work / "gdb-options"
    folder.mkdir(parents=True, exist_ok=True)
    relay, targets = folder / "qclr-gdb.exe", folder / "targets.json"
    relay.write_bytes(b"")
    targets.write_text(json.dumps({"version": 1, "targets": [dict(
        name="gdbtest", host="192.0.2.7", port=22, user="root", identity=str(folder / "no-key"), arch="aarch64",
        root="/tmp/qclr-sdktest-none", default=True, qconnPort=8123)]}, indent=2), encoding="utf-8")
    return relay, targets


def check_tier0_gdb_options(ctx):
    """-t:QClrWriteNativeDebugOptions on tier0-build's Loop (task 0019): obj/Debug/netrt1.0/qclr-gdb.rsp is gdb-options
    --runtime native --app-name T0Loop --target --targets-file, then --relay, --qnx-host, --qnx-target, --out,
    --source-root and an --executable per architecture; qclr-gdb.xml is LocalLaunchOptions for the target's aarch64
    executable (ExePath, TargetArchitecture arm64, MIDebuggerPath the relay, ntoaarch64-gdb in MIDebuggerArgs) whose
    commands connect to qconn at the target's qconnPort; the output names Debug.MIDebugLaunch; nothing else is built."""
    proj = getattr(ctx, "tier0_loop", None)
    if not proj or not all(tier0_exe(proj, a).is_file() for a in TIER0_ARCHS):
        return ["no build from the tier0-build check to use"]
    relay, targets = gdb_options_setup(ctx)
    before = tier0_mtimes(proj)
    rsp, options = proj.parent / "obj" / "Debug" / RT / "qclr-gdb.rsp", proj.parent / "obj" / "Debug" / RT / "qclr-gdb.xml"
    options.unlink(missing_ok=True)
    # relative to the project: the target makes it a full path for qclr-run
    (proj.parent / "gdb-args.txt").write_text("1500\ntwo words\n", encoding="utf-8")
    r = ctx.build("tier0-gdb-options", proj, "-t:QClrWriteNativeDebugOptions", f"-p:QClrGdbRelay={relay}",
                  "-p:QClrTarget=gdbtest", f"-p:QClrTargetsFile={targets}", "-p:QClrDebugArgumentsFile=gdb-args.txt",
                  *tier0_props(ctx))
    problems = []
    if not r.built(problems, "-t:QClrWriteNativeDebugOptions"):
        return problems
    if tier0_mtimes(proj) != before:
        problems.append("the executables were rebuilt, though the build was up to date")
    lines = rsp_lines(rsp) or []
    header = ["gdb-options", "--runtime", "native", "--app-name", "T0Loop", "--target", "gdbtest", "--targets-file", str(targets)]
    if lines[:len(header)] != header:
        problems.append(f"the rsp starts {lines[:len(header)]}, expected {header} ({rsp})")
    pairs = dict(zip(lines[len(header)::2], lines[len(header) + 1::2]))
    for option, want in [("--relay", str(relay)), ("--qnx-host", str(ctx.a.sdp / "host" / SDP_HOST / "x86_64")),
                         ("--qnx-target", str(ctx.a.sdp / "target" / "qnx")), ("--out", str(options)),
                         ("--source-root", str(proj.parent)), ("--arguments-file", str(proj.parent / "gdb-args.txt"))]:
        if norm(pairs.get(option, "")) != norm(want):
            problems.append(f"the rsp's {option} is {pairs.get(option)!r}, expected {want!r}")
    # QClr.Rt's native layer is compiled from its copy in obj\, which the map sends breakpoints to
    obj_native = proj.parent / "obj" / "Debug" / RT / "qnx"
    editor, _, compile_time = pairs.get("--source-map", "").partition("|")
    if not editor.replace("/", "\\").endswith("\\QClr.Rt\\native") or norm(compile_time) != norm(f"{obj_native}\\{{arch}}"):
        problems.append(f"the rsp's --source-map is {pairs.get('--source-map')!r}, expected <QClrRtDir>native|{obj_native}\\{{arch}}")
    executables = sorted(lines[i + 1] for i, l in enumerate(lines[:-1]) if l == "--executable")
    if executables != sorted(f"{arch}|{tier0_exe(proj, arch)}" for arch in TIER0_ARCHS):
        problems.append(f"--executable values {executables}")
    if not options.is_file():
        return problems + [f"no {options} (log {r.log})"]
    root = ET.parse(options).getroot()
    commands = [c.text for c in root.iter(GDB_NS + "Command")]
    for attribute, want in [("ExePath", str(tier0_exe(proj, "aarch64"))), ("TargetArchitecture", "arm64"),
                            ("MIDebuggerPath", str(relay)), ("MIMode", "gdb")]:
        if (got := root.get(attribute)) is None or (norm(got) if "Path" in attribute else got) != (norm(want) if "Path" in attribute else want):
            problems.append(f"{attribute} is {got!r}, expected {want!r}")
    if "ntoaarch64-gdb.exe" not in (root.get("MIDebuggerArgs") or ""):
        problems.append(f"MIDebuggerArgs {root.get('MIDebuggerArgs')!r} doesn't name ntoaarch64-gdb.exe")
    maps = [(e.get("EditorPath"), e.get("CompileTimePath")) for e in root.iter(GDB_NS + "SourceMapEntry")]
    if not maps or norm(maps[0][1]) != norm(f"{obj_native}\\aarch64\\"):
        problems.append(f"the first SourceMapEntry is {maps[:1]}, expected the aarch64 obj copy of QClr.Rt's native layer")
    if '-exec-arguments "1500" "two words"' not in commands:
        problems.append(f"no '-exec-arguments \"1500\" \"two words\"' among {commands}")
    if "-target-select qnx 192.0.2.7:8123" not in commands:
        problems.append(f"no '-target-select qnx 192.0.2.7:8123' among {commands}")
    if "Debug.MIDebugLaunch /Executable:" not in r.out:
        problems.append(f"the output doesn't name Debug.MIDebugLaunch (log {r.log})")
    return problems


def check_tier0_gdb_options_release(ctx):
    """-t:QClrWriteNativeDebugOptions -c Release is QCLR1069 alone ("needs a Debug build"), before anything is built:
    no Release qclr-gdb.xml or qclr-gdb.rsp."""
    proj = getattr(ctx, "tier0_loop", None)
    if not proj:
        return ["no project from the tier0-build check"]
    relay, targets = gdb_options_setup(ctx)
    obj = proj.parent / "obj" / "Release" / RT
    for name in ("qclr-gdb.xml", "qclr-gdb.rsp"):
        (obj / name).unlink(missing_ok=True)
    problems = tier0_error(ctx, "gdb-options-release", proj, "QCLR1069", ["needs a Debug build"], "-c", "Release",
                           "-t:QClrWriteNativeDebugOptions", f"-p:QClrGdbRelay={relay}", "-p:QClrTarget=gdbtest",
                           f"-p:QClrTargetsFile={targets}", *tier0_props(ctx))
    return problems + [f"{p} was written" for p in (obj / "qclr-gdb.xml", obj / "qclr-gdb.rsp") if p.exists()]


def check_tier0_gdb_clean_refused(ctx):
    """-t:QClrRemoveNativeDebugUpload with a path gdb-options doesn't make is qclr-run's QCLR1043 alone (no MSB3073 on
    top), before any connection; with no QClrDebugUpload, QCLR1069."""
    proj = getattr(ctx, "tier0_loop", None)
    if not proj:
        return ["no project from the tier0-build check"]
    _, targets = gdb_options_setup(ctx)
    common = ["-t:QClrRemoveNativeDebugUpload", "-p:QClrTarget=gdbtest", f"-p:QClrTargetsFile={targets}", *tier0_props(ctx)]
    return tier0_error(ctx, "gdb-clean-refused", proj, "QCLR1043", ["isn't a gdb-options upload"],
                       "-p:QClrDebugUpload=/tmp/../etc/passwd", *common) + \
        tier0_error(ctx, "gdb-clean-missing", proj, "QCLR1069", ["QClrDebugUpload names the upload"], *common)


def check_tier0_debug_toggle(ctx):
    """Changing QClrNativeDebug rebuilds the executables through flags.txt: Debug (DWARF), then
    -p:QClrNativeDebug=false (rebuilt, no debug info for the program, no -g in flags.txt), the same again
    (QClrNativeCompile skipped for both architectures, timestamps unchanged), then the default again (rebuilt, DWARF
    again)."""
    proj = tier0_project(ctx, "T0Toggle", "Loop")
    problems = []
    off = "-p:QClrNativeDebug=false"
    if not ctx.build("tier0-debug-toggle-on", proj, *tier0_props(ctx)).built(problems, "the Debug build"):
        return problems
    problems += tier0_debug_problems(proj, "Debug", True, "Debug") + tier0_flags_problems(proj, "Debug", "true", "Debug")
    on = tier0_mtimes(proj)
    steps = [("off", [off], False, "false", "rebuilt"), ("off-again", [off], False, "false", "skipped"),
             ("default", [], True, "true", "rebuilt")]
    before = on
    for label, extra, want, value, expect in steps:
        what = f"{label} ({' '.join(extra) or 'the default'})"
        r = ctx.build(f"tier0-debug-toggle-{label}", proj, *extra, *tier0_props(ctx), verbosity="d")
        if not r.built(problems, f"the {what} build"):
            return problems
        after = tier0_mtimes(proj)
        changed = sorted(a for a in TIER0_ARCHS if after.get(a) != before.get(a))
        skips = r.out.count(TIER0_NATIVE_SKIP)
        if expect == "rebuilt" and changed != sorted(TIER0_ARCHS):
            problems.append(f"{what}: only {changed} rebuilt, expected both (log {r.log})")
        if expect == "skipped" and (changed or skips != len(TIER0_ARCHS)):
            problems.append(f"{what}: rebuilt {changed}, QClrNativeCompile skipped {skips} times, expected nothing "
                            f"rebuilt and {len(TIER0_ARCHS)} skips (log {r.log})")
        problems += tier0_debug_problems(proj, "Debug", want, what) + tier0_flags_problems(proj, "Debug", value, what)
        before = after
    return problems


def check_tier0_release_unchanged(ctx):
    """QClrNativeDebug defaults to off for Release: a Release rebuild with -p:QClrNativeDebug=false given explicitly
    recompiles (new timestamps) to executables byte-identical to a default Release build's (the native build is
    deterministic)."""
    proj = tier0_project(ctx, "T0Release", "Loop")
    problems = []
    if not ctx.build("tier0-release-default", proj, "-c", "Release", *tier0_props(ctx)).built(
            problems, "the default Release build"):
        return problems
    default = {a: tier0_exe(proj, a, "Release").read_bytes() for a in TIER0_ARCHS}
    stamps = tier0_mtimes(proj, "Release")
    if not ctx.build("tier0-release-explicit", proj, "-t:Rebuild", "-c", "Release", "-p:QClrNativeDebug=false",
                     *tier0_props(ctx)).built(problems, "the Release rebuild with QClrNativeDebug=false"):
        return problems
    if same := sorted(a for a, t in tier0_mtimes(proj, "Release").items() if stamps.get(a) == t):
        problems.append(f"-t:Rebuild didn't recompile {same}")
    for arch in TIER0_ARCHS:
        exe = tier0_exe(proj, arch, "Release")
        if exe.read_bytes() != default[arch]:
            problems.append(f"{exe} differs between the default Release build and QClrNativeDebug=false")
    return problems + tier0_debug_problems(proj, "Release", False, "Release") + \
        tier0_flags_problems(proj, "Release", "false", "Release")


def check_tier0_incremental(ctx):
    """A rebuild of the Loop build doesn't rerun ilc or the link: the executables and ilc.log keep their
    timestamps. Touching Program.cs then does rerun them (the control)."""
    proj = getattr(ctx, "tier0_loop", None)
    if not proj or not all(tier0_exe(proj, a).is_file() for a in TIER0_ARCHS):
        return ["no build from the tier0-build check to rebuild"]
    obj = proj.parent / "obj" / "Debug" / RT / "qnx"
    watched = [tier0_exe(proj, a) for a in TIER0_ARCHS] + [obj / a / "ilc.log" for a in TIER0_ARCHS]
    before = {f: f.stat().st_mtime_ns for f in watched if f.is_file()}
    problems = [] if len(before) == len(watched) else [f"missing outputs: {[f for f in watched if f not in before]}"]
    if not ctx.build("tier0-incremental", proj, *tier0_props(ctx)).built(problems, "the rebuild"):
        return problems
    if changed := [str(f) for f, t in before.items() if f.stat().st_mtime_ns != t]:
        problems.append(f"an unchanged rebuild rewrote {changed}")
    source = proj.parent / "Program.cs"
    os.utime(source)
    if not ctx.build("tier0-incremental-touched", proj, *tier0_props(ctx)).built(problems, "the build after a touch"):
        return problems
    if same_time := [str(f) for f, t in before.items() if f.stat().st_mtime_ns == t]:
        problems.append(f"a touched Program.cs didn't rebuild {same_time}")
    return problems


# --- QClrNativeSource (task 0022 step 1) -------------------------------------------------------------------------

# a module the program calls: one function C# calls reaches libusbdi, so gcc can't fold the reference away and
# --as-needed must keep libusbdi.so.2
T0_NATIVE_USED_C = """struct usbd_connection;
extern int usbd_disconnect(struct usbd_connection *connection);

int qclr_ntest_add(int a, int b)
{
    return a + b;
}

int qclr_ntest_usbdi(int call)
{
    return call ? usbd_disconnect(0) : 1;
}
"""
# a second called module (the analyzer must see every module, not only the first: review C1)
T0_NATIVE_SECOND_C = """int qclr_nsecond_twice(int a)
{
    return 2 * a;
}
"""
# a module nothing calls: its archive member stays out of the link, so libscreen isn't needed
T0_NATIVE_UNUSED_C = """struct _screen_context;
extern int screen_destroy_context(struct _screen_context *context);

int qclr_nunused_touch(void)
{
    return screen_destroy_context(0);
}
"""
T0_NATIVE_PROGRAM_CS = """using System.Runtime.InteropServices;
/* SAFETY: the import takes and returns integers only */ static class Program
{
    [DllImport("qclr_ntest", EntryPoint = "qclr_ntest_add")] static extern int Add(int a, int b);
    [DllImport("qclr_ntest", EntryPoint = "qclr_ntest_usbdi")] static extern int Usbdi(int call);
    [DllImport("qclr_nsecond", EntryPoint = "qclr_nsecond_twice")] static extern int Twice(int a);
    static int Main() => Add(2, 3) == 5 && Usbdi(0) == 1 && Twice(4) == 8 ? 0 : 1;
}
"""
# -Wall's unused variable: a QCLR1076 warning per architecture (review W3)
T0_NATIVE_WARNING_C = """int qclr_nwarn_answer(void)
{
    int unused_here;
    return 42;
}
"""
T0_NATIVE_LIB_CS = """using System.Runtime.InteropServices;
/* SAFETY: the import takes and returns integers only */ public static class NativeLib
{
    [DllImport("qclr_ntest", EntryPoint = "qclr_ntest_add")] public static extern int Add(int a, int b);
}
"""
T0_NATIVE_LIB_UNDECLARED_CS = """using System.Runtime.InteropServices;
/* SAFETY: the import takes and returns integers only */ public static class NativeLib
{
    [DllImport("qclr_ntest", EntryPoint = "qclr_ntest_add")] public static extern int Add(int a, int b);
    [DllImport("qclr_other")] public static extern int Other();
}
"""
T0_NATIVE_BROKEN_C = """int qclr_broken_answer(void)
{
    return 42
}
"""
T0_NATIVE_FILES = ("libqclr_native.a", "compile.log")  # besides each <Module>.c and .o, in obj/.../qnx/<arch>/native/


def native_source(include, module, libraries=None):
    return ("QClrNativeSource", {"Include": include, "Module": module, **({"Libraries": libraries} if libraries else {})})


def native_source_project(ctx, name, items, sources, text, output_type="Exe"):
    """A netrt1.0 project in --work/plain/Tier0/<name> with QClrNativeSource items and sources ({relative path: C})."""
    folder = ctx.plain / "Tier0" / name
    for rel, c in sources.items():
        (folder / rel).parent.mkdir(parents=True, exist_ok=True)
        (folder / rel).write_text(c, encoding="utf-8")
    code = "Program.cs" if output_type == "Exe" else f"{name}.cs"
    return write_project(folder, name, dict(OutputType=output_type, TargetFramework=RT), [(None, list(items))],
                         {code: text})


def elf_needed(path):
    """The DT_NEEDED names of a 64-bit little-endian ELF file (.dynamic read against .dynstr), or None if it isn't one
    or has no .dynamic."""
    sections = elf_sections(path)
    if sections is None or ".dynamic" not in sections:
        return None
    dynamic, strings = sections[".dynamic"], sections.get(".dynstr", b"")
    needed = []
    for offset in range(0, len(dynamic) - 15, 16):
        tag, value = struct.unpack_from("<qQ", dynamic, offset)
        if tag == 0:  # DT_NULL
            break
        if tag == 1:  # DT_NEEDED
            needed.append(strings[value:strings.index(b"\0", value)].decode("ascii", "replace"))
    return needed


# Roslyn's editorconfig property line (AnalyzerConfig.s_propertyMatcher): the value ends at ';' or '#'
EDITORCONFIG_PROPERTY = re.compile(r"^\s*([\w\.\-_]+)\s*[=:]\s*(.*?)\s*([#;].*)?$")


def editorconfig_modules(proj, config="Debug"):
    """The sorted modules the analyzer sees: build_property.QClrNativeModules from the editorconfig the compiler got,
    parsed as Roslyn does and split at ',' as DeclaredModules does; None if the file or the property is missing."""
    path = proj.parent / "obj" / config / RT / f"{proj.stem}.GeneratedMSBuildEditorConfig.editorconfig"
    values = [m.group(2) for l in rsp_lines(path) or [] if (m := EDITORCONFIG_PROPERTY.match(l))
              and m.group(1).lower() == "build_property.qclrnativemodules"]
    return sorted(s for v in values[:1] for m in v.split(",") if (s := m.strip())) if len(values) == 1 else None


def native_needed_problems(proj, what, absent=("libscreen", "libm.so")):
    """Problems unless each architecture's executable is an ELF for its machine whose NEEDED has libusbdi.so.2 and no
    name starting with any of absent."""
    problems = []
    for arch, machine in TIER0_ARCHS.items():
        exe = tier0_exe(proj, arch)
        if elf_machine(exe) != machine:
            problems.append(f"{what}: no {arch} executable at {exe}")
            continue
        needed = elf_needed(exe)
        if needed is None or "libusbdi.so.2" not in needed:
            problems.append(f"{what}: {exe}'s NEEDED is {needed}, expected libusbdi.so.2 in it")
        elif extra := [n for n in needed if n.startswith(absent)]:
            problems.append(f"{what}: {exe} needs {extra}, which --as-needed should drop (NEEDED {needed})")
    return problems


def check_tier0_native_source(ctx):
    """A program with three QClrNativeSource items: qclr_ntest (called; Libraries usbdi), qclr_nsecond (called; no
    Libraries) and qclr_nunused (never called; Libraries "screen;usbdi"). It builds without warnings for both
    architectures (so the analyzer saw both called modules); each executable needs libusbdi.so.2 and neither
    libscreen nor libm (--as-needed); flags.txt's ilc= line has the three --directpinvoke:<Module>s, its qcc= line
    -Wl,--as-needed, -lusbdi once, -lscreen and <Module>=<source full path> per source; the editorconfig, parsed as
    Roslyn does, gives all three modules; the sources are UpToDateCheckInput; obj/.../qnx/<arch>/native has the
    copied sources, objects, archive and compile.log. An unchanged rebuild relinks nothing; touching a called .c
    relinks both (the IL assembly untouched); adding "socket" to its Libraries, then pointing it at an older copy of
    the file (the project's timestamp kept both times) rewrites flags.txt and relinks both, libsocket not needed;
    -t:Clean removes the native/ files."""
    items = [native_source("native\\ntest.c", "qclr_ntest", "usbdi"),
             native_source("native\\second.c", "qclr_nsecond"),
             native_source("native\\unused.c", "qclr_nunused", "screen;usbdi")]
    modules = ["qclr_ntest", "qclr_nsecond", "qclr_nunused"]
    proj = native_source_project(ctx, "T0NativeSource", items,
                                 {"native/ntest.c": T0_NATIVE_USED_C, "native/second.c": T0_NATIVE_SECOND_C,
                                  "native/unused.c": T0_NATIVE_UNUSED_C}, T0_NATIVE_PROGRAM_CS)
    problems = []
    if not ctx.build("tier0-native-source", proj, *tier0_props(ctx)).built(problems, "the QClrNativeSource build"):
        return problems
    problems += native_needed_problems(proj, "the first build")
    flags = dict(l.split("=", 1) for l in tier0_flags(proj) or [] if "=" in l)
    ilc, qcc = flags.get("ilc", "").split(), flags.get("qcc", "").split()
    if len(tier0_flags(proj) or []) != 2:
        problems.append(f"flags.txt is {tier0_flags(proj)}, expected two lines")
    if missing := [f"--directpinvoke:{m}" for m in modules if f"--directpinvoke:{m}" not in ilc]:
        problems.append(f"flags.txt's ilc= line {flags.get('ilc')!r} lacks {missing}")
    if "-Wl,--as-needed" not in qcc or qcc.count("-lusbdi") != 1 or "-lscreen" not in qcc:
        problems.append(f"flags.txt's qcc= line {flags.get('qcc')!r}: expected -Wl,--as-needed, one -lusbdi and -lscreen")
    sources = {m: proj.parent / "native" / n for m, n in zip(modules, ("ntest.c", "second.c", "unused.c"))}
    if missing := [m for m, p in sources.items() if f"{m}={p}" not in qcc]:
        problems.append(f"flags.txt's qcc= line {flags.get('qcc')!r} lacks <Module>=<full path> for {missing}")
    if any(f.startswith("--directpinvoke:") and f[16:] in ("usbdi", "screen") for f in ilc):
        problems.append(f"a Libraries name became a --directpinvoke: {flags.get('ilc')!r}")
    if (seen := editorconfig_modules(proj)) != sorted(modules):
        problems.append(f"the analyzer sees QClrNativeModules {seen} in the editorconfig, expected {sorted(modules)}")
    r = ctx.msbuild("tier0-native-source-inputs", proj, "-getItem:UpToDateCheckInput", *tier0_props(ctx))
    # the items keep their project-relative Identity
    inputs = {norm(i.get("FullPath", i["Identity"])) for i in r.json().get("Items", {}).get("UpToDateCheckInput", [])} \
        if not r.rc else set()
    if missing := sorted({norm(p) for p in sources.values()} - inputs):
        problems.append(f"UpToDateCheckInput lacks {missing} (log {r.log})")
    obj = proj.parent / "obj" / "Debug" / RT / "qnx"
    native_files = [obj / a / "native" / f"{m}{e}" for a in TIER0_ARCHS for m in modules for e in (".c", ".o")] + \
        [obj / a / "native" / n for a in TIER0_ARCHS for n in T0_NATIVE_FILES]
    if missing := [str(f) for f in native_files if not f.is_file()]:
        problems.append(f"missing native outputs {missing}")

    il = proj.parent / "obj" / "Debug" / RT / f"{proj.stem}.dll"
    before = tier0_mtimes(proj)
    if not ctx.build("tier0-native-source-unchanged", proj, *tier0_props(ctx)).built(problems, "the unchanged rebuild"):
        return problems
    if tier0_mtimes(proj) != before:
        problems.append("an unchanged rebuild relinked the executables")

    il_time = il.stat().st_mtime_ns
    os.utime(proj.parent / "native" / "ntest.c")
    if not ctx.build("tier0-native-source-touched", proj, *tier0_props(ctx)).built(problems, "the build after a touch"):
        return problems
    after = tier0_mtimes(proj)
    if same := sorted(a for a in TIER0_ARCHS if after.get(a) == before.get(a)):
        problems.append(f"touching native/ntest.c didn't relink {same}")
    if il.stat().st_mtime_ns != il_time:
        problems.append("touching native/ntest.c recompiled the IL assembly (the relink should come from the source alone)")

    # each edit alone: the project file keeps its timestamp, so only flags.txt can make QClrNativeCompile run
    def edit(label, item, want_in_qcc, what):
        nonlocal before
        stamp = proj.stat()
        items[0] = item
        write_project(proj.parent, proj.stem, dict(OutputType="Exe", TargetFramework=RT), [(None, items)])
        os.utime(proj, ns=(stamp.st_atime_ns, stamp.st_mtime_ns))
        old_flags, il_time = tier0_flags(proj), il.stat().st_mtime_ns
        if not ctx.build(label, proj, *tier0_props(ctx)).built(problems, f"the build after {what}"):
            return False
        new_flags = tier0_flags(proj) or []
        qcc = next((l for l in new_flags if l.startswith("qcc=")), "").split()
        if new_flags == old_flags or want_in_qcc not in qcc:
            problems.append(f"{what} left flags.txt {new_flags} (was {old_flags}), expected {want_in_qcc} in its qcc= line")
        after = tier0_mtimes(proj)
        if same := sorted(a for a in TIER0_ARCHS if after.get(a) == before.get(a)):
            problems.append(f"{what} didn't relink {same}")
        if il.stat().st_mtime_ns != il_time:
            problems.append(f"{what} recompiled the IL assembly, so the relink proves nothing about flags.txt")
        before = after
        return True

    before = after
    if not edit("tier0-native-source-libraries", native_source("native\\ntest.c", "qclr_ntest", "usbdi;socket"),
                "-lsocket", "adding socket to Libraries"):
        return problems
    problems += native_needed_problems(proj, "after adding socket", ("libscreen", "libm.so", "libsocket"))
    # an older file than the executables: only its path in flags.txt (review W2) can make the build relink
    moved = proj.parent / "native" / "moved.c"
    moved.write_text(T0_NATIVE_USED_C, encoding="utf-8")
    old = time.time() - 30 * 86400
    os.utime(moved, (old, old))
    if not edit("tier0-native-source-moved", native_source("native\\moved.c", "qclr_ntest", "usbdi;socket"),
                f"qclr_ntest={moved}", "pointing qclr_ntest at an older file"):
        return problems
    problems += native_needed_problems(proj, "after the move", ("libscreen", "libm.so", "libsocket"))

    r = ctx.msbuild("tier0-native-source-clean", proj, "-t:Clean", "-p:Configuration=Debug", *tier0_props(ctx))
    if r.rc:
        return problems + [f"-t:Clean failed (exit {r.rc}, log {r.log})"]
    return problems + [f"-t:Clean left {f}" for f in native_files if f.exists()]


def check_tier0_native_source_qclr1074(ctx):
    """One build with four bad QClrNativeSource items: a missing file, a Module with a '-', a Libraries name with a '/',
    and two sources for one Module. Exactly QCLR1074, its message listing each problem on its own line; nothing
    compiled."""
    items = [native_source("native\\missing.c", "qclr_missing"),
             native_source("native\\a.c", "bad-name"),
             native_source("native\\b.c", "qclr_b", "usbdi;lib/evil"),
             native_source("native\\c.c", "qclr_dup"),
             native_source("native\\d.c", "qclr_dup"),
             # wildcards (review S4): "usbd*" would otherwise expand against the project folder, which holds usbdi_fake
             native_source("native\\e.c", "qclr_e", "usbd*"),
             native_source("native\\f.c", "qclr_f", "usb?di")]
    sources = {f"native/{n}.c": f"int qclr_{n}_answer(void) {{ return 42; }}\n" for n in ("a", "b", "c", "d", "e", "f")}
    proj = native_source_project(ctx, "T0NativeBad", items, sources, "static class Program\n{\n    static int Main() => 0;\n}\n")
    (proj.parent / "usbdi_fake").write_text("not a library\n", encoding="utf-8")
    r = ctx.build("tier0-native-source-qclr1074", proj, *tier0_props(ctx))
    if not r.rc:
        return [f"the build succeeded (log {r.log})"]
    problems = [] if r.errors == ["QCLR1074"] else [f"error codes {r.errors}, expected [QCLR1074] (log {r.log})"]
    lines = [l.strip() for l in r.out.splitlines()]
    libraries = "Libraries names libraries as for -l (usbdi for libusbdi.so): "
    wanted = [("the header", "QClrNativeSource items are invalid:"),
              ("the missing file", f"file not found: {proj.parent / 'native' / 'missing.c'}"),
              ("the bad Module", 'Module must be letters, digits and _ (the DllImport name): ' + host_path("native\\a.c") + ' (Module "bad-name")'),
              ("the bad libraries", libraries),
              ("the duplicate Module", "one source per Module: qclr_dup has 2")]
    for what, text in wanted:
        if not any(text in l for l in lines):
            problems.append(f"no line for {what} ({text!r}) (log {r.log})")
    # each problem on its own line
    if crowded := [l for l in lines if sum(text in l for _, text in wanted) > 1]:
        problems.append(f"problems share a line: {crowded[0]!r} (log {r.log})")
    library_lines = [l for l in lines if libraries in l]
    for bad in ('"lib/evil"', "usbd*", "usb?di"):
        if not any(bad in l for l in library_lines):
            problems.append(f"the Libraries line doesn't name {bad} (log {r.log})")
    if any('"usbdi"' in l or "usbdi_fake" in l for l in library_lines):
        problems.append(f"QCLR1074 lists the good library usbdi or the wildcard's match usbdi_fake (log {r.log})")
    if compiled := tier0_compiled(proj):
        problems.append(f"compiled despite QCLR1074: {compiled}")
    return problems


def check_tier0_native_source_library(ctx):
    """A netrt1.0 library declaring QClrNativeSource qclr_ntest builds without warnings with its DllImport("qclr_ntest")
    (no QCLR2009), with QClrIlc missing and no SDP, and makes no qnx/ folder (nothing compiled or linked); the same
    library with a DllImport("qclr_other") too fails with QCLR2009 for that one only."""
    env = {k: v for k, v in ctx.env.items() if k.upper() not in ("QNX_HOST", "QNX_TARGET")}
    no_ilc = f"-p:QClrIlc={ctx.work / 'missing' / 'ilc.exe'}"
    items = [native_source("native\\ntest.c", "qclr_ntest", "usbdi")]
    lib = native_source_project(ctx, "T0NativeLib", items, {"native/ntest.c": T0_NATIVE_USED_C}, T0_NATIVE_LIB_CS,
                                output_type="Library")
    problems = []
    r = ctx.run("tier0-native-source-library", ["dotnet", "build", str(lib), "-nologo", "-tl:off", "-nodeReuse:false",
                                                "-v:m", no_ilc], lib.parent, env=env)
    if r.built(problems, "the library with a QClrNativeSource (no ilc, no SDP)"):
        if not (lib.parent / "bin" / "Debug" / RT / "T0NativeLib.dll").is_file():
            problems.append("no bin/Debug/netrt1.0/T0NativeLib.dll")
        if qnx := [str(p) for p in lib.parent.glob("**/qnx") if p.is_dir()]:
            problems.append(f"a library build made {qnx}")
        if editorconfig_modules(lib) != ["qclr_ntest"]:
            problems.append(f"the library's editorconfig QClrNativeModules is {editorconfig_modules(lib)!r}, expected qclr_ntest")
    bad = native_source_project(ctx, "T0NativeLibUndeclared", items, {"native/ntest.c": T0_NATIVE_USED_C},
                                T0_NATIVE_LIB_UNDECLARED_CS, output_type="Library")
    r = ctx.run("tier0-native-source-library-undeclared", ["dotnet", "build", str(bad), "-nologo", "-tl:off",
                                                           "-nodeReuse:false", "-v:m", no_ilc], bad.parent, env=env)
    if not r.rc:
        return problems + [f"the library with DllImport(\"qclr_other\") built (log {r.log})"]
    if r.errors != ["QCLR2009"]:
        problems.append(f"error codes {r.errors}, expected [QCLR2009] (log {r.log})")
    reported = [l for l in r.out.splitlines() if "error QCLR2009" in l]
    if not any('DllImport("qclr_other")' in l for l in reported):
        problems.append(f"no QCLR2009 for DllImport(\"qclr_other\") (log {r.log})")
    if any('DllImport("qclr_ntest")' in l for l in reported):
        problems.append(f"QCLR2009 for the declared DllImport(\"qclr_ntest\") (log {r.log})")
    return problems


def check_tier0_native_source_compile_error(ctx):
    """A QClrNativeSource with a syntax error: the build fails with QCLR1064 alone ("Compiling QClrNativeSource for
    <arch> failed", naming native/compile.log, which holds gcc's error); no executable."""
    proj = native_source_project(ctx, "T0NativeBroken", [native_source("native\\broken.c", "qclr_broken")],
                                 {"native/broken.c": T0_NATIVE_BROKEN_C}, "static class Program\n{\n    static int Main() => 0;\n}\n")
    r = ctx.build("tier0-native-source-compile-error", proj, *tier0_props(ctx))
    if not r.rc:
        return [f"the build succeeded (log {r.log})"]
    problems = []
    # gcc's own "broken.c:3:14: error: expected ';'" lines, quoted in the message, parse as an error with no code
    if (codes := [c for c in r.errors if c]) != ["QCLR1064"]:
        problems.append(f"error codes {codes}, expected [QCLR1064] (log {r.log})")
    if not re.search(r"Compiling QClrNativeSource for (x86_64|aarch64) failed", r.out):
        problems.append(f"no 'Compiling QClrNativeSource for <arch> failed' (log {r.log})")
    logs = [proj.parent / "obj" / "Debug" / RT / "qnx" / a / "native" / "compile.log" for a in TIER0_ARCHS]
    named = [p for p in logs if str(p) in r.out]
    if not named:
        problems.append(f"QCLR1064 doesn't name {logs[0]} or {logs[1]} (log {r.log})")
    elif "error" not in named[0].read_text(encoding="utf-8", errors="replace"):
        problems.append(f"{named[0]} has no gcc error")
    if "expected" not in r.out or "broken.c" not in r.out:
        problems.append(f"QCLR1064 doesn't quote gcc's error (log {r.log})")
    return problems + [f"an executable despite QCLR1064: {e}" for a in TIER0_ARCHS if (e := tier0_exe(proj, a)).exists()]


def check_tier0_native_source_warning(ctx):
    """A QClrNativeSource with an unused variable (-Wall): the build succeeds with only QCLR1076 warnings, one per
    architecture, each quoting gcc's "unused variable" and naming its architecture; both executables are built."""
    proj = native_source_project(ctx, "T0NativeWarn", [native_source("native\\warn.c", "qclr_nwarn")],
                                 {"native/warn.c": T0_NATIVE_WARNING_C}, "static class Program\n{\n    static int Main() => 0;\n}\n")
    r = ctx.build("tier0-native-source-warning", proj, *tier0_props(ctx))
    problems = []
    if not r.built(problems, "the build with a gcc warning", warnings=False):
        return problems
    # gcc's own "warn.c:3:9: warning: unused variable" quoted in the text parses as a warning with no code
    if (codes := [c for c in r.warning_codes if c]) != ["QCLR1076"]:
        problems.append(f"warning codes {codes}, expected [QCLR1076] (log {r.log})")
    gcc = [w for w in r.warnings if "QCLR1076" in w and "unused variable" in w and "unused_here" in w]
    if missing := [a for a in TIER0_ARCHS if not any(f"QClrNativeSource for {a} " in w for w in gcc)]:
        problems.append(f"no QCLR1076 quoting gcc's unused variable for {missing} (log {r.log})")
    for arch, machine in TIER0_ARCHS.items():
        if elf_machine(exe := tier0_exe(proj, arch)) != machine:
            problems.append(f"no {arch} executable at {exe}")
    return problems


# a different unused variable per architecture: each batch's QCLR1076 must quote only its own gcc output (review W-A1:
# the aarch64 batch re-reported x86_64's lines when the batch items leaked)
T0_NATIVE_ARCH_WARNING_C = """int qclr_narch_answer(void)
{
#ifdef __x86_64__
    int unused_x86;
#else
    int unused_arm;
#endif
    return 42;
}
"""


def check_tier0_native_source_warning_arch(ctx):
    """A source whose unused variable is unused_x86 under __x86_64__ and unused_arm otherwise: QCLR1076 for x86_64 quotes
    unused_x86 only and for aarch64 unused_arm only; no warning for one architecture quotes the other's variable."""
    proj = native_source_project(ctx, "T0NativeWarnArch", [native_source("native\\arch.c", "qclr_narch")],
                                 {"native/arch.c": T0_NATIVE_ARCH_WARNING_C},
                                 "static class Program\n{\n    static int Main() => 0;\n}\n")
    r = ctx.build("tier0-native-source-warning-arch", proj, *tier0_props(ctx))
    problems = []
    if not r.built(problems, "the build with per-architecture gcc warnings", warnings=False):
        return problems
    if (codes := [c for c in r.warning_codes if c]) != ["QCLR1076"]:
        problems.append(f"warning codes {codes}, expected [QCLR1076] (log {r.log})")
    own = {"x86_64": "unused_x86", "aarch64": "unused_arm"}
    for arch, variable in own.items():
        mine = [w for w in r.warnings if "QCLR1076" in w and f"QClrNativeSource for {arch} " in w]
        if not any(variable in w for w in mine):
            problems.append(f"no QCLR1076 for {arch} quoting {variable} (log {r.log})")
        if leaked := [w for w in mine if any(v in w for a, v in own.items() if a != arch)]:
            problems.append(f"QCLR1076 for {arch} quotes the other architecture's gcc output: {leaked[0][-200:]} (log {r.log})")
    return problems


T0_UNSAFE_CS = """static class Program
{
    static int Main()
    {
        int x = 1;
        /* SAFETY: p points at the local x */ unsafe
        {
            int* p = &x;
            *p = 0;
        }
        return x;
    }
}
"""


def check_tier0_unsafe_default(ctx):
    """AllowUnsafeBlocks is only a default for netrt1.0: a program with an unsafe block builds both executables without
    the property, and with <AllowUnsafeBlocks>false</AllowUnsafeBlocks> fails with CS0227 alone, nothing compiled."""
    problems = []
    ok = tier0_project(ctx, "T0Unsafe", None, text=T0_UNSAFE_CS)
    if ctx.build("tier0-unsafe-default", ok, *tier0_props(ctx)).built(problems, "the unsafe block by default"):
        problems += [f"no {a} executable at {e}" for a, m in TIER0_ARCHS.items()
                     if elf_machine(e := tier0_exe(ok, a)) != m]
    off = tier0_project(ctx, "T0UnsafeOff", None, dict(AllowUnsafeBlocks="false"), text=T0_UNSAFE_CS)
    problems += tier0_error(ctx, "unsafe-off", off, "CS0227", [], *tier0_props(ctx))
    if compiled := tier0_compiled(off):
        problems.append(f"compiled despite CS0227: {compiled}")
    return problems


def check_tier0_clean(ctx):
    """-t:Clean removes the executables and obj/.../qnx's objects, maps, logs and flags.txt."""
    proj = getattr(ctx, "tier0_loop", None)
    if not proj:
        return ["no build from the tier0-build check to clean"]
    obj = proj.parent / "obj" / "Debug" / RT / "qnx"
    files = [tier0_exe(proj, a) for a in TIER0_ARCHS] + [obj / "flags.txt"] + \
        [obj / a / n for a in TIER0_ARCHS
         for n in ("program.o", "program", "qclr_rt.c", TIER0_STUBS[a], f"{proj.stem}.map.xml", "ilc.log", "link.log")]
    if missing := [str(f) for f in files if not f.is_file()]:
        return [f"nothing to clean: {missing} missing"]
    r = ctx.msbuild("tier0-clean", proj, "-t:Clean", "-p:Configuration=Debug", *tier0_props(ctx))
    if r.rc:
        return [f"-t:Clean failed (exit {r.rc}, log {r.log})"]
    return [f"-t:Clean left {f}" for f in files if f.exists()]


TIER0_CHECKS = [("tier0-build", check_tier0_build), ("tier0-spaced-path", check_tier0_spaced_path),
                ("tier0-arch", check_tier0_arch), ("tier0-rsp", check_tier0_rsp),
                ("tier0-qclr1001", check_tier0_qclr1001), ("tier0-qclr1001-net", check_tier0_qclr1001_net),
                ("tier0-qclr1060", check_tier0_qclr1060),
                ("tier0-qclr1061", check_tier0_qclr1061), ("tier0-qclr1063", check_tier0_qclr1063),
                ("tier0-analyzer", check_tier0_analyzer), ("tier0-analyzer-clean", check_tier0_analyzer_clean),
                ("tier0-analyzer-design-time", check_tier0_analyzer_design_time),
                ("tier0-qclr1071", check_tier0_qclr1071),
                ("tier0-suppression", check_tier0_suppression), ("tier0-qclr1077", check_tier0_qclr1077),
                ("tier0-qclr1041", check_tier0_qclr1041), ("tier0-nu1202", check_tier0_nu1202),
                ("tier0-nu1201", check_tier0_nu1201), ("tier0-qclr1065", check_tier0_qclr1065),
                ("tier0-library", check_tier0_library), ("tier0-defines", check_tier0_defines),
                ("tier0-transitive", check_tier0_transitive), ("tier0-guard-qclr1047", check_tier0_guard_qclr1047),
                ("tier0-guard-incremental", check_tier0_guard_incremental),
                ("tier0-guard-design-time", check_tier0_guard_design_time),  # after tier0-qclr1065: uses its project
                ("tier0-qclr1066", check_tier0_qclr1066), ("tier0-restore-log", check_tier0_restore_log),
                ("tier0-qclr1067", check_tier0_qclr1067),
                ("tier0-eager", check_tier0_eager),
                ("tier0-debug-info", check_tier0_debug_info),  # reads tier0-build's Loop, adds a Release build of it
                ("tier0-debug-toggle", check_tier0_debug_toggle),
                ("tier0-release-unchanged", check_tier0_release_unchanged),
                ("tier0-incremental", check_tier0_incremental),  # after tier0-rsp, which edits the Loop project
                ("tier0-gdb-options", check_tier0_gdb_options),  # needs tier0-build's up-to-date Debug build
                ("tier0-gdb-options-release", check_tier0_gdb_options_release),
                ("tier0-gdb-clean-refused", check_tier0_gdb_clean_refused),
                ("tier0-native-source", check_tier0_native_source),
                ("tier0-native-source-qclr1074", check_tier0_native_source_qclr1074),
                ("tier0-native-source-library", check_tier0_native_source_library),
                ("tier0-native-source-compile-error", check_tier0_native_source_compile_error),
                ("tier0-native-source-warning", check_tier0_native_source_warning),
                ("tier0-native-source-warning-arch", check_tier0_native_source_warning_arch),
                ("tier0-unsafe-default", check_tier0_unsafe_default),
                ("tier0-clean", check_tier0_clean)]  # last: removes tier0-build's outputs


def main():
    started = time.monotonic()
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--corelib", type=Path, default=DEFAULT_CORELIB)
    ap.add_argument("--mdp", type=Path, default=DEFAULT_MDP)
    ap.add_argument("--interpreter-build", type=Path, default=DEFAULT_INTERPRETER)
    ap.add_argument("--work", type=Path, default=DEFAULT_WORK)
    ap.add_argument("--sdp", type=Path, default=DEFAULT_SDP)
    ap.add_argument("--only", choices=["tier0"], help="run only this section's checks (after the setup)")
    a = ap.parse_args()
    a.corelib, a.mdp, a.interpreter_build = a.corelib.resolve(), a.mdp.resolve(), a.interpreter_build.resolve()
    a.sdp, a.ilc = a.sdp.resolve(), default_ilc()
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

    # a renamed check would otherwise run on Linux unnoticed
    assert WINDOWS_ONLY_CHECKS <= {n for n, _ in TIER0_CHECKS}, WINDOWS_ONLY_CHECKS - {n for n, _ in TIER0_CHECKS}

    def tier0():
        # the packed SDK, not the repository's: QClr.Rt by HintPath from Sdk/tools/QClr.Rt and its packed native layer
        run("tier0-pack", check_tier0_pack, ctx, sdk)
        if reason := tier0_skip_reason(a):
            for name, _ in TIER0_CHECKS:
                check.skip(name, reason)
            return
        print(f"tier0: ilc {a.ilc}, SDP {a.sdp}", flush=True)
        for name, func in TIER0_CHECKS:
            if name in WINDOWS_ONLY_CHECKS and not ON_WINDOWS:
                check.skip(name, "Visual Studio's Tier 0 debugging (qclr-gdb) is Windows only")
            else:
                run(name, func, ctx)

    if a.only == "tier0":
        tier0()
        passed = sum(ok for _, ok in check.results)
        expected = 1 + len(TIER0_CHECKS)
        print(f"[SDK] summary pass={passed} fail={len(check.results) - passed} skipped={len(check.skipped)} "
              f"expected={expected} (--only tier0) time={time.monotonic() - started:.0f}s")
        print(f"output: {work}")
        sys.exit(0 if passed == len(check.results) and passed + len(check.skipped) == expected else 1)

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
    run("corelib-implicit", check_corelib_implicit, ctx)
    run("runtime-packages", check_runtime_packages, ctx)
    run("project-targets-file", check_project_targets_file, ctx)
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
    run("gc-trace", check_gc_trace, ctx, multi)  # uses debug-rsp's App
    lib, app = app_projects(ctx)
    run("projectref", check_projectref, ctx, lib, app)
    run("release", check_release, ctx, lib, app)
    run("publish", check_publish, ctx, app)  # uses the release check's build
    run("deployfiles-outer-projectref", check_deployfiles_outer_projectref, ctx, lib)
    run("incremental", check_incremental, ctx, lib, app)
    run("clean", check_clean, ctx, lib, app)
    tier0()

    passed = sum(ok for _, ok in check.results)
    print(f"[SDK] summary pass={passed} fail={len(check.results) - passed} skipped={len(check.skipped)} "
          f"expected={EXPECTED} time={time.monotonic() - started:.0f}s")
    print(f"output: {work}")
    # a skipped check (only Tier 0's, without ilc or the SDP) counts towards EXPECTED but never as a pass
    sys.exit(0 if passed == len(check.results) and passed + len(check.skipped) == EXPECTED else 1)


if __name__ == "__main__":
    main()
