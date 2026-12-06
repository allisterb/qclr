"""Integration test of qclr-debug (task 0013 step 3; the nanoCLR leg task 0014 step 5): drives the adapter over stdio as an
IDE does, launching a test program through dotnet run on one QNX target over SSH: tests/monodebug/DebugApp.cs on Mono
(--runtime mono, the default), or tests/nfdebugapp/DebugApp.cs on nanoCLR (--runtime nanoclr).

Usage: python -I tools/qclr_debug_test.py --host HOST --known-hosts FILE [--runtime mono|nanoclr] [--mono-runtime DIR]
                                          [--identity KEY] [--interpreter DIR] [--debug-interpreter DIR] [--corelib DIR]
                                          [--mdp DIR] [--work DIR]

  --host           the target (logged in as root); --known-hosts pins its host key (the test uses a copy)
  --runtime        the leg: mono (the default) or nanoclr
  --mono-runtime   (mono, required) a runtime-only Mono stage with the debugger fix of 2026-11-30 or later ({arch}
                   allowed), such as D:\\qflat-runtime-build\\runtime-small-release-x86_64 or runtime-small-aarch64
  --identity       SSH key (default ~/.ssh/qflat_qnx_vm)
  --interpreter, --corelib, --mdp
                   what the QClr.Sdk pack needs, as qclr_run_test.py; the nanoCLR leg's QClrInterpreterBuild (its
                   native_assemblies.json is the app's contract, which --debug-interpreter's must match: QCLR1053)
  --debug-interpreter
                   (nanoclr) the nanoCLR debugger build ({arch} allowed; default the repo's
                   ext/nf-interpreter/build/posix-qnx-{arch}-ipc-dbgon), the SDK's QClrDebugInterpreterBuild
  --work           local scratch folder outside the repository (default %TEMP%\\qclr-debugtest); emptied first, only if
                   this tool made it

Setup, in --work: packs src/QClr.Sdk at 0.1.0-runtest.<timestamp> into a feed of its own (qclr_run_test.py's
pack_sdk), publishes src/QClr.Debug (Release, framework-dependent) as the adapter, writes the DebugApp project
(net10.0, compiling the repository's tests/monodebug/DebugApp.cs in place, so breakpoints use that file's path as an
IDE would; for the nanoCLR leg three netnano1.0 projects compiling tests/nfdebugapp/DebugApp.cs, with a
Directory.Build.props naming QClrInterpreterBuild and QClrDebugInterpreterBuild), and adds the target as "debugtest"
with root /tmp/qclr-debugtest in a targets file of its own (QCLR_TARGETS_FILE), then builds the app (or apps) once. Each session starts the adapter with that environment, and the adapter
starts dotnet run itself.

On the target it writes only under /tmp/qclr-debugtest: removed at the start if a run left it, and at the end
(qclr-run clean --all, then rm -rf). Processes are stopped only with qnx_procs.kill_from over that root's runtimes
(after each group of sessions too, so a failed one's leftovers aren't blamed on the next). The one exception is the
system's /var/dumper: a mono-sgen core file that appears there during a session is removed (one fills the QEMU guest's
/data; QNX names it by program, so another mono-sgen's crash in the same window would be removed too) and fails the
session's last check that ran.

A step that reports a problem fails its check and the session goes on; a step that raises (the program isn't where the
next step expects it) ends the session: it is closed as an IDE would (disconnect, then the adapter's exit; its tree is
killed only after 60 s), what it left on the target fails that step too, and the later checks are "not reached".

Checks, one "[DBG] check <name>: ok|FAIL ..." line each:
  full/      the VS Code order (setBreakpoints, setExceptionBreakpoints "all" and configurationDone before the launch
             response), with an incremental build: initialize (capabilities; initialized), breakpoints (Main's first
             line, the Add call, and Late.Run, whose type isn't loaded yet), launch (progressStart/End, the ready line
             relayed), main-first (stopped, the frame's file and line), next (the next line), locals (an argument,
             locals, an object's fields X=3 Y=4), evaluate (a + b = 42, a hover of point.X), step-in (into Add: x=20
             y=22), step-out (back in Main; sum = 42 after the line), thread (Late.Run's breakpoint on the worker
             thread: another thread id, value=42, box.X), exception (the caught exception stops with filter "all":
             exceptionInfo, the Exception scope), exit (exited 42 then terminated; the program's lines as stdout),
             disconnect (the adapter exits 0, nothing left on the target)
  crash/     the VS order (configurationDone after the launch response), --no-build: unhandled (an exception left
             unhandled on a worker thread stops there with no filter set), exit (continued: exited 1, terminated,
             nothing left)
  step/      Just My Code, --no-build: over-throw (next from a breakpoint on the caught throw lands on the catch in Main,
             not in the exception's constructor), into-framework (stepIn on the catch's Console.WriteLine goes over
             it; then exited 42, terminated, nothing left)
  stop/      while-stopped (disconnect at a breakpoint: answered within 2 s and only after terminated, as VS Code kills
             the adapter's process tree once disconnect is answered; the program gone: no mono-sgen of ours, no
             run.pid, no lock), pause (pause while sleeping: stopped with reason "pause"), while-running
             (disconnect while running, after that pause and a continue: the same), terminate (terminate while
             running: the same, and the disconnect VS Code sends after terminated is answered),
             config-wait (disconnect while the adapter holds the program for configurationDone:
             Main never ran)
  errors/    unknown-target (a launch naming a target the targets file lacks fails with QCLR1044, then terminated)

The nanoCLR leg (task 0014): tests/nfdebugapp/DebugApp.cs, built three times since nanoCLR's runner takes no program
arguments: DebugApp (the full run), DebugAppSleep (QCLR_SLEEP) and DebugAppCrash (QCLR_CRASH), netnano1.0. Every run is
a debug run, so the programs run on --debug-interpreter's build. Its core files (nanoFramework.nanoCLR.*, about 27 MB)
are removed as Mono's are, and fail the session (another nanoCLR runner's crash in that window would be removed too).
It refuses to start with under 8 MB free in the target's /tmp, naming any such core files. Its checks:
  nfull/     initialize, breakpoints (one on a comment line), launch (that one moves to the next statement: a
             "changed" breakpoint event, the only one), main-first, next, locals (an object's fields, an array, a
             154-byte string), evaluate (a field on hover, an element, a string's Length; "a + b" refused naming
             nanoCLR), step-in, step-out (back in Main; sum = 42 after the line), next-out (into Point.Sum, a small instance method nanoCLR
             inlines without a debugger, and Next off its last line back to Main's next line), thread (the worker's
             breakpoint), exception (filter "all": a first-chance throw caught in the same method; exceptionInfo, the
             Exception scope), next-same (Next from that stop to the method's catch), next-caller (Next over a call whose
             callee throws, to the caller's catch), exit (exited 0 then terminated; the program's lines as stdout),
             disconnect
  ncrash/    unhandled (an exception left unhandled on a worker thread stops there), exit (continued: exited 0, the
             program carries on after the worker)
  nstep/     over-throw (Just My Code: Next from a breakpoint on a throw caught in Main, the thread's outermost frame,
             lands on the catch; it crashed the runner before task 0014's fork fix), into-framework (stepIn on the
             catch's Debug.WriteLine goes over it; then exited 0)
  nstop/     as stop/, on DebugAppSleep: while-stopped, pause, while-running, terminate, config-wait (and none
             shows the runner's startup output, which qclr-run holds back until the program prints)
  nattach/   an attach ("runtime": "nanoclr", "tokenFile", "symbols") to DebugAppSleep held by its own dotnet run: attach,
             output (the program's text relayed as console output), pause (Main's frame on its Thread.Sleep line), detach
             (the program runs on; closing that run's stdin then stops it)
  nerrors/   unknown-target
Not covered: a CLR restart (only a ClrOnly Monitor_Reboot or nanoFramework.Runtime.Native's Power API causes one; the
adapter sends neither and the SDK doesn't ship that package), which QClr.Debug.Tests cover against a fake device.

"[DBG] measure" lines record how long a stop took and the crash's exit code. The adapter's own log and every DAP
message of each session go to --work/logs. Exits 0 only if all the leg's checks pass (Mono 23, nanoCLR 30). Windows
only (taskkill).
"""
import argparse, json, os, re, shutil, stat, subprocess, sys, tempfile, threading, time, uuid
import xml.etree.ElementTree as ET
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the imports below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import qclr_sdk_test as sdk  # noqa: E402  (project helpers)
import qclr_run_test as rt  # noqa: E402  (its Context, pack_sdk and core-file helpers)
import qnx_procs  # noqa: E402  (stops only this test's own processes on the target)

REPO = sdk.REPO
MONO_SOURCE = REPO / "tests" / "monodebug" / "DebugApp.cs"
NANO_SOURCE = REPO / "tests" / "nfdebugapp" / "DebugApp.cs"
APP_SOURCE = MONO_SOURCE  # the leg's (main sets it)
APP = "DebugApp"
# the nanoCLR leg's projects by mode, each DebugApp.cs with its symbol
NANO_APPS = {"full": ("DebugApp", None), "sleep": ("DebugAppSleep", "QCLR_SLEEP"), "crash": ("DebugAppCrash", "QCLR_CRASH")}
NANO_MARKS = {"main-first", "second", "call", "after-call", "add-body", "sum-call", "after-sum", "sum-body", "late",
              "call-thrower", "catch-caller", "throw", "catch", "print-caught", "end-catch", "here-throw", "here-catch",
              "crash", "unbound", "sleep"}
EXPECTED_NANO = 30
NANO_MIN_KIB = 8 * 1024  # free KiB in the target's /tmp the nanoCLR leg needs
ADAPTER_PROJ = REPO / "src" / "QClr.Debug" / "QClr.Debug.csproj"
DEFAULT_WORK = Path(tempfile.gettempdir()) / "qclr-debugtest"
MARKER_FILE = ".qclr-debugtest"
TARGET = "debugtest"
ROOT = "/tmp/qclr-debugtest"
MONO_MARGIN = 4 * 1024  # KiB beyond the runtime's size: the app and its pdb
EXPECTED = 23
LAUNCH_TIMEOUT = 600  # s: the first launch builds, uploads the runtime and starts Mono (about a minute on the Pi)
STOP_TIMEOUT = 60  # s from a stop request to terminated (measured: about 0.2 s; qclr-run's SIGKILL comes after 3 s)
READY = re.compile(r"\[qclr-run\] debugger: 127\.0\.0\.1:\d+")
MARKS = {"main-first", "second", "call", "after-call", "add-body", "late", "throw", "catch", "print-caught", "end-catch",
         "crash"}
LINE = {}  # mark -> line in APP_SOURCE (main reads them)


def fail(msg):
    sys.exit(f"qclr_debug_test: {msg}")


class Checks:
    def __init__(self):
        self.results = []

    def __call__(self, name, problems):
        self.results.append((name, not problems))
        print(f"[DBG] check {name}: " + ("ok" if not problems else "FAIL " + "; ".join(map(str, problems))), flush=True)

    @property
    def passed(self):
        return sum(ok for _, ok in self.results)


class Dap:
    """qclr-debug over stdio as an IDE runs it. Every message is kept in arrival order and written to the session's
    log at the end; events are taken in order, each once."""

    def __init__(self, ctx, label):
        self.log = ctx.next_log(label)
        self.adapter_log = self.log.with_name(self.log.stem + "-adapter.txt")
        self.p = subprocess.Popen(["dotnet", str(ctx.adapter), "--log", str(self.adapter_log)], stdin=subprocess.PIPE,
                                  stdout=subprocess.PIPE, stderr=subprocess.PIPE, cwd=ctx.work, env=ctx.env)
        self.msgs, self.taken, self.stderr, self.eof = [], set(), [], False
        self.cond = threading.Condition()
        self.seq, self.t0 = 0, time.monotonic()
        self.transcript = []
        self.threads = [threading.Thread(target=t, daemon=True) for t in (self._read, self._read_err)]
        for t in self.threads:
            t.start()
        ctx.sessions.append(self)

    def _read(self):
        """Reads messages until EOF or a malformed one; either way, waits stop at once from then on."""
        out = self.p.stdout
        try:
            while True:
                length = None
                while (h := out.readline()) not in (b"\r\n", b"\n"):
                    if not h:
                        return
                    if h.lower().startswith(b"content-length:"):
                        length = int(h.split(b":", 1)[1])
                if length is None:
                    raise ValueError("a message without Content-Length")
                m = json.loads(out.read(length))
                with self.cond:
                    self.msgs.append(m)
                    self.transcript.append(f"{time.monotonic() - self.t0:8.2f} <- {json.dumps(m)}")
                    self.cond.notify_all()
        except Exception as e:  # a broken stream ends the session as EOF does, recorded in the log
            with self.cond:
                self.transcript.append(f"{time.monotonic() - self.t0:8.2f} !! reader: {type(e).__name__}: {e}")
        finally:
            with self.cond:
                self.eof = True
                self.cond.notify_all()

    def _read_err(self):
        for line in iter(self.p.stderr.readline, b""):
            self.stderr.append(line.decode("utf-8", "replace").rstrip())

    def send(self, command, arguments=None):
        with self.cond:
            self.seq += 1
            msg = {"seq": self.seq, "type": "request", "command": command, "arguments": arguments or {}}
            self.transcript.append(f"{time.monotonic() - self.t0:8.2f} -> {json.dumps(msg)}")
        body = json.dumps(msg).encode()
        try:
            self.p.stdin.write(b"Content-Length: %d\r\n\r\n" % len(body) + body)
            self.p.stdin.flush()
        except OSError:  # the adapter has gone: the wait for the response reports it
            pass
        return msg["seq"]

    def _wait(self, find, timeout):
        deadline = time.monotonic() + timeout
        with self.cond:
            while (found := find()) is None:
                if time.monotonic() > deadline or self.eof:
                    return None
                self.cond.wait(0.2)
            return found

    def response(self, seq, timeout=60):
        return self._wait(lambda: next((m for m in self.msgs if m.get("type") == "response"
                                        and m.get("request_seq") == seq), None), timeout)

    def request(self, command, arguments=None, timeout=60):
        return self.response(self.send(command, arguments), timeout)

    def body(self, command, arguments=None, timeout=60):
        """A successful response's body; raises with the response otherwise."""
        r = self.request(command, arguments, timeout)
        if not r or not r.get("success"):
            raise RuntimeError(f"{command} failed: {r}")
        return r.get("body") or {}

    def event(self, name, timeout=60):
        """The next event of that name not taken yet, or None."""
        def find():
            for i, m in enumerate(self.msgs):
                if i not in self.taken and m.get("type") == "event" and m.get("event") == name:
                    self.taken.add(i)
                    return m
            return None
        return self._wait(find, timeout)

    def events(self, name):
        with self.cond:
            return [m for m in self.msgs if m.get("type") == "event" and m.get("event") == name]

    def output(self, category=None):
        return "".join(e["body"].get("output", "") for e in self.events("output")
                       if category is None or e["body"].get("category") == category)

    def index(self, msg):
        with self.cond:
            return next(i for i, m in enumerate(self.msgs) if m is msg)

    def finish(self, timeout=30):
        """Waits for the adapter to exit (killing its tree after timeout); writes the log; returns the exit code."""
        try:
            rc = self.p.wait(timeout)
        except subprocess.TimeoutExpired:
            subprocess.run(["taskkill", "/F", "/T", "/PID", str(self.p.pid)], capture_output=True)
            self.p.wait(30)
            rc = None
        for t in self.threads:  # the last messages are in the log too
            t.join(5)
        with self.cond:
            text = "\n".join(self.transcript)
        self.log.write_text(f"[adapter exit {rc}]\n{text}\n\n[adapter stderr]\n" + "\n".join(self.stderr) + "\n",
                            encoding="utf-8")
        return rc

    def close(self):
        """Ends a session that failed midway as an IDE would: disconnect, then the adapter's exit (its tree killed only
        after STOP_TIMEOUT), so qclr-run still stops the program and releases the target."""
        if self.p.poll() is None:
            self.send("disconnect", {})
            try:  # EOF ends the adapter's session too, as when an IDE closes the stream
                self.p.stdin.close()
            except OSError:
                pass
        return self.finish(STOP_TIMEOUT)

    # --- the requests a session repeats ----------------------------------------------------------------------------

    def start(self, breakpoints=(), all_exceptions=False):
        """initialize, then breakpoints and exception filters; returns (initialize body, setBreakpoints body)."""
        caps = self.body("initialize", {"clientID": "qclr-debug-test", "adapterID": "qclr", "linesStartAt1": True,
                                        "columnsStartAt1": True, "pathFormat": "path", "supportsProgressReporting": True})
        if not self.event("initialized", 10):
            raise RuntimeError("no initialized event")
        bps = self.body("setBreakpoints", {"source": {"path": str(APP_SOURCE)},
                                           "breakpoints": [{"line": LINE[b]} for b in breakpoints]})
        self.body("setExceptionBreakpoints", {"filters": ["all"] if all_exceptions else []})
        return caps, bps

    def launch_args(self, ctx, args=(), no_build=True, target=TARGET, mode="full"):
        """A launch configuration; mode "sleep" or "crash" is the Mono app's argument, or the nanoCLR leg's project."""
        if ctx.nano:
            return {"project": str(ctx.nano_projs[mode]), "target": target, "noBuild": no_build, "args": list(args)}
        return {"project": str(ctx.app_proj), "target": target, "noBuild": no_build,
                "args": list(args) + ([] if mode == "full" else [mode])}

    def stopped(self, timeout=60):
        e = self.event("stopped", timeout)
        if not e:
            raise RuntimeError("no stopped event")
        return e["body"]

    def top(self, thread):
        frames = self.body("stackTrace", {"threadId": thread, "startFrame": 0, "levels": 20})["stackFrames"]
        if not frames:
            raise RuntimeError("an empty stack")
        return frames[0]

    def locals(self, frame_id):
        scopes = self.body("scopes", {"frameId": frame_id})["scopes"]
        ref = next(s["variablesReference"] for s in scopes if s["name"] == "Locals")
        return {v["name"]: v for v in self.body("variables", {"variablesReference": ref, "timeout": 1500})["variables"]}

    def children(self, var):
        return {v["name"]: v["value"] for v in self.body("variables", {"variablesReference": var["variablesReference"],
                                                                       "timeout": 1500})["variables"]}

    def evaluate(self, expression, frame_id, context="watch"):
        return self.body("evaluate", {"expression": expression, "frameId": frame_id, "context": context})["result"]

    def ended(self, timeout=STOP_TIMEOUT):
        """(exited event or None, terminated event or None), each waited for."""
        terminated = self.event("terminated", timeout)
        exited = self.event("exited", 1)
        return exited, terminated


# --- the target --------------------------------------------------------------------------------------------------------

def ours(ctx):
    """'pid exe' of every process run from the test's root."""
    roots = [f"{p}/qclr-debugtest/*" for p in ("/tmp", ctx.tmp_phys)]
    return ctx.remote.out(r"""for f in /proc/[0-9]*/exefile; do p=${f#/proc/}; p=${p%/exefile}
[ "$p" = "$$" ] && continue
e=$(tr -d '\000' < "$f" 2>/dev/null) || continue
case "$e" in """ + "|".join(roots) + r""") echo "$p $e";; esac
done; true""").strip()


def leftovers(ctx, settle=3):
    """Problems if a program of ours still runs, or run.pid or the lock is left; waits up to settle seconds for them to go
    (the adapter has exited by now, after qclr-run, which checks the program is gone before it exits)."""
    deadline = time.monotonic() + settle
    while True:
        procs = ours(ctx)
        files = ctx.remote.out(f"ls -d {ctx.phys}/apps/*/run.pid {ctx.phys}/.lock 2>/dev/null").split()
        if not procs and not files:
            return []
        if time.monotonic() > deadline:
            return [f"left on the target: processes {procs!r}, files {files}"]
        time.sleep(1)


def core_files(ctx):
    """The leg's runtime's core files in the target's dumper folder (each one fills much of a QEMU guest's /data)."""
    return rt.dumper_cores(ctx, "nanoFramework.nanoCLR" if ctx.nano else "mono-sgen")


def drop_core_files(ctx, before):
    """Removes the leg's runtime's core files that appeared since before; a problem if any did."""
    return rt.drop_new_cores(ctx, before, "nanoFramework.nanoCLR" if ctx.nano else "mono-sgen")


def kill_ours(ctx):
    names = ctx.remote.out(f"ls {ROOT}/runtimes 2>/dev/null").split()
    folders = [f"{ROOT}/runtimes/{n}" for n in names if qnx_procs.FOLDER.fullmatch(f"/{n}")]
    if folders:
        ctx.remote.run(qnx_procs.kill_from("KILL", *folders))


def probe_target(ctx):
    rc, out, err = ctx.remote.run("uname -p; cd -P /tmp && pwd -P")
    lines = out.split()
    if rc or len(lines) < 2:
        fail(f"cannot reach {ctx.a.host}: {(out + err).strip()}")
    ctx.arch = "aarch64" if lines[0].startswith("aarch64") else "x86_64" if lines[0].startswith("x86_64") else None
    if ctx.arch is None:
        fail(f"unknown processor {lines[0]!r} from uname -p")
    ctx.tmp_phys = lines[1]
    ctx.phys = f"{ctx.tmp_phys}/{ROOT.rsplit('/', 1)[1]}"
    if ctx.remote.out(f"ls -d {ROOT} 2>/dev/null").strip():
        print(f"removing what an earlier run left on the target: {ROOT}", flush=True)
        kill_ours(ctx)
        ctx.remote.run(f"rm -rf {ROOT}; sync")


# --- setup -------------------------------------------------------------------------------------------------------------

def prepare_work(work):
    if work == REPO or REPO in work.parents:
        fail("--work must be outside the repository")
    for d in work.parents:  # MSBuild would import these into the project
        for f in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
            if (d / f).exists():
                fail(f"{d / f} would be imported by the project: use a --work elsewhere")
    if work.exists():
        if not work.is_dir() or (any(work.iterdir()) and not (work / MARKER_FILE).is_file()):
            fail(f"{work} exists and was not made by this tool: remove it or choose another --work")

        def writable(func, path, _):
            os.chmod(path, stat.S_IWRITE)
            func(path)
        shutil.rmtree(work, **({"onexc": writable} if sys.version_info >= (3, 12) else {"onerror": writable}))
    work.mkdir(parents=True)
    (work / MARKER_FILE).write_text("made by tools/qclr_debug_test.py; emptied on each run\n", encoding="utf-8")
    for d in ("feed", "packages", "logs", "projects"):
        (work / d).mkdir()


def publish_adapter(ctx):
    out = ctx.work / "adapter"
    r = ctx.run("publish-adapter", ["dotnet", "publish", str(ADAPTER_PROJ), "-c", "Release", "-o", str(out), "-nologo",
                                    "-tl:off", "-nodeReuse:false", "-p:RestoreLockedMode=true"], cwd=REPO, env=ctx.pack_env)
    ctx.adapter = out / "qclr-debug.dll"
    if r.rc or not ctx.adapter.is_file():
        fail(f"publishing {ADAPTER_PROJ} failed: {r.brief(1500)}")


def write_project(ctx):
    """The Mono leg's project and its Directory.Build.props (QClrMonoRuntime)."""
    p = ctx.projects
    write_feed_files(ctx)
    props = ET.Element("Project")
    group = ET.SubElement(props, "PropertyGroup")
    ET.SubElement(group, "QClrMonoRuntime").text = ctx.mono + os.sep
    ET.indent(props)
    (p / "Directory.Build.props").write_text(ET.tostring(props, encoding="unicode") + "\n", encoding="utf-8")
    ctx.app_proj = sdk.write_project(p / APP, APP, dict(OutputType="Exe", TargetFramework=sdk.NET,
                                                        EnableDefaultCompileItems="false", ImplicitUsings="disable"),
                                     [(None, [("Compile", {"Include": str(APP_SOURCE), "Link": APP_SOURCE.name})])])


def write_feed_files(ctx):
    """Both legs' nuget.config (the test's own feed and package folder) and global.json (the packed QClr.Sdk)."""
    p = ctx.projects
    config = ET.Element("configuration")
    for section, extra in (("packageSources", {"local": str(ctx.feed)}), ("fallbackPackageFolders", {}),
                           ("auditSources", {})):
        s = ET.SubElement(config, section)
        ET.SubElement(s, "clear")
        for k, v in extra.items():
            ET.SubElement(s, "add", key=k, value=v)
    ET.SubElement(ET.SubElement(config, "config"), "add", key="globalPackagesFolder", value=str(ctx.work / "packages"))
    ET.indent(config)
    (p / "nuget.config").write_text(sdk.xml(config), encoding="utf-8")
    (p / "global.json").write_text(json.dumps({"msbuild-sdks": {"QClr.Sdk": ctx.version}}, indent=2) + "\n",
                                   encoding="utf-8")


def add_target(ctx):
    known = ctx.work / "known_hosts"
    shutil.copy(ctx.a.known_hosts, known)
    r = ctx.qclr("target-add", "target", "add", TARGET, "--host", ctx.a.host, "--identity", str(ctx.a.identity),
                 "--known-hosts", str(known), "--root", ROOT)
    if r.rc:
        fail(f"target add failed: {r.brief()}")


# --- the sessions ------------------------------------------------------------------------------------------------------

def same_path(a, b):
    return os.path.normcase(os.path.normpath(a)) == os.path.normcase(os.path.normpath(b))


def run_steps(ctx, d, steps):
    """Runs a session's steps in order: {name: problems}. A step reports what it found and the session goes on; a step
    that raises ends it (the later ones depend on where it left the program): the session is closed as an IDE would,
    and what it left on the target is that step's problem too. The steps not run are absent."""
    res = {}
    for name, step in steps:
        try:
            res[name] = step() or []
        except Exception as e:  # the program isn't where the next step expects it
            res[name] = [f"{type(e).__name__}: {e}"]
            rc = d.close()
            res[name] += ([] if rc == 0 else [f"adapter exit {rc} after a disconnect"]) + leftovers(ctx)
            break
    return res


def results(names, res, cores):
    """Each check's problems in order; new core files go to the last step that ran."""
    last = [n for n in names if n in res][-1:]
    return [res.get(n, ["not reached"]) + (cores if [n] == last else []) for n in names]


def session_full(ctx):
    s = {}
    cores = core_files(ctx)
    d = Dap(ctx, "full")

    def initialize():
        caps, s["bps"] = d.start(("main-first", "call", "late"), all_exceptions=True)
        filters = [f.get("filter") for f in caps.get("exceptionBreakpointFilters", [])]
        return [] if caps.get("supportsConfigurationDoneRequest") and caps.get("supportsTerminateRequest") \
            and filters == ["all"] else [f"capabilities {caps}"]

    def breakpoints():
        got = [b.get("line") for b in s["bps"]["breakpoints"]]
        return [] if got == [LINE["main-first"], LINE["call"], LINE["late"]] else [f"breakpoints {s['bps']}"]

    def launch():
        seq = d.send("launch", d.launch_args(ctx, no_build=False))
        d.body("configurationDone")  # VS Code's order: before the launch response
        r = d.response(seq, LAUNCH_TIMEOUT)
        if not (r and r.get("success")):
            raise RuntimeError(f"launch response {r}")
        problems = []
        # progressEnd follows the launch response
        if not (d.event("progressStart", 1) and d.event("progressEnd", 5)):
            problems.append("no progressStart/progressEnd")
        if not READY.search(d.output("stderr")):
            problems.append("the ready line wasn't relayed as stderr output")
        return problems

    def main_first():
        b = d.stopped()
        s["main"] = b["threadId"]
        top = d.top(s["main"])
        return [] if b["reason"] == "breakpoint" and top["line"] == LINE["main-first"] and "Main" in top["name"] \
            and same_path(top.get("source", {}).get("path", ""), APP_SOURCE) else [f"stopped {b}, top frame {top}"]

    def next_():
        d.body("next", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        return [] if b["reason"] == "step" and b["threadId"] == s["main"] and top["line"] == LINE["second"] \
            and "Main" in top["name"] else [f"stopped {b}, top frame {top}"]

    def locals_():
        d.body("continue", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        if b["reason"] != "breakpoint" or top["line"] != LINE["call"]:
            return [f"stopped {b}, top frame {top}"]
        s["frame"] = top["id"]
        vs = d.locals(top["id"])
        point = d.children(vs["point"]) if vs.get("point", {}).get("variablesReference") else {}
        ok = "args" in vs and vs.get("a", {}).get("value") == "20" and vs.get("b", {}).get("value") == "22" \
            and point.get("X") == "3" and point.get("Y") == "4"
        return [] if ok else [f"locals { {k: v.get('value') for k, v in vs.items()} }, point {point}"]

    def evaluate():
        total = d.evaluate("a + b", s["frame"])
        hover = d.evaluate("point.X", s["frame"], "hover")
        return [] if total == "42" and hover == "3" else [f"a + b = {total!r}, hover point.X = {hover!r}"]

    def step_in():
        d.body("stepIn", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        vs = d.locals(top["id"])
        # Add's opening brace (a sequence point in a Debug build) or its first statement
        return [] if b["reason"] == "step" and "Add" in top["name"] and top["line"] in (LINE["add-body"] - 1, LINE["add-body"]) \
            and vs.get("x", {}).get("value") == "20" and vs.get("y", {}).get("value") == "22" \
            else [f"stopped {b}, top frame {top}, locals { {k: v.get('value') for k, v in vs.items()} }"]

    def step_out():
        d.body("stepOut", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        if b["reason"] != "step" or "Main" not in top["name"]:
            return [f"stopped {b}, top frame {top}"]
        if top["line"] == LINE["call"]:  # back mid-statement: the assignment to sum is still to run
            d.body("next", {"threadId": s["main"]})
            d.stopped()
            top = d.top(s["main"])
        total = d.evaluate("sum", top["id"])
        return [] if top["line"] == LINE["after-call"] and total == "42" else [f"top frame {top}, sum = {total!r}"]

    def thread():
        d.body("continue", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(b["threadId"])
        listed = [t["id"] for t in d.body("threads")["threads"]]
        vs = d.locals(top["id"])
        box = d.evaluate("box.X", top["id"])
        return [] if b["reason"] == "breakpoint" and b["threadId"] != s["main"] and top["line"] == LINE["late"] \
            and {s["main"], b["threadId"]} <= set(listed) and vs.get("value", {}).get("value") == "42" and box == "42" \
            else [f"stopped {b}, top frame {top}, threads {listed}, value {vs.get('value')}, box.X {box!r}"]

    def exception():
        d.body("continue", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(b["threadId"])
        info = d.body("exceptionInfo", {"threadId": b["threadId"]})
        scopes = [x["name"] for x in d.body("scopes", {"frameId": top["id"]})["scopes"]]
        return [] if b["reason"] == "exception" and b["threadId"] == s["main"] and top["line"] == LINE["throw"] \
            and info.get("exceptionId") == "CLR/System.InvalidOperationException" and "caught" in info.get("description", "") \
            and "Exception" in scopes else [f"stopped {b}, top frame {top}, exceptionInfo {info}, scopes {scopes}"]

    def exit_():
        d.body("continue", {"threadId": s["main"]})
        exited, terminated = d.ended()
        out = d.output("stdout")
        problems = [] if exited and terminated and exited["body"].get("exitCode") == 42 \
            and d.index(exited) < d.index(terminated) else [f"exited {exited}, terminated {terminated}"]
        missing = [t for t in ("[DEBUGAPP] sum 42 3", "[DEBUGAPP] late 42", "[DEBUGAPP] caught") if t not in out]
        return problems + ([f"stdout lacks {missing}: {out[-400:]!r}"] if missing else [])

    def disconnect():
        r = d.request("disconnect", {})
        rc = d.finish()
        return ([] if r and r.get("success") and rc == 0 else [f"disconnect {r}, adapter exit {rc}"]) + leftovers(ctx)

    steps = [("initialize", initialize), ("breakpoints", breakpoints), ("launch", launch), ("main-first", main_first),
             ("next", next_), ("locals", locals_), ("evaluate", evaluate), ("step-in", step_in), ("step-out", step_out),
             ("thread", thread), ("exception", exception), ("exit", exit_), ("disconnect", disconnect)]
    res = run_steps(ctx, d, steps)
    return results([n for n, _ in steps], res, drop_core_files(ctx, cores))


def session_crash(ctx):
    s = {}
    cores = core_files(ctx)
    d = Dap(ctx, "crash")

    def unhandled():
        d.start()
        d.body("launch", d.launch_args(ctx, ["crash"]), LAUNCH_TIMEOUT)
        d.body("configurationDone")  # VS's order: after the launch response
        b = d.stopped()
        s["thread"] = b["threadId"]
        top = d.top(b["threadId"])
        info = d.body("exceptionInfo", {"threadId": b["threadId"]})
        return [] if b["reason"] == "exception" and top["line"] == LINE["crash"] \
            and info.get("exceptionId") == "CLR/System.InvalidOperationException" \
            and "unhandled on a worker" in info.get("description", "") \
            else [f"stopped {b}, top frame {top}, exceptionInfo {info}"]

    def exit_():
        d.body("continue", {"threadId": s["thread"]})
        exited, terminated = d.ended()
        code = exited["body"].get("exitCode") if exited else None
        print(f"[DBG] measure crash/exit-code: {code}", flush=True)
        r = d.request("disconnect", {})
        rc = d.finish()
        # 1: Mono's unhandled-exception exit (not 130, a stop, or 125, a tool error)
        problems = [] if exited and terminated and code == 1 else [f"exited {exited}, terminated {terminated}"]
        return problems + ([] if r and r.get("success") and rc == 0 else [f"disconnect {r}, adapter exit {rc}"]) \
            + leftovers(ctx)

    steps = [("unhandled", unhandled), ("exit", exit_)]
    return results([n for n, _ in steps], run_steps(ctx, d, steps), drop_core_files(ctx, cores))


def session_step(ctx):
    """Steps that would leave the app's code without Just My Code (on by default)."""
    s = {}
    cores = core_files(ctx)
    d = Dap(ctx, "step")

    def step(command, mark, via=()):
        """Steps until the mark's line, passing only through the lines in `via`."""
        while True:
            d.body(command, {"threadId": s["main"]})
            b = d.stopped(20)
            top = d.top(s["main"])
            ok = b["reason"] == "step" and b["threadId"] == s["main"] and "Main" in top["name"] \
                and same_path(top.get("source", {}).get("path", ""), APP_SOURCE)
            if ok and top["line"] == LINE[mark]:
                return []
            if not (ok and top["line"] in via):
                return [f"{command} to {mark}: stopped {b}, top frame {top}"]
            via = [v for v in via if v != top["line"]]

    def over_throw():
        d.start(("throw",))
        d.body("launch", d.launch_args(ctx), LAUNCH_TIMEOUT)
        d.body("configurationDone")
        b = d.stopped()
        s["main"] = b["threadId"]
        top = d.top(s["main"])
        if b["reason"] != "breakpoint" or top["line"] != LINE["throw"]:
            raise RuntimeError(f"stopped {b}, top frame {top}")
        # a throw is the last sequence point on its path, and Main has no caller to land in: without Just My Code, Mono
        # steps into the exception's constructor (a frame with no source)
        return step("next", "catch")

    def into_framework():
        # first: the catch block's "{" is a sequence point of its own in a Debug build; second: over Console.WriteLine
        # and the interpolation (System.Console's and CoreLib's); the session ends below either way
        problems = step("next", "print-caught", via=[LINE["catch"] + 1]) + step("stepIn", "end-catch")
        out = d.output("stdout")
        d.body("continue", {"threadId": s["main"]})
        exited, terminated = d.ended()
        r = d.request("disconnect", {})
        rc = d.finish()
        problems += [] if "[DEBUGAPP] caught" in out else [f"stdout lacks the caught line: {out[-300:]!r}"]
        problems += [] if exited and terminated and exited["body"].get("exitCode") == ctx.full_exit \
            else [f"exited {exited}, terminated {terminated}"]
        return problems + ([] if r and r.get("success") and rc == 0 else [f"disconnect {r}, adapter exit {rc}"]) \
            + leftovers(ctx)

    steps = [("over-throw", over_throw), ("into-framework", into_framework)]
    return results([n for n, _ in steps], run_steps(ctx, d, steps), drop_core_files(ctx, cores))


def stop_session(ctx, label, breakpoints, when, stop):
    """A sleeping program stopped by `stop` ("disconnect" or "terminate") once `when(d)` has run; problems."""
    cores = core_files(ctx)
    d = Dap(ctx, label)
    try:
        d.start(breakpoints)
        problems = when(d) or []
        t0 = time.monotonic()
        seq = d.send(stop, {})
        r = d.response(seq, 10)
        answered = time.monotonic() - t0
        exited, terminated = d.ended()
        took = time.monotonic() - t0
        # VS Code's Stop: terminate, then disconnect once terminated comes; the adapter must still answer it
        after = d.request("disconnect", {}, 3) if stop == "terminate" and terminated else None
        if stop == "terminate" and not (after and after.get("success")):
            problems.append(f"the disconnect after terminated wasn't answered: {after}")
        rc = d.finish()
        code = exited["body"].get("exitCode") if exited else None
        print(f"[DBG] measure {label}: answered in {answered:.1f}s, terminated after {took:.1f}s, exit code {code}",
              flush=True)
        problems += [] if r and r.get("success") and answered < 2 and terminated and rc == 0 \
            else [f"{stop} {r} after {answered:.1f}s, terminated {terminated}, adapter exit {rc}"]
        # VS Code kills the adapter's process tree once disconnect is answered: the program must be gone by then
        if stop == "disconnect" and r and terminated and d.index(terminated) > d.index(r):
            problems.append("disconnect was answered before terminated (VS Code would kill qclr-run mid-stop)")
        # a stopped run doesn't dump the nanoCLR runner's startup output, held back while the program printed nothing
        # (task 0014 step 7)
        startup = re.compile(r"(Loading Assemblies|Debugger listening on|Created EE)")
        if dumped := [l for l in d.output("stdout").splitlines() if startup.match(l)]:
            problems.append(f"the runner's startup output was shown after the stop: {dumped[:3]}")
    except Exception as e:  # reported as this check's failure
        rc = d.close()
        problems = [f"{type(e).__name__}: {e}"] + ([] if rc == 0 else [f"adapter exit {rc} after a disconnect"])
    return problems + leftovers(ctx) + drop_core_files(ctx, cores)


def session_stops(ctx):
    def at_breakpoint(d):
        d.body("launch", d.launch_args(ctx, mode="sleep"), LAUNCH_TIMEOUT)
        d.body("configurationDone")
        b = d.stopped()
        return [] if b["reason"] == "breakpoint" else [f"stopped {b}"]
    while_stopped = stop_session(ctx, "while-stopped", ("main-first",), at_breakpoint, "disconnect")

    pause = ["not reached"]

    def sleeping(d):
        d.body("launch", d.launch_args(ctx, mode="sleep"), LAUNCH_TIMEOUT)
        d.body("configurationDone")
        deadline = time.monotonic() + 30
        while "[DEBUGAPP] sleeping" not in d.output("stdout"):
            if time.monotonic() > deadline:
                raise RuntimeError("the program never printed its sleeping line")
            time.sleep(0.2)

    def paused_then_running(d):
        sleeping(d)
        d.body("pause", {"threadId": d.body("threads")["threads"][0]["id"]})
        b = d.stopped(15)
        pause[:] = [] if b["reason"] == "pause" else [f"stopped {b}"]
        d.body("continue", {"threadId": b["threadId"]})
        time.sleep(1)  # running again
    while_running = stop_session(ctx, "while-running", (), paused_then_running, "disconnect")
    terminate = stop_session(ctx, "terminate", (), sleeping, "terminate")

    def held(d):
        d.body("launch", d.launch_args(ctx, mode="sleep"), LAUNCH_TIMEOUT)  # the adapter now holds Main for configurationDone
        time.sleep(3)  # the sleeping line comes about 0.3 s after a resume; the hold lasts 10 s
        return []
    config_wait = stop_session(ctx, "config-wait", (), held, "disconnect")
    out = ctx.sessions[-1].output("stdout")
    config_wait += [f"Main ran: {out[-300:]!r}"] if "[DEBUGAPP] sleeping" in out else []
    return while_stopped, pause, while_running, terminate, config_wait


def session_errors(ctx):
    d = Dap(ctx, "unknown-target")
    try:
        d.start()
        r = d.request("launch", d.launch_args(ctx, target="nosuchtarget"), LAUNCH_TIMEOUT)
        terminated = d.event("terminated", 30)
        d.request("disconnect", {}, 10)
        rc = d.finish()
        message = (r or {}).get("message", "") + json.dumps((r or {}).get("body", {}))
        return [] if r and not r.get("success") and "QCLR1044" in message and terminated and rc == 0 \
            else [f"launch {r}, terminated {terminated}, adapter exit {rc}"]
    except Exception as e:  # reported as this check's failure
        rc = d.close()
        return [f"{type(e).__name__}: {e}"] + ([] if rc == 0 else [f"adapter exit {rc} after a disconnect"]) \
            + leftovers(ctx)


# --- the nanoCLR leg (task 0014) ---------------------------------------------------------------------------------------

def write_nano_projects(ctx):
    """nuget.config and global.json as the Mono leg's; the interpreter builds (outside the repository the SDK has no
    default; every run here is a debug run, on --debug-interpreter's build, and --interpreter's native_assemblies.json
    must match it); DebugApp.cs compiled in place by a project per mode."""
    write_feed_files(ctx)
    props = ET.Element("Project")
    group = ET.SubElement(props, "PropertyGroup")
    ET.SubElement(group, "QClrInterpreterBuild").text = ctx.interpreter + os.sep
    ET.SubElement(group, "QClrDebugInterpreterBuild").text = ctx.debug_interpreter + os.sep
    ET.indent(props)
    (ctx.projects / "Directory.Build.props").write_text(ET.tostring(props, encoding="unicode") + "\n", encoding="utf-8")
    ctx.nano_projs = {}
    for mode, (name, symbol) in NANO_APPS.items():
        props = dict(OutputType="Exe", TargetFramework=rt.NANO, EnableDefaultCompileItems="false")
        if symbol:
            props["DefineConstants"] = f"$(DefineConstants);{symbol}"
        ctx.nano_projs[mode] = sdk.write_project(ctx.projects / name, name, props, [(None, [
            rt.META_ITEM, ("Compile", {"Include": str(NANO_SOURCE), "Link": NANO_SOURCE.name})])])


def nano_values(vs):
    return {k: v.get("value") for k, v in vs.items()}


def session_nano_full(ctx):
    s = {}
    cores = core_files(ctx)
    d = Dap(ctx, "nano-full")

    def initialize():
        caps, s["bps"] = d.start(("main-first", "call", "late", "unbound"))
        filters = [f.get("filter") for f in caps.get("exceptionBreakpointFilters", [])]
        return [] if caps.get("supportsConfigurationDoneRequest") and filters == ["all"] else [f"capabilities {caps}"]

    def breakpoints():
        # before the program has loaded, each is answered verified on its own line
        got = [(b.get("line"), b.get("verified")) for b in s["bps"]["breakpoints"]]
        return [] if got == [(LINE[m], True) for m in ("main-first", "call", "late", "unbound")] \
            else [f"breakpoints {s['bps']}"]

    def launch():
        seq = d.send("launch", d.launch_args(ctx, no_build=False))
        d.body("configurationDone")  # VS Code's order
        r = d.response(seq, LAUNCH_TIMEOUT)
        if not (r and r.get("success")):
            raise RuntimeError(f"launch response {r}")
        problems = [] if d.event("progressStart", 1) and d.event("progressEnd", 5) else ["no progressStart/progressEnd"]
        err = d.output("stderr")
        if not re.search(rt.NANO_READY, err, re.M) or "[qclr-run] symbols: " not in err:
            problems.append("the nanoCLR ready line or the symbols line wasn't relayed as stderr output")
        # bound at the program's load: only the comment line's moves, to the next statement (the try block's "{", or
        # the throw)
        moved = [e["body"] for e in d.events("breakpoint")]
        unbound = s["bps"]["breakpoints"][3]
        bp = moved[0].get("breakpoint", {}) if len(moved) == 1 and moved[0].get("reason") == "changed" else {}
        if not (bp.get("id") == unbound.get("id") and bp.get("verified")
                and bp.get("line") in (LINE["unbound"] + 2, LINE["throw"])):
            problems.append(f"breakpoint events {moved} (expected the comment line's, id {unbound.get('id')}, moved)")
        return problems

    def main_first():
        b = d.stopped(120)
        s["main"] = b["threadId"]
        top = d.top(s["main"])
        return [] if b["reason"] == "breakpoint" and top["line"] == LINE["main-first"] and top["name"].endswith("DebugApp.Main") \
            and same_path(top.get("source", {}).get("path", ""), APP_SOURCE) else [f"stopped {b}, top frame {top}"]

    def next_():
        d.body("next", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        return [] if b["reason"] == "step" and top["line"] == LINE["second"] else [f"stopped {b}, top frame {top}"]

    def locals_():
        d.body("continue", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        if b["reason"] != "breakpoint" or top["line"] != LINE["call"]:
            return [f"stopped {b}, top frame {top}"]
        s["frame"] = top["id"]
        vs = d.locals(top["id"])
        point = d.children(vs["point"]) if vs.get("point", {}).get("variablesReference") else {}
        numbers = d.children(vs["numbers"]) if vs.get("numbers", {}).get("variablesReference") else {}
        banner = vs.get("banner", {}).get("value", "")
        ok = vs.get("a", {}).get("value") == "20" and vs.get("b", {}).get("value") == "22" and point == {"X": "3", "Y": "4"} \
            and numbers == {"[0]": "5", "[1]": "6", "[2]": "7"} and banner == '"' + "q" * 150 + '|end"'
        return [] if ok else [f"locals {nano_values(vs)}, point {point}, numbers {numbers}"]

    def evaluate():
        got = {e: d.evaluate(e, s["frame"], "hover" if e == "point.X" else "watch")
               for e in ("point.X", "numbers[1]", "banner.Length", "a + b")}
        return [] if got["point.X"] == "3" and got["numbers[1]"] == "6" and got["banner.Length"] == "154" \
            and "nanoCLR" in got["a + b"] else [f"evaluated {got}"]

    def step_in():
        d.body("stepIn", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        vs = d.locals(top["id"])
        return [] if b["reason"] == "step" and top["name"].endswith(".Add") \
            and top["line"] in (LINE["add-body"] - 1, LINE["add-body"]) \
            and vs.get("x", {}).get("value") == "20" and vs.get("y", {}).get("value") == "22" \
            else [f"stopped {b}, top frame {top}, locals {nano_values(vs)}"]

    def step_out():
        d.body("stepOut", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        if b["reason"] != "step" or not top["name"].endswith("DebugApp.Main"):
            return [f"stopped {b}, top frame {top}"]
        if top["line"] == LINE["call"]:  # back mid-statement: the assignment to sum is still to run
            d.body("next", {"threadId": s["main"]})
            d.stopped()
            top = d.top(s["main"])
        total = d.evaluate("sum", top["id"])
        return [] if top["line"] == LINE["after-call"] and total == "42" else [f"top frame {top}, sum = {total!r}"]

    def next_out():
        # to the call of Point.Sum, into it, then Next off its last line ("}") back to Main's next line
        d.body("next", {"threadId": s["main"]})
        d.stopped()
        d.body("stepIn", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        if b["reason"] != "step" or not top["name"].endswith("Point.Sum") \
                or top["line"] not in (LINE["sum-body"] - 1, LINE["sum-body"]):
            return [f"stepIn: stopped {b}, top frame {top}"]
        seen = []
        for _ in range(4):
            d.body("next", {"threadId": s["main"]})
            d.stopped()
            top = d.top(s["main"])
            seen.append((top["name"], top["line"]))
            if top["name"].endswith("DebugApp.Main"):
                break
        both = d.evaluate("both", top["id"])
        return [] if top["name"].endswith("DebugApp.Main") and top["line"] == LINE["after-sum"] and both == "7" \
            else [f"next through Point.Sum: {seen}, both = {both!r}"]

    def thread():
        d.body("continue", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(b["threadId"])
        listed = [t["id"] for t in d.body("threads")["threads"]]
        box = d.evaluate("box.X", top["id"])
        return [] if b["reason"] == "breakpoint" and b["threadId"] != s["main"] and top["line"] == LINE["late"] \
            and {s["main"], b["threadId"]} <= set(listed) and box == "42" \
            else [f"stopped {b}, top frame {top}, threads {listed}, box.X {box!r}"]

    def exception():
        d.body("setExceptionBreakpoints", {"filters": ["all"]})
        d.body("continue", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(b["threadId"])
        info = d.body("exceptionInfo", {"threadId": b["threadId"]})
        scopes = [x["name"] for x in d.body("scopes", {"frameId": top["id"]})["scopes"]]
        return [] if b["reason"] == "exception" and b["threadId"] == s["main"] and top["line"] == LINE["here-throw"] \
            and info.get("exceptionId") == "CLR/System.InvalidOperationException" and info.get("description") == "caught here" \
            and "Exception" in scopes else [f"stopped {b}, top frame {top}, exceptionInfo {info}, scopes {scopes}"]

    def next_same():
        d.body("setExceptionBreakpoints", {"filters": []})
        d.body("next", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        return [] if b["reason"] == "step" and top["name"].endswith(".CatchHere") \
            and top["line"] in (LINE["here-catch"], LINE["here-catch"] + 1) else [f"stopped {b}, top frame {top}"]

    def next_caller():
        d.body("setBreakpoints", {"source": {"path": str(APP_SOURCE)}, "breakpoints": [{"line": LINE["call-thrower"]}]})
        d.body("continue", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        if b["reason"] != "breakpoint" or top["line"] != LINE["call-thrower"]:
            return [f"continue: stopped {b}, top frame {top}"]
        d.body("next", {"threadId": s["main"]})
        b = d.stopped()
        top = d.top(s["main"])
        return [] if b["reason"] == "step" and top["name"].endswith("DebugApp.Main") \
            and top["line"] in (LINE["catch-caller"], LINE["catch-caller"] + 1) else [f"stopped {b}, top frame {top}"]

    def exit_():
        d.body("continue", {"threadId": s["main"]})
        exited, terminated = d.ended()
        out = d.output("stdout")
        problems = [] if exited and terminated and exited["body"].get("exitCode") == 0 \
            and d.index(exited) < d.index(terminated) else [f"exited {exited}, terminated {terminated}"]
        # whole lines: "[DEBUGAPP] caught" is also the start of the other two
        lines = {l.strip() for l in out.splitlines()}
        missing = [t for t in ("[DEBUGAPP] sum 42 3", "[DEBUGAPP] both 7", "[DEBUGAPP] late 42", "[DEBUGAPP] caught here",
                               "[DEBUGAPP] caught in the caller", "[DEBUGAPP] caught", "[DEBUGAPP] done 7 154 7")
                   if t not in lines]
        return problems + ([f"stdout lacks {missing}: {out[-400:]!r}"] if missing else [])

    def disconnect():
        r = d.request("disconnect", {})
        rc = d.finish()
        return ([] if r and r.get("success") and rc == 0 else [f"disconnect {r}, adapter exit {rc}"]) + leftovers(ctx)

    steps = [("initialize", initialize), ("breakpoints", breakpoints), ("launch", launch), ("main-first", main_first),
             ("next", next_), ("locals", locals_), ("evaluate", evaluate), ("step-in", step_in), ("step-out", step_out),
             ("next-out", next_out), ("thread", thread), ("exception", exception), ("next-same", next_same),
             ("next-caller", next_caller), ("exit", exit_), ("disconnect", disconnect)]
    return results([n for n, _ in steps], run_steps(ctx, d, steps), drop_core_files(ctx, cores))


def session_nano_crash(ctx):
    s = {}
    cores = core_files(ctx)
    d = Dap(ctx, "nano-crash")

    def unhandled():
        d.start()
        d.body("launch", d.launch_args(ctx, mode="crash"), LAUNCH_TIMEOUT)
        d.body("configurationDone")  # VS's order: after the launch response
        b = d.stopped(120)
        s["thread"] = b["threadId"]
        info = d.body("exceptionInfo", {"threadId": b["threadId"]})
        frames = d.body("stackTrace", {"threadId": b["threadId"], "startFrame": 0, "levels": 20})["stackFrames"]
        print(f"[DBG] measure ncrash/frames: {[(f['name'], f['line']) for f in frames]}", flush=True)
        return [] if b["reason"] == "exception" and info.get("exceptionId") == "CLR/System.InvalidOperationException" \
            and info.get("description") == "unhandled on a worker" else [f"stopped {b}, exceptionInfo {info}"]

    def exit_():
        d.body("continue", {"threadId": s["thread"]})
        exited, terminated = d.ended()
        out = d.output("stdout")
        r = d.request("disconnect", {})
        rc = d.finish()
        # nanoCLR reports the uncaught exception and carries on: the program's own end, 0
        problems = [] if exited and terminated and exited["body"].get("exitCode") == 0 \
            and "[DEBUGAPP] after the crash 42" in out else [f"exited {exited}, terminated {terminated}, stdout {out[-300:]!r}"]
        return problems + ([] if r and r.get("success") and rc == 0 else [f"disconnect {r}, adapter exit {rc}"]) \
            + leftovers(ctx)

    steps = [("unhandled", unhandled), ("exit", exit_)]
    return results([n for n, _ in steps], run_steps(ctx, d, steps), drop_core_files(ctx, cores))


def session_nano_attach(ctx):
    """An attach to DebugAppSleep held by a dotnet run of its own (QClrDebugPort=0, the token, stdin as the stop channel)."""
    s = {}
    cores = core_files(ctx)
    token = ctx.work / "attach-token"
    token.write_text(uuid.uuid4().hex + uuid.uuid4().hex, encoding="ascii")
    run = rt.Live(ctx, "nano-attach-run", ["dotnet", "run", "--project", str(ctx.nano_projs["sleep"]), "--no-build",
                                           "-p:QClrDebugPort=0", "-p:QClrStopOnStdin=true", f"-p:QClrDebugTokenFile={token}"],
                  cwd=ctx.projects, stdin=subprocess.PIPE)
    d = Dap(ctx, "nano-attach")

    def attach():
        m = run.wait_for(rt.NANO_READY, "err", LAUNCH_TIMEOUT)
        if not m:
            raise RuntimeError(f"no ready line from the dotnet run: {run.text('err')[-600:]!r}")
        symbols = [l[len("[qclr-run] symbols: "):] for l in run.text("err").splitlines() if l.startswith("[qclr-run] symbols: ")]
        d.start()
        seq = d.send("attach", {"runtime": "nanoclr", "address": "127.0.0.1", "port": int(m[1]), "tokenFile": str(token),
                                "symbols": symbols})
        d.body("configurationDone")
        r = d.response(seq, 60)
        return [] if r and r.get("success") else [f"attach {r}"]

    def output():
        deadline = time.monotonic() + 30
        while "[DEBUGAPP] sleeping 42" not in d.output("console"):
            if time.monotonic() > deadline:
                return [f"no relayed program line in the console output: {d.output()[-400:]!r}"]
            time.sleep(0.2)
        return []

    def pause():
        d.body("pause", {"threadId": d.body("threads")["threads"][0]["id"]})
        b = d.stopped(15)
        s["thread"] = b["threadId"]
        frames = d.body("stackTrace", {"threadId": b["threadId"], "startFrame": 0, "levels": 20})["stackFrames"]
        # mscorlib's Thread.Sleep (no source) on top; the app's first frame is Main, on the sleep's line
        mine = next((f for f in frames if same_path((f.get("source") or {}).get("path", ""), APP_SOURCE)), None)
        return [] if b["reason"] == "pause" and mine and mine["name"].endswith("DebugApp.Main") \
            and mine["line"] == LINE["sleep"] \
            else [f"stopped {b}, frames {[(f['name'], f['line']) for f in frames]}"]

    def detach():
        r = d.request("disconnect", {})
        rc = d.finish()
        problems = [] if r and r.get("success") and rc == 0 else [f"disconnect {r}, adapter exit {rc}"]
        time.sleep(2)
        if run.p.poll() is not None:
            problems.append(f"the program ended with the detach: {run.text('err')[-300:]!r}")
        run.p.stdin.close()
        code = run.finish(60)
        return problems + ([] if code == 130 else [f"the run's exit after closing its stdin: {code}"]) + leftovers(ctx)

    def stop_run():
        if run.p.poll() is None:
            run.p.stdin.close()
            run.finish(60)

    def stopping(step):
        """A step that, failing, stops the held run too before run_steps looks for leftovers."""
        def run_step():
            try:
                return step()
            except Exception:
                d.close()
                stop_run()
                raise
        return run_step

    steps = [("attach", stopping(attach)), ("output", stopping(output)), ("pause", stopping(pause)), ("detach", detach)]
    try:
        return results([n for n, _ in steps], run_steps(ctx, d, steps), drop_core_files(ctx, cores))
    finally:
        stop_run()


def cleanup(ctx):
    for d in ctx.sessions:
        if d.p.poll() is None:
            subprocess.run(["taskkill", "/F", "/T", "/PID", str(d.p.pid)], capture_output=True)
    if ctx.phys:
        kill_ours(ctx)
        if ctx.tool:
            ctx.qclr("clean-all", "clean", TARGET, "--all")
        rc, out, err = ctx.remote.run(f"rm -rf {ROOT}; sync")
        if rc or ctx.remote.out(f"ls -d {ROOT} 2>/dev/null").strip():
            print(f"warning: could not remove {ROOT} from the target: {(out + err).strip()}", flush=True)


def main():
    started = time.monotonic()
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", type=Path, required=True)
    ap.add_argument("--runtime", choices=("mono", "nanoclr"), default="mono")
    ap.add_argument("--mono-runtime")
    ap.add_argument("--identity", type=Path, default=rt.DEFAULT_IDENTITY)
    ap.add_argument("--interpreter", default=str(rt.DEFAULT_INTERPRETER))
    ap.add_argument("--debug-interpreter", default=str(rt.DEFAULT_DEBUG_INTERPRETER))
    ap.add_argument("--corelib", type=Path, default=sdk.DEFAULT_CORELIB)
    ap.add_argument("--mdp", type=Path, default=sdk.DEFAULT_MDP)
    ap.add_argument("--work", type=Path, default=DEFAULT_WORK)
    a = ap.parse_args()
    if os.name != "nt":
        fail("Windows only (taskkill)")
    nano = a.runtime == "nanoclr"
    if not nano and not a.mono_runtime:
        fail("the Mono leg needs --mono-runtime")
    global APP_SOURCE
    APP_SOURCE, marks, expected = (NANO_SOURCE, NANO_MARKS, EXPECTED_NANO) if nano else (MONO_SOURCE, MARKS, EXPECTED)
    a.corelib, a.mdp, a.known_hosts, a.identity = (a.corelib.resolve(), a.mdp.resolve(), a.known_hosts.resolve(),
                                                   a.identity.expanduser().resolve())
    a.interpreter = str(Path(a.interpreter).resolve())
    a.debug_interpreter = str(Path(a.debug_interpreter).resolve())
    for f in [*(a.corelib / f"mscorlib.{e}" for e in ("dll", "pe", "pdbx")), a.mdp / sdk.MDP_DLL, a.known_hosts,
              a.identity, sdk.SDK_PROJ, APP_SOURCE]:
        if not f.is_file():
            fail(f"missing {f}")
    for tool in ("dotnet", "ssh", "taskkill"):
        if shutil.which(tool) is None:
            fail(f"{tool} is not on PATH")
    LINE.update({m[1]: i + 1 for i, l in enumerate(APP_SOURCE.read_text(encoding="utf-8").splitlines())
                 if (m := re.search(r"// QCLR-DEBUG: (\S+)", l))})
    missing = marks - LINE.keys()
    if missing:
        fail(f"{APP_SOURCE} lacks the QCLR-DEBUG lines {sorted(missing)}")
    work = a.work.resolve()
    prepare_work(work)
    ctx = rt.Context(a, work)
    ctx.sessions, ctx.adapter, ctx.app_proj, ctx.nano_projs = [], None, None, {}
    # the full run's exit code: the Mono app's own, nanoCLR's runner always 0
    ctx.nano, ctx.full_exit = nano, 0 if nano else 42

    probe_target(ctx)
    free = rt.free_kib(ctx)
    if nano:
        for build in (ctx.interpreter, ctx.debug_interpreter):
            if not (Path(build.replace("{arch}", ctx.arch)) / "native_assemblies.json").is_file():
                fail(f"{build} isn't a nanoCLR build for {ctx.arch} (no native_assemblies.json)")
        # the runtime, three apps and the runs' logs need a few MB; a runner's core file alone is about 27 MB
        if free < NANO_MIN_KIB:
            cores = sorted(core_files(ctx))
            fail(f"the target's /tmp has {free} KiB free and the nanoCLR leg needs {NANO_MIN_KIB}" +
                 (f"; nanoCLR core files in {rt.DUMPER} (remove them if they are a test's): {cores}" if cores else ""))
        ctx.mono = ""
    else:
        ctx.mono = str(Path(a.mono_runtime.replace("{arch}", ctx.arch)).resolve())
        if not (Path(ctx.mono) / rt.MONO).is_file() or not (Path(ctx.mono) / ".qclr-mono-runtime").is_file():
            fail(f"{ctx.mono} isn't a runtime-only Mono stage (mono_qnx_run.py --runtime-only --libs-pack ...)")
        need = sum(-(-f.stat().st_size // 4096) * 4 for f in Path(ctx.mono).rglob("*") if f.is_file()) + MONO_MARGIN
        if free < need:
            fail(f"the target's /tmp has {free} KiB free and the test needs about {need}")

    check = Checks()
    try:  # the setup too: a failure there still removes the root
        rt.pack_sdk(ctx)
        publish_adapter(ctx)
        (write_nano_projects if nano else write_project)(ctx)
        add_target(ctx)
        # built once here, so a session that fails early can't leave the --no-build ones without a build
        for proj in ctx.nano_projs.values() if nano else [ctx.app_proj]:
            r = ctx.dotnet(f"build-{proj.stem}", "build", str(proj), "-nologo", "-tl:off", "-v:q")
            if r.rc:
                fail(f"building {proj.stem} failed: {r.brief(1500)}")
        print(f"setup: QClr.Sdk {ctx.version}, {a.runtime}, target {a.host} ({ctx.arch}, /tmp -> {ctx.tmp_phys}, "
              f"{free} KiB free), {time.monotonic() - started:.0f} s", flush=True)
        stops = (["stop/while-stopped", "stop/pause", "stop/while-running", "stop/terminate", "stop/config-wait"],
                 session_stops)
        errors = (["errors/unknown-target"], lambda c: [session_errors(c)])
        if nano:
            groups = [(["nfull/" + n for n in ("initialize", "breakpoints", "launch", "main-first", "next", "locals",
                                               "evaluate", "step-in", "step-out", "next-out", "thread", "exception",
                                               "next-same", "next-caller", "exit", "disconnect")], session_nano_full),
                      (["ncrash/unhandled", "ncrash/exit"], session_nano_crash),
                      (["nstep/over-throw", "nstep/into-framework"], session_step),
                      (["n" + n for n in stops[0]], stops[1]),
                      (["nattach/attach", "nattach/output", "nattach/pause", "nattach/detach"], session_nano_attach),
                      (["n" + n for n in errors[0]], errors[1])]
        else:
            groups = [(["full/initialize", "full/breakpoints", "full/launch", "full/main-first", "full/next", "full/locals",
                        "full/evaluate", "full/step-in", "full/step-out", "full/thread", "full/exception", "full/exit",
                        "full/disconnect"], session_full),
                      (["crash/unhandled", "crash/exit"], session_crash),
                      (["step/over-throw", "step/into-framework"], session_step), stops, errors]
        for names, func in groups:
            try:
                found = func(ctx)
            except Exception as e:  # a crashed group fails its checks; the others still run
                found = [[f"crashed: {e!r}"]] * len(names)
                for d in ctx.sessions:
                    if d.p.poll() is None:
                        d.close()
            for name, problems in zip(names, found):
                check(name, problems)
            kill_ours(ctx)  # whatever a failed group left can't be blamed on the next one (already reported)
    finally:
        cleanup(ctx)
    print(f"[DBG] summary pass={check.passed} fail={len(check.results) - check.passed} expected={expected} "
          f"time={time.monotonic() - started:.0f}s")
    print(f"output: {work}")
    sys.exit(0 if check.passed == len(check.results) == expected else 1)


if __name__ == "__main__":
    main()
