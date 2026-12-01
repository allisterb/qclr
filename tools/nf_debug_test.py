"""Check nanoCLR's debugger over the wire protocol on a QNX target (task 0010, step 1).

Usage: python -I tools/nf_debug_test.py --host HOST --known-hosts FILE --nanoclr BUILD [--arch x86_64|aarch64]
                                        [--corelib DIR] [--mdp DLL] [--work DIR] [--identity KEY] [--port N]
                                        [--timeout S] [--env NANOCLR_NAME=VALUE ...]

Builds tests/nfdebug/DebugTarget.cs against nanoFramework's mscorlib.dll with Roslyn and converts it with the .NET 10
MetadataProcessor, copies a posix nanoCLR build made with NANO_POSIX_ENABLE_DEBUGGER=ON (--nanoclr: a directory with
bin/ and lib/, or a build name under ext/nf-interpreter/build) to /tmp/qclr-dbg on the target, and runs it in four
scenarios, talking the nanoFramework wire protocol through an SSH tunnel (ssh -L, local port --port) that checks the
pinned host key:

  session  --debug-listen unix:/tmp/qclr-dbg/run/dbg.sock --wait-for-debugger: the socket is mode 0600 and no TCP
           port is open; a client that connects and leaves does not start the program; Ping, TargetInfo, every
           QueryCLRCapabilities sub-query, assemblies; the refused commands
           (Monitor_Execute, RAM read/write/erase/check, an oversized write, the configuration and storage
           operations, UpgradeToSsl, Execution_Allocate, Stack_SetIP, Messaging_Send; those the transport's gate
           refuses must also be in its stderr log) and Execution_BasePtr = 0; a second client
           is refused; resume, forwarded Debug.WriteLine text, Thread_List; stop, and the program stays stopped;
           disconnect while stopped, and the program runs to its end.
  reboot   a plain Monitor_Reboot ends the process before the program runs.
  tcp      --debug-listen 127.0.0.1:PORT+1: it listens on loopback only, and the program runs to its end connected.
  refused  --debug-listen 0.0.0.0:..., --wait-for-debugger without --debug-listen, and a Unix socket in /tmp
           (writable by everyone), are rejected at startup.

Prints a "[DBG] check name=... ok=0|1" line per check and saves every run's output under --work. Exits 1 unless every
check passed (a check that did not run counts as failed).
"""
import argparse, re, shlex, socket, struct, subprocess, sys, threading, time, xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
FORK = REPO / "ext" / "nf-interpreter"
BUILDS = FORK / "build"
TEST = REPO / "tests" / "nfdebug" / "DebugTarget.cs"
DEFAULT_CORELIB = Path("D:/qflat-runtime-build/packages/corelibrary-2.0.0-preview.67/lib/netnano1.0")
DEFAULT_MDP = (FORK.parent / "metadata-processor" / "MetadataProcessor.Console.Net" / "bin" / "Release" / "net10.0"
               / "nanoFramework.Tools.MetadataProcessor.dll")
REMOTE = "/tmp/qclr-dbg"
SOCKET = f"{REMOTE}/run/dbg.sock"
RUNNER = "nanoFramework.nanoCLR.test"
SOCKSTAT_NAME = RUNNER[-10:]  # sockstat keeps the last 10 characters of the command name
ENV = re.compile(r"NANOCLR_[A-Z0-9_]+=[A-Za-z0-9_.,:-]*")
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]*")

# wire protocol (src/CLR/Include/WireProtocol.h, nanoCLR_Debugging.h, nanoCLR_Messaging.h)
MARKER = b"NFPKTV1\0"
HEADER = struct.Struct("<8sIIIHHII")  # signature, crcHeader, crcData, cmd, seq, seqReply, flags, size
F_NONCRITICAL, F_REPLY, F_NACK, F_ACK = 0x0001, 0x0002, 0x4000, 0x8000
PING, MESSAGE, READ_MEMORY, WRITE_MEMORY, CHECK_MEMORY, ERASE_MEMORY, EXECUTE, REBOOT = 0, 1, 2, 3, 4, 5, 6, 7
QUERY_CONFIGURATION, STORAGE_OPERATION, CONFIGURATION_OPERATION, TARGET_INFO = 0x0F, 0x11, 0x13, 0x20
BASE_PTR, CHANGE_CONDITIONS, ALLOCATE, QUERY_CAPABILITIES = 0x20000, 0x20001, 0x20004, 0x20008
THREAD_LIST, ASSEMBLIES, RESOLVE_ASSEMBLY, UPGRADE_TO_SSL, MESSAGING_SEND = 0x20011, 0x20040, 0x20050, 0x20069, 0x20091
STACK_SET_IP = 0x20021
PING_SOURCE_HOST, PING_SOURCE_CLR, PING_STOP = 0x00010002, 0x00010000, 0x1
STOPPED = 0x80000000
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

    def run(self, cmd, timeout=60):
        return subprocess.run(["ssh", *self.ssh, self.target, cmd], capture_output=True, text=True, encoding="utf-8",
                              errors="replace", timeout=timeout)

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

    def __init__(self, remote, name, flags, work, timeout, env):
        self.name, self.lines, self.cond = name, [], threading.Condition()
        envs = " ".join(["LD_LIBRARY_PATH=lib", *env])
        cmd = (f"cd {REMOTE} && {envs} timeout -s KILL {timeout} ./{RUNNER} {flags} mscorlib.pe nfdebug.pe 2>&1;"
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
    mscorlib = a.corelib / "mscorlib.dll"
    for f in (mscorlib, a.corelib / "mscorlib.pe", a.mdp, TEST):
        if not f.is_file():
            fail(f"missing {f}")
    test = work / "test"
    test.mkdir(parents=True, exist_ok=True)
    proj = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = dict(OutputType="Exe", TargetFramework="net10.0", AssemblyName="nfdebug", NoStdLib="true", NoConfig="true",
                 DisableImplicitFrameworkReferences="true", GenerateAssemblyInfo="false",
                 GenerateTargetFrameworkAttribute="false", RuntimeMetadataVersion="v4.0.30319",
                 ImplicitUsings="disable", Nullable="disable", Optimize="false", DebugType="portable",
                 UseAppHost="false", DefineConstants="DEBUG",  # Debug.WriteLine is [Conditional("DEBUG")]
                 GenerateRuntimeConfigurationFiles="false", EnableDefaultCompileItems="false", OutDir="bin/")
    group = ET.SubElement(proj, "PropertyGroup")
    for k, v in props.items():
        ET.SubElement(group, k).text = v
    items = ET.SubElement(proj, "ItemGroup")
    ET.SubElement(items, "Compile", Include=str(TEST), Link=TEST.name)
    ET.SubElement(ET.SubElement(items, "Reference", Include="mscorlib"), "HintPath").text = str(mscorlib)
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
    r = subprocess.run(["dotnet", str(a.mdp), "-loadHints", "mscorlib", str(mscorlib), "-parse",
                        str(test / "bin" / "nfdebug.dll"), "-compile", str(pe), "false"], cwd=work,
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode or not pe.is_file():
        fail(f"metadata-processor failed (exit {r.returncode}): {(r.stdout + r.stderr).strip()[-400:]}")
    return [a.corelib / "mscorlib.pe", pe]


def cstr(b):
    return b.split(b"\0", 1)[0].decode("ascii", "replace")


def u32(data, offset=0):
    return struct.unpack_from("<I", data, offset)[0] if len(data) >= offset + 4 else None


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

        r = c.request(TARGET_INFO)
        if check("target_info_reply", r and r[0] and len(r[1]) >= 16 + 128 + 32 + 32 + 128):
            info, target, platform = cstr(r[1][16:144]), cstr(r[1][144:176]), cstr(r[1][176:208])
            check("target_info", target == "QCLR-QNX" and platform == f"QNX-{a.arch}" and "QNX" in info,
                  f"target={target!r} platform={platform!r} info={info!r}")

        caps = {}
        for sub in (1, 3, 5, 6, 7, 8, 9):
            r = c.request(QUERY_CAPABILITIES, struct.pack("<I", sub))
            caps[sub] = r[1] if r and r[0] else None
            check(f"capabilities_{sub}", caps[sub], f"{len(caps[sub] or b'')} bytes")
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
        denied("read_ram", READ_MEMORY, struct.pack("<II", 0x1000, 64))
        denied("write_ram", WRITE_MEMORY, struct.pack("<II", 0x1000, 4) + b"\0" * 4)
        denied("erase_ram", ERASE_MEMORY, struct.pack("<II", 0x1000, 64))
        nack("check_ram", CHECK_MEMORY, struct.pack("<II", 0x1000, 64), gated=False)
        nack("write_oversized", WRITE_MEMORY, struct.pack("<II", 0, 4096) + b"\0" * 16, gated=False)
        nack("stack_set_ip", STACK_SET_IP, b"\0" * 16)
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
            r = c.request(CHANGE_CONDITIONS, struct.pack("<II", 0, STOPPED))
            check("tcp_runs_to_end", r and r[0] and c.wait_text(r"\[DBGT\] main done ticks=24", 60))
            c.close()
    finally:
        tunnel.terminate()
    code = run.finish(30)
    check("tcp_exit", code == 0, f"exit={code}")


def refused(a, remote, check, work):
    for name, flags, message in (
            ("refused_remote_bind", f"--debug-listen 0.0.0.0:{a.port + 1}", "not a loopback address"),
            ("refused_wait_without_listen", "--wait-for-debugger", "need --debug-listen"),
            # /tmp is writable by everyone (and a symbolic link on some images)
            ("refused_shared_directory", "--debug-listen unix:/tmp/qclr-dbg-shared.sock",
             "the socket's directory must belong")):
        run = Run(remote, name, flags, work, 30, a.env)
        code = run.finish(60)
        check(name, code not in (0, None) and message in run.output() and "Ready." not in run.output(),
              f"exit={code}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--nanoclr", required=True)
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--corelib", type=Path, default=DEFAULT_CORELIB)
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

    pes = build(a, work)
    print("built: " + ", ".join(f"{p.name} ({p.stat().st_size} bytes)" for p in pes), flush=True)

    remote = Remote(a)
    q = shlex.quote(REMOTE)
    # the socket's directory must belong to root and be writable by it only
    if remote.run(f"rm -rf {q} && mkdir -p {q}/lib && mkdir -m 700 {q}/run").returncode:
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
    for scenario in (session, reboot, tcp, refused):
        try:
            scenario(a, remote, check, work)
        except Exception as e:  # a crashed scenario fails, the others still run
            check(f"{scenario.__name__}_completed", False, repr(e))
        remote.run("slay -f nanoFramework.nanoCLR.test", timeout=30)

    expected = 49  # session 37, reboot 4, tcp 5, refused 3
    passed = sum(ok for _, ok in check.results)
    print(f"[DBG] summary pass={passed} fail={len(check.results) - passed} expected={expected}")
    print(f"output: {work}")
    sys.exit(0 if passed == len(check.results) == expected else 1)


if __name__ == "__main__":
    main()
