"""Copy the nanoFramework extension's MSBuild files out of a VSIX into a per-user folder (task 0010, step 4).

Usage: python -I tools/nf_vs_msbuild.py VSIX [--dest DIR]

An all-users VSIX install puts the extension's "$MSBuild/nanoFramework/v1.0" files (NFProjectSystem.*.props/targets,
Rules, the metadata processor and build task DLLs) into Visual Studio's own MSBuild folder; a per-user or
experimental-instance install doesn't, so .nfproj projects fail to load ("missing some critical imports"). QCLR's
templates in the extension fork look in %LOCALAPPDATA%\\QCLR\\nanoFramework\\v1.0\\ first, so this fills that folder
instead and Visual Studio's install is left alone. Rerun it after each VSIX rebuild; close Visual Studio and any
leftover MSBuild.exe first, since they keep the task DLLs open. Delete the folder to fall back to Visual Studio's.

The files are written to DEST.qclr-new first and swapped in, so a locked old copy stays whole. DEST must be absent,
empty, or one this tool wrote (it holds a .qclr-vsix marker); so must the .qclr-new and .qclr-old folders beside it.
"""
import argparse, hashlib, os, re, shutil, sys, zipfile
from pathlib import Path, PurePosixPath

PREFIX = "$MSBuild/nanoFramework/v1.0/"
MARKER = ".qclr-vsix"
REQUIRED = ("NFProjectSystem.Default.props", "NFProjectSystem.props", "NFProjectSystem.CSharp.targets",
            "NFProjectSystem.targets", "NFProjectSystem.MDP.targets",
            "nanoFramework.Tools.MetadataProcessor.MsBuildTask.dll", "nanoFramework.Tools.BuildTasks.dll")
DEVICE = re.compile(r"(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])(\..*)?", re.I)
LOCKED = "close Visual Studio and any leftover MSBuild.exe, which keep the task DLLs open"


def fail(msg):
    sys.exit(f"nf_vs_msbuild: {msg}")


def version(data, key="ProductVersion"):
    m = re.search(key + r"\x00+([0-9][0-9A-Za-z.+\-]*)", data.decode("utf-16le", "ignore"))
    return m.group(1) if m else "?"


def safe(part):
    return (part not in ("", ".", "..") and part == part.rstrip(". ") and not DEVICE.fullmatch(part)
            and not any(c in part for c in ':\\<>"|?*') and all(ord(c) >= 32 for c in part))


def ours(folder):
    """True if folder is absent, or a real folder that is empty or carries the marker; fails otherwise."""
    if not os.path.lexists(folder):
        return True
    if folder.is_symlink() or folder.is_junction() or not folder.is_dir():
        fail(f"{folder} is a link or a file: not replacing it")
    if any(folder.iterdir()) and not (folder / MARKER).is_file():
        fail(f"{folder} is not empty and wasn't written by this tool ({MARKER} missing): not replacing it")
    return True


def clear(folder):
    """Remove a folder of ours with its marker last, so a partial failure leaves it marked for the next run."""
    for entry in folder.iterdir():
        if entry.name == MARKER:
            continue
        if entry.is_dir() and not entry.is_symlink() and not entry.is_junction():
            shutil.rmtree(entry)
        else:
            entry.unlink()  # a file, or a link (removed, not followed)
    (folder / MARKER).unlink(missing_ok=True)
    folder.rmdir()


def remove(folder):
    if os.path.lexists(folder) and ours(folder):
        try:
            clear(folder)
        except OSError as e:
            fail(f"cannot remove {folder} ({e.filename}): {LOCKED}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("vsix", type=Path)
    local = os.environ.get("LOCALAPPDATA")
    ap.add_argument("--dest", type=Path, default=Path(local) / "QCLR" / "nanoFramework" / "v1.0" if local else None)
    a = ap.parse_args()
    if a.dest is None:
        fail("LOCALAPPDATA is not set: pass --dest")
    if not a.vsix.is_file():
        fail(f"missing {a.vsix}")

    with zipfile.ZipFile(a.vsix) as z:
        files = {}
        for info in z.infolist():
            if info.is_dir() or not info.filename.startswith(PREFIX):
                continue
            rel = PurePosixPath(info.filename[len(PREFIX):])
            if rel.is_absolute() or not all(map(safe, rel.parts)):
                fail(f"unsafe member name {info.filename!r}")
            if str(rel).lower() in {str(r).lower() for r in files}:
                fail(f"two members differ only in case: {info.filename!r}")
            files[rel] = z.read(info)
        try:
            manifest = z.read("extension.vsixmanifest").decode("utf-8", "replace")
        except KeyError:
            fail(f"{a.vsix.name} has no extension.vsixmanifest: not a VSIX")
    if missing := [r for r in REQUIRED if PurePosixPath(r) not in files]:
        fail(f"{a.vsix.name} has no {PREFIX}{missing[0]}")
    identity = re.search(r'<Identity [^>]*Version="([^"]+)"', manifest)

    dest = a.dest.absolute()
    new, old = dest.with_name(dest.name + ".qclr-new"), dest.with_name(dest.name + ".qclr-old")
    ours(dest)
    remove(new)  # left by a run that failed before the swap
    remove(old)  # left by a run whose cleanup failed
    digest = hashlib.sha256(a.vsix.read_bytes()).hexdigest()
    new.mkdir(parents=True)
    (new / MARKER).write_text(f"{a.vsix.resolve()}\nsha256 {digest}\n", encoding="utf-8")  # first, so a failed
    for rel, data in files.items():                                                       # run can be cleaned up
        out = new.joinpath(*rel.parts)
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_bytes(data)

    if os.path.lexists(dest):
        try:
            dest.rename(old)  # refused while a file inside is open, which leaves the old copy whole
        except OSError:
            fail(f"cannot replace {dest}: {LOCKED} (the new copy waits in {new})")
    new.rename(dest)
    if os.path.lexists(old):
        try:
            clear(old)
        except OSError:
            print(f"nf_vs_msbuild: note: {old} could not be removed; the next run removes it", file=sys.stderr)

    mdp = version(files[PurePosixPath("nanoFramework.Tools.MetadataProcessor.MsBuildTask.dll")])
    print(f"{len(files)} files from {a.vsix.name} (extension {identity.group(1) if identity else '?'}, "
          f"metadata processor {mdp}) -> {dest}")


if __name__ == "__main__":
    main()
