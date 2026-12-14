"""On-target tests for the hybrid vision example (task 0023): QClr.Rt's SharedMemory and pulse additions (step 1),
CameraFeed, the Tier 0 camera (step 2), and CameraFeed with Classifier, the Tier 2 Mono program (step 4).

Usage: python -I tools/qclr_vision_test.py [--host-aarch64 HOST --known-hosts-aarch64 FILE]
                                           [--host-x86_64 HOST --known-hosts-x86_64 FILE]
                                           [--identity KEY] [--work DIR] [--no-build] [--frames N] [--only CASE ...]
                                           [--configuration Release|Debug] [--threads N] [--qnx-sdp DIR]

Builds tests/vision/VisionChecks and ext/qclr-examples/vision/CameraFeed (QClr.Sdk, both architectures,
AllowUnsafeBlocks false; --configuration, default Release; --qnx-sdp, the SDP that links them, unless
QNX_HOST and QNX_TARGET are set), copies them to /tmp/qclr-vision on each target over SSH
(host keys pinned by the known_hosts file) and runs, under a priority-20 kill timer:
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
The Tier 2 cases (aarch64 only) also build (even with --no-build) and deploy ext/qclr-examples/vision/Classifier once
with QClr.Sdk's QClrDeploy to
/tmp/qclr-vision-t2 (a targets file in --work names the host), and start its run.sh with --exit-after-writer (and
--threads N, default 4) 1 s after CameraFeed. They need alone's figures, so selecting one runs alone first. Each needs
--frames frames, none dropped, no overruns or bus losses ("all frames"), and, where it says "timing", frame age p99 and
publish p99 each at most 1.5 x alone's + 200 us (fixed before any data: not loosened after it). Every case but
control also needs the (last) Classifier to exit 0, and the stale /dev/shmem/qclr-vision is removed before each:
  inference  timing; >= 200 results accepted, none rejected
  control    as inference with CameraFeed at --priority 10 (Tier 2's): recorded, not pass/fail
  gc-stress  Classifier --gc-stress: as inference, and Tier 2's gen-0 and gen-2 GC counts rose between its first and last counters
             lines (it starts 1 s after CameraFeed and exits just after it, so those are the lines nearest its run)
  kill-restart  kill -9 the Classifier 20 s in, start it again 10 s later: timing; >= 1 disconnect, 2 connects;
             CameraFeed accepted results for frames before 285 and after 465
  stop-cont  kill -STOP the Classifier 20 s in, -CONT 5 s later: timing; 3-6 credit timeouts; no disconnect (a
             replacement from its re-hello is allowed); results resume (one accepted in the last 10 s)
  fuzz       Classifier --fuzz (Fuzzer.cs): timing; CameraFeed counts exactly range 2, window 2, code 1, kernel 1, rate 1,
             connect 1, sender 0, 2 connects and 1 replacement, nothing accepted; every flood pulse the kernel took (the fuzzer's
             sent=) is counted as flood, the rest were refused with EAGAIN, and no other send error
  tier2-first  the Classifier starts 5 s before CameraFeed: all frames; it connects and results are accepted
Exit 0 only if every case that ran passed.

Example: python -I tools/qclr_vision_test.py --host-aarch64 192.168.8.129 --known-hosts-aarch64 <pi known_hosts>
             --host-x86_64 192.168.8.202 --known-hosts-x86_64 D:/qflat-dap/step1/known_hosts
"""
import argparse, json, re, struct, subprocess, sys, tempfile, time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import qnx_procs  # noqa: E402  (tools/, beside this script)
from qclr_uvc_test import Target, image_problem, watchdog  # noqa: E402

REPO = Path(__file__).resolve().parent.parent
PROJECTS = {"VisionChecks": REPO / "tests" / "vision" / "VisionChecks" / "VisionChecks.csproj",
            "CameraFeed": REPO / "ext" / "qclr-examples" / "vision" / "CameraFeed" / "CameraFeed.csproj"}
CLASSIFIER = REPO / "ext" / "qclr-examples" / "vision" / "Classifier" / "Classifier.csproj"
REMOTE = "/tmp/qclr-vision"
T2_DIR = "/tmp/qclr-vision-t2"  # the Classifier's deploy folder, kept between runs (its ORT libraries are large)
SHM = "/dev/shmem/qclr-vc"
VISION = "/dev/shmem/qclr-vision"
ALL = ("aarch64", "x86_64")
POOL = re.compile(r"\[VC\] pool size=(\d+) sent=(\d+) send_errors=(\d+) last_error=(-?\d+) received=(\d+)")

# FrameRing's layout (ext/qclr-examples/vision/Shared/FrameRing.cs), restated independently
SIDE = 224
TENSOR = SIDE * SIDE * 3
SLOT_SIZE = (32 + TENSOR + 63) & ~63
TOTAL = 64 + 3 * SLOT_SIZE


def dotnet(name, *args):
    r = subprocess.run(["dotnet", "build", *args, "-nologo", "-v:q"], capture_output=True, text=True, encoding="utf-8",
                       errors="replace")
    if r.returncode:
        tail = "\n".join(l for l in r.stdout.splitlines() if " error " in l) or r.stdout[-2000:]
        sys.exit(f"qclr_vision_test: {name} failed:\n{tail}")


def build(no_build, configuration, sdp):
    for name, project in PROJECTS.items():
        if not no_build:
            dotnet(f"building {name}", str(project), "-c", configuration, *([f"-p:QClrQnxSdp={sdp}"] if sdp else []))
    return {arch: [project.parent / "bin" / configuration / "netrt1.0" / "qnx" / arch / name
                   for name, project in PROJECTS.items()] for arch in ("x86_64", "aarch64")}


def deploy_classifier(host, known, identity, work, configuration):
    """QClrDeploy's the Classifier to T2_DIR on host (aarch64), through a targets file of the tool's own."""
    targets = work / "qclr-vision-targets.json"
    target = {"name": "vision", "host": host, "port": 22, "user": "root", "identity": identity.as_posix(),
              "knownHosts": known.as_posix(), "arch": "aarch64", "root": "/tmp/qclr", "default": True}
    targets.write_text(json.dumps({"version": 1, "targets": [target]}, indent=2), encoding="utf-8")
    dotnet("building the Classifier", str(CLASSIFIER), "-c", configuration)
    dotnet("deploying the Classifier", str(CLASSIFIER), "-c", configuration, "-t:QClrDeploy",
           f"-p:QClrTargetsFile={targets}", "-p:QClrTarget=vision", f"-p:QClrDeployDir={T2_DIR}")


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


def alone(target, work, frames, baseline):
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
    baseline.update(age=age["p99"], publish=publish["p99"])
    local = work / f"qclr-vision-{target.dest.split('@')[1]}.bin"
    if not target.fetch(f"{REMOTE}/vision.bin", local):
        return False, "fetching the copy of the shared memory failed"
    problem = snapshot_problem(local.read_bytes(), ready["pid"], ready["chid"], work, target.dest.split("@")[1])
    if problem:
        return False, f"{times}; shared memory: {problem}"
    return True, (f"{frames}/{frames} frames, none dropped, no overruns or bus losses, no pulses; {times}; "
                  f"the shared memory matches FrameRing (slot image in {work})")


def t2_fields(line_name, out):
    """The fields of the Classifier's '[T2] <line_name>' lines, each a dict of strings."""
    return [dict(re.findall(r"(\w+)=(\S+)", m)) for m in re.findall(rf"\[T2\] {line_name} (.*)", out)]


def t2_kill(pid_file):
    """Shell text that kills -9 each pid in pid_file still running mono-sgen (a Classifier this tool started)."""
    return (f"for p in $(cat {pid_file} 2>/dev/null); do case $(tr -d '\\000' < /proc/$p/exefile 2>/dev/null) in "
            "*/mono-sgen) kill -9 $p 2>/dev/null;; esac; done")


def paired(target, frames, threads, baseline, t0="", t2="", middle="", t2_first=False):
    """Runs CameraFeed and the Classifier together: (exit, CameraFeed's output, the Classifiers' outputs, problems).
    middle runs after both have started, with the Classifier's pid in $C; a restarted one writes t2b.log. Each starts
    after SETTLE_SECONDS idle (see there)."""
    time.sleep(SETTLE_SECONDS)
    classifier = f"{T2_DIR}/run.sh --exit-after-writer --threads {threads} {t2}".rstrip()
    feed = f"./CameraFeed {frames} {t0}".rstrip()
    start_t2 = f"{classifier} > t2.log 2> t2.err & C=$!; echo $C > t2.pid"
    start_t0 = f"{feed} > feed.log 2>&1 & P=$!"
    first = f"{start_t2}; sleep 5; {start_t0}" if t2_first else f"{start_t0}; sleep 1; {start_t2}"
    # the Classifier exits by itself once CameraFeed's memory is gone; a watchdog ends it 15 s later if not
    script = (f"( rm -f t2.log t2b.log t2.pid {VISION}; {first}; {middle + '; ' if middle else ''}wait $P; E=$?; "
              f"{watchdog('$C', 15)} W=$!; wait $C; echo \"[T2EXIT] $?\"; kill -9 $W 2>/dev/null; "
              "cat feed.log; echo '[SPLIT]'; cat t2.log; [ -f t2b.log ] && { echo '[SPLIT2]'; cat t2b.log; }; exit $E )")
    try:
        code, out = target.run(script, frames // 15 + 60)
    finally:
        # a timed-out ssh too: the next case needs the camera
        target.ssh(qnx_procs.kill_from("KILL", REMOTE) + "\n" + t2_kill(f"{REMOTE}/t2.pid"))
    feed_out, _, t2_out = out.partition("[SPLIT]")
    summary, age, publish = fields("summary", feed_out), fields("age_us", feed_out), fields("publish_us", feed_out)
    results, link = fields("results", feed_out), fields("link", feed_out)
    problems = []
    if code != 0 or not all((summary, age, publish, results, link)):
        return code, feed_out, t2_out, [f"exit {code}: {feed_out[-600:]!r}"], {}
    if (summary["frames"], summary["dropped"], summary["overruns"], summary["bus_losses"]) != (frames, 0, 0, 0):
        problems.append(f"{summary}")
    limit = {k: 1.5 * baseline[k] + 200 for k in ("age", "publish")}
    timing = {"age": age["p99"] <= limit["age"], "publish": publish["p99"] <= limit["publish"]}
    rejected = {k: v for k, v in results.items() if k != "accepted" and v}
    # the last Classifier's exit status (the restarted one in kill-restart): 0, or it crashed or hung
    t2_exit = re.search(r"\[T2EXIT\] (\d+)", feed_out)
    if not t2_exit or t2_exit.group(1) != "0":
        problems.append(f"the Classifier exited {t2_exit.group(1) if t2_exit else '?'}")
    info = {"results": results, "link": link, "timing": timing, "rejected": rejected,
            "times": (f"age p50/p99/max {age['p50']}/{age['p99']}/{age['max']} us (limit {limit['age']:.0f}), publish "
                      f"{publish['p50']}/{publish['p99']}/{publish['max']} us (limit {limit['publish']:.0f}), "
                      f"{summary['fps_milli'] / 1000:.2f} fps"),
            "counts": (f"accepted {results['accepted']}, rejected {rejected or 0}, link "
                       f"{ {k: v for k, v in link.items() if v} }")}
    return code, feed_out, t2_out, problems, info


def timing_problems(info):
    return [f"{k} p99 over the limit" for k, ok in info["timing"].items() if not ok]


def t2_summary(out):
    s = t2_fields("summary", out)
    return (f"Tier 2: {s[-1]['inferences']} inferences, infer median {s[-1]['infer_ms_median']} ms, torn "
            f"{s[-1]['torn']}, ort_errors {s[-1]['ort_errors']}") if s else "Tier 2: no summary"


def report(problems, info, *extra):
    detail = "; ".join([info["times"], info["counts"], *extra]) if info else ""
    return (not problems), ("; ".join(problems) + (" -- " if problems else "") + detail)


def inference(target, frames, threads, baseline, t2="", t0=""):
    _, _, t2_out, problems, info = paired(target, frames, threads, baseline, t0=t0, t2=t2)
    if not info:
        return False, "; ".join(problems)
    problems += timing_problems(info)
    if info["results"]["accepted"] < 200 or info["rejected"]:
        problems.append("needs >= 200 accepted and none rejected")
    return report(problems, info, t2_summary(t2_out))


def control(target, frames, threads, baseline):
    _, _, t2_out, problems, info = paired(target, frames, threads, baseline, t0="--priority 10")
    if not info:
        return False, "; ".join(problems)
    _, detail = report(problems, info, t2_summary(t2_out))
    # the spec's control run is recorded, not judged: a dropped frame here is the result it exists to show
    return True, "recorded, not pass/fail: " + detail


def gc_stress(target, frames, threads, baseline):
    _, _, t2_out, problems, info = paired(target, frames, threads, baseline, t2="--gc-stress")
    if not info:
        return False, "; ".join(problems)
    problems += timing_problems(info)
    if info["results"]["accepted"] < 200 or info["rejected"]:
        problems.append("needs >= 200 accepted and none rejected")
    counters = t2_fields("counters", t2_out)
    gc = [tuple(int(n) for n in c["gc"].split("/")) for c in counters]
    # gen 2 too (stricter than the spec): GC.Collect() after each inference shows --gc-stress ran
    if len(gc) < 2 or not gc[-1][0] > gc[0][0] or not gc[-1][2] > gc[0][2]:
        problems.append(f"Tier 2's GC counts didn't rise: first {gc[:1]}, last {gc[-1:]}")
    return report(problems, info, t2_summary(t2_out),
                  f"Tier 2 GC counts {'/'.join(map(str, gc[0]))} -> {'/'.join(map(str, gc[-1]))}" if gc else "")


def kill_restart(target, frames, threads, baseline):
    restart = (f"{T2_DIR}/run.sh --exit-after-writer --threads {threads} > t2b.log 2> t2b.err & C=$!; "
               "echo $C >> t2.pid")
    _, feed_out, t2_out, problems, info = paired(target, frames, threads, baseline,
                                                 middle=f"sleep 19; kill -9 $C; sleep 10; {restart}")
    if not info:
        return False, "; ".join(problems)
    problems += timing_problems(info)
    link = info["link"]
    if link["disconnects"] < 1 or link["connects"] != 2:
        problems.append(f"needs >= 1 disconnect and 2 connects")
    # accepted by Tier 0, by frame: the kill is about 20 s in (frame ~300), the restart ~30 s (frame ~450)
    _, _, after = t2_out.partition("[SPLIT2]")
    frames_seen = [int(n) for n in re.findall(r"\[T0\] result frame=(\d+)", feed_out)]
    accepted = (sum(n < 285 for n in frames_seen), sum(n > 465 for n in frames_seen))
    if not all(accepted):
        problems.append(f"results accepted before/after the restart: {accepted}")
    return report(problems, info, f"result lines before frame 285 / after 465: {accepted[0]}/{accepted[1]}",
                  t2_summary(after))


def stop_cont(target, frames, threads, baseline):
    _, feed_out, t2_out, problems, info = paired(target, frames, threads, baseline,
                                                 middle="sleep 19; kill -STOP $C; sleep 5; kill -CONT $C")
    if not info:
        return False, "; ".join(problems)
    problems += timing_problems(info)
    link = info["link"]
    if not 3 <= link["credit_timeouts"] <= 6 or link["disconnects"]:
        problems.append("needs 3-6 credit timeouts and no disconnect")
    last = max((int(n) for n in re.findall(r"\[T0\] result frame=(\d+)", feed_out)), default=0)
    if last < frames - 150:
        problems.append(f"no result in the last 10 s (last frame {last})")
    return report(problems, info, f"last result frame {last}", t2_summary(t2_out))


def fuzz(target, frames, threads, baseline):
    _, _, t2_out, problems, info = paired(target, frames, threads, baseline, t2="--fuzz")
    if not info:
        return False, "; ".join(problems)
    problems += timing_problems(info)
    results, link = info["results"], info["link"]
    expected = {"range": 2, "window": 2, "code": 1, "kernel": 1, "rate": 1, "connect": 1, "sender": 0, "accepted": 0}
    wrong = {k: results[k] for k, v in expected.items() if results[k] != v}
    if wrong or link["replacements"] != 1 or link["connects"] != 2:
        problems.append(f"counts differ: {wrong}, replacements {link['replacements']}, connects {link['connects']} "
                        f"(expected {expected}, 1, 2)")
    items = re.findall(r"\[T2\] fuzz item=(\w+) sent", t2_out)
    flood = t2_fields("fuzz item=9 flood", t2_out)
    if items != ["1", "2", "3", "4", "5", "6", "7a", "7b", "8"] or not flood:
        problems.append(f"the fuzzer sent items {items}, flood line {bool(flood)}")
    else:
        sent, refused, errors = (int(flood[0][k]) for k in ("sent", "eagain", "errors"))
        if errors or sent + refused != 10000 or results["flood"] != sent or not 0 < sent < 10000:
            problems.append(f"flood: sent {sent}, EAGAIN {refused}, errors {errors}; CameraFeed counted "
                            f"{results['flood']}")
    return report(problems, info, f"backlog frames {link['backlog']}",
                  f"flood sent {flood[0]['sent'] if flood else '?'}, EAGAIN {flood[0]['eagain'] if flood else '?'}")


def tier2_first(target, frames, threads, baseline):
    _, _, t2_out, problems, info = paired(target, frames, threads, baseline, t2_first=True)
    if not info:
        return False, "; ".join(problems)
    if info["link"]["connects"] < 1 or info["results"]["accepted"] < 1:
        problems.append("needs a connect and accepted results")
    return report(problems, info, t2_summary(t2_out))


# Idle before each Tier 2 case, so one case's 4-thread inference (heat, processes still exiting) doesn't count against
# the next one's timing rule. Until 2026-12-14 Target.run waited out its whole kill timer after every command, which
# left about this much by accident; the rule's limits were measured that way, and cases run back to back fail it.
SETTLE_SECONDS = 60
TIER2 = ("inference", "control", "gc-stress", "kill-restart", "stop-cont", "fuzz", "tier2-first")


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
    ap.add_argument("--configuration", default="Release", choices=("Release", "Debug"))
    ap.add_argument("--threads", type=int, default=4, help="the Classifier's ONNX Runtime threads (default 4)")
    ap.add_argument("--qnx-sdp", type=Path, help="the QNX SDP folder (else QNX_HOST and QNX_TARGET)")
    a = ap.parse_args()
    a.work.mkdir(parents=True, exist_ok=True)
    chosen = set(a.only or ("alone", *TIER2))
    chosen |= {"alone"} if chosen & set(TIER2) else set()
    if a.frames < 200 and "alone" in chosen:
        sys.exit("qclr_vision_test: --frames must be at least 200 (alone reads the shared memory 10 s in)")
    if a.frames < 600 and chosen & {"kill-restart", "stop-cont"}:
        sys.exit("qclr_vision_test: kill-restart and stop-cont need --frames of at least 600 (they act 20-30 s in)")

    executables = build(a.no_build, a.configuration, a.qnx_sdp)
    baseline = {}
    tier2 = {"inference": inference, "control": control, "gc-stress": gc_stress, "kill-restart": kill_restart,
             "stop-cont": stop_cont, "fuzz": fuzz, "tier2-first": tier2_first}
    # (name, case, architectures it runs on)
    cases = [("shm", lambda t: shm(t, a.work), ALL), ("shm-bad", shm_bad, ALL), ("pulses", pulses, ALL),
             ("sender", sender, ALL), ("pool", pool, ALL),
             ("alone", lambda t: alone(t, a.work, a.frames, baseline), ("aarch64",))]
    cases += [(name, lambda t, f=f: f(t, a.frames, a.threads, baseline) if baseline else (False, "alone failed"),
               ("aarch64",)) for name, f in tier2.items()]
    if a.only:
        unknown = set(a.only) - {name for name, _, _ in cases}
        if unknown:
            sys.exit(f"qclr_vision_test: unknown case(s) {', '.join(sorted(unknown))}")
        wanted = set(a.only) | ({"alone"} if set(a.only) & set(TIER2) else set())
        cases = [c for c in cases if c[0] in wanted]
    if any(name in TIER2 for name, _, _ in cases) and a.host_aarch64 and a.known_hosts_aarch64:
        deploy_classifier(a.host_aarch64, a.known_hosts_aarch64, a.identity, a.work, a.configuration)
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
            target.ssh(qnx_procs.kill_from("KILL", REMOTE) + "\n" + t2_kill(f"{REMOTE}/t2.pid") +
                       f"\nrm -rf {REMOTE} {objects}")

    for arch, name, ok, detail in results:
        if ok is None:
            print(f"[VIS] SKIP {arch} {name}: {detail}")
    passed = sum(1 for r in results if r[2])
    failed = sum(1 for r in results if r[2] is False)
    print(f"[VIS] summary pass={passed} fail={failed} skipped={len(results) - passed - failed}")
    return 1 if failed or passed == 0 else 0


if __name__ == "__main__":
    sys.exit(main())
