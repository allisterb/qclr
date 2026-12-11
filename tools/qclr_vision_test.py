"""On-target tests for the hybrid vision example (task 0023): QClr.Rt's SharedMemory and pulse additions (step 1) and
CameraFeed, the Tier 0 camera (step 2).

Usage: python -I tools/qclr_vision_test.py [--host-aarch64 HOST --known-hosts-aarch64 FILE]
                                           [--host-x86_64 HOST --known-hosts-x86_64 FILE]
                                           [--identity KEY] [--work DIR] [--no-build] [--frames N] [--only CASE ...]

Builds tests/vision/VisionChecks and ext/qclr-examples/vision/CameraFeed (QClr.Sdk, both architectures,
AllowUnsafeBlocks false), copies them to /tmp/qclr-vision on each target over SSH (host keys pinned by the known_hosts
file) and runs, under a priority-20 kill timer:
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
  alone      (aarch64 only: the webcam is on the Pi) CameraFeed streams --frames frames (default 900) with no Tier 2:
             all arrive, none dropped, no overruns or bus losses, no pulses counted; frame age and publish time are
             reported (the baseline). Mid-run another process (cat) reads /dev/shmem/qclr-vision: the header (magic,
             version, layout, CameraFeed's pid and chid) and the latest slot (seq even, a frameSeq, the tensor's length)
             must match FrameRing, and its 224x224 RGB tensor is saved in --work as a PPM and PNG, which must not be
             nearly uniform (look at it: a center crop of the camera's view)
Exit 0 only if every case that ran passed.

Example: python -I tools/qclr_vision_test.py --host-aarch64 192.168.8.129 --known-hosts-aarch64 <pi known_hosts>
             --host-x86_64 192.168.8.202 --known-hosts-x86_64 D:/qflat-dap/step1/known_hosts
"""
import argparse, re, struct, subprocess, sys, tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import qnx_procs  # noqa: E402  (tools/, beside this script)
from qclr_uvc_test import Target, image_problem  # noqa: E402

REPO = Path(__file__).resolve().parent.parent
PROJECTS = {"VisionChecks": REPO / "tests" / "vision" / "VisionChecks" / "VisionChecks.csproj",
            "CameraFeed": REPO / "ext" / "qclr-examples" / "vision" / "CameraFeed" / "CameraFeed.csproj"}
REMOTE = "/tmp/qclr-vision"
SHM = "/dev/shmem/qclr-vc"
VISION = "/dev/shmem/qclr-vision"
ALL = ("aarch64", "x86_64")
POOL = re.compile(r"\[VC\] pool size=(\d+) sent=(\d+) send_errors=(\d+) last_error=(-?\d+) received=(\d+)")

# FrameRing's layout (ext/qclr-examples/vision/Shared/FrameRing.cs), restated independently
SIDE = 224
TENSOR = SIDE * SIDE * 3
SLOT_SIZE = (32 + TENSOR + 63) & ~63
TOTAL = 64 + 3 * SLOT_SIZE


def build(no_build):
    for name, project in PROJECTS.items():
        if not no_build:
            r = subprocess.run(["dotnet", "build", str(project), "-nologo", "-v:q"], capture_output=True, text=True,
                               encoding="utf-8", errors="replace")
            if r.returncode:
                tail = "\n".join(l for l in r.stdout.splitlines() if " error " in l) or r.stdout[-2000:]
                sys.exit(f"qclr_vision_test: building {name} failed:\n{tail}")
    return {arch: [project.parent / "bin" / "Debug" / "netrt1.0" / "qnx" / arch / name
                   for name, project in PROJECTS.items()] for arch in ("x86_64", "aarch64")}


def fields(line_name, out):
    """The key=value fields of CameraFeed's '[T0] <line_name>' line, as ints, or None if it's missing."""
    m = re.search(rf"\[T0\] {line_name}((?: \w+=-?\d+)+)", out)
    return {k: int(v) for k, v in re.findall(r"(\w+)=(-?\d+)", m.group(1))} if m else None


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


def snapshot_problem(data, pid, chid, work, host):
    """Why a copy of /dev/shmem/qclr-vision doesn't match FrameRing's layout or hold a plausible frame, or None."""
    if len(data) != TOTAL:
        return f"object is {len(data)} bytes, not {TOTAL}"
    magic, version, slots, slot_size, width, height, fmt, writer, result_chid, latest = struct.unpack_from("<10I", data)
    header = (magic, version, slots, slot_size, width, height, fmt, writer, result_chid)
    if header != (0x31465651, 1, 3, SLOT_SIZE, SIDE, SIDE, 1, pid, chid) or latest >= 3:
        return f"header {header} latest {latest}; expected pid {pid} chid {chid}"
    slot = 64 + latest * SLOT_SIZE
    nonce, = struct.unpack_from("<Q", data, 40)
    seq, frame_seq, completed, length = struct.unpack_from("<IIQI", data, slot)
    # frameSeq n goes to slot n % 3
    if nonce == 0 or seq % 2 or seq == 0 or frame_seq == 0 or frame_seq % 3 != latest or completed == 0 \
            or length != TENSOR:
        return (f"nonce {nonce}, slot {latest}: seq {seq}, frameSeq {frame_seq}, completedNs {completed}, "
                f"length {length}")
    ppm = work / f"qclr-vision-slot-{host}.ppm"
    ppm.write_bytes(f"P6\n{SIDE} {SIDE}\n255\n".encode() + data[slot + 32:slot + 32 + TENSOR])
    problem = image_problem(ppm, SIDE, SIDE)
    return f"slot {latest} frameSeq {frame_seq}: {problem}" if problem else None


def alone(target, work, frames):
    # CameraFeed in the background; 10 s in, cat copies the object (another process, read-only) to a file scp can fetch
    script = (f"( ./CameraFeed {frames} > feed.log 2>&1 & P=$!; sleep 10; cat {VISION} > vision.bin; "
              "wait $P; E=$?; cat feed.log; exit $E )")
    code, out = target.run(script, frames // 15 + 40)
    # the kill timer kills only the subshell: stop a CameraFeed it orphaned (FIFO 14, holding the camera) now
    target.ssh(qnx_procs.kill_from("KILL", REMOTE))
    ready, summary, link, results = (fields(n, out) for n in ("ready", "summary", "link", "results"))
    age, publish = fields("age_us", out), fields("publish_us", out)
    if code != 0 or not all((ready, summary, link, results, age, publish)):
        return False, f"exit {code}: {out[-600:]!r}"
    times = (f"frame age p50/p99/max {age['p50']}/{age['p99']}/{age['max']} us, publish "
             f"{publish['p50']}/{publish['p99']}/{publish['max']} us, {summary['fps_milli'] / 1000:.2f} fps")
    counted = {k: v for k, v in {**results, **link}.items() if v and k != "reconnect_us_max"}
    if (summary["frames"], summary["dropped"], summary["overruns"], summary["bus_losses"]) != (frames, 0, 0, 0) \
            or counted:
        return False, f"{summary}, counters {counted}; {times}"
    local = work / f"qclr-vision-{target.dest.split('@')[1]}.bin"
    if not target.fetch(f"{REMOTE}/vision.bin", local):
        return False, "fetching the copy of the shared memory failed"
    problem = snapshot_problem(local.read_bytes(), ready["pid"], ready["chid"], work, target.dest.split("@")[1])
    if problem:
        return False, f"{times}; shared memory: {problem}"
    return True, (f"{frames}/{frames} frames, none dropped, no overruns or bus losses, no pulses; {times}; "
                  f"the shared memory matches FrameRing (slot image in {work})")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for arch in ("aarch64", "x86_64"):
        ap.add_argument(f"--host-{arch}")
        ap.add_argument(f"--known-hosts-{arch}", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--work", type=Path, default=Path(tempfile.gettempdir()) / "qclr-vision-test")
    ap.add_argument("--no-build", action="store_true")
    ap.add_argument("--frames", type=int, default=900, help="CameraFeed's frames for alone (default 900, 60 s)")
    ap.add_argument("--only", nargs="+", metavar="CASE", help="run only these cases")
    a = ap.parse_args()
    a.work.mkdir(parents=True, exist_ok=True)
    if a.frames < 200 and (not a.only or "alone" in a.only):
        sys.exit("qclr_vision_test: --frames must be at least 200 (alone reads the shared memory 10 s in)")

    executables = build(a.no_build)
    # (name, case, architectures it runs on)
    cases = [("shm", lambda t: shm(t, a.work), ALL), ("shm-bad", shm_bad, ALL), ("pulses", pulses, ALL),
             ("sender", sender, ALL), ("pool", pool, ALL),
             ("alone", lambda t: alone(t, a.work, a.frames), ("aarch64",))]
    if a.only:
        unknown = set(a.only) - {name for name, _, _ in cases}
        if unknown:
            sys.exit(f"qclr_vision_test: unknown case(s) {', '.join(sorted(unknown))}")
        cases = [c for c in cases if c[0] in a.only]
    objects = f"{SHM} {SHM}-stale {SHM}-bad /dev/shmem/{'a' * 126} {VISION}"  # 'a's: shm's longest-name check
    results = []
    for arch in ALL:
        here = [(name, case) for name, case, arches in cases if arch in arches]
        host, known = getattr(a, f"host_{arch}"), getattr(a, f"known_hosts_{arch}")
        if not here:
            continue
        if not host:
            results += [(arch, name, None, "no host") for name, _ in here]
            continue
        if not re.fullmatch(r"[A-Za-z0-9.-]+", host) or not known:
            sys.exit(f"qclr_vision_test: --host-{arch} needs a host name or address and --known-hosts-{arch}")
        target = Target(host, known, a.identity, remote=REMOTE)
        target.ssh(f"rm -f {objects}")
        try:
            if not target.upload(executables[arch]):
                results += [(arch, name, False, "upload failed") for name, _ in here]
                continue
            for name, case in here:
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
