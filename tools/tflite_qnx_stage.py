"""Stage QNX's TensorFlow Lite (the tflite-runtime package and its dependencies) on a QNX target, for programs using
QClr.TFLite (task 0030) on a target that doesn't already have it. A target with QNX's TFLite installed (for example
through python3-tflite-runtime) needs nothing: its libraries are in /usr/lib.

Usage: python -I tools/tflite_qnx_stage.py --arch aarch64|x86_64 --host HOST --known-hosts FILE [--identity KEY]
                                         [--remote DIR] [--work DIR] [--sdp DIR] [--image-mb N [--inodes N]]
                                         [--resolve-only] [--mount-only] [--refresh-indexes]

A thin wrapper over tools/py_qnx_stage.py, which resolves the closure from QNX's signed indexes, fetches and checks
every package against QNX's key (pinned by SHA-256 in tools/ort_qnx_stage.py), unpacks it and copies it to the target.
This script adds the repositories (8.0.5 core, then 8.0.5 extra, then 8.0.3 extra: tflite-runtime 2.21.0-r1 is only in
8.0.3 extra), fetches their signed indexes and the key itself into --work (once; --refresh-indexes fetches the indexes
again), and afterwards prints the licences of what it staged and the line a project needs.

--sdp (the QNX SDP root) is recommended: with it, libraries the closure needs that the target lacks (libcatalog.so.1)
are copied from the SDP. --image-mb stages into a qnx6 loopback volume instead of a folder, for a /data that is short of
inodes (the Pi's has 3,072); after a reboot, --mount-only mounts it again. --remote defaults to /data/qclr-tflite.
"""

import argparse
import datetime
import json
import subprocess
import sys
import time
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO_BASE = "https://repo.oss.qnx.com"
REPOSITORIES = ("8.0.5/core", "8.0.5/extra", "8.0.3/extra")  # first one with a name wins (py_qnx_stage.resolve)
KEY_URL = f"{REPO_BASE}/keys/qnxosd.rsa.pub"
PACKAGE = "tflite-runtime"
USER_AGENT = "qclr-tflite-stage"


def fail(msg):
    sys.exit(f"tflite_qnx_stage: {msg}")


def fetch(url, path, refresh):
    """url into path unless already there (or refresh); ~1 request a second."""
    if path.is_file() and not refresh:
        return path
    path.parent.mkdir(parents=True, exist_ok=True)
    time.sleep(1)
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    with urllib.request.urlopen(req, timeout=120) as r:
        if r.status != 200:
            fail(f"{url}: HTTP {r.status}")
        data = r.read()
    if not data:
        fail(f"{url}: empty response")
    part = path.with_name(path.name + ".part")
    part.write_bytes(data)
    part.replace(path)
    log = path.with_name("fetched.json")  # provenance: where and when
    log.write_text(json.dumps({"url": url, "fetched": datetime.date.today().isoformat(), "size": len(data)}, indent=1))
    print(f"fetched {url} ({len(data)} bytes)", flush=True)
    return path


def licences(work, arch):
    """(package file, licence) for every staged package, from py_qnx_stage's manifest."""
    manifest = work / f"apks-{arch}" / "manifest.json"
    if not manifest.is_file():
        return []
    return sorted((e["file"], e.get("license") or "?") for e in json.loads(manifest.read_text())["packages"])


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--arch", required=True, choices=("aarch64", "x86_64"))
    ap.add_argument("--host")
    ap.add_argument("--known-hosts", type=Path)
    ap.add_argument("--identity", type=Path)
    ap.add_argument("--remote", default="/data/qclr-tflite")
    ap.add_argument("--work", type=Path, default=Path.home() / ".qclr" / "tflite-stage")
    ap.add_argument("--sdp", type=Path)
    ap.add_argument("--image-mb", type=int)
    ap.add_argument("--inodes", type=int)
    ap.add_argument("--resolve-only", action="store_true")
    ap.add_argument("--mount-only", action="store_true")
    ap.add_argument("--refresh-indexes", action="store_true")
    a = ap.parse_args()
    if not a.resolve_only and not a.host:
        fail("--host (with --known-hosts) is needed unless --resolve-only")
    if a.host and not a.sdp and not a.mount_only:
        print("tflite_qnx_stage: no --sdp: libraries the target lacks (libcatalog.so.1 on our images) won't be added",
              file=sys.stderr)

    key = fetch(KEY_URL, a.work / "indexes" / "qnxosd.rsa.pub", False)  # its SHA-256 is checked by py_qnx_stage
    args = [sys.executable, "-I", str(HERE / "py_qnx_stage.py"), "--work", str(a.work), "--arch", a.arch,
            "--package", PACKAGE, "--key", str(key), "--remote", a.remote]
    if not a.mount_only:
        for repo in REPOSITORIES:
            url = f"{REPO_BASE}/{repo}/{a.arch}"
            index = fetch(f"{url}/APKINDEX.tar.gz", a.work / "indexes" / repo.replace("/", "-") / a.arch / "APKINDEX.tar.gz",
                          a.refresh_indexes)
            args += ["--index", f"{url}={index}"]
    else:
        args += ["--index", "unused=unused"]  # py_qnx_stage returns before reading indexes with --mount-only
    for flag, value in (("--host", a.host), ("--known-hosts", a.known_hosts), ("--identity", a.identity),
                        ("--sdp", a.sdp), ("--image-mb", a.image_mb), ("--inodes", a.inodes)):
        if value is not None:
            args += [flag, str(value)]
    args += [f for f, on in (("--resolve-only", a.resolve_only), ("--mount-only", a.mount_only)) if on]
    r = subprocess.run(args)
    if r.returncode:
        sys.exit(r.returncode)
    if a.resolve_only or a.mount_only:
        return

    staged = licences(a.work, a.arch)
    print(f"\nLicences of the {len(staged)} packages fetched for {a.arch} in {a.work} (from QNX's index):")
    for licence in sorted({l for _, l in staged}):
        names = [f.rsplit("-", 2)[0] for f, l in staged if l == licence]
        abseil = [n for n in names if n.startswith("abseil-cpp")]  # one entry, not 89
        names = [n for n in names if not n.startswith("abseil-cpp")] + ([f"abseil-cpp ({len(abseil)} packages)"] if abseil else [])
        print(f"  {licence}: {', '.join(sorted(names))}")
    print(f"\nTFLite is in {a.remote}/usr/lib on {a.host}. Point programs at it in their project:\n"
          f'  <QClrRunEnvironment Include="LD_LIBRARY_PATH" Value="{a.remote}/usr/lib" />')


if __name__ == "__main__":
    main()
