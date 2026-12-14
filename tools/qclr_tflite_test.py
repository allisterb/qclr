"""On-target checks for QClr.TFLite (task 0030) on a QNX target with TFLite: tests/tflite/TFLiteChecks and the
ext/qclr-examples/vision/TFLiteClassify example, on Mono.

Usage:
  python -I tools/qclr_tflite_test.py --arch aarch64|x86_64 --host HOST --known-hosts FILE --models DIR --work DIR
      [--identity ~/.ssh/qflat_qnx_vm] [--tflite-lib /data/qclr-tflite/usr/lib] [--no-build]

--models is a local folder with mobilenet_v2.tflite, mobilenet_v2_quant.tflite, labels.txt, frame.rgb (640x480 RGB),
dynamic_shapes.tflite and add.tflite (where each came from: the task spec's "Step 2 results"); they are copied to
/tmp/qclr-tflite-models on the target when missing or different (cksum). --tflite-lib is the target folder holding
libtensorflow-lite.so (tools/tflite_qnx_stage.py's usr/lib; /data/qclr-py/usr/lib for tools/py_qnx_stage.py's Python
staging). Both programs are built (Release) and QClrDeploy'd through a targets file of the tool's own in --work. Checks:
  every TFLiteChecks check  float and uint8 MobileNet v2 label the frame; no allocations over 1,000 copy/Invoke/copy
                            (SGen); outputs reallocated during Invoke (dynamic_shapes) read correctly, and with XNNPACK
                            fail cleanly; ResizeInput and its state guard; TFLite's error messages; misuse refused
  missing_library           the checks without --tflite-lib on LD_LIBRARY_PATH: exit 1 with QClr.TFLite's message (on
                            a target with TFLite in /usr/lib this fails by design: the loader still finds it)
  missing_dependency        a folder holding only a link to libtensorflow-lite.so, none of its dependencies: QNX's
                            loader ends the process in dlopen ("ldd:FATAL: Could not clean up dynamic TLS memory",
                            exit 1) before .NET can raise DllNotFoundException, so the check expects that (or
                            QClr.TFLite's message, should QNX change)
  classify_rgb / _ppm / _quant  TFLiteClassify's top label for the raw frame, a PPM of it, and the uint8 model
Before and after, the tool stops the Mono program each deploy folder's run.pid names, if that pid still runs
mono-sgen, and nothing else.
Exit status: 0 when every check passes.
"""
from __future__ import annotations

import argparse
import json
import re
import shlex
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from qclr_uvc_test import Target  # noqa: E402

REPO = Path(__file__).resolve().parent.parent
CHECKS = REPO / "tests" / "tflite" / "TFLiteChecks" / "TFLiteChecks.csproj"
CLASSIFY = REPO / "ext" / "qclr-examples" / "vision" / "TFLiteClassify" / "TFLiteClassify.csproj"
CHECKS_DIR = "/tmp/qclr-tflite-checks"
CLASSIFY_DIR = "/tmp/qclr-tflite-classify"
MODELS_DIR = "/tmp/qclr-tflite-models"
MODEL_FILES = ("mobilenet_v2.tflite", "mobilenet_v2_quant.tflite", "labels.txt", "frame.rgb", "dynamic_shapes.tflite",
               "add.tflite", "frame.ppm")
# TFLiteChecks' checks, all expected to report (a check that silently disappears fails here)
CHECK_NAMES = ("float_model", "quant_model", "no_allocations", "dynamic_outputs", "dynamic_outputs_xnnpack",
               "resize_input", "bad_shape", "missing_file", "corrupt_file", "corrupt_bytes", "wrong_element_type",
               "wrong_size", "copy_into_output", "after_dispose", "model_lifetime")
NOT_FOUND = "QClr.TFLite: libtensorflow-lite.so, or one of the libraries it needs, wasn't found"
LOADER_FATAL = "ldd:FATAL: Could not clean up dynamic TLS memory"  # QNX 8's loader, a dlopen whose dependencies fail
PARTIAL_DIR = "/tmp/qclr-tflite-partial"


def fail(msg):
    sys.exit(f"qclr_tflite_test: {msg}")


def stop(folder):
    """Shell that kills -9 the pid in folder/run.pid (QClrDeploy's run.sh writes it) if it still runs mono-sgen: a
    deployed Mono program's executable is the shared runtime's, so qnx_procs.kill_from can't find it by folder."""
    return (f"p=$(head -n 1 {folder}/run.pid 2>/dev/null); [ -n \"$p\" ] && case $(tr -d '\\000' < /proc/$p/exefile "
            f"2>/dev/null) in */mono-sgen) kill -9 $p 2>/dev/null;; esac; true")


def dotnet(what, *args):
    r = subprocess.run(["dotnet", "build", *args, "-nologo", "-v:q"], capture_output=True, text=True, encoding="utf-8",
                       errors="replace")
    if r.returncode:
        tail = "\n".join(l for l in r.stdout.splitlines() if " error " in l) or r.stdout[-2000:]
        fail(f"{what} failed:\n{tail}")


def deploy(a, targets):
    lib = f"-p:QClrTFLiteLib={a.tflite_lib}"
    for name, project, folder, extra in (("TFLiteChecks", CHECKS, CHECKS_DIR, [lib]),
                                         ("TFLiteClassify", CLASSIFY, CLASSIFY_DIR, [lib])):
        if not a.no_build:
            dotnet(f"building {name}", str(project), "-c", "Release", *extra)
        dotnet(f"deploying {name}", str(project), "-c", "Release", *extra, "-t:QClrDeploy", f"-p:QClrTargetsFile={targets}",
               "-p:QClrTarget=tflite", f"-p:QClrDeployDir={folder}")


def upload_models(target, models, work):
    """The model files the target lacks (or has with another cksum), and frame.ppm made from frame.rgb."""
    ppm = work / "frame.ppm"
    ppm.write_bytes(b"P6\n# frame.rgb as a PPM\n640 480\n255\n" + (models / "frame.rgb").read_bytes())
    local = {n: (models / n if n != "frame.ppm" else ppm) for n in MODEL_FILES}
    for n, p in local.items():
        if not p.is_file():
            fail(f"--models lacks {n}")
    listing = target.ssh(f"mkdir -p {MODELS_DIR} && cd {MODELS_DIR} && cksum * 2>/dev/null; true").stdout
    remote = {m.group(3): (int(m.group(1)), int(m.group(2))) for m in re.finditer(r"^(\d+) (\d+) (\S+)$", listing, re.M)}
    for n, p in local.items():
        data = p.read_bytes()
        if remote.get(n) != (posix_cksum(data), len(data)):
            if subprocess.run(["scp", "-q", *target.opts, p.name, f"{target.dest}:{MODELS_DIR}/{n}"], cwd=p.parent,
                              timeout=600).returncode:
                fail(f"copying {n} failed")


def posix_cksum(data):
    """POSIX cksum's CRC (polynomial 0x04C11DB7, the length appended, complemented)."""
    n, tail = len(data), bytearray()
    while n:
        tail.append(n & 0xFF)
        n >>= 8
    crc = 0
    for b in bytes(data) + bytes(tail):
        crc = ((crc << 8) & 0xFFFFFFFF) ^ CKSUM_TABLE[(crc >> 24) ^ b]
    return ~crc & 0xFFFFFFFF


def _cksum_table():
    table = []
    for i in range(256):
        c = i << 24
        for _ in range(8):
            c = ((c << 1) ^ 0x04C11DB7) & 0xFFFFFFFF if c & 0x80000000 else (c << 1) & 0xFFFFFFFF
        table.append(c)
    return table


CKSUM_TABLE = _cksum_table()


def run_checks(target):
    """[(name, ok, detail)] from TFLiteChecks' PASS/FAIL lines."""
    target.remote = CHECKS_DIR
    code, out = target.run(f"./run.sh {MODELS_DIR} all", 900)
    results = [(m.group(2), m.group(1) == "PASS", m.group(3))
               for m in re.finditer(r"^(PASS|FAIL) (\S+): (.*)$", out, re.M)]
    reported = {name for name, _, _ in results}
    results += [(n, False, f"no result (exit {code}: {out[-300:]!r})") for n in CHECK_NAMES if n not in reported]
    if code != 0 and all(ok for _, ok, _ in results):
        results.append(("checks_exit", False, f"exit {code}"))
    return results


def missing_library(target, lib, partial):
    """run.sh with the TFLite folder taken off LD_LIBRARY_PATH (partial: replaced by a folder holding only a link to
    libtensorflow-lite.so, so its dependencies are missing): the library's own message, exit 1."""
    target.remote = CHECKS_DIR
    if partial:
        prep = (f"rm -rf {PARTIAL_DIR} && mkdir -p {PARTIAL_DIR} && ln -s {lib}/libtensorflow-lite.so {PARTIAL_DIR}/ && "
                f"sed 's#{lib}#{PARTIAL_DIR}#' run.sh > run-nolib.sh")
    else:
        prep = f"sed 's#{lib}:##; s#:{lib}##' run.sh > run-nolib.sh"
    script = (f"{prep} && chmod +x run-nolib.sh && ! grep -q {shlex.quote(lib)} run-nolib.sh && "
              f"./run-nolib.sh {MODELS_DIR} version")
    code, out = target.run(script, 120)
    ok = code == 1 and (NOT_FOUND in out or partial and LOADER_FATAL in out)
    line = next((l for l in out.splitlines() if "wasn't found" in l or LOADER_FATAL in l), out[-300:])
    return ok, f"exit {code}: {line[:200]}"


def classify(target, args, expect="sweatshirt"):
    target.remote = CLASSIFY_DIR
    code, out = target.run(f"./run.sh --labels {MODELS_DIR}/labels.txt {args}", 300)
    m = re.search(r"^\s*([-\d.]+)\s+(\d+)\s+(.+)$", out, re.M)
    timing = re.search(r"first invoke [^\n]*", out)
    ok = code == 0 and m is not None and m.group(3).strip() == expect
    return ok, (f"top {m.group(3).strip()} {m.group(1)}" if m else f"exit {code}: {out[-300:]!r}") + \
        (f"; {timing.group(0)}" if timing else "")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--arch", required=True, choices=("aarch64", "x86_64"))
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--models", required=True, type=Path)
    ap.add_argument("--work", required=True, type=Path)
    ap.add_argument("--tflite-lib", default="/data/qclr-tflite/usr/lib")
    ap.add_argument("--no-build", action="store_true")
    a = ap.parse_args()
    if not re.fullmatch(r"(/[A-Za-z0-9_][A-Za-z0-9_.-]*)+", a.tflite_lib):
        fail("--tflite-lib: an absolute path of plain names")
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        fail("--host: a host name or address")
    a.work.mkdir(parents=True, exist_ok=True)
    targets = a.work / "qclr-tflite-targets.json"
    target_json = {"name": "tflite", "host": a.host, "port": 22, "user": "root", "identity": a.identity.as_posix(),
                   "knownHosts": a.known_hosts.as_posix(), "arch": a.arch, "root": "/tmp/qclr", "default": True}
    targets.write_text(json.dumps({"version": 1, "targets": [target_json]}, indent=2), encoding="utf-8")

    target = Target(a.host, a.known_hosts, a.identity, remote=CHECKS_DIR)
    stop_all = f"{stop(CHECKS_DIR)}; {stop(CLASSIFY_DIR)}"
    target.ssh(stop_all)
    if target.ssh(f"test -f {a.tflite_lib}/libtensorflow-lite.so").returncode:
        fail(f"no {a.tflite_lib}/libtensorflow-lite.so on {a.host}: stage it with tools/tflite_qnx_stage.py (or remount "
             f"a loopback volume with --mount-only after a reboot)")
    deploy(a, targets)
    upload_models(target, a.models, a.work)

    results = []
    try:
        results += run_checks(target)
        results.append(("missing_library", *missing_library(target, a.tflite_lib, False)))
        results.append(("missing_dependency", *missing_library(target, a.tflite_lib, True)))
        rgb = f"--rgb {MODELS_DIR}/frame.rgb --width 640 --height 480"
        results.append(("classify_rgb", *classify(target, f"--model {MODELS_DIR}/mobilenet_v2.tflite {rgb} --runs 10")))
        results.append(("classify_ppm", *classify(target, f"--model {MODELS_DIR}/mobilenet_v2.tflite --ppm {MODELS_DIR}/frame.ppm")))
        results.append(("classify_quant", *classify(target, f"--model {MODELS_DIR}/mobilenet_v2_quant.tflite {rgb} --runs 10")))
    finally:
        target.ssh(f"{stop_all}; rm -rf {PARTIAL_DIR}")
    for name, ok, detail in results:
        print(f"{'PASS' if ok else 'FAIL'} {a.arch} {name}: {detail}")
    failed = sum(1 for _, ok, _ in results if not ok)
    print(f"qclr_tflite_test: {len(results) - failed}/{len(results)} passed on {a.arch} ({a.host})")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
