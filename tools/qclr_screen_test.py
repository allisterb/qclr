"""On-target checks for QClr.PiHw.Framebuffer (task 0026) on the Raspberry Pi 4: the firmware framebuffer from Mono.

Usage:
  python -I tools/qclr_screen_test.py --host 192.168.8.129 --known-hosts D:/qclr-e2e/known_hosts-pi --work D:/qclr-e2e/screen
      [--identity ~/.ssh/qflat_qnx_vm] [--seconds 5] [--no-build]

Builds ext/qclr-examples/screen/Hello (Release) and QClrDeploy's it to /tmp/qclr-screen-hello through a targets file
of its own in --work (the deploy runs even with --no-build: it uploads what's built). The Pi must have booted without
QNX Screen's drm-rpi5 (no /dev/dri), and nothing else may hold the display. Checks:
  hello_draws            Hello runs --seconds: exit 0, a "display WxH" line, at least 15 fps
  second_process_refused while one Hello runs, a second exits 1 with "another process has the display" and the first
                         still exits 0 (the system-wide lock)
Each check runs under Target.run's kill timer; before and after, the tool stops any process whose executable is under
the deploy folder (qnx_procs.kill_from: a timed-out Hello's Mono) and nothing else.
Exit status: 0 when every check passes.
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import qnx_procs  # noqa: E402  (tools/, beside this script)
from qclr_uvc_test import Target  # noqa: E402

REPO = Path(__file__).resolve().parent.parent
HELLO = REPO / "ext" / "qclr-examples" / "screen" / "Hello" / "Hello.csproj"
DEPLOY = "/tmp/qclr-screen-hello"


def dotnet(what, *args):
    r = subprocess.run(["dotnet", "build", *args, "-nologo", "-v:q"], capture_output=True, text=True, encoding="utf-8",
                       errors="replace")
    if r.returncode:
        tail = "\n".join(l for l in r.stdout.splitlines() if " error " in l) or r.stdout[-2000:]
        sys.exit(f"qclr_screen_test: {what} failed:\n{tail}")


def deploy(host, known, identity, work, no_build):
    targets = work / "qclr-screen-targets.json"
    target = {"name": "screen", "host": host, "port": 22, "user": "root", "identity": identity.as_posix(),
              "knownHosts": known.as_posix(), "arch": "aarch64", "root": "/tmp/qclr", "default": True}
    targets.write_text(json.dumps({"version": 1, "targets": [target]}, indent=2), encoding="utf-8")
    if not no_build:
        dotnet("building Hello", str(HELLO), "-c", "Release")
    dotnet("deploying Hello", str(HELLO), "-c", "Release", "-t:QClrDeploy", f"-p:QClrTargetsFile={targets}",
           "-p:QClrTarget=screen", f"-p:QClrDeployDir={DEPLOY}")


def hello_draws(target, seconds):
    code, out = target.run(f"./run.sh {seconds}", seconds + 30)
    size = re.search(r"display (\d+)x(\d+) write_combined=(\d)", out)
    fps = re.search(r"frames=(\d+) fps=([\d.]+) slowest_post_ms=([\d.]+)", out)
    if code != 0 or not size or not fps:
        return False, f"exit {code}: {out[-500:]!r}"
    detail = (f"{size.group(1)}x{size.group(2)} write_combined={size.group(3)} fps={fps.group(2)} "
              f"slowest_post_ms={fps.group(3)}")
    return float(fps.group(2)) >= 15, detail


def second_process_refused(target, seconds):
    first = max(seconds, 6)
    # one subshell, so Target.run's kill timer covers both runs (it backgrounds and times a single command)
    script = (f"( ./run.sh {first} > first.log 2>&1 & A=$!; sleep 3; ./run.sh 2; echo \"[SECOND] $?\"; wait $A; "
              f"echo \"[FIRST] $?\"; cat first.log )")
    code, out = target.run(script, first + 30)
    second = re.search(r"\[SECOND\] (\d+)", out)
    first_exit = re.search(r"\[FIRST\] (\d+)", out)
    refused = "another process has the display" in out
    ok = code == 0 and second and second.group(1) == "1" and refused and first_exit and first_exit.group(1) == "0"
    return bool(ok), (f"second exit {second.group(1) if second else '?'}, first exit "
                      f"{first_exit.group(1) if first_exit else '?'}, refused={refused}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--work", required=True, type=Path)
    ap.add_argument("--seconds", type=int, default=5)
    ap.add_argument("--no-build", action="store_true")
    a = ap.parse_args()
    if not 1 <= a.seconds <= 600:
        sys.exit("qclr_screen_test: --seconds must be 1-600")
    a.work.mkdir(parents=True, exist_ok=True)

    target = Target(a.host, a.known_hosts, a.identity, remote=DEPLOY)
    if target.ssh("test -d /dev/dri").returncode == 0:
        sys.exit("qclr_screen_test: /dev/dri exists (drm-rpi5 ran this boot): power-cycle the Pi first")
    stop = qnx_procs.kill_from("KILL", DEPLOY)
    target.ssh(stop)
    deploy(a.host, a.known_hosts, a.identity, a.work, a.no_build)

    failures = 0
    try:
        for name, check in (("hello_draws", hello_draws), ("second_process_refused", second_process_refused)):
            ok, detail = check(target, a.seconds)
            failures += not ok
            print(f"{'PASS' if ok else 'FAIL'} {name}: {detail}")
    finally:
        target.ssh(stop)
    print(f"qclr_screen_test: {2 - failures}/2 passed")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
