"""Check nanoCLR's debugger over the wire protocol on a QNX target (task 0010, steps 1 to 4).

Usage: python -I tools/nf_debug_test.py --host HOST --known-hosts FILE --nanoclr BUILD [--arch x86_64|aarch64]
                                        [--mdp DLL] [--work DIR] [--identity KEY] [--port N]
                                        [--timeout S] [--env NANOCLR_NAME=VALUE ...]

Builds QClr.Qnx (src/QClr.Qnx) with QClr.Sdk, checked against the --nanoclr build's native_assemblies.json, and
tests/nfdebug/DebugTarget.cs (Debug, portable PDB) against the mscorlib.dll beside it (the nanoFramework.CoreLibrary
package's) with Roslyn, and
converts it with the .NET 10 MetadataProcessor, which also writes its JSON pdbx; again with QCLR_DEPLOYED for the deploy
scenario. Builds tools/nf-pdb/PdbLines.cs
(System.Reflection.Metadata from the BCL) to read the PDB's sequence points and local names, and maps the lines
DebugTarget.cs marks "QCLR-DEBUG: <name>" to nanoCLR IL offsets through the pdbx's ILMap. Copies a posix nanoCLR build
made with NANO_POSIX_ENABLE_DEBUGGER=ON (--nanoclr: a directory with bin/ and lib/, or a build name under
ext/nf-interpreter/build) to /tmp/qclr-dbg on the target, and runs it in nine scenarios, talking the nanoFramework
wire protocol through an SSH tunnel (ssh -L, local port --port) that checks the pinned host key:

  session  --debug-listen unix:/tmp/qclr-dbg/run/dbg.sock --wait-for-debugger: the socket is mode 0600 and no TCP
           port is open; a client that connects and leaves does not start the program; Ping, TargetInfo, every
           QueryCLRCapabilities sub-query, the nanoCLR version in TargetInfo and ClrInfo (version.json's, major 2 or
           more: debugger hosts pick the PE format from it), assemblies; Monitor_Authenticate needs no token here;
           the refused commands (Monitor_Execute, RAM read/write/erase/check, an oversized write, the configuration
           and storage operations, UpgradeToSsl, Execution_Allocate, Stack_SetIP, Thread_Unwind, Messaging_Send;
           those the transport's gate refuses must also be in its stderr log) and Execution_BasePtr = 0; a second
           client is refused; resume, forwarded Debug.WriteLine text, Thread_List; stop, and the program stays stopped;
           suspend every thread and disconnect while stopped, and the program runs to its end.
  source   stop once the assemblies load (ASSEMBLIES_LOADED), set breakpoints by method and nanoCLR IL offset, hit
           one: the stack, an argument and a local; a string longer than a value carries, read through its window
           (Monitor_ReadMemory), and its preview cut with "…" on a UTF-8 boundary (ASCII and 2-byte text; 127
           bytes uncut, 128 cut); a handle the stop issued works, a made-up one doesn't; an object's field, and
           the slot past its last field refused; step over the line; the previous stop's handle and string window
           are refused; a local after the step; a breakpoint on a second thread and its local; run to the end.
  stepping steps built as Visual Studio builds them (task 0014): step into Pair.Sum, a method nanoCLR inlines when no
           debugger steps, as a frame of its own, and out of it back to the caller; mark the app's assembly Just My
           Code (Info_SetJMC), step in through mscorlib's Object.Equals to Pair.Equals, and out past mscorlib to
           Steps, the type's third static method with two static fields; run to the end.
  deploy   --deploy-size 4 --debug-after-exit: the target built with QCLR_IPC (with QClr.Qnx) runs and keeps a named
           QNX channel open; deploy mscorlib, QClr.Qnx and the QCLR_IPC;QCLR_DEPLOYED build as nf-debugger does
           (flash sector map, erase every block, write, CheckMemory CRC32), with writes past and across the region's
           end refused and a dirtied block erased; a ClrOnly reboot keeps the connection and sends a Ping; the
           deployed build runs, replacing all three, and attaches the same channel name; a plain reboot ends it.
  reboot   a plain Monitor_Reboot ends the process before the program runs.
  tcp      --debug-listen 127.0.0.1:PORT+1: it listens on loopback only, Monitor_Authenticate accepts the empty token,
           and the program runs to its end connected.
  token    --debug-token-file (0600): Ping works but other commands are refused until Monitor_Authenticate, and a Ping
           (request or reply) then doesn't start the held program; a wrong token fails, the right one works; a new
           connection must authenticate again; three wrong tokens in a row over two connections drop the client, and
           the next is refused for the hold-off (its stderr line); three on one connection end with upstream's
           "dropped" result; then the program runs to its end.
  attach   --debug-attach-timeout 3 with a token: with no client the run ends with exit 1 and its stderr line, before the
           program runs; a client that pings and sends a wrong token doesn't stop that; an authenticated one does, and
           the program, still held past the timeout, runs to its end. Without a token (the Unix socket, with
           --debug-after-exit), a Ping without the stop flag releases the program, which counts as attached: the
           runner outlives the timeout and a plain reboot ends it.
  refused  --debug-listen 0.0.0.0:..., --wait-for-debugger without --debug-listen, a Unix socket in /tmp (writable by
           everyone), --debug-token-file with a Unix socket, a token file others can read, --debug-attach-timeout
           without --wait-for-debugger and --debug-attach-timeout 0 are rejected at startup.

Prints a "[DBG] check name=... ok=0|1" line per check and saves every run's output under --work. Exits 1 unless every
check passed (a check that did not run counts as failed).
"""
import argparse, json, os, re, secrets, shlex, shutil, socket, struct, subprocess, sys, threading, time
import xml.etree.ElementTree as ET
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
sys.dont_write_bytecode = True  # no tools/__pycache__ from the import below
import qnx_procs  # noqa: E402  (stops only this tool's own processes on the target)

REPO = Path(__file__).resolve().parent.parent
FORK = REPO / "ext" / "nf-interpreter"
BUILDS = FORK / "build"
TEST = REPO / "tests" / "nfdebug" / "DebugTarget.cs"
QNX_PROJ = REPO / "src" / "QClr.Qnx" / "QClr.Qnx.csproj"
DEFAULT_MDP = (FORK.parent / "metadata-processor" / "MetadataProcessor.Console.Net" / "bin" / "Release" / "net10.0"
               / "nanoFramework.Tools.MetadataProcessor.dll")
REMOTE = "/tmp/qclr-dbg"
SOCKET = f"{REMOTE}/run/dbg.sock"
RUNNER = "nanoFramework.nanoCLR.test"
SOCKSTAT_NAME = RUNNER[-10:]  # sockstat keeps the last 10 characters of the command name
ENV = re.compile(r"NANOCLR_[A-Z0-9_]+=[A-Za-z0-9_.,:-]*")
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]*")


def firmware_version():
    """The nanoCLR version the posix build reports: version.json's major.minor.build, revision 0."""
    v = json.loads((FORK / "version.json").read_text(encoding="utf-8"))["version"]
    m = re.fullmatch(r"([0-9]+)\.([0-9]+)(?:\.([0-9]+))?(?:[-+].*)?", v)  # as the posix CMakeLists.txt parses it
    if not m:
        sys.exit(f"nf_debug_test: {FORK / 'version.json'}: unexpected version {v!r}")
    return int(m[1]), int(m[2]), int(m[3] or 0), 0

# wire protocol (src/CLR/Include/WireProtocol.h, nanoCLR_Debugging.h, nanoCLR_Messaging.h)
MARKER = b"NFPKTV1\0"
HEADER = struct.Struct("<8sIIIHHII")  # signature, crcHeader, crcData, cmd, seq, seqReply, flags, size
F_NONCRITICAL, F_REPLY, F_NACK, F_ACK = 0x0001, 0x0002, 0x4000, 0x8000
PING, MESSAGE, READ_MEMORY, WRITE_MEMORY, CHECK_MEMORY, ERASE_MEMORY, EXECUTE, REBOOT = 0, 1, 2, 3, 4, 5, 6, 7
QUERY_CONFIGURATION, STORAGE_OPERATION, CONFIGURATION_OPERATION, AUTHENTICATE, TARGET_INFO = 0x0F, 0x11, 0x13, 0x14, 0x20
AUTH_OK, AUTH_FAILED, AUTH_DROPPED = 0, 1, 2  # Monitor_Authenticate's result (WireProtocol_Transport.h)
TOKEN_FILE = f"{REMOTE}/run/token"  # mode 0600 in the 0700 directory
BASE_PTR, CHANGE_CONDITIONS, ALLOCATE, QUERY_CAPABILITIES = 0x20000, 0x20001, 0x20004, 0x20008
THREAD_LIST, ASSEMBLIES, RESOLVE_ASSEMBLY, UPGRADE_TO_SSL, MESSAGING_SEND = 0x20011, 0x20040, 0x20050, 0x20069, 0x20091
STACK_SET_IP = 0x20021
BREAKPOINTS, BREAKPOINT_HIT, BREAKPOINT_STATUS = 0x20005, 0x20006, 0x20007
THREAD_STACK, THREAD_SUSPEND, THREAD_UNWIND = 0x20012, 0x20014, 0x20017
VALUE_GET_STACK, VALUE_GET_FIELD, VALUE_GET_BLOCK = 0x20031, 0x20032, 0x20034
PING_SOURCE_HOST, PING_SOURCE_CLR, PING_STOP = 0x00010002, 0x00010000, 0x1
STOPPED, SOURCE_LEVEL_DEBUGGING = 0x80000000, 0x10000000
# Debugging_Execution_BreakpointDef: id, flags, pid, depth, IPStart, IPEnd, md, IP, td, depthExceptionHandler
BREAKPOINT = struct.Struct("<HHiIIIIIII")
BP_STEP_OVER, BP_HARD, BP_ASSEMBLIES_LOADED, BP_LAST = 0x0002, 0x0008, 0x0200, 0x0400
BP_STEP_IN, BP_STEP_OUT, BP_THREAD_TERMINATED, BP_STEP_JMC = 0x0001, 0x0004, 0x0080, 0x0800
INFO_SET_JMC, REFLECTION_ASSEMBLY = 0x200C0, 0x01
PID_ANY = 0x7FFFFFFF
LOCAL, ARGUMENT = 0, 1
VALUE_SIZE = 180  # Debugging_Value; m_builtinValue at 16, m_bytesInString at 144, m_charsInString at 148
# what DebugTarget.cs computes
TOTAL = sum(i % 7 for i in range(1000))
SQUARES = sum(i * i for i in range(1, 11))
ANSWER = TOTAL % 1000 + SQUARES
BANNER = "q" * 150 + "|end"
ACCENTS = "q" + "é" * 80  # 161 UTF-8 bytes; the preview's cut (byte 124) falls inside an 'é'
PREVIEW_BYTES = 127  # m_builtinValue less its NUL; a longer string's preview ends with "…" on a character boundary
PDB_TOOL = REPO / "tools" / "nf-pdb" / "PdbLines.cs"
FLASH_SECTOR_MAP = 0x0C
REBOOT_CLR_ONLY, REBOOT_WAIT_FOR_DEBUGGER = 2, 4
ACCESS_NO_ERROR = 0x1
DEPLOY_MIB = 4  # the deploy scenario's region: 64 blocks of 64 KiB to erase
WRITE_CHUNK = 1016  # Monitor_WriteMemory: address and length, then data, in a 1024-byte packet
RAM_PROBE = 0x20001000
CAPS_SOURCE_LEVEL, CAPS_SOFT_REBOOT, CAPS_THREAD_CREATE_EX = 0x2, 0x20, 0x400
PERMISSION_DENIED = 0x10
NATIVE_ASSEMBLY = struct.Struct("<I128s")  # v2 record: contract hash, name


def fail(msg):
    sys.exit(f"nf_debug_test: {msg}")


class Checks:
    def __init__(self):
        self.results = []

    def __call__(self, name, ok, detail=""):
        self.results.append((name, bool(ok)))
        print(f"[DBG] check name={name} ok={int(bool(ok))}" + (f" {detail}" if detail else ""), flush=True)
        return ok


class Client:
    """A wire-protocol client: requests wait for their reply; Monitor_Message text and device requests are kept."""

    def __init__(self, port, timeout=10):
        self.sock = socket.create_connection(("127.0.0.1", port), timeout=timeout)
        self.sock.settimeout(None)
        self.seq = 0
        self.replies = {}
        self.text = []
        self.events = []
        self.closed = False
        self.cond = threading.Condition()
        threading.Thread(target=self._read, daemon=True).start()

    def _recv(self, n):
        data = b""
        while len(data) < n:
            chunk = self.sock.recv(n - len(data))
            if not chunk:
                raise EOFError
            data += chunk
        return data

    def _read(self):
        try:
            while True:
                sig, _, _, cmd, seq, seq_reply, flags, size = HEADER.unpack(self._recv(HEADER.size))
                if sig not in (MARKER, b"NFDBGV1\0"):
                    raise EOFError
                payload = self._recv(size) if size else b""
                with self.cond:
                    if flags & F_REPLY:
                        self.replies[seq_reply] = (flags, payload)
                    elif cmd == MESSAGE:
                        self.text.append(payload.decode("utf-8", "replace"))
                    else:
                        self.events.append((cmd, flags, payload))
                    self.cond.notify_all()
        except (OSError, EOFError, struct.error):
            with self.cond:
                self.closed = True
                self.cond.notify_all()

    def send(self, cmd, payload=b"", flags=0):
        self.seq = (self.seq + 1) & 0xFFFF
        self.sock.sendall(HEADER.pack(MARKER, 0, 0, cmd, self.seq, 0, flags, len(payload)) + payload)
        return self.seq

    def request(self, cmd, payload=b"", timeout=5):
        """(acked, payload), or None if no reply came in time."""
        seq = self.send(cmd, payload)
        with self.cond:
            self.cond.wait_for(lambda: seq in self.replies or self.closed, timeout)
            if seq not in self.replies:
                return None
            flags, data = self.replies.pop(seq)
            return bool(flags & F_ACK) and not flags & F_NACK, data

    def wait_event(self, cmd, timeout):
        """The payload of the next unsolicited packet with this command, or None."""
        with self.cond:
            self.cond.wait_for(lambda: any(e[0] == cmd for e in self.events) or self.closed, timeout)
            for i, e in enumerate(self.events):
                if e[0] == cmd:
                    return self.events.pop(i)[2]
            return None

    def wait_text(self, pattern, timeout):
        with self.cond:
            return self.cond.wait_for(lambda: re.search(pattern, "".join(self.text), re.M), timeout)

    def all_text(self):
        with self.cond:
            return "".join(self.text)

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass


class Remote:
    def __init__(self, a):
        self.a = a
        self.ssh = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o",
                    "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
        self.target = "root" + "@" + a.host

    def run(self, cmd, timeout=60, stdin=None):
        return subprocess.run(["ssh", *self.ssh, self.target, cmd], capture_output=True, text=True, encoding="utf-8",
                              errors="replace", timeout=timeout, input=stdin)

    def tunnel(self, local_port, remote):
        """An ssh -L forward from 127.0.0.1:local_port to remote (a Unix socket path or host:port on the target)."""
        t = subprocess.Popen(["ssh", "-N", "-o", "ExitOnForwardFailure=yes", "-o", "LogLevel=ERROR", *self.ssh, "-L",
                              f"127.0.0.1:{local_port}:{remote}", self.target], stdin=subprocess.DEVNULL,
                             stdout=subprocess.DEVNULL)
        deadline = time.time() + 20
        while time.time() < deadline and t.poll() is None:
            try:
                socket.create_connection(("127.0.0.1", local_port), timeout=1).close()
                return t
            except OSError:
                time.sleep(0.3)
        t.terminate()
        fail(f"the SSH tunnel to {remote} did not come up")


class Run:
    """One nanoCLR run on the target, its output collected as it arrives."""

    def __init__(self, remote, name, flags, work, timeout, env, pes="mscorlib.pe nfdebug.pe"):
        self.name, self.lines, self.cond = name, [], threading.Condition()
        envs = " ".join(["LD_LIBRARY_PATH=lib", *env])
        cmd = (f"cd {REMOTE} && {envs} timeout -s KILL {timeout} ./{RUNNER} {flags} {pes} 2>&1;"
               " echo \"[exit $?]\"")
        print(f"+ [{name}] {cmd}", flush=True)
        self.work = work
        self.proc = subprocess.Popen(["ssh", *remote.ssh, remote.target, cmd], stdin=subprocess.DEVNULL,
                                     stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8",
                                     errors="replace")
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for line in self.proc.stdout:
            with self.cond:
                self.lines.append(line.rstrip("\r\n"))
                self.cond.notify_all()
        with self.cond:
            self.lines.append("[ssh closed]")
            self.cond.notify_all()

    def output(self):
        with self.cond:
            return "\n".join(self.lines)

    def wait_for(self, pattern, timeout):
        with self.cond:
            return self.cond.wait_for(lambda: re.search(pattern, "\n".join(self.lines), re.M), timeout)

    def finish(self, timeout):
        self.wait_for(r"^\[exit \d+\]$", timeout)
        try:
            self.proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.proc.kill()
        (self.work / f"{self.name}.txt").write_text(self.output() + "\n", encoding="utf-8")
        m = re.search(r"^\[exit (\d+)\]$", self.output(), re.M)
        return int(m[1]) if m else None


def build(a, work):
    """The files to stage: mscorlib.pe, DebugTarget's nfdebug.pe, QClr.Qnx.pe, and nfdebug-ipc.pe (the target built
    with QCLR_IPC, assembly name nfdebug). Also work/deployed/nfdebug.pe, built with QCLR_IPC and QCLR_DEPLOYED, which
    the deploy scenario sends over the wire protocol."""
    manifest = a.build_dir / "native_assemblies.json"
    for f in (a.mdp, TEST, QNX_PROJ, manifest):
        if not f.is_file():
            fail(f"missing {f}" + (": use an interpreter build that has one (e.g. posix-qnx-<arch>-rtdbg)"
                                   if f == manifest else ""))
    if '"QClr.Qnx"' not in manifest.read_text(encoding="utf-8-sig"):
        fail(f"{manifest} doesn't list QClr.Qnx: use an interpreter build with QClr.Qnx's natives")

    # QClr.Qnx with QClr.Sdk, which writes its .pe, checks it against the --nanoclr build's native_assemblies.json and
    # puts the CoreLibrary package's mscorlib.dll and .pe beside it: the mscorlib everything here uses (a.corelib)
    qnx = work / "qnx"
    # locked: the vetted CoreLibrary in src/QClr.Qnx/packages.lock.json, never a rewrite of it; no telemetry or
    # first-run calls from the dotnet CLI
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1",
               DOTNET_NOLOGO="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")
    r = subprocess.run(["dotnet", "build", str(QNX_PROJ), "-nologo", "-v", "q", "-c", "Release", "-p:RestoreLockedMode=true",
                        f"-p:QClrMetadataProcessor={a.mdp}", f"-p:QClrNativeManifest={manifest}",
                        "-o", str(qnx)], cwd=REPO, capture_output=True, text=True, encoding="utf-8", errors="replace",
                       env=env)
    if r.returncode:
        fail(f"QClr.Qnx did not build: {r.stdout.strip()[-600:]}")
    for f in ("QClr.Qnx.dll", "QClr.Qnx.pe", "mscorlib.dll", "mscorlib.pe"):
        if not (qnx / f).is_file():
            fail(f"QClr.Qnx's build has no {f} in {qnx}")
    a.corelib = qnx

    ipc = {"QClr.Qnx": qnx / "QClr.Qnx.dll"}
    compile_target(a, work, work / "deployed", "DEBUG;QCLR_IPC;QCLR_DEPLOYED", ipc)
    ipc_pe = work / "ipc" / "nfdebug-ipc.pe"
    shutil.copyfile(compile_target(a, work, work / "ipc", "DEBUG;QCLR_IPC", ipc), ipc_pe)
    return [a.corelib / "mscorlib.pe", compile_target(a, work, work / "test", "DEBUG"), qnx / "QClr.Qnx.pe", ipc_pe]


def mdp(a, work, dll, pe, hints):
    args = ["dotnet", str(a.mdp)]
    for name, path in hints.items():
        args += ["-loadHints", name, str(path)]
    r = subprocess.run([*args, "-parse", str(dll), "-compile", str(pe), "false"], cwd=work, capture_output=True,
                       text=True, encoding="utf-8", errors="replace")
    if r.returncode or not pe.is_file():
        fail(f"metadata-processor failed on {dll.name} (exit {r.returncode}): {(r.stdout + r.stderr).strip()[-400:]}")


def compile_target(a, work, test, defines, refs=None):
    mscorlib = a.corelib / "mscorlib.dll"
    refs = {"mscorlib": mscorlib, **(refs or {})}
    test.mkdir(parents=True, exist_ok=True)
    proj = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = dict(OutputType="Exe", TargetFramework="net10.0", AssemblyName="nfdebug", NoStdLib="true", NoConfig="true",
                 DisableImplicitFrameworkReferences="true", GenerateAssemblyInfo="false",
                 GenerateTargetFrameworkAttribute="false", RuntimeMetadataVersion="v4.0.30319",
                 ImplicitUsings="disable", Nullable="disable", Optimize="false", DebugType="portable",
                 UseAppHost="false", DefineConstants=defines,  # Debug.WriteLine is [Conditional("DEBUG")]
                 GenerateRuntimeConfigurationFiles="false", EnableDefaultCompileItems="false", OutDir="bin/")
    group = ET.SubElement(proj, "PropertyGroup")
    for k, v in props.items():
        ET.SubElement(group, k).text = v
    items = ET.SubElement(proj, "ItemGroup")
    ET.SubElement(items, "Compile", Include=str(TEST), Link=TEST.name)
    for name, path in refs.items():
        ET.SubElement(ET.SubElement(items, "Reference", Include=name), "HintPath").text = str(path)
    ET.indent(proj)
    (test / "nfdebug.csproj").write_text(ET.tostring(proj, encoding="unicode") + "\n", encoding="utf-8")
    # The generated project lives outside the repository: keep the repo's Directory.Build.* and lock policy out.
    r = subprocess.run(["dotnet", "build", str(test / "nfdebug.csproj"), "-nologo", "-v", "q", "-c", "Debug",
                        "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                        "-p:ImportDirectoryPackagesProps=false"], cwd=test, capture_output=True, text=True,
                       encoding="utf-8", errors="replace")
    if r.returncode:
        fail(f"DebugTarget did not compile: {r.stdout.strip()[-600:]}")
    pe = test / "nfdebug.pe"
    mdp(a, work, test / "bin" / "nfdebug.dll", pe, refs)
    return pe


def symbols(work):
    """Where the marked lines of DebugTarget.cs are in nanoCLR terms, and each method's local names:
    {"methods": {name: {"index": nanoCLR MethodDef index, "locals": {name: slot}}},
     "lines": {marker: (method name, nanoCLR IL offset of the line, of the line after it)}}.
    The portable PDB's sequence points give CLR IL offsets; the pdbx's ILMap turns them into nanoCLR ones."""
    test, tool = work / "test", work / "pdbtool"
    tool.mkdir(parents=True, exist_ok=True)
    proj = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    group = ET.SubElement(proj, "PropertyGroup")
    for k, v in dict(OutputType="Exe", TargetFramework="net10.0", AssemblyName="PdbLines", Nullable="disable",
                     ImplicitUsings="disable", EnableDefaultCompileItems="false", OutDir="bin/").items():
        ET.SubElement(group, k).text = v
    ET.SubElement(ET.SubElement(proj, "ItemGroup"), "Compile", Include=str(PDB_TOOL), Link=PDB_TOOL.name)
    (tool / "PdbLines.csproj").write_text(ET.tostring(proj, encoding="unicode") + "\n", encoding="utf-8")
    r = subprocess.run(["dotnet", "build", str(tool / "PdbLines.csproj"), "-nologo", "-v", "q",
                        "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                        "-p:ImportDirectoryPackagesProps=false"], cwd=tool, capture_output=True, text=True,
                       encoding="utf-8", errors="replace")
    if r.returncode:
        fail(f"PdbLines did not compile: {r.stdout.strip()[-600:]}")
    r = subprocess.run(["dotnet", str(tool / "bin" / "PdbLines.dll"), str(test / "bin" / "nfdebug.dll"),
                        str(test / "bin" / "nfdebug.pdb")], capture_output=True, text=True, encoding="utf-8")
    if r.returncode:
        fail(f"PdbLines failed: {r.stderr.strip()[-400:]}")
    pdb = json.loads(r.stdout)
    pdbx = json.loads((test / "nfdebug.pdbx").read_text(encoding="utf-8-sig"))

    methods, maps = {}, {}
    for cls in pdbx["Assembly"]["Classes"]:
        for m in cls["Methods"]:
            clr = int(m["Token"]["CLR"], 16)
            info = pdb.get(f"0x{clr:08X}", {})
            methods[m["Name"]] = {"index": int(m["Token"]["NanoCLR"], 16) & 0xFFFF, "clr": clr,
                                  "locals": {name: int(slot) for slot, name in info.get("locals", {}).items()},
                                  "points": sorted(info.get("points", []))}
            maps[m["Name"]] = sorted((int(e["Token"]["CLR"], 16), int(e["Token"]["NanoCLR"], 16))
                                     for e in m.get("ILMap") or [])

    def nano(name, il):
        base = (0, 0)
        for entry in maps[name]:
            if entry[0] <= il:
                base = entry
        return base[1] + il - base[0]

    lines = {}
    for number, text in enumerate(TEST.read_text(encoding="utf-8").splitlines(), 1):
        if m := re.search(r"QCLR-DEBUG: ([\w-]+)", text):
            for name, info in methods.items():
                points = info["points"]
                for i, (il, start, _) in enumerate(points):
                    if start == number:
                        end = points[i + 1][0] if i + 1 < len(points) else il + 1
                        lines[m[1]] = (name, nano(name, il), nano(name, end))
    if set(lines) != {"break", "next", "thread", "inline", "jmc", "after-jmc"}:
        fail(f"could not place the QCLR-DEBUG lines: {lines}")
    return {"methods": methods, "lines": lines}


def cstr(b):
    return b.split(b"\0", 1)[0].decode("ascii", "replace")


def u32(data, offset=0):
    return struct.unpack_from("<I", data, offset)[0] if len(data) >= offset + 4 else None


def authenticate(c, token):
    """Monitor_Authenticate's result, or None without an acknowledged reply."""
    r = c.request(AUTHENTICATE, struct.pack("<I", len(token)) + token)
    return u32(r[1]) if r and r[0] else None


def connect(port, check, name):
    """A client that has answered a Ping (the tunnel accepts before the target end is open), or None."""
    deadline = time.time() + 30
    while time.time() < deadline:
        try:
            c = Client(port)
        except OSError:
            time.sleep(0.5)
            continue
        r = c.request(PING, struct.pack("<II", PING_SOURCE_HOST, PING_STOP), timeout=3)
        if r:
            check(f"{name}_ping", r[0] and u32(r[1]) == PING_SOURCE_CLR and (u32(r[1], 4) & 0xF00) == 0x100,
                  f"source=0x{u32(r[1]) or 0:08X} flags=0x{u32(r[1], 4) or 0:08X}")
            return c
        c.close()
        time.sleep(0.5)
    check(f"{name}_ping", False, "no reply")
    return None


def session(a, remote, check, work):
    firmware = firmware_version()
    run = Run(remote, "session", f"--debug-listen unix:{SOCKET} --wait-for-debugger", work, a.timeout, a.env)
    if not check("session_listening", run.wait_for(r"^Debugger listening on unix:", 30)):
        run.finish(5)
        return
    ls = remote.run(f"ls -l {shlex.quote(SOCKET)}").stdout.strip()
    check("socket_mode_0600", ls.startswith("srw-------"), ls)
    tcp = [l for l in remote.run("sockstat -l -P tcp").stdout.splitlines() if SOCKSTAT_NAME in l]
    check("no_tcp_listener", not tcp, "; ".join(tcp))

    tunnel = remote.tunnel(a.port, SOCKET)
    c = None
    try:
        c = connect(a.port, check, "session")
        if not c:
            run.finish(5)
            return

        # what the host library sends after each Ping: a Unix-socket session needs no token
        result = authenticate(c, b"")
        check("authenticate_unix", result == AUTH_OK, f"result={result}")

        r = c.request(TARGET_INFO)
        if check("target_info_reply", r and r[0] and len(r[1]) >= 16 + 128 + 32 + 32 + 128):
            info, target, platform = cstr(r[1][16:144]), cstr(r[1][144:176]), cstr(r[1][176:208])
            check("target_info", target == "QCLR-QNX" and platform == f"QNX-{a.arch}" and "QNX" in info,
                  f"target={target!r} platform={platform!r} info={info!r}")
            # debugger hosts take the PE format from the nanoCLR major version (2 and up: NFMRK2)
            clr = struct.unpack_from("<4H", r[1], 8)
            check("target_info_clr_version", clr == firmware and clr[0] >= 2,
                  f"{'.'.join(map(str, clr))}, version.json {'.'.join(map(str, firmware))}")

        caps = {}
        for sub in (1, 3, 5, 6, 7, 8, 9):
            r = c.request(QUERY_CAPABILITIES, struct.pack("<I", sub))
            caps[sub] = r[1] if r and r[0] else None
            check(f"capabilities_{sub}", caps[sub], f"{len(caps[sub] or b'')} bytes")
        clr = struct.unpack_from("<4H", caps[6]) if caps[6] and len(caps[6]) >= 8 else None
        check("clr_info_version", clr == firmware, clr and ".".join(map(str, clr)))
        flags = u32(caps[1] or b"") or 0
        want = CAPS_SOURCE_LEVEL | CAPS_SOFT_REBOOT | CAPS_THREAD_CREATE_EX
        check("capability_flags", flags & want == want, f"0x{flags:08X}")
        count = u32(caps[9] or b"") or 0
        natives = [cstr(NATIVE_ASSEMBLY.unpack_from(caps[8], i * NATIVE_ASSEMBLY.size)[1])
                   for i in range(len(caps[8] or b"") // NATIVE_ASSEMBLY.size)]
        check("native_assemblies", count > 0 and len(natives) == count and "mscorlib" in natives,
              f"count={count} names={','.join(natives)}")

        # refused: each gets a NACK, or a reply carrying PermissionDenied. A command the transport's gate refuses
        # must also be logged by it, since some handlers would NACK these on posix anyway.
        def nack(name, cmd, payload=b"", gated=True):
            r = c.request(cmd, payload)
            logged = not gated or run.wait_for(rf"^debugger: refused command 0x{cmd:08X}$", 3)
            check(f"refused_{name}", r is not None and not r[0] and logged,
                  "no reply" if r is None else ("" if logged else "not refused by the gate"))

        def denied(name, cmd, payload):
            r = c.request(cmd, payload)
            check(f"refused_{name}", r and r[0] and u32(r[1]) == PERMISSION_DENIED and not any(r[1][4:]),
                  "no reply" if r is None else f"ack={int(r[0])} error=0x{u32(r[1]) or 0:X}")

        nack("execute", EXECUTE, struct.pack("<I", 0x1000))
        # past the deployment region (at most 256 MiB from 0) and below the string windows (0x40000000)
        denied("read_ram", READ_MEMORY, struct.pack("<II", RAM_PROBE, 64))
        denied("write_ram", WRITE_MEMORY, struct.pack("<II", RAM_PROBE, 4) + b"\0" * 4)
        denied("erase_ram", ERASE_MEMORY, struct.pack("<II", RAM_PROBE, 64))
        nack("check_ram", CHECK_MEMORY, struct.pack("<II", RAM_PROBE, 64), gated=False)
        nack("write_oversized", WRITE_MEMORY, struct.pack("<II", 0, 4096) + b"\0" * 16, gated=False)
        nack("stack_set_ip", STACK_SET_IP, b"\0" * 16)
        nack("thread_unwind", THREAD_UNWIND, b"\0" * 12)
        nack("query_configuration", QUERY_CONFIGURATION, struct.pack("<II", 1, 0))
        nack("configuration_operation", CONFIGURATION_OPERATION, b"\0" * 32)
        nack("storage_operation", STORAGE_OPERATION, b"\0" * 32)
        nack("upgrade_to_ssl", UPGRADE_TO_SSL, struct.pack("<I", 0))
        nack("allocate", ALLOCATE, struct.pack("<I", 64))
        nack("messaging_send", MESSAGING_SEND, b"\0" * 32)
        r = c.request(BASE_PTR)
        check("base_ptr_zero", r and r[0] and u32(r[1]) == 0, "" if r is None else f"0x{u32(r[1]) or 0:X}")

        # a second client is closed at once, and the first is unaffected
        second = socket.create_connection(("127.0.0.1", a.port), timeout=10)
        second.settimeout(5)
        try:
            closed = second.recv(1) == b""
        except TimeoutError:  # still open after 5 s: not refused
            closed = False
        except OSError:  # reset
            closed = True
        second.close()
        r = c.request(PING, struct.pack("<II", PING_SOURCE_HOST, PING_STOP))
        check("second_client_refused", closed and r and r[0])

        # the tunnel's probe connected and left without a word: that must not have started the program
        out = run.output()
        check("waits_for_debugger", "[DBGT]" not in out and out.count("Debugger connected.") >= 2 and
              "Debugger disconnected." in out)
        r = c.request(CHANGE_CONDITIONS, struct.pack("<II", 0, STOPPED))
        check("resume", r and r[0] and not u32(r[1]) & STOPPED)
        check("output_forwarded", c.wait_text(r"\[DBGT\] tick 2", 20), c.all_text().count("[DBGT]"))
        r = c.request(THREAD_LIST)
        threads = u32(r[1]) if r and r[0] else 0
        check("thread_list", threads >= 2, f"threads={threads}")

        r = c.request(CHANGE_CONDITIONS, struct.pack("<II", STOPPED, 0))
        time.sleep(0.5)  # a tick already being printed may still arrive
        before = c.all_text().count("tick ")
        time.sleep(2)
        after = c.all_text().count("tick ")
        check("stop", r and r[0] and u32(r[1]) & STOPPED and after == before, f"ticks {before} -> {after}")

        # loaded only now: --wait-for-debugger stops before the assemblies load, as upstream does
        r = c.request(ASSEMBLIES)
        names = []
        for i in range(len(r[1]) // 4 if r and r[0] else 0):
            rr = c.request(RESOLVE_ASSEMBLY, r[1][i * 4:i * 4 + 4])
            names.append(cstr(rr[1][12:]) if rr and rr[0] else "?")
        check("assemblies", "mscorlib" in names and "nfdebug" in names, ",".join(names))

        # suspend every thread: leaving must resume them too, or the program can't finish
        r = c.request(THREAD_LIST)
        pids = [u32(r[1], 4 + 4 * i) for i in range(u32(r[1]) or 0)] if r and r[0] else []
        suspended = [c.request(THREAD_SUSPEND, struct.pack("<I", p)) for p in pids]
        check("suspend_threads", pids and all(s and s[0] for s in suspended), f"pids={pids}")
        c.close()
        c = None
    finally:
        if c:
            c.close()
        tunnel.terminate()
    code = run.finish(60)
    out = run.output()
    check("disconnect_resumes", "Debugger disconnected." in out and "[DBGT] main done ticks=24" in out and code == 0,
          f"exit={code}")


def bp(flags, pid=PID_ANY, depth=0, ip_start=0, ip_end=0, md=0, ip=0, bp_id=1):
    return BREAKPOINT.pack(bp_id, flags, pid, depth, ip_start, ip_end, md, ip, 0, 0)


def install(c, *defs):
    r = c.request(BREAKPOINTS, struct.pack("<I", 0) + b"".join(defs))
    return r is not None and r[0]


def resume(c):
    r = c.request(CHANGE_CONDITIONS, struct.pack("<II", 0, STOPPED))
    return r is not None and r[0]


def wait_hit(c, timeout=30):
    """The breakpoint hit as a dict, after draining the CLR's queue of active breakpoints (BreakpointStatus), or
    None. The CLR only sends the event for the first queued hit."""
    payload = c.wait_event(BREAKPOINT_HIT, timeout)
    if payload is None or len(payload) < BREAKPOINT.size:
        return None
    _, flags, pid, depth, _, _, md, ip, _, _ = BREAKPOINT.unpack_from(payload)
    for _ in range(16):
        r = c.request(BREAKPOINT_STATUS)
        if not r or not r[0] or BREAKPOINT.unpack_from(r[1])[1] & BP_LAST:
            break
    return {"flags": flags, "pid": pid, "depth": depth, "md": md, "ip": ip}


def value(c, cmd, payload):
    """A Debugging_Value as a dict, or None (NACK or no reply). A reference comes as the slot followed by what it
    points to: this is the last of them, the object itself."""
    r = c.request(cmd, payload)
    if not r or not r[0] or len(r[1]) < VALUE_SIZE:
        return None
    v = r[1][(len(r[1]) // VALUE_SIZE - 1) * VALUE_SIZE:]
    return {"ref": u32(v), "dt": u32(v, 4), "builtin": v[16:144], "bytes": u32(v, 144), "chars": u32(v, 148)}


def stack_value(c, pid, kind, index, depth):
    return value(c, VALUE_GET_STACK, struct.pack("<IIII", pid, depth, kind, index))


def as_int(v, size=4):
    return int.from_bytes(v["builtin"][:size], "little", signed=True) if v else None


def source(a, remote, check, work, syms):
    """Breakpoints, the stack, arguments and locals, a long string, a step over, a second thread's breakpoint, and
    the handle and string-window rules (task 0010 step 2)."""
    run = Run(remote, "source", f"--debug-listen unix:{SOCKET} --wait-for-debugger", work, a.timeout, a.env)
    if not check("source_listening", run.wait_for(r"^Debugger listening on unix:", 30)):
        run.finish(5)
        return
    lines, methods = syms["lines"], syms["methods"]
    tunnel = remote.tunnel(a.port, SOCKET)
    c = None
    try:
        c = connect(a.port, check, "source")
        if not c:
            return

        # stopped before loading: stop again once the assemblies are loaded, to set breakpoints by method
        r = c.request(CHANGE_CONDITIONS, struct.pack("<II", SOURCE_LEVEL_DEBUGGING, 0))
        ok = r and r[0] and install(c, bp(BP_ASSEMBLIES_LOADED)) and resume(c)
        hit = wait_hit(c) if ok else None
        check("assemblies_loaded", hit and hit["flags"] & BP_ASSEMBLIES_LOADED, str(hit))
        r = c.request(ASSEMBLIES)
        asm = 0
        for i in range(len(r[1]) // 4 if r and r[0] else 0):
            rr = c.request(RESOLVE_ASSEMBLY, r[1][i * 4:i * 4 + 4])
            if rr and rr[0] and cstr(rr[1][12:]) == "nfdebug":
                asm = u32(r[1], i * 4)
        md = {name: asm | info["index"] for name, info in methods.items()}
        brk, nxt, thr = lines["break"], lines["next"], lines["thread"]

        ok = install(c, bp(BP_HARD, md=md[brk[0]], ip=brk[1], bp_id=2),
                     bp(BP_HARD, md=md[thr[0]], ip=thr[1], bp_id=3)) and resume(c)
        hit = wait_hit(c) if ok else None
        check("breakpoint", hit and hit["flags"] & BP_HARD and (hit["md"], hit["ip"]) == (md[brk[0]], brk[1]),
              str(hit))
        if not hit:
            return
        pid, depth = hit["pid"], hit["depth"]

        # frames come outermost first, and a frame's depth is its index there (the hit's depth)
        r = c.request(THREAD_STACK, struct.pack("<I", pid))
        frames = [struct.unpack_from("<II", r[1], 12 + 8 * i) for i in range(u32(r[1]) or 0)] if r and r[0] else []
        check("stack", [f[0] for f in frames] == [md["Main"], md["Compute"]] and frames[depth][1] == brk[1],
              f"{len(frames)} frames: {[(hex(m), ip) for m, ip in frames]}")

        loc = methods["Compute"]["locals"]
        total = as_int(stack_value(c, pid, ARGUMENT, 0, depth), 8)
        check("argument", total == TOTAL, f"total={total} (want {TOTAL})")
        squares = as_int(stack_value(c, pid, LOCAL, loc["squares"], depth))
        check("local", squares == SQUARES, f"squares={squares} (want {SQUARES})")

        # a string longer than a value carries: the rest is read through its window
        banner = stack_value(c, pid, LOCAL, loc["banner"], depth)
        text = None
        if banner and banner["bytes"] == len(BANNER):
            r = c.request(READ_MEMORY, struct.pack("<II", banner["chars"], banner["bytes"]))
            text = r[1][4:4 + banner["bytes"]].decode("ascii", "replace") if r and r[0] and u32(r[1]) == 1 else None
        check("long_string", text == BANNER, f"bytes={banner and banner['bytes']} window=0x{(banner or {}).get('chars', 0):X}")

        # what the stock host shows for it: the preview, marked as cut
        def preview(v):
            return v["builtin"].split(b"\0", 1)[0].decode("utf-8", "replace") if v else None

        shown = preview(banner)
        check("long_string_preview", shown == "q" * 124 + "…", repr(shown))
        accents = stack_value(c, pid, LOCAL, loc["accents"], depth)
        shown = preview(accents)
        check("long_string_preview_utf8", accents and accents["bytes"] == len(ACCENTS.encode()) and
              shown == "q" + "é" * 61 + "…" and len(accents["builtin"].split(b"\0", 1)[0]) <= PREVIEW_BYTES,
              f"bytes={accents and accents['bytes']} {shown!r}")
        fits, over = (stack_value(c, pid, LOCAL, loc[n], depth) for n in ("fits", "over"))
        check("preview_127_uncut", fits and fits["bytes"] == PREVIEW_BYTES and preview(fits) == "f" * PREVIEW_BYTES,
              f"bytes={fits and fits['bytes']} {preview(fits)!r}")
        check("preview_128_cut", over and over["bytes"] == PREVIEW_BYTES + 1 and preview(over) == "o" * 124 + "…",
              f"bytes={over and over['bytes']} {preview(over)!r}")

        # handles: one this stop issued works; one made up doesn't
        issued = value(c, VALUE_GET_BLOCK, struct.pack("<I", banner["ref"])) if banner else None
        made_up = value(c, VALUE_GET_BLOCK, struct.pack("<I", (banner["ref"] + 64) if banner else 64))
        check("handle_issued", issued is not None and issued["bytes"] == len(BANNER))
        check("handle_made_up_refused", made_up is None)

        # a field of an object, and the slot just past its last field (Pair has two: offsets 1 and 2)
        pair = stack_value(c, pid, LOCAL, loc["pair"], depth)
        field = value(c, VALUE_GET_FIELD, struct.pack("<III", pair["ref"], 1, 0)) if pair else None
        past = value(c, VALUE_GET_FIELD, struct.pack("<III", pair["ref"], 3, 0)) if pair else None
        check("field", as_int(field) == 3, f"A={as_int(field)}")
        check("field_out_of_range_refused", pair is not None and past is None)

        # step over the line: stop where it ends, at the same depth
        ok = install(c, bp(BP_STEP_OVER, pid=pid, depth=depth, ip_start=brk[1], ip_end=brk[2], bp_id=4),
                     bp(BP_HARD, md=md[thr[0]], ip=thr[1], bp_id=3)) and resume(c)
        hit = wait_hit(c) if ok else None
        check("step_over", hit and hit["flags"] & BP_STEP_OVER and (hit["md"], hit["ip"]) == (md[nxt[0]], nxt[1]),
              str(hit))

        # what the previous stop issued has lapsed
        stale = value(c, VALUE_GET_BLOCK, struct.pack("<I", banner["ref"])) if banner else None
        r = c.request(READ_MEMORY, struct.pack("<II", banner["chars"], 16)) if banner else None
        check("handle_stale_refused", banner and stale is None)
        check("string_window_stale_refused", r and r[0] and u32(r[1]) == PERMISSION_DENIED)
        answer = as_int(stack_value(c, pid, LOCAL, loc["answer"], depth))
        check("local_after_step", answer == ANSWER, f"answer={answer} (want {ANSWER})")

        ok = install(c, bp(BP_HARD, md=md[thr[0]], ip=thr[1], bp_id=3)) and resume(c)
        hit = wait_hit(c) if ok else None
        check("thread_breakpoint", hit and (hit["md"], hit["ip"]) == (md[thr[0]], thr[1]) and hit["pid"] != pid,
              str(hit))
        doubled = (as_int(stack_value(c, hit["pid"], LOCAL, methods["Work"]["locals"]["doubled"], hit["depth"]))
                   if hit else None)
        check("thread_local", doubled == 2 * ANSWER, f"doubled={doubled} (want {2 * ANSWER})")

        ok = install(c) and resume(c)
        check("resume_to_end", ok and c.wait_text(rf"\[DBGT\] main done ticks=24 result={ANSWER}", 60))
    finally:
        if c:
            c.close()
        tunnel.terminate()
        code = run.finish(30)
        check("source_exit", code == 0, f"exit={code}")


CRC_TABLE = []
for _n in range(256):
    _c = _n << 24
    for _ in range(8):
        _c = ((_c << 1) ^ 0x04C11DB7 if _c & 0x80000000 else _c << 1) & 0xFFFFFFFF
    CRC_TABLE.append(_c)


def crc32(data, crc=0):
    """SUPPORT_ComputeCRC (src/CLR/Core/nanoSupport_CRC32.c): CRC-32, MSB first, no reflection, seed 0."""
    for b in data:
        crc = CRC_TABLE[((crc >> 24) ^ b) & 0xFF] ^ ((crc << 8) & 0xFFFFFFFF)
    return crc


def deploy(a, remote, check, work):
    """Deploy the QCLR_DEPLOYED build over the wire protocol as nf-debugger does (Engine.DeploymentExecuteIncremental):
    the flash sector map, erase every deployment block, write, CRC-check, ClrOnly reboot (task 0010 step 3). The
    command-line program (QCLR_IPC) runs first and leaves a named QNX channel open; the deploy happens while it runs or
    after it ended (--debug-after-exit), and the deployed build, replacing mscorlib, QClr.Qnx and nfdebug, must attach
    the same name: the reboot released it."""
    run = Run(remote, "deploy",
              f"--debug-listen unix:{SOCKET} --wait-for-debugger --debug-after-exit --deploy-size {DEPLOY_MIB}", work,
              a.timeout, a.env, "mscorlib.pe QClr.Qnx.pe nfdebug-ipc.pe")
    if not check("deploy_listening", run.wait_for(r"^Debugger listening on unix:", 30)):
        run.finish(5)
        return
    tunnel = remote.tunnel(a.port, SOCKET)
    c = None
    try:
        c = connect(a.port, check, "deploy")
        if not c:
            return

        ok = resume(c) and c.wait_text(r"\[DBGT\] channel attached", 30)
        check("program_holds_channel", ok, c.all_text()[-200:])

        r = c.request(FLASH_SECTOR_MAP)
        sectors = [struct.unpack_from("<IIII", r[1], 16 * i) for i in range(len(r[1]) // 16)] if r and r[0] else []
        region = [s for s in sectors if s[3] & 0xF0 == 0x50]  # c_MEMORY_USAGE_DEPLOYMENT
        start, blocks, block_size = region[0][:3] if region else (0, 0, 0)
        check("flash_sector_map", len(region) == 1 and start == 0 and blocks * block_size == DEPLOY_MIB << 20,
              f"{[tuple(hex(v) for v in s) for s in sectors]}")
        if not region:
            return

        # outside the region is RAM, which stays refused, and so is a range that runs past its end
        end = blocks * block_size
        r = c.request(WRITE_MEMORY, struct.pack("<II", end, 4) + b"\0" * 4)
        check("write_outside_region_refused", r and r[0] and u32(r[1]) == PERMISSION_DENIED)
        r = c.request(WRITE_MEMORY, struct.pack("<II", end - 4, 8) + b"\0" * 8)
        check("write_across_end_refused", r and r[0] and u32(r[1]) == PERMISSION_DENIED)

        # erase must erase: dirty a block first (the region starts erased)
        dirty = c.request(WRITE_MEMORY, struct.pack("<II", start + block_size, 16) + b"\0" * 16)
        r = c.request(CHECK_MEMORY, struct.pack("<II", start + block_size, block_size))
        was_dirty = r and r[0] and u32(r[1]) == crc32(b"\0" * 16 + b"\xff" * (block_size - 16))
        erased = [c.request(ERASE_MEMORY, struct.pack("<II", start + i * block_size, block_size)) for i in range(blocks)]
        r = c.request(CHECK_MEMORY, struct.pack("<II", start + block_size, block_size))
        check("erase", dirty and dirty[0] and was_dirty and r and r[0] and u32(r[1]) == crc32(b"\xff" * block_size) and
              all(e and e[0] and u32(e[1]) == ACCESS_NO_ERROR for e in erased), f"{blocks} blocks")

        blob = b"".join(p.read_bytes() for p in (a.corelib / "mscorlib.pe", work / "qnx" / "QClr.Qnx.pe",
                                                 work / "deployed" / "nfdebug.pe"))
        written = []
        for offset in range(0, len(blob), WRITE_CHUNK):
            chunk = blob[offset:offset + WRITE_CHUNK]
            written.append(c.request(WRITE_MEMORY, struct.pack("<II", start + offset, len(chunk)) + chunk))
        check("write", all(w and w[0] and u32(w[1]) == ACCESS_NO_ERROR for w in written), f"{len(blob)} bytes")
        r = c.request(CHECK_MEMORY, struct.pack("<II", start, len(blob)))
        check("check_memory", r and r[0] and u32(r[1]) == crc32(blob),
              f"device=0x{u32(r[1]) if r and r[0] else 0:08X} host=0x{crc32(blob):08X}")

        # The CLR restarts in this process, keeps the connection and announces itself with a Ping. Older Pings
        # (discovery at the first start) must not count.
        with c.cond:
            c.events = [e for e in c.events if e[0] != PING]
        r = c.request(REBOOT, struct.pack("<I", REBOOT_CLR_ONLY | REBOOT_WAIT_FOR_DEBUGGER))
        ping = c.wait_event(PING, 30) if r and r[0] else None
        check("reboot_clr_only", ping is not None)
        r = c.request(PING, struct.pack("<II", PING_SOURCE_HOST, PING_STOP))
        ok = r and r[0] and resume(c)
        check("deployed_runs", ok and c.wait_text(r"\[DBGT\] deployed build", 30) and
              c.wait_text(rf"\[DBGT\] main done ticks=24 result={ANSWER}", 60))
        # attached twice: the first program's channel name was released by the reboot
        check("channel_released", c.all_text().count("[DBGT] channel attached") == 2)
        out = run.output()
        check("deployed_replaces",
              all(f"{name}: the deployed assembly replaces" in out for name in ("mscorlib", "QClr.Qnx", "nfdebug")))

        # --debug-after-exit keeps the process: a plain reboot ends it
        r = c.request(REBOOT, struct.pack("<I", 0))
        check("deploy_reboot_exits", r and r[0])
    finally:
        if c:
            c.close()
        tunnel.terminate()
        code = run.finish(30)
        check("deploy_exit", code == 0 and "[DBGT] deployed build" in run.output(), f"exit={code}")


def reboot(a, remote, check, work):
    run = Run(remote, "reboot", f"--debug-listen unix:{SOCKET} --wait-for-debugger", work, a.timeout, a.env)
    if not check("reboot_listening", run.wait_for(r"^Debugger listening on unix:", 30)):
        run.finish(5)
        return
    tunnel = remote.tunnel(a.port, SOCKET)
    try:
        c = connect(a.port, check, "reboot")
        if c:
            r = c.request(REBOOT, struct.pack("<I", 0))
            check("reboot_reply", r and r[0])
            c.close()
    finally:
        tunnel.terminate()
    code = run.finish(30)
    check("reboot_exits", code == 0 and "[DBGT]" not in run.output(), f"exit={code}")


def tcp(a, remote, check, work):
    port = a.port + 1
    run = Run(remote, "tcp", f"--debug-listen 127.0.0.1:{port} --wait-for-debugger", work, a.timeout, a.env)
    if not check("tcp_listening", run.wait_for(r"^Debugger listening on 127\.0\.0\.1:", 30)):
        run.finish(5)
        return
    lines = [l for l in remote.run("sockstat -l -P tcp").stdout.splitlines() if f":{port}" in l]
    # also shows that SOCKSTAT_NAME finds the runner, so the session scenario's no_tcp_listener means something
    check("tcp_loopback_only", lines and all("127.0.0.1:" in l and SOCKSTAT_NAME in l for l in lines),
          "; ".join(lines))
    tunnel = remote.tunnel(a.port, f"127.0.0.1:{port}")
    try:
        c = connect(a.port, check, "tcp")
        if c:
            result = authenticate(c, b"")
            check("tcp_authenticate_open", result == AUTH_OK, f"result={result} (no --debug-token-file)")
            r = c.request(CHANGE_CONDITIONS, struct.pack("<II", 0, STOPPED))
            check("tcp_runs_to_end", r and r[0] and c.wait_text(r"\[DBGT\] main done ticks=24", 60))
            c.close()
    finally:
        tunnel.terminate()
    code = run.finish(30)
    check("tcp_exit", code == 0, f"exit={code}")


def token(a, remote, check, work):
    secret = secrets.token_hex(16).encode()
    # on stdin, so the token never shows in the target's process list
    if remote.run(f"umask 077 && cat > {TOKEN_FILE}", stdin=secret.decode()).returncode:
        check("token_file", False)
        return
    port = a.port + 1
    run = Run(remote, "token", f"--debug-listen 127.0.0.1:{port} --debug-token-file {TOKEN_FILE} --wait-for-debugger",
              work, a.timeout, a.env)
    if not check("token_listening", run.wait_for(r"^Debugger listening on 127\.0\.0\.1:\d+ \(token required\)$", 30)):
        run.finish(5)
        return
    tunnel = remote.tunnel(a.port, f"127.0.0.1:{port}")
    c = None
    try:
        c = connect(a.port, check, "token")  # Ping needs no token
        if not c:
            return
        r = c.request(TARGET_INFO)
        check("token_gates_commands", r is not None and not r[0], "no reply" if r is None else f"ack={int(r[0])}")
        # a Ping that doesn't ask to stop would start a program held by --wait-for-debugger: not before authenticating,
        # whether it comes as a request or as a reply (Monitor_Ping handles both)
        r = c.request(PING, struct.pack("<II", PING_SOURCE_HOST, 0))
        c.send(PING, struct.pack("<II", 0, 0), flags=F_REPLY)
        time.sleep(2)
        check("token_ping_keeps_program_held", r and r[0] and "[DBGT]" not in run.output())
        result = authenticate(c, b"not-the-token")
        check("token_wrong", result == AUTH_FAILED, f"result={result}")
        result = authenticate(c, secret)
        r = c.request(TARGET_INFO)
        check("token_right", result == AUTH_OK and r and r[0], f"result={result}")
        c.close()

        # a new connection is a new session; two wrong tokens on it...
        c = connect(a.port, check, "token_again")
        if not c:
            return
        r = c.request(TARGET_INFO)
        check("token_new_session_gated", r is not None and not r[0])
        results = [authenticate(c, b"wrong") for _ in range(2)]
        c.close()

        # ...and one on the next is the third in a row: reconnecting doesn't reset the count. The client is dropped,
        # and the next one is refused for a second.
        c = connect(a.port, check, "token_third")
        if not c:
            return
        results.append(authenticate(c, b"wrong"))
        with c.cond:
            closed = c.cond.wait_for(lambda: c.closed, 5)
        check("token_dropped_across_connections", results == [AUTH_FAILED] * 3 and closed, f"results={results}")
        c.close()
        probe = Client(a.port)
        r = probe.request(PING, struct.pack("<II", PING_SOURCE_HOST, PING_STOP), timeout=3)
        probe.close()
        check("token_hold_off", r is None and run.wait_for(r"^debugger: client refused \(hold-off\)$", 3),
              "" if r is None else "a client was accepted at once")
        time.sleep(1.5)

        # three wrong tokens on one connection: upstream's own count says so in the third reply
        c = connect(a.port, check, "token_fourth")
        if not c:
            return
        results = [authenticate(c, b"wrong") for _ in range(3)]
        with c.cond:
            closed = c.cond.wait_for(lambda: c.closed, 5)
        check("token_dropped_in_session", results == [AUTH_FAILED, AUTH_FAILED, AUTH_DROPPED] and closed,
              f"results={results}")
        c.close()
        time.sleep(1.5)

        c = connect(a.port, check, "token_after_hold_off")
        if c:
            result = authenticate(c, secret)
            r = c.request(CHANGE_CONDITIONS, struct.pack("<II", 0, STOPPED))
            check("token_runs_to_end", result == AUTH_OK and r and r[0] and
                  c.wait_text(r"\[DBGT\] main done ticks=24", 60), f"result={result}")
    finally:
        if c:
            c.close()
        tunnel.terminate()
        code = run.finish(30)
        check("token_exit", code == 0, f"exit={code}")
        remote.run(f"rm -f {TOKEN_FILE}")


def assembly(c, name):
    """The assembly's index as the CLR reports it (the high byte of its method indexes), or 0."""
    r = c.request(ASSEMBLIES)
    for i in range(len(r[1]) // 4 if r and r[0] else 0):
        rr = c.request(RESOLVE_ASSEMBLY, r[1][i * 4:i * 4 + 4])
        if rr and rr[0] and cstr(rr[1][12:]) == name:
            return u32(r[1], i * 4)
    return 0


def thread_frames(c, pid):
    """(method, IP) of each frame, outermost first."""
    r = c.request(THREAD_STACK, struct.pack("<I", pid))
    return [struct.unpack_from("<II", r[1], 12 + 8 * i) for i in range(u32(r[1]) or 0)] if r and r[0] else []


def stepping(a, remote, check, work, syms):
    """Steps as Visual Studio builds them (task 0014): into and out of a method nanoCLR inlines when no debugger steps
    (the transport turns inlining off under source-level debugging), and Just My Code through mscorlib, out to a static
    method that SetJMC's assembly marking must include."""
    run = Run(remote, "stepping", f"--debug-listen unix:{SOCKET} --wait-for-debugger", work, a.timeout, a.env)
    if not check("stepping_listening", run.wait_for(r"^Debugger listening on unix:", 30)):
        run.finish(5)
        return
    lines, methods = syms["lines"], syms["methods"]
    tunnel = remote.tunnel(a.port, SOCKET)
    c = None
    try:
        c = connect(a.port, check, "stepping")
        if not c:
            return
        r = c.request(CHANGE_CONDITIONS, struct.pack("<II", SOURCE_LEVEL_DEBUGGING, 0))
        ok = r and r[0] and install(c, bp(BP_ASSEMBLIES_LOADED)) and resume(c)
        hit = wait_hit(c) if ok else None
        if not check("stepping_assemblies_loaded", hit and hit["flags"] & BP_ASSEMBLIES_LOADED, str(hit)):
            return
        asm = assembly(c, "nfdebug")
        md = {name: asm | info["index"] for name, info in methods.items()}
        inline, jmc, after = lines["inline"], lines["jmc"], lines["after-jmc"]
        # a step that runs on past where it should stop ends here instead
        guard = bp(BP_HARD, md=md[after[0]], ip=after[1], bp_id=3)
        ends = BP_STEP_OUT | BP_THREAD_TERMINATED  # every step ends on a return, as Visual Studio's do

        ok = install(c, bp(BP_HARD, md=md[inline[0]], ip=inline[1], bp_id=2), guard) and resume(c)
        hit = wait_hit(c) if ok else None
        if not check("stepping_breakpoint", hit and (hit["md"], hit["ip"]) == (md[inline[0]], inline[1]), str(hit)):
            return
        pid, depth = hit["pid"], hit["depth"]

        # into Pair.Sum: a frame of its own
        ok = install(c, bp(BP_STEP_IN | BP_STEP_OVER | ends, pid=pid, depth=depth, ip_start=inline[1],
                           ip_end=inline[2], bp_id=4), guard) and resume(c)
        hit = wait_hit(c) if ok else None
        check("step_in_inlinable", hit and hit["flags"] & BP_STEP_IN and hit["md"] == md["Sum"] and
              hit["depth"] == depth + 1, str(hit))
        frames = [f[0] for f in thread_frames(c, pid)]
        check("step_in_inlinable_stack", frames[-2:] == [md["SumOf"], md["Sum"]], str([hex(f) for f in frames]))

        # out of it, back in SumOf where the call returns; inlined, the stop named Steps (SumOf's caller) while the
        # thread was still in SumOf
        if hit:
            ok = install(c, bp(ends, pid=pid, depth=hit["depth"], bp_id=5), guard) and resume(c)
            hit = wait_hit(c) if ok else None
        check("step_out_of_inlinable", hit and hit["flags"] & BP_STEP_OUT and hit["md"] == md["SumOf"] and
              hit["depth"] == depth, str(hit))

        ok = install(c, bp(BP_HARD, md=md[jmc[0]], ip=jmc[1], bp_id=6), guard) and resume(c)
        hit = wait_hit(c) if ok else None
        if not check("jmc_breakpoint", hit and (hit["md"], hit["ip"]) == (md[jmc[0]], jmc[1]), str(hit)):
            return
        depth = hit["depth"]  # Steps'

        # the app's assembly is the user's code; mscorlib's Object.Equals, which calls Pair.Equals, isn't
        r = c.request(INFO_SET_JMC, struct.pack("<III", 1, REFLECTION_ASSEMBLY, asm))
        check("jmc_mark_assembly", r and r[0])
        ok = install(c, bp(BP_STEP_IN | BP_STEP_OVER | ends | BP_STEP_JMC, pid=pid, depth=depth, ip_start=jmc[1],
                           ip_end=jmc[2], bp_id=7), guard) and resume(c)
        hit = wait_hit(c) if ok else None
        check("jmc_step_in_through_mscorlib", hit and hit["flags"] & BP_STEP_IN and hit["md"] == md["Equals"] and
              hit["depth"] == depth + 2, str(hit))

        # out past mscorlib's frame to Steps; left unmarked, the step ran on to the guard
        if hit:
            ok = install(c, bp(ends | BP_STEP_JMC, pid=pid, depth=hit["depth"], bp_id=8), guard) and resume(c)
            hit = wait_hit(c) if ok else None
        check("jmc_step_out_to_static", hit and hit["flags"] & BP_STEP_OUT and hit["md"] == md["Steps"] and
              hit["depth"] == depth, str(hit))

        ok = install(c) and resume(c)
        check("stepping_runs_to_end", ok and c.wait_text(r"\[DBGT\] steps 11\b", 30) and
              c.wait_text(rf"\[DBGT\] main done ticks=24 result={ANSWER}", 60))
    finally:
        if c:
            c.close()
        tunnel.terminate()
        code = run.finish(30)
        check("stepping_exit", code == 0, f"exit={code}")


def attach(a, remote, check, work):
    """--debug-attach-timeout: with nobody attached, or only a client with a wrong token, the run ends with exit 1;
    an authenticated debugger stops the timer."""
    secret = secrets.token_hex(16).encode()
    if remote.run(f"umask 077 && cat > {TOKEN_FILE}", stdin=secret.decode()).returncode:
        check("attach_token_file", False)
        return
    port = a.port + 1

    def flags(seconds):
        return (f"--debug-listen 127.0.0.1:{port} --debug-token-file {TOKEN_FILE} --wait-for-debugger "
                f"--debug-attach-timeout {seconds}")

    def gone(seconds):
        return rf"^debugger: no debugger attached within {seconds} s; exiting$"

    # long enough for the tunnel and a client to come up first
    slow = 12
    try:
        start = time.time()
        run = Run(remote, "attach_none", flags(3), work, a.timeout, a.env)
        code = run.finish(30)
        out = run.output()
        check("attach_timeout_ends_run", code == 1 and re.search(gone(3), out, re.M) and "[DBGT]" not in out and
              time.time() - start >= 3, f"exit={code}")

        # a Ping and a wrong token don't count
        run = Run(remote, "attach_wrong", flags(slow), work, a.timeout, a.env)
        tunnel = None
        if check("attach_wrong_listening", run.wait_for(r"^Debugger listening on 127\.0\.0\.1:", 30)):
            tunnel = remote.tunnel(a.port, f"127.0.0.1:{port}")
            c = connect(a.port, check, "attach_wrong")
            result = authenticate(c, b"wrong") if c else None
            code = run.finish(slow + 30)
            check("attach_wrong_token_ends_run", result == AUTH_FAILED and code == 1 and
                  re.search(gone(slow), run.output(), re.M), f"result={result} exit={code}")
            if c:
                c.close()
        else:
            run.finish(5)
        if tunnel:
            tunnel.terminate()

        # authenticated: still held past the timeout, then runs to its end when resumed
        run = Run(remote, "attach_ok", flags(slow), work, a.timeout, a.env)
        tunnel = c = None
        try:
            if not check("attach_ok_listening", run.wait_for(r"^Debugger listening on 127\.0\.0\.1:", 30)):
                return
            start = time.time()  # the runner's timer started a little earlier
            tunnel = remote.tunnel(a.port, f"127.0.0.1:{port}")
            c = connect(a.port, check, "attach_ok")
            result = authenticate(c, secret) if c else None
            time.sleep(max(0.0, start + slow + 3 - time.time()))
            out = run.output()
            check("attach_ok_held_past_timeout", result == AUTH_OK and "[exit" not in out and
                  not re.search(gone(slow), out, re.M), f"result={result}")
            r = c.request(CHANGE_CONDITIONS, struct.pack("<II", 0, STOPPED)) if c else None
            check("attach_ok_runs_to_end", r and r[0] and c.wait_text(r"\[DBGT\] main done ticks=24", 60))
        finally:
            if c:
                c.close()
            if tunnel:
                tunnel.terminate()
            code = run.finish(30)
            check("attach_ok_exit", code == 0, f"exit={code}")

        # no token (the Unix socket): a Ping without the stop flag releases the held program, and that counts as
        # attached too; --debug-after-exit keeps the runner past the timeout after the program ends
        run = Run(remote, "attach_ping", f"--debug-listen unix:{SOCKET} --wait-for-debugger --debug-after-exit "
                                         f"--debug-attach-timeout {slow}", work, a.timeout, a.env)
        tunnel = c = None
        try:
            if not check("attach_ping_listening", run.wait_for(r"^Debugger listening on unix:", 30)):
                return
            start = time.time()
            tunnel = remote.tunnel(a.port, SOCKET)
            c = connect(a.port, check, "attach_ping")  # its Ping keeps the program held
            r = c.request(PING, struct.pack("<II", PING_SOURCE_HOST, 0)) if c else None
            ran = r and r[0] and run.wait_for(r"\[DBGT\] main done ticks=24", 60)
            time.sleep(max(0.0, start + slow + 3 - time.time()))
            out = run.output()
            check("attach_ping_release_survives_timeout", ran and "[exit" not in out and
                  not re.search(gone(slow), out, re.M), "the program didn't run" if not ran else "")
            r = c.request(REBOOT, struct.pack("<I", 0)) if c else None
            check("attach_ping_reboot", r and r[0])
        finally:
            if c:
                c.close()
            if tunnel:
                tunnel.terminate()
            code = run.finish(30)
            check("attach_ping_exit", code == 0, f"exit={code}")
    finally:
        remote.run(f"rm -f {TOKEN_FILE}")


def refused(a, remote, check, work):
    open_token = f"{REMOTE}/token-readable"
    remote.run(f"printf %s abc > {open_token} && chmod 644 {open_token}")
    for name, flags, message in (
            ("refused_remote_bind", f"--debug-listen 0.0.0.0:{a.port + 1}", "not a loopback address"),
            ("refused_wait_without_listen", "--wait-for-debugger", "need --debug-listen"),
            # /tmp is writable by everyone (and a symbolic link on some images)
            ("refused_shared_directory", "--debug-listen unix:/tmp/qclr-dbg-shared.sock",
             "the socket's directory must belong"),
            ("refused_token_unix", f"--debug-listen unix:{SOCKET} --debug-token-file {open_token}",
             "applies to a TCP endpoint"),
            ("refused_token_readable", f"--debug-listen 127.0.0.1:{a.port + 1} --debug-token-file {open_token}",
             "readable by no one else"),
            ("refused_attach_timeout_without_wait", f"--debug-listen unix:{SOCKET} --debug-attach-timeout 3",
             "needs --wait-for-debugger"),
            ("refused_attach_timeout_zero", f"--debug-listen unix:{SOCKET} --wait-for-debugger --debug-attach-timeout 0",
             "from 1 to 86400")):
        run = Run(remote, name, flags, work, 30, a.env)
        code = run.finish(60)
        check(name, code not in (0, None) and message in run.output() and "Ready." not in run.output(),
              f"exit={code}")
    remote.run(f"rm -f {open_token}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--nanoclr", required=True)
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--mdp", type=Path, default=DEFAULT_MDP)
    ap.add_argument("--work", type=Path, default=Path.home() / "AppData" / "Local" / "Temp" / "qclr-nfdebug")
    ap.add_argument("--port", type=int, default=55570, help="local tunnel port; the TCP scenario's target port is +1")
    ap.add_argument("--timeout", type=int, default=180)
    ap.add_argument("--env", action="append", default=[])
    a = ap.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        fail("--host: a host name or address")
    if bad := [e for e in a.env if not ENV.fullmatch(e)]:
        fail(f"--env {bad[0]!r} is not NANOCLR_NAME=VALUE")
    if not 1024 <= a.port < 65535:
        fail("--port: 1024-65534")
    work = a.work.resolve()
    if work == REPO or REPO in work.parents:
        fail("--work must be outside the repository")
    build_dir = BUILDS / a.nanoclr if NAME.fullmatch(a.nanoclr) else Path(a.nanoclr)
    runner, lib = build_dir / "bin" / RUNNER, build_dir / "lib" / "nanoFramework.nanoCLR.so"
    if not runner.is_file() or not lib.is_file():
        fail(f"{build_dir} has no bin/{RUNNER} and lib/nanoFramework.nanoCLR.so")

    a.build_dir = build_dir
    pes = build(a, work)
    syms = symbols(work)
    print("built: " + ", ".join(f"{p.name} ({p.stat().st_size} bytes)" for p in pes) +
          "; lines: " + ", ".join(f"{k}={v[0]}@{v[1]}" for k, v in syms["lines"].items()), flush=True)

    remote = Remote(a)
    q = shlex.quote(REMOTE)
    # the socket's directory must belong to root and be writable by it only
    # mkdir without -p: if someone recreates the folder between rm and mkdir, the run stops instead of using theirs
    if remote.run(f"rm -rf {q} && mkdir -m 700 {q} && mkdir {q}/lib && mkdir -m 700 {q}/run").returncode:
        fail("cannot create the remote folder")
    for files, dest in (([runner], REMOTE), ([lib], f"{REMOTE}/lib"), (pes, REMOTE)):
        # Copied one folder at a time from each file's own folder: scp reads the "D:" of a Windows path as a host.
        for f in files:
            if subprocess.run(["scp", "-q", *remote.ssh, f.name, f"{remote.target}:{dest}/"], cwd=f.parent,
                              timeout=300).returncode:
                fail(f"scp of {f} failed")
    if remote.run(f"chmod +x {q}/{RUNNER}").returncode:
        fail("cannot make the runner executable")

    check = Checks()
    for scenario in (session, source, stepping, deploy, reboot, tcp, token, attach, refused):
        try:
            scenario(a, remote, check, work, *([syms] if scenario in (source, stepping) else []))
        except Exception as e:  # a crashed scenario fails, the others still run
            check(f"{scenario.__name__}_completed", False, repr(e))
        # the scenario's runners only: those run from this test's folder, never other programs of the same name
        remote.run(qnx_procs.kill_from("TERM", REMOTE), timeout=30)

    expected = 141  # session 42, source 24, stepping 13, deploy 15, reboot 4, tcp 6, token 16, attach 14, refused 7
    passed = sum(ok for _, ok in check.results)
    print(f"[DBG] summary pass={passed} fail={len(check.results) - passed} expected={expected}")
    print(f"output: {work}")
    sys.exit(0 if passed == len(check.results) == expected else 1)


if __name__ == "__main__":
    main()
