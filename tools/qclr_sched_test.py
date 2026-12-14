"""On-target checks for QClr.Qnx's Scheduling on Mono (task 0031): builds tests/qnxsched/SchedulingChecks and runs it
with dotnet run (QClr.Sdk's qclr-run) on each target given, through a targets file of the tool's own in --work.

Usage:
  python -I tools/qclr_sched_test.py --work DIR [--host-aarch64 HOST --known-hosts-aarch64 FILE]
      [--host-x86_64 HOST --known-hosts-x86_64 FILE] [--identity ~/.ssh/qflat_qnx_vm]

Checks (SchedulingChecks' PASS/FAIL lines, every one required):
  read                       the starting policy and priority read back sensibly
  set_fifo                   FIFO 20: policy, priority and current priority all say so
  set_round_robin            round robin 15
  bad_priority_refused       priority 300 throws QnxException EINVAL and leaves round robin 15 in place
  sporadic_needs_its_method  Set(Sporadic) throws ArgumentException
  sporadic / sporadic_after_period  SetSporadic(20, 8, 2 ms, 10 ms): the policy is sporadic, before and after a period
  sporadic_fields            the kernel's copy of every sporadic field (low priority, replenishments, period, budget)
  pin_cpu0 / pin_empty_refused      pinned to CPU 0, then the last CPU, the thread is seen only there
                             (RealTimeDiagnostics); Pin(0) throws EINVAL
  restored                   the starting policy and priority are put back (a sporadic start as OTHER)
Runs as root (the targets file's user). Exit status: 0 when every check passes on every target.
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
PROJECT = REPO / "tests" / "qnxsched" / "SchedulingChecks" / "SchedulingChecks.csproj"
CHECKS = ("read", "set_fifo", "set_round_robin", "bad_priority_refused", "sporadic_needs_its_method", "sporadic",
          "sporadic_fields", "sporadic_after_period", "pin_cpu0", "pin_empty_refused", "restored")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for arch in ("aarch64", "x86_64"):
        ap.add_argument(f"--host-{arch}")
        ap.add_argument(f"--known-hosts-{arch}", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--work", required=True, type=Path)
    a = ap.parse_args()
    a.work.mkdir(parents=True, exist_ok=True)
    failed = ran = 0
    for arch in ("aarch64", "x86_64"):
        host, known = getattr(a, f"host_{arch}"), getattr(a, f"known_hosts_{arch}")
        if not host:
            continue
        if not re.fullmatch(r"[A-Za-z0-9.-]+", host) or not known:
            sys.exit(f"qclr_sched_test: --host-{arch} needs a host name or address and --known-hosts-{arch}")
        targets = a.work / f"qclr-sched-targets-{arch}.json"
        target = {"name": "sched", "host": host, "port": 22, "user": "root", "identity": a.identity.as_posix(),
                  "knownHosts": known.as_posix(), "arch": arch, "root": "/tmp/qclr", "default": True}
        targets.write_text(json.dumps({"version": 1, "targets": [target]}, indent=2), encoding="utf-8")
        r = subprocess.run(["dotnet", "run", "--project", str(PROJECT), "-c", "Release", f"-p:QClrTargetsFile={targets}"],
                           capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=900)
        out = r.stdout + r.stderr
        results = {m.group(2): (m.group(1) == "PASS", m.group(3)) for m in re.finditer(r"^(PASS|FAIL) (\S+): (.*)$", out, re.M)}
        ran += 1
        for name in CHECKS:
            ok, detail = results.get(name, (False, f"no result (exit {r.returncode}: {out[-300:]!r})"))
            failed += not ok
            print(f"{'PASS' if ok else 'FAIL'} {arch} {name}: {detail}")
        for line in re.findall(r"^INFO .*$", out, re.M):
            print(f"{arch} {line}")
        if r.returncode and all(results.get(n, (False,))[0] for n in CHECKS):
            failed += 1
            print(f"FAIL {arch} exit: {r.returncode}")
    if not ran:
        sys.exit("qclr_sched_test: give at least one --host-<arch>")
    print(f"qclr_sched_test: {'all passed' if not failed else f'{failed} failed'}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
