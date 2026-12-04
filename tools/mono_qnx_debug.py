"""Run a .NET app on Mono on a QNX target under the soft debugger, for an IDE to attach to (VS Code's Mono Debug,
Rider's "Mono Remote").

Usage: python -I tools/mono_qnx_debug.py --host HOST --known-hosts FILE --pack DIR --libs-pack DIR --app DLL
                                         [--libs-rid RID] [--arch x86_64|aarch64] [--build NAME] [--out DIR]
                                         [--identity KEY] [--port N] [--interpreter] [--exclude GLOB ...]
                                         [--app-arg ARG ...]

Stages and runs --app (built Debug, with its portable PDB next to it, which is staged too) through mono_qnx_run.py
with --debug --debugger-agent=transport=dt_socket,address=127.0.0.1:<PORT+1>,server=y,suspend=y,timeout=300000, so the
app waits for the debugger before Main. The agent has no authentication and the app runs as root, so the agent
listens on the target's loopback only and is reached through an SSH tunnel (ssh -L, local port PORT+1) that checks
the pinned host key, as in mono_debug_test.py. This tool listens on 127.0.0.1:PORT (default 55555) at once and prints
"[QCLR-DEBUG] ready": point the IDE there. Mono's agent accepts one debugger, and IDEs try to attach once, so the
tool holds the IDE's connection until the agent on the target answers (staging and startup take a while), then relays
both ways. One debugger per run: once attached, the tool stops listening, so a second attach is refused rather than
left hanging, and when the session ends with the app still running (Stop only detaches the debugger), the tool
stops it as mono_qnx_run.py does at its timeout: the mono-sgen run from mono_qnx_run.py's /tmp/qclr-mono only
(qnx_procs.py). Other Mono programs on the target (qclr-run's, a deployed app) survive; any Mono run staged by
mono_qnx_run.py (the mono_* tools, the IPC and dev tests' Mono legs) would not.
Start the tool again to debug again. A debugger that gives up while the agent
is not yet answering can attach again. Any local process can reach both local ports while the tool runs, and whoever
attaches first controls a process running as root on the target. A target nobody attaches to exits after the
agent's 5-minute timeout; a run is cut off after an hour. --build defaults to mono-qnx-<arch>-release. The app's
output is mono_qnx_run.py's; the tool exits with 1 if the run failed or the tunnel ended.
"""
import argparse, re, select, socket, subprocess, sys, threading, time
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the import below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import mono_debug_test as dbg  # noqa: E402  (tunnel helpers and the agent timeout)
import mono_qnx_run  # noqa: E402  (its REMOTE, where the app's mono-sgen runs from)
import qnx_procs  # noqa: E402  (stops only this tool's own processes on the target)

HANDSHAKE = b"DWP-Handshake"


def fail(msg):
    print(f"[QCLR-DEBUG] error: {msg}", flush=True)
    sys.exit(1)


def recv_exact(sock, n):
    data = b""
    while len(data) < n:
        chunk = sock.recv(n - len(data))
        if not chunk:
            raise EOFError("connection closed")
        data += chunk
    return data


def gone(ide):
    """Whether the IDE has closed its connection (it sends nothing before the agent's handshake)."""
    try:
        return bool(select.select([ide], [], [], 0)[0]) and ide.recv(1, socket.MSG_PEEK) == b""
    except OSError:
        return True


def connect_agent(port, alive, ide):
    """Through the tunnel, retrying until the agent sends its handshake; returns the socket, handshake consumed, or
    None if the run ended or the IDE left first (before the agent's single accept is used)."""
    while alive() and not gone(ide):
        sock = None
        try:
            sock = socket.create_connection(("127.0.0.1", port), timeout=5)
            sock.settimeout(30)
            if recv_exact(sock, len(HANDSHAKE)) == HANDSHAKE:
                sock.settimeout(None)
                return sock
            sock.close()
            raise ConnectionError("the agent sent no DWP handshake")
        except (OSError, EOFError):
            if sock:
                sock.close()
            time.sleep(1)
    return None


def pump(src, dst):
    """Copies src to dst until either fails or closes, then shuts both down so the other direction ends too."""
    try:
        while chunk := src.recv(65536):
            dst.sendall(chunk)
    except OSError:
        pass
    finally:
        for s in (src, dst):
            try:
                s.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass


def relay(listener, agent_port, alive):
    """Accepts the IDE, connects it to the agent once that answers, and relays until either side ends. Returns
    whether a debugger was attached (however the session ended: the app finished, the IDE detached or reset, or the
    tunnel died)."""
    listener.settimeout(1)
    while True:
        try:
            ide, _ = listener.accept()
        except socket.timeout:
            if alive():
                continue
            print("[QCLR-DEBUG] the run or the tunnel ended before a debugger attached", flush=True)
            return False
        ide.setblocking(True)
        print("[QCLR-DEBUG] debugger connected; waiting for the agent on the target", flush=True)
        agent = connect_agent(agent_port, alive, ide)
        if agent:
            break
        ide.close()
        if not alive():
            print("[QCLR-DEBUG] the run or the tunnel ended before the agent answered", flush=True)
            return False
        print("[QCLR-DEBUG] the debugger left before the agent answered; waiting for it again", flush=True)
    listener.close()  # the agent takes one debugger per run: refuse a second attach rather than leave it hanging
    try:
        ide.sendall(HANDSHAKE)  # the agent speaks first; the IDE's answer is relayed below
    except OSError:
        agent.close()
        print("[QCLR-DEBUG] the debugger left as the agent answered", flush=True)
        return True
    print("[QCLR-DEBUG] attached", flush=True)
    back = threading.Thread(target=pump, args=(agent, ide), daemon=True)
    back.start()
    pump(ide, agent)
    back.join(timeout=5)
    ide.close()
    agent.close()
    return True


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--pack", required=True, type=Path)
    ap.add_argument("--libs-pack", required=True, type=Path)
    ap.add_argument("--libs-rid", choices=("linux-x64", "linux-arm64"))
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--build", help="runtime build folder under --out (default mono-qnx-<arch>-release)")
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--app", required=True, type=Path)
    ap.add_argument("--app-arg", action="append", default=[])
    ap.add_argument("--exclude", action="append", default=[], metavar="GLOB",
                    help="class libraries to leave unstaged (the QEMU guest's small /tmp needs some)")
    ap.add_argument("--port", type=int, default=55555, help="where the IDE attaches; the tunnel uses PORT+1")
    ap.add_argument("--interpreter", action="store_true", help="run on Mono's interpreter instead of the JIT")
    a = ap.parse_args()
    print("[QCLR-DEBUG] starting", flush=True)
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        fail("--host: a host name or address")
    if not 1024 <= a.port < 65535:
        fail("--port: 1024-65534")
    build = a.build or f"mono-qnx-{a.arch}-release"
    if not re.fullmatch(rf"mono-qnx-{a.arch}(-[a-z0-9_-]+)?", build):
        fail(f"--build: a mono-qnx-{a.arch}... folder (pass --arch for another architecture)")
    pdb = a.app.with_suffix(".pdb")
    if not a.app.is_file():
        fail(f"no app at {a.app}")
    if not pdb.is_file():
        print(f"[QCLR-DEBUG] warning: no {pdb.name} next to the app, so no source-level debugging", flush=True)

    listener = socket.socket()
    try:
        listener.bind(("127.0.0.1", a.port))
    except OSError as e:
        fail(f"cannot listen on 127.0.0.1:{a.port}: {e}")
    listener.listen(1)
    agent_port = a.port + 1
    ssh = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o",
           "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
    # LogLevel=ERROR drops the per-attempt "open failed" lines from before the agent listens; real errors (host key,
    # authentication, a busy local port) still reach this console.
    tunnel = subprocess.Popen(["ssh", "-N", "-o", "ExitOnForwardFailure=yes", "-o", "LogLevel=ERROR", *ssh, "-L",
                               f"127.0.0.1:{agent_port}:127.0.0.1:{agent_port}", "root" + "@" + a.host],
                              stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
    run = None
    try:
        deadline = time.time() + 20
        while True:  # until ssh has authenticated and bound the forward
            if tunnel.poll() is not None:
                fail(f"the SSH tunnel to {a.host} failed (ssh's message is above)")
            try:
                socket.create_connection(("127.0.0.1", agent_port), timeout=1).close()
                break
            except OSError:
                if time.time() > deadline:
                    fail(f"the SSH tunnel did not bind 127.0.0.1:{agent_port} within 20 s")
                time.sleep(0.5)
        agent = (f"--debugger-agent=transport=dt_socket,address=127.0.0.1:{agent_port},server=y,suspend=y,"
                 f"timeout={dbg.AGENT_TIMEOUT_MS}")
        cmd = [sys.executable, "-I", str(dbg.REPO / "tools" / "mono_qnx_run.py"), "--host", a.host,
               "--known-hosts", str(a.known_hosts), "--identity", str(a.identity), "--pack", str(a.pack),
               "--libs-pack", str(a.libs_pack), *(["--libs-rid", a.libs_rid] if a.libs_rid else []),
               "--arch", a.arch, "--out", str(a.out), "--build", build, *(f"--exclude={g}" for g in a.exclude),
               "--app", str(a.app), *(["--app-file", str(pdb)] if pdb.is_file() else []),
               *(f"--app-arg={x}" for x in a.app_arg), "--timeout", "3600",
               *(f"--env={e}" for e in dbg.RUN_ENV),
               "--", "--debug", agent, *(["--interpreter"] if a.interpreter else [])]
        print(f"[QCLR-DEBUG] ready: attach the debugger to 127.0.0.1:{a.port}", flush=True)
        run = subprocess.Popen(cmd, stdin=subprocess.DEVNULL)
        if relay(listener, agent_port, lambda: run.poll() is None and tunnel.poll() is None):
            # However the session ended, an app still running a few seconds later has lost its debugger (Stop only
            # detaches, and the agent then resumes the app): stop it, as mono_qnx_run.py does at its own timeout.
            try:
                run.wait(timeout=10)
            except subprocess.TimeoutExpired:
                print(f"[QCLR-DEBUG] debugger gone; stopping the app (the mono-sgen run from {mono_qnx_run.REMOTE})",
                      flush=True)
                try:
                    subprocess.run(["ssh", *ssh, "root" + "@" + a.host, qnx_procs.kill_from("TERM", mono_qnx_run.REMOTE)],
                                   timeout=30, stdin=subprocess.DEVNULL)
                except (OSError, subprocess.TimeoutExpired) as e:
                    print(f"[QCLR-DEBUG] error: could not stop the app: {e}", flush=True)
        code = run.wait()
        tunnel_died = tunnel.poll() is not None
    finally:
        listener.close()
        if run and run.poll() is None:
            run.terminate()
        tunnel.terminate()
    if tunnel_died:
        print("[QCLR-DEBUG] error: the SSH tunnel ended during the run", flush=True)
    sys.exit(1 if code or tunnel_died else 0)


if __name__ == "__main__":
    main()
