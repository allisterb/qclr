"""Byte-compare the .NET 10 MetadataProcessor port's output for a CoreLibrary mscorlib with the shipped one.

Usage: python -I tools/mdp_parity.py <corelib_dir> [--mdp DLL] [--work DIR]

<corelib_dir> holds a nanoFramework.CoreLibrary package's mscorlib.dll, mscorlib.pe and mscorlib.pdbx
(the package's lib/netnano1.0 folder). --mdp defaults to the Release build of
ext/metadata-processor/MetadataProcessor.Console.Net. The environment is passed through, so globalization
settings can be varied. --work must not be <corelib_dir>.

Exit code 0 when mscorlib.pe and .pdbx are identical, 1 when either differs, 2 when an input is missing or
the MetadataProcessor fails or writes no output. Its own exit code is printed: it exits 2 in invariant-
globalization mode, and exits 0 without output on some errors.
"""
import argparse, filecmp, shutil, subprocess, sys, tempfile
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
DEFAULT_MDP = (REPO / "ext" / "metadata-processor" / "MetadataProcessor.Console.Net" / "bin" / "Release" / "net10.0"
               / "nanoFramework.Tools.MetadataProcessor.dll")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("corelib_dir", type=Path)
    ap.add_argument("--mdp", type=Path, default=DEFAULT_MDP)
    ap.add_argument("--work", type=Path, help="output folder (default: a new temporary folder)")
    a = ap.parse_args()
    needed = [p for p in [a.mdp] + [a.corelib_dir / f"mscorlib.{x}" for x in ("dll", "pe", "pdbx")] if not p.is_file()]
    if needed:
        print(f"error: missing {', '.join(map(str, needed))}", file=sys.stderr)
        return 2
    work = a.work or Path(tempfile.mkdtemp(prefix="mdp-parity-"))
    if work.resolve() == a.corelib_dir.resolve():
        print("error: --work must not be the CoreLibrary folder (its reference files would be replaced)", file=sys.stderr)
        return 2
    work.mkdir(parents=True, exist_ok=True)
    for x in ("pe", "pdbx"):  # never compare a previous run's output
        (work / f"mscorlib.{x}").unlink(missing_ok=True)
    shutil.copy(a.corelib_dir / "mscorlib.dll", work / "mscorlib.dll")
    r = subprocess.run(["dotnet", str(a.mdp), "-parse", str(work / "mscorlib.dll"),
                        "-compile", str(work / "mscorlib.pe"), "true"])  # true: isCoreLibrary
    print(f"MetadataProcessor exit {r.returncode}; output in {work}")
    produced = [x for x in ("pe", "pdbx") if (work / f"mscorlib.{x}").is_file()]
    if r.returncode or len(produced) < 2:
        print(f"error: MetadataProcessor failed or wrote no output (found: {produced})", file=sys.stderr)
        return 2
    same = {x: filecmp.cmp(work / f"mscorlib.{x}", a.corelib_dir / f"mscorlib.{x}", shallow=False) for x in produced}
    for ext, s in same.items():
        print(f"mscorlib.{ext}: {'IDENTICAL' if s else 'DIFFERENT'}")
    return 0 if all(same.values()) else 1


if __name__ == "__main__":
    sys.exit(main())
