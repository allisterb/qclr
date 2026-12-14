"""On-target tests for QClr.Usb's UVC streaming and QClr.Rt's FileWriter (task 0022, step 3).

Usage: python -I tools/qclr_uvc_test.py [--host-aarch64 HOST --known-hosts-aarch64 FILE]
                                        [--host-x86_64 HOST --known-hosts-x86_64 FILE]
                                        [--identity KEY] [--work DIR] [--no-build] [--quick]

Builds ext/qclr-examples/usb/Webcam and tests/uvc/UvcChecks with dotnet (QClr.Sdk, both architectures; both set
AllowUnsafeBlocks false, and qclr_sdk_test's tier0-unsafe-off case shows an unsafe block is then CS0227), copies them
to /tmp/qclr-uvc on each target over SSH (host keys pinned by the known_hosts file) and runs the cases one at a time,
each under a kill timer at priority 20 so a stuck stream can't outlive it.

The aarch64 host is the board with the camera (a Pi 4 with a C270):
  webcam-320, webcam-640   Webcam streams 100 frames at 320x240 @ 15 and 640x480 @ 5: none dropped, no overruns, no
                           bus losses; the last frame comes back as a PPM of the right size that isn't uniform
  checks-camera            UvcChecks camera: EBUSY on a second start, EINVAL for small storage, EBADF after a
                           copy's Dispose, a bigger second mode, a span kept past its stream read without a fault
  busy                     100 ms of CPU work after each frame at priority 10: every frame arrives (overruns and bus
                           losses are reported, not errors)
  load                     a priority-10 spin on every core while streaming at the default event priority (15): every
                           frame arrives with no bus losses (at 9 the load starves Open; task 0022 open item 1)
  sigterm                  SIGTERM mid-stream ends the process within 2 s, and a rerun streams again
  files                    UvcChecks files (FileWriter's errors, stale copies, slots) and the written file's contents
The x86_64 host (the QEMU guest, no camera) runs files and nodevice (Open gives NoDevice within its 2 s timeout + 1 s).
A missing host's cases are reported SKIP. --quick drops webcam-640 and load. --work (default %TEMP%\\qclr-uvc-test)
keeps the fetched images, with a PNG of each beside it. Exit 0 only if every case that ran passed.

Example: python -I tools/qclr_uvc_test.py --host-aarch64 192.168.8.129 --known-hosts-aarch64 <pi known_hosts>
             --host-x86_64 192.168.8.202 --known-hosts-x86_64 D:/qflat-dap/step1/known_hosts
"""
import argparse, math, re, shlex, subprocess, sys, tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import ppm_to_png, qnx_procs  # noqa: E402  (tools/, beside this script)

REPO = Path(__file__).resolve().parent.parent
PROJECTS = {"Webcam": REPO / "ext" / "qclr-examples" / "usb" / "Webcam" / "Webcam.csproj",
            "UvcChecks": REPO / "tests" / "uvc" / "UvcChecks" / "UvcChecks.csproj"}
REMOTE = "/tmp/qclr-uvc"
WRITTEN = "hello -42 9223372036854775807 -9223372036854775808 0\n"
STATS = re.compile(r"frames (\d+), (\d+) fps, frame age mean (\d+) us max (\d+) us, dropped (\d+), overruns (\d+), "
                   r"bus losses (\d+), urbs (\d+), errored packets (\d+)")
BUSY = re.compile(r"\[UVC\] busy frames=(\d+) errors=(\d+) dropped=(\d+) overruns=(\d+) bus_losses=(\d+)")


def watchdog(kill, seconds, priority=20):
    """Shell text that starts a background timer (its pid is then in $!) at priority, which kills -9 kill (shell words
    such as "$P") after seconds. End it with kill -9: QNX's sh survives SIGTERM while it waits, and would then still
    run the kill -9 on a pid that may have been reused. It holds none of the session's output (else ssh waits out its
    sleep, which outlives the shell), and it is one sleep, not a polling loop: a loop's process creations at this
    priority would preempt the FIFO 14 camera under test every second."""
    return f"on -p {priority} sh -c \"sleep {seconds}; kill -9 {kill} 2>/dev/null\" </dev/null >/dev/null 2>&1 &"


class Target:
    def __init__(self, host, known_hosts, identity, remote=REMOTE):
        self.dest = "root" + "@" + host
        self.remote = remote  # the folder upload fills and run works in (qclr_vision_test.py passes its own)
        self.opts = ["-i", str(identity), "-o", f"UserKnownHostsFile={Path(known_hosts).as_posix()}",
                     "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]

    def ssh(self, command, timeout=180):
        return subprocess.run(["ssh", *self.opts, self.dest, command], capture_output=True, text=True,
                              encoding="utf-8", errors="replace", timeout=timeout)

    def upload(self, files):
        d = self.remote
        if self.ssh(qnx_procs.kill_from("KILL", d) + f"\nrm -rf {d} && mkdir -p {d}").returncode:
            return False
        for f in files:
            if subprocess.run(["scp", "-q", *self.opts, f.name, f"{self.dest}:{d}/"], cwd=f.parent,
                              timeout=300).returncode:
                return False
        return self.ssh(f"cd {d} && chmod +x " + " ".join(shlex.quote(f.name) for f in files)).returncode == 0

    def fetch(self, remote, local):
        return subprocess.run(["scp", "-q", *self.opts, f"{self.dest}:{remote}", str(local)], timeout=120).returncode == 0

    def run(self, command, limit):
        """Runs command in self.remote under a priority-20 kill timer of limit seconds (watchdog): (exit status,
        output). A kill shows as exit 137 and is reported here."""
        script = (f"cd {self.remote}; {command} & P=$!; {watchdog('$P', limit)} T=$!; wait $P; E=$?; kill -9 $T 2>/dev/null; "
                  f"[ $E = 137 ] && echo '[TIMER] killed'; echo \"[EXIT] $E\"")
        r = self.ssh(script, timeout=limit + 60)
        out = r.stdout + r.stderr
        m = re.search(r"\[EXIT\] (\d+)", out)
        return (int(m.group(1)) if m else -1), out


def build(no_build):
    for name, project in PROJECTS.items():
        if not no_build:
            r = subprocess.run(["dotnet", "build", str(project), "-nologo", "-v:q"], capture_output=True, text=True,
                               encoding="utf-8", errors="replace")
            if r.returncode:
                tail = "\n".join(l for l in r.stdout.splitlines() if " error " in l) or r.stdout[-2000:]
                sys.exit(f"qclr_uvc_test: building {name} failed:\n{tail}")
    return {(name, arch): project.parent / "bin" / "Debug" / "netrt1.0" / "qnx" / arch / name
            for name, project in PROJECTS.items() for arch in ("x86_64", "aarch64")}


def checks_failed(out):
    """The UvcChecks lines that failed, or a reason if the run didn't finish."""
    failed = re.findall(r"\[UVC\] check name=(\S+) pass=0 value=(-?\d+)", out)
    if failed:
        return ", ".join(f"{n} (value {v})" for n, v in failed)
    return None if "[UVC] done failures=0" in out else "no '[UVC] done failures=0' line"


def image_problem(path, width, height):
    """Why the fetched PPM isn't a plausible camera frame, or None."""
    try:
        w, h, rgb = ppm_to_png.read_ppm(path.read_bytes())
    except (OSError, ValueError) as e:
        return str(e)
    if (w, h) != (width, height):
        return f"image is {w}x{h}, not {width}x{height}"
    sample = rgb[::7]
    mean = sum(sample) / len(sample)
    deviation = math.sqrt(sum((b - mean) ** 2 for b in sample) / len(sample))
    if deviation < 8 or len(set(sample)) < 32:
        return f"image is nearly uniform (deviation {deviation:.1f}, {len(set(sample))} values)"
    path.with_suffix(".png").write_bytes(ppm_to_png.png(w, h, rgb))
    return None


def webcam(target, work, width, height, fps, frames):
    name = f"webcam-{width}x{height}.ppm"
    code, out = target.run(f"./Webcam {width} {height} {fps} {frames} {REMOTE}/{name}", frames // fps + 40)
    m = STATS.search(out)
    if code != 0 or not m:
        return False, f"exit {code}: {out.strip()[-400:]}"
    got, rate, _, max_age, dropped, overruns, losses = (int(g) for g in m.groups()[:7])
    detail = f"{got} frames, {rate} fps, max age {max_age} us, dropped {dropped}, overruns {overruns}, bus losses {losses}"
    if got != frames or dropped or overruns or losses:
        return False, detail
    local = work / name
    if not target.fetch(f"{REMOTE}/{name}", local):
        return False, detail + "; couldn't fetch the image"
    problem = image_problem(local, width, height)
    return problem is None, detail + (f"; {problem}" if problem else f"; image {local.with_suffix('.png')}")


def checks(target, mode, limit=60):
    code, out = target.run(f"./UvcChecks {mode}", limit)
    problem = checks_failed(out)
    count = len(re.findall(r"pass=1", out))
    return code == 0 and problem is None, f"{count} checks" + (f"; exit {code}; {problem}" if problem or code else "")


def busy(target, command, limit):
    code, out = target.run(command, limit)
    m = BUSY.search(out)
    if not m:
        return False, f"exit {code}: {out.strip()[-400:]}"
    frames, errors, dropped, overruns, losses = (int(g) for g in m.groups())
    return code == 0 and errors == 0, f"{frames} frames, {errors} errors, dropped {dropped}, overruns {overruns}, bus losses {losses}"


def load(target):
    # four priority-10 spinners, one per core of the Pi 4, killed by pid (a priority-21 timer too, if this ssh dies)
    # UvcChecks' own pid goes to the timer too (Target.run's timer only sees this wrapper); evtprio 0 is the default
    spin = "on -p 10 sh -c 'while :; do :; done'"
    script = (f"L=''; for i in 1 2 3 4; do {spin} & L=\"$L $!\"; done; "
              f"on -p 11 ./UvcChecks busy 0 100 0 & U=$!; "
              f"{watchdog('$L $U', 40, priority=21)} K=$!; "
              f"wait $U; E=$?; kill -9 $L; kill -9 $K 2>/dev/null; echo \"[EXIT] $E\"")
    code, out = target.run(f"sh -c {shlex.quote(script)}", 60)
    m = BUSY.search(out)
    if not m:
        return False, f"exit {code}: {out.strip()[-400:]}"
    frames, errors, dropped, overruns, losses = (int(g) for g in m.groups())
    detail = f"{frames} frames under load, dropped {dropped}, overruns {overruns}, bus losses {losses}"
    return code == 0 and errors == 0 and losses == 0 and frames == 100, detail


def sigterm(target):
    # SIGTERM only once the stream has started (its "streaming" line, polled for up to 10 s); date has 1 s resolution,
    # so "within 2 s" allows up to 2.99 s
    script = (f"cd {REMOTE}; ./Webcam 320 240 15 1000 >term.log 2>&1 & P=$!; "
              f"{watchdog('$P', 20)} T=$!; "
              f"i=0; while [ $i -lt 20 ] && ! grep -q streaming term.log; do sleep 0.5; i=$((i+1)); done; "
              f"grep -q streaming term.log && echo '[STREAMING]'; S=$(date +%s); kill -TERM $P; wait $P; "
              f"E=$?; echo \"[TERM] $E $(( $(date +%s) - S ))\"; kill -9 $T 2>/dev/null")
    out = target.ssh(script, timeout=60).stdout
    m = re.search(r"\[TERM\] (\d+) (\d+)", out)
    if "[STREAMING]" not in out:
        return False, f"never started streaming: {out.strip()[-300:]}"
    if not m:
        return False, f"didn't end on SIGTERM: {out.strip()[-300:]}"
    code, seconds = int(m.group(1)), int(m.group(2))
    if code != 143 or seconds > 2:
        return False, f"ended with status {code} after {seconds} s (want 143 within 2 s)"
    rerun_code, rerun = target.run("./Webcam 320 240 15 30", 40)
    m = STATS.search(rerun)
    if rerun_code != 0 or not m or int(m.group(1)) != 30:
        return False, f"rerun after SIGTERM failed: exit {rerun_code}: {rerun.strip()[-300:]}"
    return True, f"ended with status {code} within {seconds} s; the rerun streamed 30 frames"


def files(target):
    ok, detail = checks(target, f"files {REMOTE}")
    text = target.ssh(f"cat {REMOTE}/written.txt").stdout
    if text != WRITTEN:
        return False, detail + f"; written.txt is {text!r}"
    return ok, detail + "; contents match"


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for arch in ("aarch64", "x86_64"):
        ap.add_argument(f"--host-{arch}")
        ap.add_argument(f"--known-hosts-{arch}", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--work", type=Path, default=Path(tempfile.gettempdir()) / "qclr-uvc-test")
    ap.add_argument("--no-build", action="store_true")
    ap.add_argument("--quick", action="store_true")
    a = ap.parse_args()
    a.work.mkdir(parents=True, exist_ok=True)

    executables = build(a.no_build)
    cases = {
        "aarch64": [("files", files), ("webcam-320", lambda t: webcam(t, a.work, 320, 240, 15, 100)),
                    ("webcam-640", lambda t: webcam(t, a.work, 640, 480, 5, 100)),
                    ("checks-camera", lambda t: checks(t, "camera")),
                    ("busy", lambda t: busy(t, "./UvcChecks busy 0 30 100", 60)),
                    ("load", load), ("sigterm", sigterm)],
        "x86_64": [("files", files), ("nodevice", lambda t: checks(t, "nodevice"))],
    }
    results = []
    for arch, arch_cases in cases.items():
        host, known = getattr(a, f"host_{arch}"), getattr(a, f"known_hosts_{arch}")
        if a.quick:
            arch_cases = [c for c in arch_cases if c[0] not in ("webcam-640", "load")]
        if not host:
            results += [(arch, name, None, "no host") for name, _ in arch_cases]
            continue
        if not re.fullmatch(r"[A-Za-z0-9.-]+", host) or not known:
            sys.exit(f"qclr_uvc_test: --host-{arch} needs a host name or address and --known-hosts-{arch}")
        target = Target(host, known, a.identity)
        if not target.upload([executables[("Webcam", arch)], executables[("UvcChecks", arch)]]):
            results += [(arch, name, False, "upload failed") for name, _ in arch_cases]
            continue
        for name, case in arch_cases:
            try:
                ok, detail = case(target)
            except subprocess.TimeoutExpired:
                ok, detail = False, "ssh timed out"
            results.append((arch, name, ok, detail))
            print(f"[UVC] {'PASS' if ok else 'FAIL'} {arch} {name}: {detail}", flush=True)
        # anything of ours still running (a case that lost its ssh), then the folder
        target.ssh(qnx_procs.kill_from("KILL", REMOTE) + f"\nrm -rf {REMOTE}")

    for arch, name, ok, detail in results:
        if ok is None:
            print(f"[UVC] SKIP {arch} {name}: {detail}")
    passed = sum(1 for r in results if r[2])
    failed = sum(1 for r in results if r[2] is False)
    print(f"[UVC] summary pass={passed} fail={failed} skipped={len(results) - passed - failed}")
    return 1 if failed or passed == 0 else 0


if __name__ == "__main__":
    sys.exit(main())
