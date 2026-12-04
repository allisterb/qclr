"""Make a QNX target's nanoCLR show up in Visual Studio's nanoFramework Device Explorer (task 0010, step 4).

Usage: python -I tools/nf_qnx_debug.py --host HOST --known-hosts FILE --nanoclr BUILD [--arch x86_64|aarch64]
                                       [--corelib DIR] [--identity KEY] [--port N] [--deploy-size MIB]
                                       [--name NAME] [--announce-every S] [--trace]

Copies a posix nanoCLR built with NANO_POSIX_ENABLE_DEBUGGER=ON (--nanoclr: a directory with bin/ and lib/, or a build
name under ext/nf-interpreter/build) and mscorlib.pe (--corelib, default nf_corelib_build.py's output) to
/tmp/qclr-vsdbg on the target and starts it with --debug-listen on a Unix socket there (mode 0600, in a 0700 folder),
--wait-for-debugger and --debug-after-exit. An SSH tunnel that checks the pinned host key forwards 127.0.0.1:PORT on
this machine to that socket, and the tool announces the device to the nanoFramework debugger library's discovery
listener on 127.0.0.1:23657 (UDP, loopback only, never the LAN) every few seconds, in both formats: "+:PORT:NAME"
(nf-debugger develop, the address being the sender's) and "+:127.0.0.1:PORT" (main). Each library ignores the other's
form. A plain reboot from the debugger (Visual Studio's Stop sends one) ends the runner where a board would restart,
so a runner that exits cleanly is started again, with an empty deployment region (five clean exits within 10 s stop
the tool instead; a Stop/F5 cycle takes longer). --trace sets NANOCLR_DEBUG_TRACE=1: the runner prints each
wire-protocol packet it dispatches or sends. On exit (Ctrl+C, the runner failing or the tunnel ending) it announces the
departure ("-:PORT", "-:127.0.0.1:PORT"), closes the tunnel and stops the runner: only processes run from
/tmp/qclr-vsdbg (qnx_procs.py), so other nanoCLR programs on the target, a qclr-run or deployed app, are left alone.

Visual Studio then validates the device (Ping, TargetInfo), deploys over the wire into the RAM region, and reboots the
CLR (ClrOnly + WaitForDebugger), which loads the deployed assemblies in place of the command line's mscorlib. The
target's console output is printed here. While it runs, 127.0.0.1:PORT is open to every local process, as for
mono_qnx_debug.py; the Unix-socket session needs no token.
"""
import argparse, re, shlex, signal, socket, subprocess, sys, tempfile, threading, time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
sys.dont_write_bytecode = True  # no tools/__pycache__ from the import below
import qnx_procs  # noqa: E402  (stops only this tool's own processes on the target)

REPO = Path(__file__).resolve().parent.parent
BUILDS = REPO / "ext" / "nf-interpreter" / "build"
DEFAULT_CORELIB = Path(tempfile.gettempdir()) / "qclr-corelib"  # tools/nf_corelib_build.py's output
RUNNER = "nanoFramework.nanoCLR.test"
REMOTE = "/tmp/qclr-vsdbg"
SOCKET = f"{REMOTE}/run/dbg.sock"
DISCOVERY = ("127.0.0.1", 23657)  # PortTcpIpManager.DiscoveryPort
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]*")


def fail(msg):
    sys.exit(f"nf_qnx_debug: {msg}")


def announce(sock, port, name, arriving):
    for message in ((f"+:{port}:{name}", f"+:127.0.0.1:{port}") if arriving else (f"-:{port}", f"-:127.0.0.1:{port}")):
        try:
            sock.sendto(message.encode("ascii"), DISCOVERY)
        except OSError:
            pass  # nobody listening yet: Visual Studio not started, or its device watchers are off


def stop(*_):
    raise KeyboardInterrupt


def main():
    # Ctrl+Break and SIGTERM stop it as Ctrl+C does, with the departure announced and the runner stopped
    for name in ("SIGBREAK", "SIGTERM"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), stop)
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--nanoclr", required=True)
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--corelib", type=Path, default=DEFAULT_CORELIB)
    ap.add_argument("--port", type=int, default=55590, help="where Visual Studio connects (127.0.0.1)")
    ap.add_argument("--deploy-size", type=int, default=16, help="the RAM deployment region in MiB (1 to 256)")
    ap.add_argument("--name", default="QCLR-QNX", help="the target name announced to the develop debugger library")
    ap.add_argument("--announce-every", type=float, default=3.0)
    ap.add_argument("--trace", action="store_true", help="print wire-protocol packets (NANOCLR_DEBUG_TRACE=1)")
    a = ap.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        fail("--host: a host name or address")
    if not 1024 <= a.port <= 65535:
        fail("--port: 1024-65535")
    if not 1 <= a.deploy_size <= 256:
        fail("--deploy-size: 1-256")
    if not 0.5 <= a.announce_every <= 60:
        fail("--announce-every: 0.5 to 60 seconds")
    if not NAME.fullmatch(a.name) or ":" in a.name:
        fail("--name: letters, digits, '.', '_' or '-'")
    if re.search(r"\s", a.known_hosts.as_posix()):  # ssh splits UserKnownHostsFile on whitespace
        fail("--known-hosts path must not contain whitespace")
    build_dir = BUILDS / a.nanoclr if NAME.fullmatch(a.nanoclr) else Path(a.nanoclr)
    files = [build_dir / "bin" / RUNNER, build_dir / "lib" / "nanoFramework.nanoCLR.so", a.corelib / "mscorlib.pe"]
    if missing := [f for f in files + [a.identity, a.known_hosts] if not f.is_file()]:
        fail(f"missing {missing[0]}")

    ssh = ["-i", str(a.identity), "-o", "IdentitiesOnly=yes", "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}",
           "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
    target = "root" + "@" + a.host
    q = shlex.quote(REMOTE)

    def sh(cmd, timeout=60):
        return subprocess.run(["ssh", *ssh, target, cmd], capture_output=True, text=True, encoding="utf-8",
                              errors="replace", timeout=timeout)

    # the socket's folder must belong to root and be writable by it only; mkdir without -p, so a folder someone else
    # recreated between rm and mkdir stops the run instead of receiving the runner
    # first stops a runner a crashed launcher left behind, by its folder (never by name)
    if sh(f"{qnx_procs.kill_from('KILL', REMOTE)}; rm -rf {q} && mkdir -m 700 {q} && mkdir {q}/lib && mkdir -m 700 {q}/run").returncode:
        fail("cannot create the remote folder")
    for f, dest in zip(files, (REMOTE, f"{REMOTE}/lib", REMOTE)):
        # one file at a time from its own folder: scp reads the "D:" of a Windows path as a host
        if subprocess.run(["scp", "-q", *ssh, f.name, f"{target}:{dest}/"], cwd=f.parent, timeout=300).returncode:
            fail(f"scp of {f} failed")
    if sh(f"chmod +x {q}/{RUNNER}").returncode:
        fail("cannot make the runner executable")

    trace = "NANOCLR_DEBUG_TRACE=1 " if a.trace else ""
    cmd = (f"cd {q} && {trace}LD_LIBRARY_PATH=lib ./{RUNNER} --debug-listen unix:{SOCKET} --wait-for-debugger "
           f"--debug-after-exit --deploy-size {a.deploy_size} mscorlib.pe 2>&1")
    print(f"+ {cmd}", flush=True)
    listening, disconnected = threading.Event(), threading.Event()

    def echo(proc):
        for line in proc.stdout:
            print(f"[target] {line.rstrip()}", flush=True)
            if line.startswith("Debugger listening on"):
                listening.set()
            elif line.startswith("Debugger disconnected."):
                disconnected.set()

    def start():
        listening.clear()
        proc = subprocess.Popen(["ssh", *ssh, target, cmd], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace")
        try:
            threading.Thread(target=echo, args=(proc,), daemon=True).start()
            deadline = time.monotonic() + 30
            while not listening.wait(0.2):
                if proc.poll() is not None or time.monotonic() > deadline:
                    fail("the runner did not start listening (its output is above)")
            return proc
        except BaseException:
            proc.terminate()  # not yet in run, so the cleanup below wouldn't end it
            raise

    run, tunnel, stopped = None, None, False
    udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    udp.bind(("127.0.0.1", 0))  # sent from loopback, so the develop library lists the device at 127.0.0.1
    try:
        # started inside the try, so a stop arriving now still stops it
        run = start()
        tunnel = subprocess.Popen(["ssh", "-N", "-o", "ExitOnForwardFailure=yes", "-o", "LogLevel=ERROR", *ssh,
                                   "-L", f"127.0.0.1:{a.port}:{SOCKET}", target], stdin=subprocess.DEVNULL)
        deadline = time.monotonic() + 20
        while True:
            if tunnel.poll() is not None:
                fail(f"the SSH tunnel to {a.host} failed (ssh's message is above)")
            try:
                # a debugger that comes and goes: harmless before Main
                with socket.create_connection(("127.0.0.1", a.port), timeout=1):
                    break
            except OSError:
                if time.monotonic() > deadline:
                    fail(f"the SSH tunnel did not bind 127.0.0.1:{a.port} within 20 s")
                time.sleep(0.3)
        # until the runner has closed that session, it refuses the next client: announce only then
        if not disconnected.wait(10):
            fail("the runner did not see the tunnel's probe leave (its output is above)")
        print(f"[QCLR-DEBUG] {a.name} ({a.arch}) at 127.0.0.1:{a.port}; announcing to Device Explorer. "
              "Ctrl+C to stop.", flush=True)
        failed, announced, restarts = False, 0.0, []
        while tunnel.poll() is None:
            code = run.poll()
            if code == 0:
                # a plain reboot (Visual Studio's Stop sends one) ends the process; a board would come back up, so
                # start it again. The tunnel connects to the socket per client and survives.
                now = time.monotonic()
                # a crash loop, not Stop/F5: each VS cycle (deploy, reboot, run) takes more than 2 s
                restarts = [t for t in restarts if now - t < 10] + [now]
                if len(restarts) >= 5:
                    fail("the runner exited cleanly 5 times within 10 s; not restarting it (its output is above)")
                print("[QCLR-DEBUG] the runner exited (a reboot); starting it again", flush=True)
                run = start()
                continue
            if code is not None:
                failed = True
                break
            if time.monotonic() - announced >= a.announce_every:
                announce(udp, a.port, a.name, True)
                announced = time.monotonic()
            time.sleep(0.2)
        print("[QCLR-DEBUG] error: " + (f"the runner or its SSH session ended ({run.returncode})" if failed
                                        else "the SSH tunnel ended"), flush=True)
    except KeyboardInterrupt:
        print("[QCLR-DEBUG] stopping", flush=True)
        stopped = True
    finally:
        # A second stop no longer interrupts this function. A second Ctrl+C or Ctrl+Break in the console still
        # reaches the cleanup's own ssh, though, and can leave the runner on the target: the next start stops it, or
        # see the message below.
        for name in ("SIGBREAK", "SIGTERM", "SIGINT"):
            if hasattr(signal, name):
                signal.signal(getattr(signal, name), signal.SIG_IGN)
        announce(udp, a.port, a.name, False)
        udp.close()
        if tunnel:
            tunnel.terminate()
        # even if the run's ssh has ended (Ctrl+Break reaches it too): the runner on the target outlives it
        try:
            slain = sh(qnx_procs.kill_from("TERM", REMOTE), timeout=30).returncode != 255
        except subprocess.TimeoutExpired:
            slain = False
        if not slain:
            print(f"[QCLR-DEBUG] could not stop the runner on {a.host}: the next nf_qnx_debug.py start stops it, or kill "
                  f"the {RUNNER} running from {REMOTE} there (pidin -F '%a %A')", flush=True)
        if run and run.poll() is None:
            run.terminate()
    return 0 if stopped else 1  # the loop above ends only on an error


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:  # stopped while staging, before anything ran on the target
        sys.exit(130)
