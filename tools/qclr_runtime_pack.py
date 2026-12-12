"""Packs QCLR's QNX runtimes for nuget.org (task 0024 step 3R): QClr.Runtime.Mono.Qnx and QClr.Runtime.NanoClr.Qnx,
built from committed sources at QClr.Sdk's version, then checks the .nupkg files.

Usage: python -I tools/qclr_runtime_pack.py --version 0.1.0-preview --out DIR --sdp DIR [--sdk-package NUPKG]
                                            [--only mono|nanoclr] [--cmake EXE] [--ninja EXE] [--allow-dirty]
                                            [--reuse-builds] [--judged-leads JSON]

  --version       the packages' version: QClr.Sdk's, which downloads exactly this version of each
  --out           folder for the .nupkg files and the builds, outside the repository
  --sdp           QNX SDP root: the builds' toolchain, and the target/ tree no packed file may match
  --sdk-package   QClr.Sdk's .nupkg (tools/qclr_sdk_pack.py): same version and commit, and its native_assemblies.json
                  equals every nanoCLR build's. Required unless --allow-dirty
  --only          pack one of the two
  --allow-dirty   a trial pack: skips the uncommitted-changes check (never for the packages that are uploaded)
  --reuse-builds  with --allow-dirty: keep <out>/build and the nanoCLR build folders if they exist (iterating on staging)
  --judged-leads  a JSON list of codepoint-scan leads in our own binaries judged benign by hand, each {member, sha256,
                  position, codepoint} for that exact file; a failed scan writes <out>/unjudged-leads-<id>.json with
                  those fields plus the ELF section and the bytes around each lead, to judge them by. Kept outside the
                  repository: it names one build's files

Steps:
  1. refuses uncommitted changes: the repository, ext/runtime and ext/nf-interpreter (ignored files in the source trees
     they compile too), and a HEAD on no remote branch;
  2. downloads Microsoft's runtime packs (Mono CoreLib, the class libraries) into <out>/nuget through the repository's
     nuget.config (signatures required) and checks each one's contentHash against the one vetted;
  3. builds for x86_64 and aarch64, afresh: Mono (Release, SGen) and its native shims into <out>/build with
     tools/mono_qnx_build.py, with -ffile-prefix-map so no local path is compiled in; nanoCLR with tools/nf_qnx_build.py
     into ext/nf-interpreter/build/posix-qnx-<arch>-rt and -rtdbg (Release, SHIP_OPTIONS, the second with the
     debugger), every native_assemblies.json with the same contracts (only "target", the architecture, differs);
  4. stages each package's files into <out>/stage/<package id>;
  5. refuses any staged file whose content equals a file in the SDP's target/ tree, or whose name (any letter case)
     a file or symbolic link there has;
  6. dotnet pack of src/QClr.Runtime.<Mono|NanoClr>.Qnx with ContinuousIntegrationBuild, then tools/qclr_sdk_pack.py's
     package checks (metadata, commit, no local paths in any file, the SDP's and --out's included, codepoint scan).
     Each codepoint lead is judged at its own position: accepted in files byte-identical to the verified Microsoft
     packs', in our own QNX binaries' .text (machine code read as UTF-16), or when --judged-leads lists it.
"""
import argparse, hashlib, json, os, re, shutil, struct, subprocess, sys, zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
sys.dont_write_bytecode = True
from nf_qnx_build import SHIP_OPTIONS  # noqa: E402  (one option set for every shipped nanoCLR build)
import qclr_sdk_pack as sdkpack  # noqa: E402  (its clean, package and codepoint checks)
from qclr_sdk_pack import REPO, fail, git, run  # noqa: E402

ARCHS = ("x86_64", "aarch64")
MONO_ID, NANOCLR_ID = "QClr.Runtime.Mono.Qnx", "QClr.Runtime.NanoClr.Qnx"
PROJECTS = {MONO_ID: REPO / "src" / MONO_ID / f"{MONO_ID}.csproj",
            NANOCLR_ID: REPO / "src" / NANOCLR_ID / f"{NANOCLR_ID}.csproj"}
SUBMODULES = ("ext/runtime", "ext/nf-interpreter")
# the source trees the builds compile (CMake globs some of them): an ignored file there would be compiled in
IGNORED_CHECKED = {"ext/runtime": ["src/mono", "src/native"], "ext/nf-interpreter": ["src", "targets/posix"]}
INTERPRETER = REPO / "ext" / "nf-interpreter"
NANOCLR_BUILDS = {"nanoclr": "rt", "nanoclr-debug": "rtdbg"}  # package folder: nf_qnx_build.py --variant
NANOCLR_FILES = ("bin/nanoFramework.nanoCLR.test", "lib/nanoFramework.nanoCLR.so", "native_assemblies.json")
# Microsoft's runtime packs, as vetted 2026-11-16 (the Mono spike; packageHash rechecked 2026-12-11): id, version,
# contentHash (NuGet's hash without the signature, which a re-signing doesn't change)
MS_VERSION = "10.0.15"
MS_PACKS = {
    "microsoft.netcore.app.runtime.mono.android-x64":
        "debqcUX6iMxaTwb2lhmAMVGuMLGLYf7yijDYSuj66+iDlxYsrupLoXLirJqdayYcQwaMz9asVX7L+2eNaDRD8Q==",
    "microsoft.netcore.app.runtime.mono.android-arm64":
        "cqB4PViLob+eSFI8JEDXcHbRL8dFalVq9QEHc89UIq3N3vvOIM9xHqiAHTCXWAW7jqmVRa6KJwhxWUIyl99W2A==",
    "microsoft.netcore.app.runtime.linux-x64":
        "ALsQzH86bVhGmWjv/sESo973cpasVCDicswfJt3bDB7/IUkEs17ilOCyxXbiAGDyCFylNDSAEaFyNwdoU/mAQw==",
}
CORELIB_RID = {"x86_64": "android-x64", "aarch64": "android-arm64"}
# the class libraries are IL (their ReadyToRun code, which Mono ignores, is x64), so linux-x64's serve both
LIBS_RID = "linux-x64"
# the QNX-built shims: (build subfolder, file); the crypto shim loads the target's own libcrypto.so.3 and libssl.so.3
MONO_NATIVES = (("System.Native", "libSystem.Native.so"),
                ("System.IO.Compression.Native", "libSystem.IO.Compression.Native.so"),
                ("System.Security.Cryptography.Native", "libSystem.Security.Cryptography.Native.OpenSsl.so"))
MONO_MARKER = ".qclr-mono-runtime"  # qclr-run's Program.MonoRuntimeMarker


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def tool_args(a):
    return [*(["--cmake", a.cmake] if a.cmake else []), *(["--ninja", a.ninja] if a.ninja else [])]


# --- step 2: Microsoft's packs ----------------------------------------------------------------------------------------

def download_ms_packs(out):
    """Restores a project of PackageDownloads into a fresh <out>/nuget (a cache hit isn't re-validated, and these files
    are trusted below); returns {id: package folder}."""
    cache, proj = out / "nuget", out / "ms-packs"
    if cache.exists():
        shutil.rmtree(cache)
    proj.mkdir(exist_ok=True)
    items = "\n".join(f'    <PackageDownload Include="{p}" Version="[{MS_VERSION}]" />' for p in MS_PACKS)
    (proj / "MsPacks.csproj").write_text(
        '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n'
        f"  <ItemGroup>\n{items}\n  </ItemGroup>\n</Project>\n", encoding="utf-8")
    env = dict(os.environ, NUGET_PACKAGES=str(cache))
    print(f"> dotnet restore (Microsoft's runtime packs) into {cache}", flush=True)
    r = subprocess.run(["dotnet", "restore", str(proj / "MsPacks.csproj"), "--configfile", str(REPO / "nuget.config"),
                        "-nologo"], cwd=proj, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
    (out / "ms-packs.log").write_text(r.stdout + r.stderr, encoding="utf-8")
    if r.returncode:
        fail(f"restoring Microsoft's runtime packs failed (log {out / 'ms-packs.log'}):\n{(r.stdout + r.stderr)[-3000:]}")
    folders = {}
    for pid, want in MS_PACKS.items():
        folder = cache / pid / MS_VERSION
        meta = folder / ".nupkg.metadata"
        got = json.loads(meta.read_text(encoding="utf-8-sig")).get("contentHash") if meta.is_file() else None
        if got != want:
            fail(f"{pid} {MS_VERSION}: contentHash {got}, not the vetted {want}")
        folders[pid] = folder
    return folders


# --- step 3: builds ---------------------------------------------------------------------------------------------------

def build_mono(a, out, arch):
    build = out / "build"
    # __FILE__ (asserts, logging) would carry this checkout's and the build folder's paths into the binaries
    maps = f"-ffile-prefix-map={REPO.as_posix()}=/_/qclr -ffile-prefix-map={build.as_posix()}=/_/build"
    flags = [f"-DCMAKE_C_FLAGS={maps}", f"-DCMAKE_CXX_FLAGS={maps}"]
    for component in ("mono", "native"):
        folder = build / f"{component}-qnx-{arch}-release"
        if a.reuse_builds and folder.is_dir():
            continue
        if folder.exists():
            shutil.rmtree(folder)
        run([sys.executable, "-I", REPO / "tools" / "mono_qnx_build.py", "--component", component, arch, "all",
             "--config", "Release", "--out", build, "--sdp", a.sdp, *tool_args(a), "--", *flags],
            log=out / f"build-{component}-{arch}.log")
    return build


def build_nanoclr(a, out, arch):
    manifests = {}
    for folder, variant in NANOCLR_BUILDS.items():
        build = INTERPRETER / "build" / f"posix-qnx-{arch}-{variant}"
        if not (a.reuse_builds and build.is_dir()):
            if build.exists():
                shutil.rmtree(build)
            options = [*SHIP_OPTIONS, *(["NANO_POSIX_ENABLE_DEBUGGER"] if folder == "nanoclr-debug" else [])]
            run([sys.executable, "-I", REPO / "tools" / "nf_qnx_build.py", arch, "all", "--config", "Release",
                 "--variant", variant, "--sdp", a.sdp, *tool_args(a), "--", *(f"-D{o}=ON" for o in options)],
                log=out / f"build-nanoclr-{arch}-{variant}.log")
        for f in NANOCLR_FILES:
            if not (build / f).is_file():
                fail(f"{build} has no {f}")
        manifests[folder] = build
    return manifests


def read_manifest(path):
    """The contracts of a native_assemblies.json: all but its "target" (posix-QNX-<arch>, which differs by design)."""
    return {k: v for k, v in json.loads(Path(path).read_text(encoding="utf-8-sig")).items() if k != "target"}


# --- step 4: staging --------------------------------------------------------------------------------------------------

def fresh(folder):
    if folder.exists():
        shutil.rmtree(folder)
    folder.mkdir(parents=True)
    return folder


def stage_mono(out, build, packs):
    stage = fresh(out / "stage" / MONO_ID)
    libs = packs["microsoft.netcore.app.runtime.linux-x64"] / "runtimes" / LIBS_RID / "lib" / "net10.0"
    for arch in ARCHS:
        lib = (stage / arch / "lib")
        lib.mkdir(parents=True)
        shutil.copy2(build / f"mono-qnx-{arch}-release" / "out" / "bin" / "mono-sgen", stage / arch)
        corelib = (packs[f"microsoft.netcore.app.runtime.mono.{CORELIB_RID[arch]}"] / "runtimes" / CORELIB_RID[arch]
                   / "native" / "System.Private.CoreLib.dll")
        shutil.copy2(corelib, lib)
        for dll in sorted(libs.glob("*.dll")):
            if dll.name != "System.Private.CoreLib.dll":  # CoreCLR's; Mono's comes from the android pack
                shutil.copy2(dll, lib)
        for sub, name in MONO_NATIVES:
            shutil.copy2(build / f"native-qnx-{arch}-release" / sub / name, lib)
        (stage / arch / MONO_MARKER).write_text("runtime-only Mono stage from tools/qclr_runtime_pack.py\n",
                                                encoding="utf-8")
    return stage


def stage_nanoclr(out, builds):
    stage = fresh(out / "stage" / NANOCLR_ID)
    for arch, folders in builds.items():
        for folder, build in folders.items():
            for f in NANOCLR_FILES:
                dest = stage / folder / arch / f
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(build / f, dest)
    return stage


# --- step 5: nothing from the SDP -------------------------------------------------------------------------------------

def check_no_sdp_files(sdp, stages):
    """No staged file may have the content, or the name (any letter case), of any file or symbolic link in the SDP's
    target/ tree (only files of a staged file's size are hashed)."""
    target = Path(sdp) / "target"
    if not target.is_dir():
        fail(f"no SDP target tree at {target}")
    staged = [f for s in stages for f in s.rglob("*") if f.is_file()]
    sizes = {f.stat().st_size for f in staged}
    names = {f.name.lower() for f in staged}
    sdp_hashes, name_hits = set(), []
    for f in target.rglob("*"):
        if f.name.lower() in names and (f.is_file() or f.is_symlink()):
            name_hits.append(f)
        if f.is_file() and not f.is_symlink() and f.stat().st_size in sizes:
            sdp_hashes.add(sha256(f))
    problems = [f"{f} has the name of the SDP's {h}" for h in name_hits for f in staged if f.name.lower() == h.name.lower()]
    problems += [f"{f} has the content of a file in {target}" for f in staged if sha256(f) in sdp_hashes]
    if problems:
        fail("staged files match the QNX SDP:\n  " + "\n  ".join(problems))
    print(f"SDP check: none of {len(staged)} staged files matches {target} by content or name", flush=True)


# --- step 6: pack -----------------------------------------------------------------------------------------------------

def pack(a, out, pid, stage):
    nupkg = out / f"{pid}.{a.version}.nupkg"
    run(["dotnet", "pack", PROJECTS[pid], "-c", "Release", "-o", out, "-nologo", "-tl:off", "-nodeReuse:false",
         f"-p:Version={a.version}", "-p:ContinuousIntegrationBuild=true", "-p:RestoreLockedMode=true",
         f"-p:QClrRuntimeStage={stage}{os.sep}"], log=out / f"pack-{pid}.log")
    if not nupkg.is_file():
        fail(f"dotnet pack gave no {nupkg}")
    with zipfile.ZipFile(nupkg) as z:  # every staged file, at its place
        names = set(z.namelist())
    prefix = "mono/" if pid == MONO_ID else ""
    missing = [p for f in stage.rglob("*") if f.is_file()
               if (p := prefix + f.relative_to(stage).as_posix()) not in names]
    if missing:
        fail(f"{nupkg} lacks staged files: {missing[:10]}")
    return nupkg


def elf_section(data, offset):
    """The name of the ELF64 section whose file bytes hold offset, or None."""
    shoff, = struct.unpack_from("<Q", data, 0x28)
    shentsize, shnum, shstrndx = struct.unpack_from("<HHH", data, 0x3A)
    sections = [struct.unpack_from("<IIQQQQ", data, shoff + i * shentsize) for i in range(shnum)]
    names = sections[shstrndx][4]
    for name, kind, _flags, _addr, start, size in sections:
        if kind != 8 and start <= offset < start + size:  # 8: SHT_NOBITS, no file bytes
            return data[names + name:data.index(b"\0", names + name)].decode("ascii", "replace")
    return None


class Leads:
    """Judges codepoint-scan leads in a package's staged files: Microsoft's assemblies (byte-identical to a verified
    pack's file) aren't ours to judge; in our own QNX binaries a UTF-16 lead in .text is machine code read as text;
    any other lead must be in the --judged-leads file, judged by hand for that exact file (its sha256) and position."""

    def __init__(self, members, trusted, judged):
        self.members, self.trusted, self.judged = members, trusted, judged
        self.data, self.hashes, self.decoded = {}, {}, {}

    def bytes_of(self, member):
        if member not in self.data:
            self.data[member] = self.members[member].read_bytes()
            self.hashes[member] = hashlib.sha256(self.data[member]).hexdigest()
        return self.data[member]

    def offset(self, member, phase, index):
        """The byte offset of the index-th character of the file decoded as UTF-16 from byte phase, as
        scan_codepoints.py counts (with 'replace': a surrogate pair is 4 bytes but one character, a lone surrogate's
        U+FFFD 2 bytes)."""
        key = (member, phase)
        if key not in self.decoded:
            self.decoded[key] = self.bytes_of(member)[phase:].decode("utf-16-le", "replace")
        return phase + len(self.decoded[key][:index].encode("utf-16-le"))

    def section(self, member, position):
        """(section name, byte offset) of a UTF-16 lead in one of our ELF64 files, else (None, None)."""
        m = re.fullmatch(r"utf16le\+([01]):(\d+)", position)
        data = self.bytes_of(member)
        if not m or data[:5] != b"\x7fELF\x02":
            return None, None
        offset = self.offset(member, int(m[1]), int(m[2]))
        return elf_section(data, offset), offset

    def __call__(self, member, codepoint, position):
        if member not in self.members:
            return False
        self.bytes_of(member)
        if self.hashes[member] in self.trusted:
            return True
        if (member, self.hashes[member], position, codepoint) in self.judged:
            return True
        return self.section(member, position)[0] == ".text"

    def describe(self, member, codepoint, position):
        """A --judged-leads entry for a lead, with where it lies and the bytes around it (to judge it by)."""
        section, offset = self.section(member, position) if member in self.members else (None, None)
        data = self.bytes_of(member) if member in self.members else b""
        around = data[max(0, offset - 24):offset + 24].hex(" ") if offset is not None else ""
        return {"member": member, "sha256": self.hashes.get(member), "position": position, "codepoint": codepoint,
                "section": section, "offset": offset, "bytes": around}


def load_judged(path):
    """--judged-leads: a JSON list of {member, sha256, position, codepoint} judged benign by hand (see Leads)."""
    if not path:
        return set()
    return {(e["member"], e["sha256"], e["position"], e["codepoint"])
            for e in json.loads(Path(path).read_text(encoding="utf-8"))}


def check_sdk_package(a, manifest):
    """The SDK package of this version and commit, with the same native_assemblies.json."""
    with zipfile.ZipFile(a.sdk_package) as z:
        sdk_manifest = {k: v for k, v in json.loads(z.read("Sdk/native_assemblies.json").decode("utf-8-sig")).items()
                        if k != "target"}
        nuspec = z.read("QClr.Sdk.nuspec").decode("utf-8-sig")
    head = git("rev-parse", "HEAD").strip()
    problems = [m for m, bad in ((f"its version isn't {a.version}", f"<version>{a.version}</version>" not in nuspec),
                                 (f"its commit isn't HEAD ({head})", f'commit="{head}"' not in nuspec),
                                 ("its native_assemblies.json differs from the nanoCLR builds'",
                                  manifest is not None and sdk_manifest != manifest)) if bad]
    if problems:
        fail(f"--sdk-package {a.sdk_package}: " + "; ".join(problems))


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--version", required=True)
    ap.add_argument("--out", required=True, type=Path)
    ap.add_argument("--sdp", required=True, type=Path)
    ap.add_argument("--sdk-package", type=Path)
    ap.add_argument("--only", choices=("mono", "nanoclr"))
    ap.add_argument("--cmake")
    ap.add_argument("--ninja")
    ap.add_argument("--allow-dirty", action="store_true")
    ap.add_argument("--reuse-builds", action="store_true")
    ap.add_argument("--judged-leads", type=Path)
    a = ap.parse_args()
    if "-" not in a.version:
        fail(f"--version {a.version} has no prerelease label (QClr.Sdk's never does)")
    if a.reuse_builds and not a.allow_dirty:
        fail("--reuse-builds is for trials (--allow-dirty): a release builds afresh")
    if not a.allow_dirty and not a.sdk_package:
        fail("--sdk-package is required for a release: the runtimes ship with QClr.Sdk's version, commit and manifest")
    if a.sdk_package and not a.sdk_package.is_file():
        fail(f"--sdk-package {a.sdk_package} doesn't exist")
    out = a.out.resolve()
    if out == REPO or REPO in out.parents:
        fail("--out must be outside the repository")
    out.mkdir(parents=True, exist_ok=True)
    ids = [i for i in (MONO_ID, NANOCLR_ID) if not a.only or i == {"mono": MONO_ID, "nanoclr": NANOCLR_ID}[a.only]]
    for pid in ids:
        if (out / f"{pid}.{a.version}.nupkg").exists():
            fail(f"{out / f'{pid}.{a.version}.nupkg'} exists: remove it first")
    if not a.allow_dirty:
        sdkpack.check_clean(trees=(), submodules=SUBMODULES, wildcard_submodules=IGNORED_CHECKED)

    stages, trusted, manifest = {}, set(), None
    if MONO_ID in ids:
        packs = download_ms_packs(out)
        trusted = {sha256(f) for p in packs.values() for f in p.rglob("*.dll")}
        build = None
        for arch in ARCHS:
            build = build_mono(a, out, arch)
        stages[MONO_ID] = stage_mono(out, build, packs)
    if NANOCLR_ID in ids:
        builds = {arch: build_nanoclr(a, out, arch) for arch in ARCHS}
        manifests = {f"{arch}/{f}": read_manifest(b / "native_assemblies.json")
                     for arch, folders in builds.items() for f, b in folders.items()}
        manifest = next(iter(manifests.values()))
        if any(m != manifest for m in manifests.values()):
            fail(f"the nanoCLR builds' native_assemblies.json differ: {sorted(manifests)}")
        stages[NANOCLR_ID] = stage_nanoclr(out, builds)
    if a.sdk_package:
        check_sdk_package(a, manifest)
    check_no_sdp_files(a.sdp, stages.values())

    judged = load_judged(a.judged_leads)
    for pid, stage in stages.items():
        nupkg = pack(a, out, pid, stage)
        members = {("mono/" if pid == MONO_ID else "") + f.relative_to(stage).as_posix(): f
                   for f in stage.rglob("*") if f.is_file()}
        leads = Leads(members, trusted, judged)
        unjudged = []

        def accept(member, codepoint, position):
            ok = leads(member, codepoint, position)
            if not ok and member in members:
                unjudged.append(leads.describe(member, codepoint, position))
            return ok
        try:
            sdkpack.check_package(nupkg, a.version, release=not a.allow_dirty, package_id=pid, accept_lead=accept,
                                  local_paths=(a.sdp, out))
        except SystemExit:
            if unjudged:  # what to judge, in --judged-leads form
                report = out / f"unjudged-leads-{pid}.json"
                report.write_text(json.dumps(unjudged, indent=1) + "\n", encoding="utf-8")
                print(f"{len(unjudged)} lead(s) in our files to judge by hand: {report} (an entry judged benign "
                      "goes into a --judged-leads file)", file=sys.stderr)
            raise


if __name__ == "__main__":
    main()
