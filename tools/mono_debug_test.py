"""Check Mono's soft debugger on a QNX target: breakpoints, stack, locals and arguments, stepping and threads.

Usage: python -I tools/mono_debug_test.py --host HOST --known-hosts FILE --pack DIR --libs-pack DIR [--libs-rid RID]
                                          [--arch x86_64|aarch64] [--build NAME ...] [--mode jit|interp ...]
                                          [--port N] [--out DIR] [--identity KEY]

Builds tests/monodebug/DebugTarget.cs (Debug, portable PDB) and, for each --build (default the SGen and Boehm Release
builds of --arch) and --mode, runs it through mono_qnx_run.py with --debug
--debugger-agent=transport=dt_socket,address=127.0.0.1:PORT,server=y,suspend=y,timeout=300000 (plus --interpreter for
interp). The agent has no authentication and gives whoever attaches first full control of a process running as root,
so it listens on the target's loopback only, and the client reaches it through an SSH tunnel (ssh -L, local port
PORT, default 55555) that checks the pinned host key. The tunnel's local end, 127.0.0.1:PORT on this machine, is open
to local processes for the whole run, and runs against two targets at once need different --port values. A target
nobody attaches to should exit after the agent's 5-minute timeout, and mono_qnx_run.py's 10-minute limit ends it
otherwise. A minimal client of the debugger wire protocol (the one IDEs speak: Rider's "Mono Remote", VS Code's
Mono Debug) then waits for DebugTarget's type to load, sets breakpoints on the lines marked "QCLR-DEBUG: break"
and "QCLR-DEBUG: thread", and checks that each is hit on the right thread, the stack, an argument and locals, and
that stepping over from the first lands on "QCLR-DEBUG: next". The run must end with exit code 42. Prints
"[DBG] check" lines, saves each run's output, the tunnel's log and a run.json (ext/runtime revision, hashes) under
<out>/debugtest/<timestamp>/, and exits 1 if any check failed. Needs a runtime whose build defines HAVE_GETADDRINFO
(QNX keeps it in libsocket; ext/runtime's QNX block in src/mono/CMakeLists.txt sets it): without it the agent aborts
with "No networking implementation available".
"""
import argparse, datetime, json, re, socket, struct, subprocess, sys, time
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the import below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import mono_gcbench  # noqa: E402

REPO = mono_gcbench.REPO
SOURCE = REPO / "tests" / "monodebug" / "DebugTarget.cs"
MARK = re.compile(r"//\s*QCLR-DEBUG:\s*(\w+)")
EXCLUDE = mono_gcbench.EXCLUDE + ["System.Runtime.Serialization*", "System.Formats.*", "System.IO.Packaging.dll",
                                  "System.Threading.Tasks.Dataflow.dll", "System.Collections.Immutable.dll",
                                  "System.Text.Encoding.CodePages.dll", "System.Text.Encodings.Web.dll"]
RUN_ENV = ["DOTNET_SYSTEM_TIMEZONE_INVARIANT=1"]
AGENT_TIMEOUT_MS = 300_000  # the agent exits the target if no debugger attaches within this
# DebugTarget's values at its marked lines.
TOTAL = sum(i % 7 for i in range(100_000))
SQUARES = sum(i * i for i in range(1, 11))
ANSWER = TOTAL % 1000 + SQUARES

# Wire protocol (ext/runtime/src/mono/mono/component/debugger-protocol.h; 2.67 in .NET 10).
PROTOCOL = (2, 67)
SET_VM, SET_THREAD, SET_EVENT_REQUEST, SET_FRAME, SET_METHOD, SET_TYPE, SET_EVENT = 1, 11, 15, 16, 22, 23, 64
VM_VERSION, VM_RESUME, VM_SET_PROTOCOL = 1, 4, 8
REQ_SET, REQ_CLEAR, REQ_CLEAR_BREAKPOINTS = 1, 2, 3
EV_VM_START, EV_VM_DEATH, EV_BREAKPOINT, EV_STEP, EV_TYPE_LOAD = 0, 1, 10, 11, 12
MOD_LOCATION, MOD_STEP, MOD_SOURCE_FILE = 7, 10, 12
SUSPEND_ALL, STEP_LINE, STEP_OVER = 2, 1, 1
TAG_I4, TAG_I8 = 0x08, 0x0A


def fail(msg):
    sys.exit(f"mono_debug_test: {msg}")


class Reader:
    def __init__(self, data):
        self.data, self.pos = data, 0

    def take(self, fmt):
        v = struct.unpack_from(fmt, self.data, self.pos)
        self.pos += struct.calcsize(fmt)
        return v[0] if len(v) == 1 else v

    def int(self):
        return self.take(">i")

    def byte(self):
        return self.take(">B")

    def long(self):
        return self.take(">q")

    def str(self):
        n = self.int()
        self.pos += n
        return self.data[self.pos - n:self.pos].decode()

    def value(self):
        tag = self.byte()
        return self.int() if tag == TAG_I4 else self.long() if tag == TAG_I8 else ("tag", tag)


def string(text):
    b = text.encode()
    return struct.pack(">i", len(b)) + b


class Client:
    """Just enough of the soft-debugger protocol for the checks: packets are an 11-byte big-endian header (length,
    id, flags, then command set and command, or a reply's error code) and a body; events arrive as composite packets."""

    def __init__(self, port, alive, deadline):
        # Through the SSH tunnel: until the agent listens, the tunnel accepts and then drops the connection.
        while True:
            try:
                self.sock = socket.create_connection(("127.0.0.1", port), timeout=5)
                self.sock.settimeout(120)
                if self.recv(13) != b"DWP-Handshake":
                    raise ConnectionError("no DWP handshake")
                break
            except (OSError, EOFError):
                if getattr(self, "sock", None):
                    self.sock.close()
                if not alive() or time.time() > deadline:
                    raise ConnectionError("the debugger agent never listened")
                time.sleep(1)
        self.sock.sendall(b"DWP-Handshake")
        self.next_id, self.events = 1, []

    def recv(self, n):
        data = b""
        while len(data) < n:
            chunk = self.sock.recv(n - len(data))
            if not chunk:
                raise EOFError("connection closed")
            data += chunk
        return data

    def packet(self):
        length, pid, flags, a, b = struct.unpack(">IIBBB", self.recv(11))
        body = self.recv(length - 11)
        if flags & 0x80:
            return pid, (a << 8) | b, body
        if (a, b) != (SET_EVENT, 100):
            raise ConnectionError(f"unexpected command {a}/{b} from the agent")
        self.events += parse_events(body)
        return None, None, None

    def call(self, cmd_set, cmd, data=b""):
        pid = self.next_id
        self.next_id += 1
        self.sock.sendall(struct.pack(">IIBBB", 11 + len(data), pid, 0, cmd_set, cmd) + data)
        while True:
            rid, err, body = self.packet()
            if rid == pid:
                if err:
                    raise RuntimeError(f"command {cmd_set}/{cmd} failed: error {err}")
                return Reader(body)

    def wait(self, kind):
        while True:
            for i, e in enumerate(self.events):
                if e[0] == kind:
                    return self.events.pop(i)
            self.packet()

    def request(self, kind, modifiers):
        head = bytes([kind, SUSPEND_ALL, len(modifiers)])
        return self.call(SET_EVENT_REQUEST, REQ_SET, head + b"".join(modifiers)).int()

    def resume(self):
        self.call(SET_VM, VM_RESUME)


def parse_events(body):
    r = Reader(body)
    r.byte()  # suspend policy
    events = []
    for _ in range(r.int()):
        kind, req, thread = r.byte(), r.int(), r.int()
        if kind in (EV_BREAKPOINT, EV_STEP):
            events.append((kind, req, thread, r.int(), r.long()))
        elif kind in (EV_TYPE_LOAD, EV_VM_START):
            events.append((kind, req, thread, r.int()))
        elif kind == EV_VM_DEATH:
            events.append((kind, req, thread, r.int()))
        else:
            return events + [(kind, req, thread)]  # no payload we need; stop rather than misparse the rest
    return events


def scenario(client, lines, check):
    """The breakpoint/step/thread checks against DebugTarget; returns when the target is left running to its end."""
    r = client.call(SET_VM, VM_VERSION)
    check("connect", True, f"{r.str()}, protocol {r.int()}.{r.int()}")
    client.call(SET_VM, VM_SET_PROTOCOL, struct.pack(">ii", *PROTOCOL))
    client.wait(EV_VM_START)
    req = client.request(EV_TYPE_LOAD, [bytes([MOD_SOURCE_FILE]) + struct.pack(">i", 1) + string(SOURCE.name)])
    client.resume()
    while True:  # the first type from the file should be DebugTarget; skip any other (its lambda's closure class)
        type_id = client.wait(EV_TYPE_LOAD)[3]
        r = client.call(SET_TYPE, 2, struct.pack(">i", type_id))  # Type.GetMethods (2.59+: id and token)
        methods = [r.take(">ii")[0] for _ in range(r.int())]
        names = {client.call(SET_METHOD, 1, struct.pack(">i", m)).str(): m for m in methods}  # Method.GetName
        if "Work" in names:
            break
        client.resume()
    client.call(SET_EVENT_REQUEST, REQ_CLEAR, bytes([EV_TYPE_LOAD]) + struct.pack(">i", req))

    def line_table(method):
        r = client.call(SET_METHOD, 3, struct.pack(">i", method))  # Method.GetDebugInfo
        r.int()
        for _ in range(r.int()):
            r.str(), r.take("16s")
        return [r.take(">iiiiii")[:2] for _ in range(r.int())]  # IL offset, line, file, column, end line/column

    def locals_of(method):
        r = client.call(SET_METHOD, 5, struct.pack(">i", method))  # Method.GetLocalsInfo
        for _ in range(r.int()):
            r.int(), r.int()
        n = r.int()
        [r.int() for _ in range(n)]
        names = [r.str() for _ in range(n)]
        [r.take(">ii") for _ in range(n)]
        return dict(zip(names, (r.int() for _ in range(n))))

    def frames(thread):
        r = client.call(SET_THREAD, 1, struct.pack(">iii", thread, 0, -1))  # Thread.GetFrameInfo
        return [(r.int(), r.int(), r.int(), r.byte()) for _ in range(r.int())]

    def values(thread, frame, positions):  # >= 0: local index; -1 - n: argument n
        r = client.call(SET_FRAME, 1, struct.pack(">iii", thread, frame, len(positions))
                        + b"".join(struct.pack(">i", p) for p in positions))
        return [r.value() for _ in positions]

    work, worker, main = names["Work"], names["Worker"], names["Main"]
    tables = {work: line_table(work), worker: line_table(worker)}
    il = {k: min(o for o, ln in tables[m] if ln == lines[k]) for k, m in (("break", work), ("thread", worker))}
    for k, m in (("break", work), ("thread", worker)):
        client.request(EV_BREAKPOINT, [bytes([MOD_LOCATION]) + struct.pack(">iq", m, il[k])])
    t0 = time.monotonic()
    client.resume()
    _, _, thread, method, at = client.wait(EV_BREAKPOINT)
    check("breakpoint", (method, at) == (work, il["break"]),
          f"Work IL {at:#x} (line {lines['break']}) after {time.monotonic() - t0:.2f} s")
    stack = frames(thread)
    check("stack", [f[1] for f in stack[:2]] == [work, main], f"{len(stack)} frames, Work called from Main")
    total, squares = values(thread, stack[0][0], [-1, locals_of(work)["squares"]])
    check("argument", total == TOTAL, f"total={total} (want {TOTAL})")
    check("local", squares == SQUARES, f"squares={squares} (want {SQUARES})")

    req = client.request(EV_STEP, [bytes([MOD_STEP]) + struct.pack(">iiii", thread, STEP_LINE, STEP_OVER, 0)])
    client.resume()
    _, _, step_thread, method, at = client.wait(EV_STEP)
    next_il = min(o for o, ln in tables[work] if ln == lines["next"])
    check("step_over", (method, step_thread, at) == (work, thread, next_il),
          f"IL {at:#x} (want {next_il:#x}, line {lines['next']})")
    answer = values(step_thread, frames(step_thread)[0][0], [locals_of(work)["answer"]])[0]
    check("local_after_step", answer == ANSWER, f"answer={answer} (want {ANSWER})")
    client.call(SET_EVENT_REQUEST, REQ_CLEAR, bytes([EV_STEP]) + struct.pack(">i", req))

    client.resume()
    _, _, wthread, method, at = client.wait(EV_BREAKPOINT)
    check("thread_breakpoint", (method, at) == (worker, il["thread"]) and wthread != thread,
          f"Worker IL {at:#x} on thread {wthread} (main thread {thread})")
    doubled = values(wthread, frames(wthread)[0][0], [locals_of(worker)["doubled"]])[0]
    check("thread_local", doubled == 2 * ANSWER, f"doubled={doubled} (want {2 * ANSWER})")
    client.call(SET_EVENT_REQUEST, REQ_CLEAR_BREAKPOINTS)
    client.resume()
    # The agent never sends VM_DEATH (its runtime_shutdown callback is not registered): the target runs to its end
    # and the connection closes. The exit code comes from the run's output.
    try:
        while True:
            client.packet()
    except (EOFError, ConnectionError):
        pass


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--pack", required=True, type=Path)
    ap.add_argument("--libs-pack", required=True, type=Path)
    ap.add_argument("--libs-rid", choices=("linux-x64", "linux-arm64"))
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--build", action="append", help="runtime build folder under --out (repeatable)")
    ap.add_argument("--mode", action="append", choices=("jit", "interp"))
    ap.add_argument("--port", type=int, default=55555)
    a = ap.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        fail("--host: a host name or address")
    if not 1024 <= a.port <= 65535:
        fail("--port: 1024-65535")
    builds = a.build or [f"mono-qnx-{a.arch}-release", f"mono-qnx-{a.arch}-boehm-release"]
    if any(not re.fullmatch(rf"mono-qnx-{a.arch}(-[a-z0-9_-]+)?", b) for b in builds):
        fail(f"--build: a mono-qnx-{a.arch}... folder (pass --arch for another architecture)")
    modes = a.mode or ["jit", "interp"]
    marks = [(m.group(1), n) for n, text in enumerate(SOURCE.read_text(encoding="utf-8").splitlines(), 1)
             if (m := MARK.search(text))]
    lines = dict(marks)
    if sorted(k for k, _ in marks) != ["break", "next", "thread"]:
        fail(f"{SOURCE.name}: want one QCLR-DEBUG marker each for break, next and thread, found {sorted(marks)}")

    app = mono_gcbench.build(a.out / "debug-target", SOURCE, "debugtarget", config="Debug")
    pdb = app.with_suffix(".pdb")
    if not pdb.is_file():
        fail(f"no portable PDB next to {app}")
    run_dir = a.out / "debugtest" / datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
    run_dir.mkdir(parents=True, exist_ok=True)
    git = ["git", "-C", str(REPO / "ext" / "runtime")]
    rev = subprocess.run([*git, "rev-parse", "HEAD"], capture_output=True, text=True).stdout.strip()
    dirty = subprocess.run([*git, "status", "--porcelain"], capture_output=True, text=True).stdout.strip() != ""
    files = [a.out / b / "out" / "bin" / "mono-sgen" for b in builds] + [app, pdb, SOURCE]
    meta = dict(host=a.host, arch=a.arch, builds=builds, modes=modes, port=a.port, runtime_rev=rev,
                runtime_dirty=dirty, hashes={(p.relative_to(a.out).as_posix() if a.out in p.parents else p.name):
                                             mono_gcbench.sha256(p) for p in files if p.is_file()})
    # The agent has no authentication and the target runs as root, so it listens on the target's loopback only and
    # the client reaches it through an SSH tunnel with the pinned host key. timeout: a target nobody attaches to exits.
    ssh = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o",
           "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
    # ssh logs a line for every attempt made before the agent listens: to a file, since an unread pipe would fill and
    # stall the tunnel.
    tunnel_log = run_dir / "tunnel.txt"
    with tunnel_log.open("w", encoding="utf-8") as tlog:
        tunnel = subprocess.Popen(["ssh", "-N", "-o", "ExitOnForwardFailure=yes", *ssh, "-L",
                                   f"127.0.0.1:{a.port}:127.0.0.1:{a.port}", "root" + "@" + a.host],
                                  stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=tlog)
    try:
        wait_for_tunnel(tunnel, a.port, tunnel_log)
        agent = (f"--debugger-agent=transport=dt_socket,address=127.0.0.1:{a.port},server=y,suspend=y,"
                 f"timeout={AGENT_TIMEOUT_MS}")
        failed, results = 0, {}
        for b in builds:
            staged = False
            for mode in modes:
                if tunnel.poll() is not None:
                    results[f"{b}-{mode}"] = dict(ok=False, checks=[dict(name="tunnel", ok=False, detail=tail(
                        tunnel_log))])
                    failed += 1
                    continue
                name, ok, checks = run_one(a, b, mode, app, pdb, agent, staged, run_dir, lines, tunnel)
                staged = staged or ok is not None
                failed += not ok
                results[name] = dict(ok=bool(ok), checks=checks)
    finally:
        tunnel.terminate()
    (run_dir / "run.json").write_text(json.dumps(dict(meta, results=results), indent=1), encoding="utf-8")
    print(f"results in {run_dir}")
    sys.exit(1 if failed else 0)


def tail(path, n=400):
    return path.read_text(encoding="utf-8", errors="replace").strip()[-n:] or "(no output)"


def wait_for_tunnel(tunnel, port, log):
    """Until ssh has connected, authenticated and bound the local forward (ConnectTimeout is 10 s), or has exited."""
    deadline = time.time() + 20
    while time.time() < deadline:
        if tunnel.poll() is not None:
            fail(f"the SSH tunnel failed: {tail(log)}")
        try:
            socket.create_connection(("127.0.0.1", port), timeout=1).close()
            return
        except OSError:
            time.sleep(0.5)
    tunnel.terminate()
    fail(f"the SSH tunnel did not bind 127.0.0.1:{port} within 20 s: {tail(log)}")


def run_one(a, b, mode, app, pdb, agent, staged, run_dir, lines, tunnel):
    """One build and mode; returns (name, ok or None if the run never reached the target, checks)."""
    name = f"{b}-{mode}"
    cmd = [sys.executable, "-I", str(REPO / "tools" / "mono_qnx_run.py"), "--host", a.host,
           "--known-hosts", str(a.known_hosts), "--identity", str(a.identity),
           "--pack", str(a.pack), "--libs-pack", str(a.libs_pack),
           *(["--libs-rid", a.libs_rid] if a.libs_rid else []), "--arch", a.arch, "--out", str(a.out),
           "--build", b, *(f"--exclude={g}" for g in EXCLUDE), "--app", str(app), "--app-file", str(pdb),
           *(["--no-stage"] if staged else []), "--timeout", "600", *(f"--env={e}" for e in RUN_ENV),
           "--", "--debug", agent, *(["--interpreter"] if mode == "interp" else [])]
    log = run_dir / f"{name}.txt"
    checks = []

    def check(check_name, cond, detail=""):
        checks.append(dict(name=check_name, ok=bool(cond), detail=detail))
        print(f"[DBG] check name={check_name} pass={int(bool(cond))} {detail}".rstrip(), flush=True)

    print(f"== {name}", flush=True)
    with log.open("w", encoding="utf-8") as out:
        proc = subprocess.Popen(cmd, stdout=out, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)
        try:
            alive = lambda: proc.poll() is None and tunnel.poll() is None  # noqa: E731
            client = Client(a.port, alive, time.time() + 900)
            try:
                scenario(client, lines, check)
            finally:
                client.sock.close()
        except Exception as e:  # a test harness: any failure is a failed check, then the next build and mode
            check("scenario", False, f"{type(e).__name__}: {e}")
        try:
            proc.wait(timeout=AGENT_TIMEOUT_MS // 1000 + 360)
        except subprocess.TimeoutExpired:
            proc.kill()
            check("run_finished", False, "mono_qnx_run.py did not finish")
    text = log.read_text(encoding="utf-8", errors="replace")
    check("exit_code", "[exit=42]" in text and f"[DBGTARGET] done {ANSWER}" in text,
          next((ln for ln in text.splitlines() if ln.startswith("[exit=")), "no exit line"))
    ok = all(c["ok"] for c in checks)
    if not ok:
        print("  " + "\n  ".join(text.splitlines()[-12:]), flush=True)
    return name, (ok if "[exit=" in text else None), checks


if __name__ == "__main__":
    main()
