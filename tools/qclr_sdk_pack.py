"""Packs QClr.Sdk for nuget.org (task 0024 step 3) from committed sources, then checks the .nupkg.

Usage: python -I tools/qclr_sdk_pack.py --version 0.1.0-preview --out DIR [--sdp DIR] [--cmake EXE] [--ninja EXE]
                                        [--allow-dirty]

  --version      the package version; it must have a prerelease label (QClr.Sdk stays a preview while
                 nanoFramework.CoreLibrary is one)
  --out          folder for the .nupkg, outside the repository
  --sdp          QNX SDP root, for configuring the interpreter (else QNX_HOST/QNX_TARGET); --cmake/--ninja as for
                 tools/nf_qnx_build.py
  --allow-dirty  a trial pack: skips the uncommitted-changes check (never for the package that is uploaded)

Steps:
  1. refuses uncommitted changes: any changed or untracked file in the repository (a submodule at another commit than
     the one recorded included), ignored files in the trees packed by wildcard, changes in ext/metadata-processor and
     ext/nf-interpreter, and a HEAD on no remote branch;
  2. builds MetadataProcessor afresh into <out>/mdp (Release, locked restore, ContinuousIntegrationBuild: it is built
     on its own, so the pack's global properties don't reach it);
  3. configures a fresh nanoCLR build, ext/nf-interpreter/build/posix-qnx-x86_64-pack, with the options of the build
     QCLR ships (SHIP_OPTIONS), for its native_assemblies.json; compares it with posix-qnx-x86_64-ipc's if that exists;
  4. dotnet pack with ContinuousIntegrationBuild (it reaches qclr-run, QClr.Rt and the analyzer, which the pack builds);
  5. checks the .nupkg: the nuspec's metadata (repository commit = HEAD, which must be pushed), the README's QClr.Sdk
     version = --version (so a trial packs 0.1.0-preview too, into a folder of its own), no <!-- --> markers in the
     README (release runs: nuget.org would show them as text), under 250 MB, no local
     paths or names in any file (text or binary), and tools/scan_codepoints.py.
"""
import argparse, json, os, re, shutil, subprocess, sys, zipfile
import xml.etree.ElementTree as ET
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
from nf_qnx_build import SHIP_OPTIONS  # noqa: E402  (one option set for every shipped nanoCLR build)

REPO = Path(__file__).resolve().parent.parent
SDK_PROJECT = REPO / "src" / "QClr.Sdk" / "QClr.Sdk.csproj"
MDP_PROJECT = REPO / "ext" / "metadata-processor" / "MetadataProcessor.Console.Net" / "MetadataProcessor.Console.Net.csproj"
INTERPRETER = REPO / "ext" / "nf-interpreter"
PACK_BUILD = "posix-qnx-{arch}-pack"
SHIPPED_BUILD = INTERPRETER / "build" / "posix-qnx-x86_64-ipc"
# packed or compiled by wildcard (Sdk/**, native/*, **/*.cs): an ignored file in them would ship too (.gitignore covers
# *.user, Log/, Release/ and the like); their bin/ and obj/ are build output
WILDCARD_TREES = ("src/QClr.Sdk", "src/QClr.Rt", "src/QClr.Run", "src/QClr.Analyzers")
SUBMODULES = ("ext/metadata-processor", "ext/nf-interpreter")
# MetadataProcessor is compiled from its tree by wildcard too
WILDCARD_SUBMODULES = ("ext/metadata-processor",)
BUILD_OUTPUT = re.compile(r"(^|/)(bin|obj)/")
# local paths and names no package file may contain, in UTF-8 or UTF-16, besides this checkout's and home's full paths
# ("Projects" only under a drive: URLs such as .../projects/... in third-party notices aren't local paths)
LOCAL_PATTERNS = (r"[A-Za-z]:[\\/]Users[\\/]", r"/home/[^/\s]", r"[A-Za-z]:[\\/]Projects[\\/]", r"qnx800", r"qflat", r"qclrvm1",
                  r"qclr_vm1", r"192\.168\.")
MAX_BYTES = 250 * 1024 * 1024
# scan_codepoints.py leads judged benign: variation selectors read out of BouncyCastle 2.7.0's static tables (DES weak
# keys and the like; judged when SSH.NET was vetted, 2026-12-04), for that version only.
KNOWN_LEADS_VERSION = "2.7.0"
KNOWN_LEADS = {("Sdk/tools/QClr.Run/BouncyCastle.Cryptography.dll", "U+FE01"),
               ("Sdk/tools/QClr.Run/BouncyCastle.Cryptography.dll", "U+FE03")}


def fail(msg):
    sys.exit(f"qclr_sdk_pack: {msg}")


def run(args, cwd=REPO, log=None, check=True):
    print("> " + " ".join(str(a) for a in args), flush=True)
    r = subprocess.run([str(a) for a in args], cwd=cwd, capture_output=True, text=True, encoding="utf-8",
                       errors="replace")
    if log:
        log.write_text(r.stdout + r.stderr, encoding="utf-8")
    if not check:
        return r
    if r.returncode:
        fail(f"exit code {r.returncode}{f' (log: {log})' if log else ''}:\n{(r.stdout + r.stderr)[-4000:]}")
    return r.stdout


def git(*args, cwd=REPO):
    return run(["git", "-C", cwd, *args])


def check_clean(trees=WILDCARD_TREES, submodules=SUBMODULES, wildcard_submodules=WILDCARD_SUBMODULES):
    """trees and wildcard_submodules are checked for ignored files too ({sub: [paths]} narrows a submodule's)."""
    dirty = []
    # tracked changes anywhere; a submodule's own working tree is checked below, its recorded commit here
    # rstrip: porcelain lines start with a meaningful space
    # untracked files too, repository-wide: the pack reads Directory.Build.*, global.json and nuget.config by walking up
    if out := git("status", "--porcelain", "--untracked-files=all", "--ignore-submodules=dirty").rstrip():
        dirty.append(f"(repository):\n{out}")
    def ignored(cwd, paths):
        lines = git("status", "--porcelain", "--ignored", "--untracked-files=all", "--", *paths, cwd=cwd).splitlines()
        return "\n".join(l for l in lines if l.startswith("!!") and not BUILD_OUTPUT.search(l[3:]))
    if trees and (out := ignored(REPO, trees)):
        dirty.append(f"(ignored files in trees packed or compiled by wildcard):\n{out}")
    for sub in wildcard_submodules:
        paths = wildcard_submodules[sub] if isinstance(wildcard_submodules, dict) else ["."]
        if out := ignored(REPO / sub, paths):
            dirty.append(f"{sub} (ignored files):\n{out}")
    for sub in submodules:
        if out := git("status", "--porcelain", cwd=REPO / sub).rstrip():
            dirty.append(f"{sub}:\n{out}")
    if dirty:
        fail("uncommitted changes (commit them first, or --allow-dirty for a trial):\n" + "\n".join(dirty))
    # the nuspec names HEAD, which must be on the remote (as last fetched), as must the submodule commits it records
    # (the notices point at the forks' commits)
    for where in (None, *submodules):
        if not git("branch", "-r", "--contains", "HEAD", cwd=REPO / where if where else REPO).strip():
            fail(f"{where or 'HEAD'}'s commit isn't on any remote branch: push it first (the package names its commit)")


def build_mdp(out):
    """A full rebuild into a fresh folder of the output's own, so nothing an earlier build left behind ships and
    ContinuousIntegrationBuild reaches every compile."""
    mdp = out / "mdp"
    if mdp.exists():
        shutil.rmtree(mdp)
    run(["dotnet", "build", MDP_PROJECT, "-c", "Release", "-o", mdp, "--no-incremental", "-nologo", "-tl:off",
         "-nodeReuse:false", "-p:RestoreLockedMode=true", "-p:ContinuousIntegrationBuild=true"], log=out / "mdp-build.log")
    if not (mdp / "nanoFramework.Tools.MetadataProcessor.dll").is_file():
        fail(f"MetadataProcessor's build gave no {mdp / 'nanoFramework.Tools.MetadataProcessor.dll'}")
    return mdp


def configure_interpreter(a, out):
    build = INTERPRETER / "build" / PACK_BUILD.format(arch="x86_64")
    if build.exists():
        shutil.rmtree(build)
    run([sys.executable, "-I", REPO / "tools" / "nf_qnx_build.py", "x86_64", "configure", "--config", "Release",
         "--variant", "pack", *(["--sdp", a.sdp] if a.sdp else []), *(["--cmake", a.cmake] if a.cmake else []),
         *(["--ninja", a.ninja] if a.ninja else []), "--", *(f"-D{o}=ON" for o in SHIP_OPTIONS)],
        log=out / "interpreter-configure.log")
    manifest = build / "native_assemblies.json"
    if not manifest.is_file():
        fail(f"configuring {build} wrote no native_assemblies.json")
    shipped = SHIPPED_BUILD / "native_assemblies.json"
    if shipped.is_file():
        same = json.loads(shipped.read_text(encoding="utf-8")) == json.loads(manifest.read_text(encoding="utf-8"))
        print(f"native_assemblies.json matches {shipped}" if same else
              f"note: {shipped} differs from the committed sources' manifest: that build is stale (reconfigure and "
              "rebuild it before testing against this package)")
    return INTERPRETER / "build" / PACK_BUILD


def pack(a, out, mdp, interpreter):
    run(["dotnet", "pack", SDK_PROJECT, "-c", "Release", "-o", out, "-nologo", "-tl:off", "-nodeReuse:false",
         f"-p:Version={a.version}", "-p:ContinuousIntegrationBuild=true",
         f"-p:QClrMetadataProcessorDir={mdp}{os.sep}", f"-p:QClrInterpreterBuild={interpreter}{os.sep}"],
        log=out / "pack.log")
    nupkg = out / f"QClr.Sdk.{a.version}.nupkg"
    if not nupkg.is_file():
        fail(f"dotnet pack gave no {nupkg}")
    return nupkg


def check_package(nupkg, version, release, package_id="QClr.Sdk", accept_lead=None, local_paths=()):
    """accept_lead(member, codepoint, position) may accept codepoint-scan leads beyond KNOWN_LEADS (check_codepoints);
    local_paths are more folders no file may name (the SDP, the output folder)."""
    problems = []
    if nupkg.stat().st_size > MAX_BYTES:
        problems.append(f"{nupkg.stat().st_size:,} bytes: over nuget.org's 250 MB")
    with zipfile.ZipFile(nupkg) as z:
        names = z.namelist()
        # the namespace varies with the nuspec schema version NuGet picks
        root = ET.fromstring(z.read(f"{package_id}.nuspec"))
        ns = root.tag[:root.tag.index("}") + 1] if root.tag.startswith("{") else ""
        meta = root.find(f"{ns}metadata")
        get = lambda tag: (meta.find(f"{ns}{tag}").text or "") if meta.find(f"{ns}{tag}") is not None else ""
        for tag in ("authors", "description", "projectUrl", "icon", "readme", "copyright", "tags"):
            if not get(tag).strip():
                problems.append(f"nuspec: no <{tag}>")
        if get("version") != version:
            problems.append(f"nuspec: version {get('version')}, not {version}")
        if meta.find(f"{ns}license") is None:
            problems.append("nuspec: no <license>")
        for tag in ("icon", "readme"):
            if get(tag) and get(tag) not in names:
                problems.append(f"nuspec: <{tag}> {get(tag)} isn't in the package")
        repo = meta.find(f"{ns}repository")
        head = git("rev-parse", "HEAD").strip()
        if repo is None or repo.get("commit") != head or not (repo.get("url") or "").startswith("https://github.com/"):
            problems.append(f"nuspec: <repository> {repo.attrib if repo is not None else None}, expected commit {head}")
        # local paths and names, in text and in binary strings (UTF-8 and UTF-16)
        # (full paths only: a checkout or user name alone, such as "qclr", is also an ordinary word in the package)
        home = Path.home()
        paths = {str(REPO), REPO.as_posix(), str(home), home.as_posix(),
                 *(form for p in map(Path, local_paths) for form in (str(p.resolve()), p.resolve().as_posix()))}
        # the full paths as UTF-8 and UTF-16 bytes; the ASCII patterns also against each file with its zero bytes
        # removed (in UTF-16 each ASCII character is followed by a zero byte)
        pats = [re.compile(re.escape(p.encode(enc)), re.I) for p in paths for enc in ("utf-8", "utf-16-le")]
        ascii_pats = [re.compile(r.encode("ascii"), re.I) for r in LOCAL_PATTERNS]
        for n in names:
            data = z.read(n)
            hits = {m.group().decode("utf-8", "replace") for p in pats for m in p.finditer(data)}
            hits |= {m.group().decode("ascii", "replace") for p in ascii_pats for d in (data, data.replace(b"\0", b""))
                     for m in p.finditer(d)}
            if hits:
                problems.append(f"{n}: local path or name {sorted(hits)}")
        # the README's version is the one being packed (the extension README names the same, checked by hand)
        readme = z.read("README.md").decode("utf-8-sig") if "README.md" in names else ""
        if versions := set(re.findall(r"QClr\.Sdk/([0-9][^\"\s/<]*)", readme, re.I)) - {version}:
            problems.append(f"README.md names QClr.Sdk {sorted(versions)}, not {version}")
        # nuget.org shows HTML as text, and the comments mark claims still to be made true (task 0024's checklist)
        if "<!--" in readme and release:
            problems.append("README.md has <!-- --> comments: resolve the claims they mark and remove them")
    if problems:
        fail("the package fails its checks:\n  " + "\n  ".join(problems))
    check_codepoints(nupkg, accept_lead)
    print(f"{nupkg}: {nupkg.stat().st_size:,} bytes, {len(names)} files; checks passed")


def check_codepoints(nupkg, accept_lead=None):
    """tools/scan_codepoints.py: every suspicious codepoint, homoglyph word or injection phrase fails the pack, except
    KNOWN_LEADS (binary data judged by hand) and leads accept_lead(member, codepoint, position) accepts (position as
    the scan prints it, e.g. utf16le+0:1783876)."""
    r = run([sys.executable, "-I", REPO / "tools" / "scan_codepoints.py", nupkg], check=False)
    text = r.stdout + r.stderr
    counts = {k: int(m.group(1)) if (m := re.search(rf"{k}: (\d+)", text)) else None
              for k in ("SUSPICIOUS CODEPOINTS", "HOMOGLYPH WORDS", "INJECTION-PHRASE MATCHES")}
    if None in counts.values():
        fail(f"scan_codepoints.py's output isn't the expected report (exit code {r.returncode}):\n{text[-4000:]}")
    found = re.findall(r"!(\S+) @(\S+) (U\+[0-9A-F]{4,6}) ", text)  # (member, position, codepoint)
    # the caller judges each lead at its own position (one accepted lead must not clear others with its codepoint)
    accepted = {lead for lead in found if accept_lead and accept_lead(lead[0], lead[2], lead[1])}
    rest = [lead for lead in found if lead not in accepted]
    unknown = [lead for lead in rest if (lead[0], lead[2]) not in KNOWN_LEADS]
    if counts["HOMOGLYPH WORDS"] or counts["INJECTION-PHRASE MATCHES"] or unknown or len(found) != counts["SUSPICIOUS CODEPOINTS"]:
        listed = "".join(f"\n  {m} @{p} {cp}" for m, p, cp in unknown)
        fail(f"scan_codepoints.py found leads to judge:{listed}\n{text[-4000:]}")
    if accepted:
        print(f"codepoint scan: {len(accepted)} lead(s) accepted by the caller ({len({m for m, _, _ in accepted})} files)")
    if leads := sorted({(m, cp) for m, _, cp in rest}):
        with zipfile.ZipFile(nupkg) as z:
            deps = z.read("Sdk/tools/QClr.Run/qclr-run.deps.json").decode("utf-8-sig")
        if f'"BouncyCastle.Cryptography/{KNOWN_LEADS_VERSION}"' not in deps:
            fail(f"KNOWN_LEADS were judged for BouncyCastle.Cryptography {KNOWN_LEADS_VERSION}, which qclr-run no longer "
                 f"uses: judge these leads again:\n{text[-4000:]}")
        print(f"codepoint scan: {len(leads)} known lead(s) only {sorted(set(leads))}")


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--version", required=True)
    ap.add_argument("--out", required=True, type=Path)
    ap.add_argument("--sdp")
    ap.add_argument("--cmake")
    ap.add_argument("--ninja")
    ap.add_argument("--allow-dirty", action="store_true")
    a = ap.parse_args()
    if "-" not in a.version:
        fail(f"--version {a.version} has no prerelease label")
    out = a.out.resolve()
    if out == REPO or REPO in out.parents:
        fail("--out must be outside the repository")
    out.mkdir(parents=True, exist_ok=True)
    if (out / f"QClr.Sdk.{a.version}.nupkg").exists():
        fail(f"{out / f'QClr.Sdk.{a.version}.nupkg'} exists: remove it first")
    if not a.allow_dirty:
        check_clean()
    mdp = build_mdp(out)
    interpreter = configure_interpreter(a, out)
    check_package(pack(a, out, mdp, interpreter), a.version, release=not a.allow_dirty,
                  local_paths=[p for p in (a.sdp, out) if p])


if __name__ == "__main__":
    main()
