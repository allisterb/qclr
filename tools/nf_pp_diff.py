"""Check that a configured nanoCLR QNX build preprocesses identically to an earlier fork revision.

Usage: python -I tools/nf_pp_diff.py --base <rev> [--arch x86_64|aarch64] [--sdp DIR] [--ninja EXE]
                                     [--work DIR] [--keep] [FILE ...]

Runs every C/C++ translation unit of ext/nf-interpreter/build/posix-qnx-<arch> (or only the given source files)
through the QNX compiler with -E -P twice: once on the working tree, once on <rev> extracted with `git archive`.
Include paths into the fork's src/ and targets/ are redirected to the extracted copy; the build directory's
generated headers are shared. Outputs are compared after dropping blank lines, trailing whitespace and linemarkers,
so a hook that compiles to nothing (a macro expanding to empty, a #if block) counts as identical. A command whose
source path is not redirected is an error, so both runs can never silently read the working tree.

Use it on a build configured with every experimental option OFF: exit 0 means every translation unit of this build
preprocesses as on <rev>. Not covered: the compile flags, the list of translation units and the generated headers
all come from the working tree's CMake configuration, so a changed CMakeLists.txt needs reviewing on its own.
Exit 1 lists the translation units that differ, with the first differing lines.

--work (default %TEMP%\\qflat-ppdiff) must be outside the repository. The tool deletes it only if it is absent,
empty, or carries the marker file an earlier run of this tool left there.
"""
import argparse
import difflib
import json
import os
import platform
import re
import shlex
import shutil
import subprocess
import sys
import tarfile
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
FORK = ROOT / "ext" / "nf-interpreter"


def qnx_env(sdp):
    env = dict(os.environ)
    if sdp:
        host_os = {"Windows": "win64", "Linux": "linux"}.get(platform.system())
        env["QNX_HOST"] = (sdp / "host" / host_os / "x86_64").as_posix()
        env["QNX_TARGET"] = (sdp / "target" / "qnx").as_posix()
    elif not (env.get("QNX_HOST") and env.get("QNX_TARGET")):
        sys.exit("set QNX_HOST and QNX_TARGET or pass --sdp <SDP root>")
    host = Path(env["QNX_HOST"])
    env["PATH"] = os.pathsep.join([str(host / "usr" / "bin"), str(host.parent.parent / "common" / "bin"), env["PATH"]])
    env.setdefault("QNX_CONFIGURATION", (Path.home() / ".qnx").as_posix())
    env.setdefault("QNX_CONFIGURATION_EXCLUSIVE", env["QNX_CONFIGURATION"])
    return env


def norm(p):
    return os.path.normcase(os.path.normpath(p))


def extract(rev, dest):
    """Extracts src/ and targets/ of <rev> into dest, without touching the fork's working tree or index."""
    archive = subprocess.run(["git", "-C", str(FORK), "archive", "--format=tar", rev, "src", "targets"],
                             capture_output=True, check=True).stdout
    tar_path = dest / "base.tar"
    tar_path.write_bytes(archive)
    with tarfile.open(tar_path) as tar:
        for m in tar.getmembers():
            if m.issym() or m.islnk() or m.name.startswith("/") or ".." in Path(m.name).parts:
                sys.exit(f"refusing archive member {m.name!r}")
        if hasattr(tarfile, "data_filter"):
            tar.extractall(dest / "base", filter="data")
        else:
            tar.extractall(dest / "base")
    tar_path.unlink()
    return dest / "base"


def preprocess(entry, out, base_root=None):
    """Re-runs the compile command as written (so Windows quoting is untouched) with -E -P instead of -c/-o/-M*.
    With base_root, paths under the fork's src/ and targets/ point at the extracted base copy instead."""
    cmd = entry["command"]
    cmd = re.sub(r"\s-(?:MT|MF|MQ)\s+\S+", "", cmd)
    cmd = re.sub(r"\s-M{1,2}D(?=\s)", "", cmd)
    cmd = re.sub(r"\s-o\s+\S+", "", cmd)
    cmd = re.sub(r"\s-c(?=\s)", "", cmd)
    if base_root:
        fork = re.escape(FORK.as_posix()).replace("/", r"[/\\]")
        live = re.compile(fork + r"[/\\](src|targets)(?=[/\\\s\"])", re.IGNORECASE)
        cmd, n = live.subn(lambda m: (base_root / m.group(1)).as_posix(), cmd)
        source = re.escape(Path(entry["file"]).name)
        if n == 0 or not re.search(re.escape(base_root.as_posix()) + r"\S*" + source, cmd, re.IGNORECASE):
            return "source path was not redirected to the base copy (subst drive, junction or 8.3 path?)"
    cmd += f' -E -P -o "{out}"'
    r = subprocess.run(cmd if os.name == "nt" else shlex.split(cmd), cwd=entry["directory"], env=ENV,
                       capture_output=True, text=True)
    if r.returncode:
        return r.stderr.strip() or f"exit {r.returncode}"
    return None


MARKER = ".qflat-ppdiff"
LINEMARKER = re.compile(r'^#\s*\d+\s+"')  # qcc keeps these despite -P; they carry the (different) source paths


def lines(path):
    return [l.rstrip() for l in path.read_text(encoding="utf-8", errors="replace").splitlines()
            if l.strip() and not LINEMARKER.match(l)]


def main():
    global ENV
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--base", required=True, help="fork revision to compare with, e.g. qflat")
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--sdp", type=Path)
    ap.add_argument("--ninja", default=shutil.which("ninja"))
    ap.add_argument("--work", type=Path, default=Path(tempfile.gettempdir()) / "qflat-ppdiff")
    ap.add_argument("--keep", action="store_true", help="keep the work folder")
    ap.add_argument("files", nargs="*", help="limit to these source files")
    a = ap.parse_args()
    if not a.ninja:
        sys.exit("ninja not found on PATH; pass --ninja")
    ENV = qnx_env(a.sdp)

    build = FORK / "build" / f"posix-qnx-{a.arch}"
    if not (build / "build.ninja").is_file():
        sys.exit(f"{build} is not configured; run tools/nf_qnx_build.py first")
    a.work = a.work.resolve()
    if norm(a.work).startswith(norm(ROOT) + os.sep) or norm(a.work) == norm(ROOT) or norm(ROOT).startswith(
            norm(a.work) + os.sep):
        sys.exit("--work must be outside the repository and must not contain it")
    if a.work.exists() and any(a.work.iterdir()) and not (a.work / MARKER).is_file():
        sys.exit(f"{a.work} exists and was not created by this tool; pass an empty or new --work folder")

    compdb = json.loads(subprocess.run([a.ninja, "-C", str(build), "-t", "compdb"],
                                       capture_output=True, text=True, check=True).stdout)
    entries = [e for e in compdb if Path(e["file"]).suffix in (".c", ".cpp")]
    if a.files:
        wanted = {norm(Path(f).resolve()) for f in a.files}
        entries = [e for e in entries if norm(Path(e["directory"], e["file"])) in wanted]
    if not entries:
        sys.exit("no translation units selected")

    if a.work.exists():
        shutil.rmtree(a.work)
    a.work.mkdir(parents=True)
    (a.work / MARKER).write_text("created by tools/nf_pp_diff.py; safe to delete\n", encoding="utf-8")
    base_root = extract(a.base, a.work)

    differing, failed, skipped = [], [], 0
    for n, e in enumerate(entries):
        src = Path(e["directory"], e["file"]).resolve()
        if not norm(src).startswith(norm(FORK) + os.sep):
            skipped += 1  # fetched dependencies (e.g. mbedTLS) are not part of the fork
            continue
        new, old = a.work / f"{n}.new.i", a.work / f"{n}.base.i"
        err = preprocess(e, new) or preprocess(e, old, base_root)
        rel = os.path.relpath(src, FORK)
        if err:
            failed.append((rel, err))
            continue
        a_lines, b_lines = lines(old), lines(new)
        if a_lines != b_lines:
            diff = list(difflib.unified_diff(a_lines, b_lines, "base", "working tree", n=1, lineterm=""))
            differing.append((rel, diff[:12]))

    print(f"{len(entries) - skipped} fork translation units compared ({skipped} outside the fork skipped), "
          f"{len(differing)} differ, {len(failed)} failed to preprocess")
    for rel, diff in differing:
        print(f"\nDIFFERS {rel}")
        print("\n".join("    " + d for d in diff))
    for rel, err in failed:
        print(f"\nFAILED {rel}: {err.splitlines()[0] if err else ''}")
    if not a.keep:
        shutil.rmtree(a.work, ignore_errors=True)
    sys.exit(1 if differing or failed else 0)


if __name__ == "__main__":
    main()
