"""Build and run the QClr.Qnx message-passing test (tests/qnxipc) on a QNX target (tasks 0005 and 0006).

Usage: python -I tools/nf_qnx_ipc_test.py --host HOST --known-hosts FILE --nanoclr BUILD [--arch x86_64|aarch64]
                                          [--sdp DIR] [--mdp DLL] [--work DIR] [--identity KEY]
                                          [--heap-mib N] [--timeout S] [--preempt 0|1|both]
                                          [--env NANOCLR_NAME=VALUE ...] [--server nanoclr|mono]
                                          [--mono-pack DIR [--mono-libs-pack DIR [--mono-libs-rid RID]]
                                           [--mono-build NAME] [--mono-out DIR]]

Builds QClr.Qnx (src/QClr.Qnx) with QClr.Sdk, which checks its .pe against the --nanoclr build's native_assemblies.json,
and checks that its native contract hash matches the fork's (ext/nf-interpreter/src/QClr.Qnx/QClr_Qnx.cpp). Builds the
two test programs (tests/qnxipc/IpcTest.cs, the server; IpcPeer.cs, a C# client) against the mscorlib.dll beside it
(the nanoFramework.CoreLibrary package's) with Roslyn and converts them with the .NET 10 MetadataProcessor. Builds the
C client and server (tools/qnx-ipc/qnx_ipc_client.c) with the SDP's qcc (--sdp, or QNX_HOST/QNX_TARGET). Copies a
posix nanoCLR build (--nanoclr: a directory with bin/ and lib/, or a build name under ext/nf-interpreter/build), the
.pe files and the client to /tmp/qclr-ipc on the target, and runs the scenario once per --preempt value (the
NANOCLR_QNX_IPC_PREEMPT setting, M4): the C server, the test runtime, then the C clients (pulses, echo sends under
each load, error cases, priorities), the C# peer and a C-to-C baseline. Saves each run's output under --work, prints
the "[IPC]" check and measure lines, and exits 1 unless every check passed. --env defaults to
NANOCLR_GC_PROFILE=lowlatency, for the allocation load.

Mono (task 0006): with --mono-pack (the extracted Mono runtime pack, as for mono_qnx_run.py), also builds QClr.Qnx for
Mono (src/QClr.Qnx.Mono) and both test programs with QCLR_MONO, stages them with the QNX Mono runtime (--mono-build
under --mono-out) to /tmp/qclr-mono through mono_qnx_run.py --stage-only, and runs the Mono peer after the nanoCLR one
(echo_mono-cs). --server mono runs the test itself on Mono instead (no bridge, overflow or priority_restored checks,
which need nanoCLR's native queue and runtime-thread boost), with both peers against it (echo_cs-mono,
echo_mono-mono); --preempt then only affects the nanoCLR peer.
"""
import argparse, os, platform, re, shlex, subprocess, sys, xml.etree.ElementTree as ET
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the import below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import mono_eintr  # noqa: E402  (its class-library exclusions, which fit the QEMU guest's small /tmp)
import qnx_procs  # noqa: E402  (stops only this tool's own processes on the target)

REPO = Path(__file__).resolve().parent.parent
FORK = REPO / "ext" / "nf-interpreter"
BUILDS = FORK / "build"
QNX_PROJ = REPO / "src" / "QClr.Qnx" / "QClr.Qnx.csproj"
MONO_PROJ = REPO / "src" / "QClr.Qnx.Mono" / "QClr.Qnx.Mono.csproj"
NATIVE_TABLE = FORK / "src" / "QClr.Qnx" / "QClr_Qnx.cpp"
TESTS = REPO / "tests" / "qnxipc"
CLIENT = REPO / "tools" / "qnx-ipc" / "qnx_ipc_client.c"
DEFAULT_MDP = (FORK.parent / "metadata-processor" / "MetadataProcessor.Console.Net" / "bin" / "Release" / "net10.0"
               / "nanoFramework.Tools.MetadataProcessor.dll")
QCC_TARGET = {"x86_64": "gcc_ntox86_64", "aarch64": "gcc_ntoaarch64le"}
REMOTE = "/tmp/qclr-ipc"
RUNNER = "nanoFramework.nanoCLR.test"
ENV = re.compile(r"NANOCLR_[A-Z0-9_]+=[A-Za-z0-9_.,:-]*")
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]*")
LOADS = ("idle", "busy", "alloc")
# Every check a complete run prints (IpcTest.cs, IpcPeer.cs and the C client): a missing one fails the run.
ARGS_CHECKS = ("create_empty create_slash start_twice start_disposed dispose_twice open_null send_null "
               "send_negative_length send_long_length pulse_code_negative pulse_code_128 pulse_priority_low "
               "pulse_priority_high send_null_reply reply_status reply_negative_status reply_long_length error_zero "
               "reply_valid reply_twice post_null post_count post_interval send_disposed pulse_disposed "
               "connection_dispose_twice").split()
EXPECTED = {*(f"bridge_{l}" for l in LOADS), "overflow", *(f"args_{n}" for n in ARGS_CHECKS),
            *(f"echo_cs-c_{l}" for l in LOADS), "send_nonblocking", "open_missing", "echo_self_idle",
            "echo_attach_idle", "early_message", "held_pulse_open", "held_order", "dispose_unstarted",
            "disconnect_during_send", "concurrent_sends", *(f"pulses_{l}" for l in LOADS), "pulse_priority", "priority_restored",
            *(f"echo_c-cs_{l}" for l in LOADS), "msg_error", "handler_throws", "system_type", "unknown_type",
            "oversize", "largest", "hold_reply", "unblock", "prio_high", "prio_low", "prio_fixed", "close_pending",
            "echo_c-c_idle", "rtdiag_snapshot", "rtdiag_calling_state", "rtdiag_cpu", "rtdiag_boost", "rtdiag_restored"}
# IpcTest.cs skips these on Mono: they need nanoCLR's native pulse queue and runtime-thread boost (Mono's
# receive thread keeps a sender's priority until it next receives).
NANOCLR_ONLY = {*(f"bridge_{l}" for l in LOADS), "overflow", "priority_restored", "rtdiag_restored"}
# No telemetry or first-run network calls from the dotnet CLI.
CHILD_ENV = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1",
                 DOTNET_NOLOGO="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")
MONO_REMOTE = "/tmp/qclr-mono"  # mono_qnx_run.py's REMOTE
MONO_ENV = "MONO_PATH=. LD_LIBRARY_PATH=. DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 DOTNET_SYSTEM_TIMEZONE_INVARIANT=1"
MONO_PROPS = dict(OutputType="Exe", TargetFramework="net10.0", DefineConstants="QCLR_MONO", Nullable="disable",
                  ImplicitUsings="disable", InvariantGlobalization="true", UseAppHost="false", Optimize="true",
                  EnableDefaultCompileItems="false", OutDir="bin/")
# No package sources: the Mono test programs reference nothing but the SDK's own packs and QClr.Qnx.
NUGET_CONFIG = """<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
  </packageSources>
</configuration>
"""


def expected(server, mono):
    """The checks a complete run prints: the server's, and each peer's echo_<client>-<server>."""
    tier = "cs" if server == "nanoclr" else "mono"
    return ((EXPECTED - NANOCLR_ONLY) if server == "mono" else EXPECTED) | {f"echo_cs-{tier}"} | (
        {f"echo_mono-{tier}"} if mono else set())


def fail(msg):
    sys.exit(f"nf_qnx_ipc_test: {msg}")


def run_tool(args, cwd, env=None):
    return subprocess.run([str(a) for a in args], cwd=cwd, capture_output=True, text=True, encoding="utf-8",
                          errors="replace", env=CHILD_ENV if env is None else env)


def mdp(a, work, dll, pe, hints, extra=()):
    args = ["dotnet", a.mdp]
    for name, path in hints.items():
        args += ["-loadHints", name, path]
    r = run_tool([*args, "-parse", dll, "-compile", pe, "false", *extra], work)
    if r.returncode or not pe.is_file():
        fail(f"metadata-processor failed on {dll.name} (exit {r.returncode}): {(r.stdout + r.stderr).strip()[-400:]}")
    return r.stdout


def build_program(work, name, source, refs, mono=False):
    """A nanoFramework program (against refs' mscorlib), or with mono a .NET 10 one for Mono (QCLR_MONO)."""
    out = work / (f"mono-{name}" if mono else name)
    out.mkdir(parents=True, exist_ok=True)
    proj = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = dict(MONO_PROPS, AssemblyName=name) if mono else dict(
        OutputType="Exe", TargetFramework="net10.0", AssemblyName=name, NoStdLib="true", NoConfig="true",
        DisableImplicitFrameworkReferences="true", GenerateAssemblyInfo="false",
        GenerateTargetFrameworkAttribute="false", RuntimeMetadataVersion="v4.0.30319",
        ImplicitUsings="disable", Nullable="disable", Optimize="true", UseAppHost="false",
        DefineConstants="DEBUG",  # Debug.WriteLine, which prints the [IPC] lines, is [Conditional("DEBUG")]
        GenerateRuntimeConfigurationFiles="false", EnableDefaultCompileItems="false", OutDir="bin/")
    if mono:
        (out / "nuget.config").write_text(NUGET_CONFIG, encoding="utf-8")
    group = ET.SubElement(proj, "PropertyGroup")
    for k, v in props.items():
        ET.SubElement(group, k).text = v
    items = ET.SubElement(proj, "ItemGroup")
    ET.SubElement(items, "Compile", Include=str(source), Link=source.name)
    for ref, path in refs.items():
        ET.SubElement(ET.SubElement(items, "Reference", Include=ref), "HintPath").text = str(path)
    ET.indent(proj)
    (out / f"{name}.csproj").write_text(ET.tostring(proj, encoding="unicode") + "\n", encoding="utf-8")
    # The generated project lives outside the repository: keep the repo's Directory.Build.* and lock policy out.
    r = run_tool(["dotnet", "build", out / f"{name}.csproj", "-nologo", "-v", "q", "-c", "Release",
                  "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                  "-p:ImportDirectoryPackagesProps=false"], out)
    if r.returncode:
        fail(f"{source.name} did not compile: {r.stdout.strip()[-800:]}")
    return out / "bin" / f"{name}.dll"


def qnx_env(sdp):
    env = dict(os.environ)
    if sdp:
        host_os = {"Windows": "win64", "Linux": "linux"}.get(platform.system())
        if not host_os:
            fail(f"no QNX SDP host tools for {platform.system()}")
        env["QNX_HOST"] = (sdp / "host" / host_os / "x86_64").as_posix()
        env["QNX_TARGET"] = (sdp / "target" / "qnx").as_posix()
    elif not (env.get("QNX_HOST") and env.get("QNX_TARGET")):
        fail("set QNX_HOST and QNX_TARGET (source qnxsdp-env) or pass --sdp <SDP root>")
    host = Path(env["QNX_HOST"])
    env["PATH"] = os.pathsep.join([str(host / "usr" / "bin"), env["PATH"]])
    env.setdefault("QNX_CONFIGURATION", (Path.home() / ".qnx").as_posix())
    env.setdefault("QNX_CONFIGURATION_EXCLUSIVE", env["QNX_CONFIGURATION"])
    qcc = host / "usr" / "bin" / ("qcc.exe" if os.name == "nt" else "qcc")
    if not qcc.is_file():
        fail(f"not a QNX SDP: {qcc} is missing")
    return env, qcc


def check_manifest(build_dir):
    """The SDK checks QClr.Qnx.pe against build_dir's native_assemblies.json: it must exist and list QClr.Qnx."""
    manifest = build_dir / "native_assemblies.json"
    if not manifest.is_file():
        fail(f"{build_dir} has no native_assemblies.json: use an interpreter build that has one (e.g. posix-qnx-<arch>-rt)")
    if '"QClr.Qnx"' not in manifest.read_text(encoding="utf-8-sig"):
        fail(f"{manifest} doesn't list QClr.Qnx: use an interpreter build with QClr.Qnx's natives")


def build_qnx(a, work, build_dir):
    """QClr.Qnx, built with QClr.Sdk into work/qnx: QClr.Qnx.dll and .pe, with the CoreLibrary package's mscorlib.dll
    and .pe beside them (the test programs compile against that mscorlib and deploy its .pe). The SDK checks the .pe's
    native contract hash against build_dir's native_assemblies.json; this checks it against the fork's QClr_Qnx.cpp."""
    for f in (a.mdp, QNX_PROJ, NATIVE_TABLE):
        if not f.is_file():
            fail(f"missing {f}")
    check_manifest(build_dir)
    lib = work / "qnx"
    # locked: the vetted CoreLibrary in src/QClr.Qnx/packages.lock.json, never a rewrite of it
    r = run_tool(["dotnet", "build", QNX_PROJ, "-nologo", "-v", "q", "-c", "Release", "-p:RestoreLockedMode=true",
                  f"-p:QClrMetadataProcessor={a.mdp}",
                  f"-p:QClrNativeManifest={build_dir / 'native_assemblies.json'}", "-o", lib], REPO)
    if r.returncode:
        fail(f"QClr.Qnx did not build: {r.stdout.strip()[-800:]}")
    for f in ("QClr.Qnx.dll", "QClr.Qnx.pe", "mscorlib.dll", "mscorlib.pe"):
        if not (lib / f).is_file():
            fail(f"QClr.Qnx's build has no {f} in {lib}")
    # The MetadataProcessor prints the native contract hash only when it writes the skeleton (core style here): a
    # second run, into a folder of its own, for that line.
    skeleton = work / "qnx-skeleton"
    skeleton.mkdir(parents=True, exist_ok=True)
    out = mdp(a, work, lib / "QClr.Qnx.dll", skeleton / "QClr.Qnx.pe", {"mscorlib": lib / "mscorlib.dll"},
              ["-generateskeleton", skeleton / "stubs", "QClr_Qnx", "QClr.Qnx", "true"])
    hash_pe = re.search(r"Native contract hash: (0x[0-9A-Fa-f]{8})", out)
    hash_fork = re.search(r'"QClr\.Qnx",\s*(0x[0-9A-Fa-f]{8})', NATIVE_TABLE.read_text(encoding="utf-8-sig"))
    if not hash_pe or not hash_fork or hash_pe[1].upper() != hash_fork[1].upper():
        fail(f"QClr.Qnx contract hash {hash_pe and hash_pe[1]} does not match the fork's {hash_fork and hash_fork[1]};"
             " regenerate the native stubs (-generateskeleton)")
    return lib


def build(a, work):
    for f in (CLIENT, TESTS / "IpcTest.cs", TESTS / "IpcPeer.cs"):
        if not f.is_file():
            fail(f"missing {f}")

    lib = build_qnx(a, work, a.build_dir)
    refs = {"mscorlib": lib / "mscorlib.dll", "QClr.Qnx": lib / "QClr.Qnx.dll"}
    pes = [lib / "mscorlib.pe", lib / "QClr.Qnx.pe"]
    for name, source in (("ipctest", TESTS / "IpcTest.cs"), ("ipcpeer", TESTS / "IpcPeer.cs")):
        dll = build_program(work, name, source, refs)
        pe = work / name / f"{name}.pe"
        mdp(a, work, dll, pe, refs)
        pes.append(pe)

    if a.mono_pack:
        mono_lib = work / "qnx-mono"
        r = run_tool(["dotnet", "build", MONO_PROJ, "-nologo", "-v", "q", "-c", "Release", "-o", mono_lib], REPO)
        if r.returncode:
            fail(f"QClr.Qnx for Mono did not compile: {r.stdout.strip()[-800:]}")
        a.mono_files = [build_program(work, n, TESTS / s, {"QClr.Qnx": mono_lib / "QClr.Qnx.dll"}, mono=True)
                        for n, s in (("ipctest", "IpcTest.cs"), ("ipcpeer", "IpcPeer.cs"))] + [mono_lib / "QClr.Qnx.dll"]

    env, qcc = qnx_env(a.sdp)
    client = work / "qnx_ipc_client"
    r = run_tool([qcc, f"-V{QCC_TARGET[a.arch]}", "-O2", "-Wall", "-o", client, CLIENT], work, env)
    if r.returncode or not client.is_file():
        fail(f"qcc failed: {(r.stdout + r.stderr).strip()[-800:]}")
    return pes, client


def scenario(env, timeout, server, mono):
    """The target-side script: C server, test runtime (nanoCLR or Mono), then the clients against it. mono: Mono is
    staged, and its peer runs after nanoCLR's."""
    t = int(timeout)
    loads = "\n".join(
        f"c load qclr-ipc {i}\nc pulse qclr-ipc 2000 500 10\nc send qclr-ipc 1000 c-cs {name}"
        for i, name in enumerate(LOADS))

    def nano(program, seconds):
        return f"timeout -s KILL {seconds} $R mscorlib.pe QClr.Qnx.pe {program}.pe"

    def on_mono(program, seconds):
        # A subshell, so the redirections after it stay relative to this folder.
        return f"(cd {MONO_REMOTE}/lib && timeout -s KILL {seconds} env {MONO_ENV} ../mono-sgen {program}.dll)"

    test = on_mono("ipctest", t * 2) if server == "mono" else nano("ipctest", t * 2)
    process = "mono-sgen" if server == "mono" else RUNNER
    mono_peer = (f'{on_mono("ipcpeer", t)} > mono-peer.txt 2>&1 || echo "[IPC] check name=mono_peer_exit pass=0 '
                 f'exit=$?"') if mono else ""
    return f"""cd {shlex.quote(REMOTE)} || exit 1
export LD_LIBRARY_PATH=lib {env}
R=./{RUNNER}
C=./qnx_ipc_client
chmod +x $R $C {f"{MONO_REMOTE}/mono-sgen" if mono else ""}
rm -f mono-peer.txt
wait_name() {{
    i=0
    while [ ! -e /dev/name/local/$1 ]; do
        i=$((i + 1))
        if [ $i -gt {t} ]; then
            echo "[IPC] check name=wait_$1 pass=0 timeout"
            pidin -p {process} 2>&1
            return 1
        fi
        sleep 1
    done
}}
# A client that fails before printing its checks (no such name, say) still shows up as a failed check.
c() {{
    $C "$@" || echo "[IPC] check name=client_$1_$2 pass=0 exit=$?"
}}
$C server qclr-ipc-c > c-server.txt 2>&1 &
CS=$!
wait_name qclr-ipc-c
{test} > server.txt 2>&1 &
NF=$!
if wait_name qclr-ipc; then
{loads}
c load qclr-ipc 0
c checks qclr-ipc
c prio qclr-ipc 40 inherit prio_high
c prio qclr-ipc 5 inherit prio_low
c prio qclr-ipc-fixed 40 fixed prio_fixed
c pulseprio qclr-ipc 40
c closecheck qclr-ipc-close 30
{nano("ipcpeer", t)} > peer.txt 2>&1 || echo "[IPC] check name=peer_exit pass=0 exit=$?"
{mono_peer}
c send qclr-ipc-c 1000 c-c idle
c done qclr-ipc
fi
wait $NF
echo "[exit $?]"
$C done qclr-ipc-c
wait $CS
cat server.txt peer.txt {"mono-peer.txt " if mono else ""}c-server.txt
"""


def stage_mono(a):
    """Stages the Mono runtime and the Mono test programs to MONO_REMOTE with mono_qnx_run.py --stage-only."""
    test, *others = a.mono_files
    cmd = [sys.executable, "-I", REPO / "tools" / "mono_qnx_run.py", "--host", a.host, "--known-hosts", a.known_hosts,
           "--identity", a.identity, "--pack", a.mono_pack, "--arch", a.arch, "--out", a.mono_out,
           "--build", a.mono_build or f"mono-qnx-{a.arch}-release", "--stage-only", "--app", test,
           *(f"--app-file={f}" for f in others), *(f"--exclude={g}" for g in mono_eintr.EXCLUDE)]
    if a.mono_libs_pack:
        cmd += ["--libs-pack", a.mono_libs_pack, *(["--libs-rid", a.mono_libs_rid] if a.mono_libs_rid else [])]
    if subprocess.run([str(c) for c in cmd], timeout=1200).returncode:
        fail("staging Mono failed")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--nanoclr", required=True)
    ap.add_argument("--arch", default="x86_64", choices=tuple(QCC_TARGET))
    ap.add_argument("--sdp", type=Path)
    ap.add_argument("--mdp", type=Path, default=DEFAULT_MDP)
    ap.add_argument("--work", type=Path, default=Path.home() / "AppData" / "Local" / "Temp" / "qclr-ipc")
    ap.add_argument("--heap-mib", type=int, default=16)
    ap.add_argument("--timeout", type=int, default=300)
    ap.add_argument("--preempt", default="both", choices=("0", "1", "both"))
    ap.add_argument("--env", action="append")
    ap.add_argument("--server", default="nanoclr", choices=("nanoclr", "mono"), help="the runtime IpcTest runs on")
    ap.add_argument("--mono-pack", type=Path, help="extracted Microsoft.NETCore.App.Runtime.Mono.android-<arch> pack: "
                    "enables the Mono programs")
    ap.add_argument("--mono-libs-pack", type=Path, help="mono_qnx_run.py --libs-pack")
    ap.add_argument("--mono-libs-rid", choices=("linux-x64", "linux-arm64"), help="mono_qnx_run.py --libs-rid")
    ap.add_argument("--mono-build", help="Mono build folder under --mono-out (default mono-qnx-<arch>-release)")
    ap.add_argument("--mono-out", type=Path, default=Path("D:/qflat-runtime-build"))
    a = ap.parse_args()
    a.env = a.env if a.env is not None else ["NANOCLR_GC_PROFILE=lowlatency"]
    if a.server == "mono" and not a.mono_pack:
        fail("--server mono needs --mono-pack")
    if (a.mono_libs_pack or a.mono_build) and not a.mono_pack:
        fail("--mono-libs-pack and --mono-build need --mono-pack")
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        fail("--host: a host name or address")
    if bad := [e for e in a.env if not ENV.fullmatch(e)]:
        fail(f"--env {bad[0]!r} is not NANOCLR_NAME=VALUE")
    if not 1 <= a.heap_mib <= 1024:
        fail("--heap-mib: 1-1024")
    if not 30 <= a.timeout <= 3600:
        fail("--timeout: 30-3600")
    work = a.work.resolve()
    if work == REPO or REPO in work.parents:
        fail("--work must be outside the repository")
    build_dir = BUILDS / a.nanoclr if NAME.fullmatch(a.nanoclr) else Path(a.nanoclr)
    runner, lib = build_dir / "bin" / RUNNER, build_dir / "lib" / "nanoFramework.nanoCLR.so"
    if not runner.is_file() or not lib.is_file():
        fail(f"{build_dir} has no bin/{RUNNER} and lib/nanoFramework.nanoCLR.so")

    a.mono_files = []
    a.build_dir = build_dir
    pes, client = build(a, work)
    print("built: " + ", ".join(f"{p.name} ({p.stat().st_size} bytes)" for p in [*pes, client, *a.mono_files]),
          flush=True)
    if a.mono_pack:
        stage_mono(a)

    ssh = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o",
           "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
    target = "root" + "@" + a.host
    remote = shlex.quote(REMOTE)
    if subprocess.run(["ssh", *ssh, target, f"rm -rf {remote} && mkdir -p {remote}/lib"], timeout=60).returncode:
        fail("cannot create the remote folder")
    for files, dest in (([runner], REMOTE), ([lib], f"{REMOTE}/lib"), ([*pes, client], REMOTE)):
        # Copied one folder at a time from each file's own folder: scp reads the "D:" of a Windows path as a host.
        for f in files:
            if subprocess.run(["scp", "-q", *ssh, f.name, f"{target}:{dest}/"], cwd=f.parent, timeout=300).returncode:
                fail(f"scp of {f} failed")

    ok = True
    want = expected(a.server, bool(a.mono_pack))
    for preempt in (("0", "1") if a.preempt == "both" else (a.preempt,)):
        env = " ".join([f"NANOCLR_HEAP_SIZE={a.heap_mib << 20}", f"NANOCLR_QNX_IPC_PREEMPT={preempt}", *a.env])
        run = f"{a.server}-preempt{preempt}"
        script = work / f"run-{run}.sh"
        script.write_bytes(scenario(env, a.timeout, a.server, bool(a.mono_pack)).encode("utf-8"))
        if subprocess.run(["scp", "-q", *ssh, script.name, f"{target}:{REMOTE}/run.sh"], cwd=work,
                          timeout=60).returncode:
            fail("scp of the scenario failed")
        print(f"+ server={a.server} preempt={preempt}: sh {REMOTE}/run.sh", flush=True)
        try:
            r = subprocess.run(["ssh", *ssh, target, f"sh {remote}/run.sh 2>&1"], capture_output=True, text=True,
                               encoding="utf-8", errors="replace", timeout=a.timeout * 3 + 120)
            text = r.stdout + r.stderr
        except subprocess.TimeoutExpired as e:
            # Keep what arrived, and stop the scenario's processes on the target: the runners, the C client and
            # server, and mono-sgen, all run from this test's folders (never by name: other programs survive)
            text = (e.stdout or b"").decode("utf-8", "replace") if isinstance(e.stdout, bytes) else (e.stdout or "")
            text += "\n[IPC] check name=ssh_timeout pass=0\n"
            folders = (REMOTE, MONO_REMOTE) if a.mono_pack else (REMOTE,)
            subprocess.run(["ssh", *ssh, target, qnx_procs.kill_from("KILL", *folders)], timeout=60)
        (work / f"output-{run}.txt").write_text(text, encoding="utf-8")
        print("\n".join(l for l in text.splitlines() if l.startswith(("[IPC] check", "[IPC] measure", "[IPC] summary",
                                                                       "[IPC] stats", "[IPC] rtdiag",
                                                                       "[exit"))))
        checks = re.findall(r"^\[IPC\] check name=(\S+) pass=(\d)", text, re.M)
        failed = [n for n, p in checks if p != "1"]
        missing = sorted(want - {n for n, _ in checks})
        summary = re.search(r"^\[IPC\] summary pass=(\d+) fail=(\d+)", text, re.M)
        run_ok = not failed and not missing and summary is not None and summary[2] == "0" and "[exit 0]" in text
        print(f"{run}: {len(checks)} checks, {len(failed)} failed{': ' + ' '.join(failed) if failed else ''}"
              f"{', missing: ' + ' '.join(missing) if missing else ''}{'' if summary else ', no summary'}; "
              f"output: {work / f'output-{run}.txt'}", flush=True)
        ok = ok and run_ok
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
