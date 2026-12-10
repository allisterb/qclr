"""On-target tests for QClr.Rt's SharedMemory and pulse additions (task 0023, step 1).

Usage: python -I tools/qclr_vision_test.py [--host-aarch64 HOST --known-hosts-aarch64 FILE]
                                           [--host-x86_64 HOST --known-hosts-x86_64 FILE]
                                           [--identity KEY] [--work DIR] [--no-build]

Builds tests/vision/VisionChecks (QClr.Sdk, both architectures, AllowUnsafeBlocks false), copies it to /tmp/qclr-vision
on each target over SSH (host keys pinned by the known_hosts file) and runs, under a priority-20 kill timer:
  shm        VisionChecks shm (names, sizes, create, seal: the creator can't resize, 32-bit access, stale replacement,
             unlink); then VisionChecks shm-resize, a second process that opens the object read-write, can neither
             shrink nor grow it; then another process (cat) reads /dev/shmem/qclr-vc: 65536 bytes, mode 0644,
             'QVF1' at 0, (i * 7) & 0xFF from 64 (a copy is kept in --work)
  shm-bad    ReadUInt32 at -4, 2, 4093 and 4096 of a 4 KiB object fails fast (status 68, "argument out of range");
             4092 reads
  pulses     VisionChecks pulses (ReceiveAnyUntil, SenderPid, negative codes, Process.Id)
  sender     VisionChecks server and client, two processes: SenderPid on the client's pulses gives the client's pid,
             not the server's, and both pulses carry one scoid
  pool       64 pulses into a 16-pulse pool: the process survives, exactly 16 arrive and the other sends fail (EAGAIN);
             with no pool all 64 do; after each drain, a pool's worth goes through again
Exit 0 only if every case that ran passed.

Example: python -I tools/qclr_vision_test.py --host-aarch64 192.168.8.129 --known-hosts-aarch64 <pi known_hosts>
             --host-x86_64 192.168.8.202 --known-hosts-x86_64 D:/qflat-dap/step1/known_hosts
"""
import argparse, re, subprocess, sys, tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import qnx_procs  # noqa: E402  (tools/, beside this script)
from qclr_uvc_test import Target  # noqa: E402

REPO = Path(__file__).resolve().parent.parent
PROJECT = REPO / "tests" / "vision" / "VisionChecks" / "VisionChecks.csproj"
REMOTE = "/tmp/qclr-vision"
SHM = "/dev/shmem/qclr-vc"
POOL = re.compile(r"\[VC\] pool size=(\d+) sent=(\d+) send_errors=(\d+) last_error=(-?\d+) received=(\d+)")


def build(no_build):
    if not no_build:
        r = subprocess.run(["dotnet", "build", str(PROJECT), "-nologo", "-v:q"], capture_output=True, text=True,
                           encoding="utf-8", errors="replace")
        if r.returncode:
            tail = "\n".join(l for l in r.stdout.splitlines() if " error " in l) or r.stdout[-2000:]
            sys.exit(f"qclr_vision_test: building VisionChecks failed:\n{tail}")
    return {arch: PROJECT.parent / "bin" / "Debug" / "netrt1.0" / "qnx" / arch / "VisionChecks"
            for arch in ("x86_64", "aarch64")}


def verdict(code, out, runs=1):
    """(ok, detail) for VisionChecks output holding runs '[VC] done' lines."""
    failed = re.findall(r"\[VC\] check name=(\S+) pass=0 value=(-?\d+)", out)
    count = len(re.findall(r"\[VC\] check name=", out))
    if failed:
        return False, "failed: " + ", ".join(f"{n} (value {v})" for n, v in failed)
    if code != 0 or out.count("[VC] done failures=0") != runs:
        return False, f"exit {code}, not {runs} '[VC] done failures=0' line(s): {out[-400:]!r}"
    return True, f"{count} checks"


def checks(target, args, limit=20):
    code, out = target.run(f"./VisionChecks {args}", limit)
    return (*verdict(code, out), out)


def shm(target, work):
    ok, detail, _ = checks(target, "shm")
    if not ok:
        return ok, detail
    ok, resize, _ = checks(target, "shm-resize")
    if not ok:
        return False, f"{detail}; shm-resize {resize}"
    listing = target.ssh(f"ls -l {SHM}").stdout.split()
    # QNX lists shared-memory objects as type 'n' (a named special file)
    if len(listing) < 5 or listing[0] != "nrw-r--r--" or listing[4] != "65536":
        return False, detail + f"; ls -l gives {' '.join(listing)!r}"
    # scp refuses non-regular files: cat (another process) reads it over ssh, in binary
    r = subprocess.run(["ssh", *target.opts, target.dest, f"cat {SHM}"], capture_output=True, timeout=60)
    if r.returncode:
        return False, detail + f"; cat of the object failed: {r.stderr[-200:]!r}"
    data = r.stdout
    (work / f"qclr-vc-{target.dest.split('@')[1]}").write_bytes(data)
    bad = [i for i in range(64, len(data)) if data[i] != (i * 7) & 0xFF]
    if len(data) != 65536 or data[:4] != b"QVF1" or data[4:8] != bytes([4, 3, 2, 1]) or bad:
        return False, detail + f"; another process read {len(data)} bytes, magic {data[:4]!r}, {len(bad)} mismatches"
    return True, (detail + "; another process can't shrink or grow it (" + resize + "), and reads 65536 bytes, "
                  "mode 0644, magic and pattern match")


def shm_bad(target):
    results = []
    for offset in ("m4", "2", "4093", "4096"):
        code, out = target.run(f"./VisionChecks shm-bad {offset}", 20)
        if code != 68 or "argument out of range" not in out:
            return False, f"offset {offset}: exit {code}, {out[-300:]!r}"
        results.append(offset)
    code, out = target.run("./VisionChecks shm-bad 4092", 20)
    if code != 0 or "[VC] read offset=4092 value=0" not in out:
        return False, f"offset 4092: exit {code}, {out[-300:]!r}"
    return True, f"offsets {', '.join(results)} fail fast (68); 4092 reads 0"


def pulses(target):
    ok, detail, _ = checks(target, "pulses")
    return ok, detail


def sender(target):
    # the server's pid comes from the shell ($S), its chid from its first line; the subshell ends with the server's
    # status. The kill timer kills only the subshell: a stuck server ends by its own 10 s deadline, and main's
    # cleanup kills anything left in REMOTE
    script = ("( ./VisionChecks server > server.log 2>&1 & S=$!; sleep 1; "
              "C=$(sed -n 's/.*server chid=\\([0-9]*\\).*/\\1/p' server.log); ./VisionChecks client $S $C; "
              "wait $S; E=$?; cat server.log; exit $E )")
    code, out = target.run(script, 30)
    return verdict(code, out, runs=2)


def pool(target):
    parts = []
    for size, expect in ((16, 16), (0, 64)):
        ok, detail, out = checks(target, f"pool {size} 64")
        m = POOL.search(out)
        if not ok or not m:
            return False, f"pool {size}: {detail}"
        received, errors, last = int(m.group(5)), int(m.group(3)), int(m.group(4))
        if received != expect or errors != 64 - expect or (errors and last != 11):
            return False, f"pool {size}: received {received}, {errors} send errors (last {last}); expected {expect}"
        parts.append(f"pool {size}: {received}/64 received, {errors} send errors (last {last}), recycled")
    return True, "; ".join(parts)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for arch in ("aarch64", "x86_64"):
        ap.add_argument(f"--host-{arch}")
        ap.add_argument(f"--known-hosts-{arch}", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--work", type=Path, default=Path(tempfile.gettempdir()) / "qclr-vision-test")
    ap.add_argument("--no-build", action="store_true")
    a = ap.parse_args()
    a.work.mkdir(parents=True, exist_ok=True)

    executables = build(a.no_build)
    cases = [("shm", lambda t: shm(t, a.work)), ("shm-bad", shm_bad), ("pulses", pulses), ("sender", sender),
             ("pool", pool)]
    objects = f"{SHM} {SHM}-stale {SHM}-bad /dev/shmem/{'a' * 126}"  # the last: shm's longest-name check
    results = []
    for arch in ("aarch64", "x86_64"):
        host, known = getattr(a, f"host_{arch}"), getattr(a, f"known_hosts_{arch}")
        if not host:
            results += [(arch, name, None, "no host") for name, _ in cases]
            continue
        if not re.fullmatch(r"[A-Za-z0-9.-]+", host) or not known:
            sys.exit(f"qclr_vision_test: --host-{arch} needs a host name or address and --known-hosts-{arch}")
        target = Target(host, known, a.identity, remote=REMOTE)
        target.ssh(f"rm -f {objects}")
        try:
            if not target.upload([executables[arch]]):
                results += [(arch, name, False, "upload failed") for name, _ in cases]
                continue
            for name, case in cases:
                try:
                    ok, detail = case(target)
                except subprocess.TimeoutExpired:
                    ok, detail = False, "ssh timed out"
                results.append((arch, name, ok, detail))
                print(f"[VIS] {'PASS' if ok else 'FAIL'} {arch} {name}: {detail}", flush=True)
        finally:
            target.ssh(qnx_procs.kill_from("KILL", REMOTE) + f"\nrm -rf {REMOTE} {objects}")

    for arch, name, ok, detail in results:
        if ok is None:
            print(f"[VIS] SKIP {arch} {name}: {detail}")
    passed = sum(1 for r in results if r[2])
    failed = sum(1 for r in results if r[2] is False)
    print(f"[VIS] summary pass={passed} fail={failed} skipped={len(results) - passed - failed}")
    return 1 if failed or passed == 0 else 0


if __name__ == "__main__":
    sys.exit(main())
