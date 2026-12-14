"""Packs the QCLR VS Code extension (src/QClr.VSCode, tasks 0013 step 4 and 0024 step 1) into a .vsix, with no npm or
vsce. Its extension.vsixmanifest matches, field for field, the one vsce 4.1.1 writes for the same package.json.

Usage: python -I tools/qclr_vscode_pack.py [--out FILE] [--work DIR] [--release]

  --out      the .vsix to write (default <work>\\<name>-<version>.vsix, both from package.json)
  --work     scratch folder outside the repository (default %TEMP%\\qclr-vscode-pack); emptied first, only if this tool
             made it
  --release  the .vsix to publish: fails on uncommitted changes in src/QClr.Debug, src/QClr.VSCode or ext/debugger-libs,
             and builds the adapter with ContinuousIntegrationBuild, so no local paths are embedded

It publishes src/QClr.Debug (Release, framework-dependent; locked restore; English resources only) and copies it into
the extension's bin/ without .pdb and .xml files and without the app host: VS Code runs it as dotnet qclr-debug.dll
(package.json's "runtime"), with the user's own .NET 10, so the .vsix isn't tied to a CPU or OS. Every
file there must be one deps.json names (the adapter's own files, or a runtime asset of a library it lists), or the
pack fails. THIRD-PARTY-NOTICES.txt is built from the bundled libraries themselves:
  - a NuGet package's own licence file when it has one (LICENSE, LICENSE.md, LICENSE.txt), else the MIT text with the
    copyright lines from COPYRIGHTS (checked by hand: Mono.Cecil's LICENSE.txt, Roslyn's own notices; another version
    of those packages fails the pack until checked) or else its nuspec's. A package whose licence expression isn't MIT,
    with no licence file, or with no copyright line, fails the pack. ThirdPartyNotices files a package carries are
    copied to notices/ and named;
  - debugger-libs' projects with that repository's LICENSE and the fork's commit (-dirty, with a warning, if it has
    uncommitted changes). Any other project reference fails the pack.
The packages are read from the NuGet folders src/QClr.Debug's project.assets.json lists, so the publish's restore
decides what is described.

The .vsix holds [Content_Types].xml, extension.vsixmanifest and extension/: package.json, extension.js (the launch
configuration provider: plain JavaScript, no packages), gcTrace.js (the GC pauses panel, task 0027), README.md,
CHANGELOG.md, templates/targets.jsonc and
schemas/qclr-targets.schema.json (QCLR: Edit Targets File's template and the targets file's schema), the icon (package.json's, a PNG of at
least 128x128 or the pack fails), LICENSE.txt (the repository's), THIRD-PARTY-NOTICES.txt, notices/ and bin/. Install it with VS Code's "Extensions: Install from
VSIX..." or code --install-extension FILE. Prints the .vsix path and its size; exits 1 on any failure.
"""
import argparse, json, os, re, shutil, stat, subprocess, sys, tempfile, zipfile
import xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
EXTENSION = REPO / "src" / "QClr.VSCode"
ADAPTER_PROJ = REPO / "src" / "QClr.Debug" / "QClr.Debug.csproj"
ASSETS = REPO / "src" / "QClr.Debug" / "obj" / "project.assets.json"
DEBUGGER_LIBS = REPO / "ext" / "debugger-libs"
ADAPTER = "qclr-debug"
DEFAULT_WORK = Path(tempfile.gettempdir()) / "qclr-vscode-pack"
MARKER_FILE = ".qclr-vscode-pack"
LICENCE_FILES = ("LICENSE", "LICENSE.md", "LICENSE.txt")
# Copyright lines for MIT packages with no licence file, used instead of the nuspec's (checked by hand on 2026-12-05;
# a version change fails the pack until it is checked again). Mono.Cecil: its nuspec has none; these are LICENSE.txt's
# at github.com/jbevain/cecil tag 0.11.6. Roslyn: its nuspecs say "(c) Microsoft Corporation"; this is the line in the
# MIT licence its packages' own ThirdPartyNotices.rtf gives.
COPYRIGHTS = {"Mono.Cecil/0.11.6": "Copyright (c) 2008 - 2015 Jb Evain\nCopyright (c) 2008 - 2011 Novell, Inc.",
              "Microsoft.CodeAnalysis.Common/5.9.0": "Copyright (c) .NET Foundation and Contributors",
              "Microsoft.CodeAnalysis.CSharp/5.9.0": "Copyright (c) .NET Foundation and Contributors"}
CHECKED = {"Mono.Cecil", "Microsoft.CodeAnalysis.Common", "Microsoft.CodeAnalysis.CSharp"}  # ids COPYRIGHTS covers
NOTICE_FILES = ("ThirdPartyNotices.rtf", "ThirdPartyNotices.txt", "THIRD-PARTY-NOTICES.txt")
MIT = """Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
"""
CONTENT_TYPES = {".json": "application/json", ".vsixmanifest": "text/xml", ".md": "text/markdown",
                 ".txt": "text/plain", ".rtf": "application/rtf", ".dll": "application/octet-stream",
                 ".js": "application/javascript", ".png": "image/png", ".jsonc": "application/json"}
# the extension's own files besides package.json's icon (the template "QCLR: Edit Targets File" copies, the targets
# file's JSON schema)
EXTENSION_FILES = ("package.json", "extension.js", "gcTrace.js", "README.md", "CHANGELOG.md", "templates/targets.jsonc",
                   "schemas/qclr-targets.schema.json")
# --release refuses uncommitted changes in these (the published .vsix must be what a commit holds)
RELEASE_TREES = (REPO / "src" / "QClr.Debug", EXTENSION, DEBUGGER_LIBS)
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


def fail(msg):
    sys.exit(f"qclr_vscode_pack: {msg}")


def prepare_work(work):
    if work == REPO or REPO in work.parents:
        fail("--work must be outside the repository")
    if work.exists():
        if not work.is_dir() or (any(work.iterdir()) and not (work / MARKER_FILE).is_file()):
            fail(f"{work} exists and was not made by this tool: remove it or choose another --work")

        def writable(func, path, _):
            os.chmod(path, stat.S_IWRITE)
            func(path)
        shutil.rmtree(work, **({"onexc": writable} if sys.version_info >= (3, 12) else {"onerror": writable}))
    work.mkdir(parents=True)
    (work / MARKER_FILE).write_text("made by tools/qclr_vscode_pack.py; emptied on each run\n", encoding="utf-8")


def check_release_trees():
    """--release: the trees the .vsix is built from have no uncommitted changes (tracked or untracked)."""
    dirty = []
    # the superproject too: a submodule checked out at another commit than the one recorded shows only here
    r = subprocess.run(["git", "-C", str(REPO), "status", "--porcelain", "--",
                        *(str(t.relative_to(REPO)) for t in RELEASE_TREES)], capture_output=True, text=True)
    if r.returncode:
        fail(f"git status failed in {REPO}: {r.stderr.strip()}")
    if r.stdout.strip():
        dirty.append(f"(repository):\n{r.stdout.rstrip()}")
    for tree in RELEASE_TREES:
        r = subprocess.run(["git", "-C", str(tree), "status", "--porcelain", "--", "."], capture_output=True, text=True)
        if r.returncode:
            fail(f"git status failed in {tree}: {r.stderr.strip()}")
        if r.stdout.strip():
            dirty.append(f"{tree.relative_to(REPO)}:\n{r.stdout.rstrip()}")
    if dirty:
        fail("--release: uncommitted changes (commit them first):\n" + "\n".join(dirty))


def check_icon(pkg):
    """package.json's icon: a PNG of at least 128x128 (the Marketplace's rule), inside the extension folder."""
    if not pkg.get("icon"):
        return
    icon = (EXTENSION / pkg["icon"]).resolve()
    if EXTENSION.resolve() not in icon.parents or not icon.is_file():
        fail(f"icon {pkg['icon']!r} isn't a file in {EXTENSION}")
    head = icon.read_bytes()[:24]
    if head[:8] != PNG_SIGNATURE or head[12:16] != b"IHDR":
        fail(f"icon {icon} isn't a PNG")
    width, height = int.from_bytes(head[16:20], "big"), int.from_bytes(head[20:24], "big")
    if width < 128 or height < 128:
        fail(f"icon {icon} is {width}x{height}; the Marketplace needs at least 128x128")


def publish(work, release):
    out = work / "publish"
    env = {**os.environ, "DOTNET_CLI_UI_LANGUAGE": "en", "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"}
    # ContinuousIntegrationBuild: no absolute local paths in the DLLs (.pdb paths, source paths in debug info)
    r = subprocess.run(["dotnet", "publish", str(ADAPTER_PROJ), "-c", "Release", "-o", str(out), "-nologo", "-tl:off",
                        "-nodeReuse:false", "-p:RestoreLockedMode=true", "-p:SatelliteResourceLanguages=en",
                        *(["-p:ContinuousIntegrationBuild=true"] if release else [])],
                       cwd=REPO, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
    (work / "publish.log").write_text(r.stdout + r.stderr, encoding="utf-8")
    if r.returncode or not (out / f"{ADAPTER}.dll").is_file():
        fail(f"dotnet publish failed (exit {r.returncode}); see {work / 'publish.log'}:\n{(r.stdout + r.stderr)[-2000:]}")
    return out


def libraries(published):
    """(deps.json's libraries, the file names deps.json accounts for)."""
    deps = json.loads((published / f"{ADAPTER}.deps.json").read_text(encoding="utf-8"))
    target = deps["targets"][deps["runtimeTarget"]["name"]]
    names = {f"{ADAPTER}.deps.json", f"{ADAPTER}.runtimeconfig.json"}
    for lib in target.values():
        names |= {Path(p).name for p in lib.get("runtime", {})}
    return deps["libraries"], names


def stage_bin(published, bin_dir, names):
    """Copies the adapter into bin/ without symbols, docs and the app host (VS Code runs dotnet qclr-debug.dll); fails on
    a file deps.json doesn't account for."""
    unknown = []
    for f in sorted(published.rglob("*")):
        if f.is_dir() or f.suffix.lower() in (".pdb", ".xml") or f.name == f"{ADAPTER}.exe":
            continue
        rel = f.relative_to(published)
        if len(rel.parts) > 1 or f.name not in names:
            unknown.append(str(rel))
            continue
        dest = bin_dir / rel
        dest.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(f, dest)
    if unknown:
        fail(f"the publish holds files deps.json doesn't name (nothing in the notices covers them): {unknown}")


def nuspec(folder):
    path = next(folder.glob("*.nuspec"), None)
    if path is None:
        fail(f"{folder} has no .nuspec")
    meta = ET.parse(path).getroot().find("{*}metadata")
    text = {e.tag.split("}")[1]: (e.text or "").strip() for e in meta}
    licence = meta.find("{*}license")
    text["licenseType"] = licence.get("type") if licence is not None else ""
    return text


def package_folder(assets, key):
    """The package's folder in the first NuGet folder that has it (as the restore found it)."""
    rel = assets["libraries"][key]["path"]
    for root in assets["packageFolders"]:
        if (Path(root) / rel).is_dir():
            return Path(root) / rel
    fail(f"{key} isn't in any NuGet folder of {ASSETS}")


def notices(libs, ext_dir):
    assets = json.loads(ASSETS.read_text(encoding="utf-8"))
    parts = ["QCLR Toolkit (the qclr-debug adapter) bundles the third-party software below. Each is listed with its",
             "licence, as its own package or repository states it.", ""]
    for key, lib in sorted(libs.items(), key=lambda kv: kv[0].lower()):
        name, version = key.split("/")
        if lib["type"] == "project":
            continue  # qclr-debug itself, and debugger-libs' projects (below)
        if lib["type"] != "package":
            fail(f"deps.json library {key} has type {lib['type']!r}")
        folder = package_folder(assets, key)
        spec = nuspec(folder)
        files = {f.name.lower(): f for f in folder.iterdir() if f.is_file()}
        own = next((files[n.lower()] for n in LICENCE_FILES if n.lower() in files), None)
        if own is not None:
            text = read_text(own)
        elif spec.get("licenseType") == "expression" and spec.get("license") == "MIT":
            if name in CHECKED and key not in COPYRIGHTS:
                fail(f"{key}: a version COPYRIGHTS hasn't been checked for; check its copyright lines and update it")
            copyright_ = COPYRIGHTS.get(key) or spec.get("copyright")
            if not copyright_:
                fail(f"{key}: an MIT licence expression but no copyright line in its nuspec or COPYRIGHTS")
            text = f"MIT License\n\n{copyright_}\n\n{MIT}"
        else:
            fail(f"{key}: licence {spec.get('license')!r} ({spec.get('licenseType')!r}) and no licence file: review it")
        extra = []
        for n in NOTICE_FILES:
            if n.lower() in files:
                dest = ext_dir / "notices" / f"{name}.{n}"
                dest.parent.mkdir(exist_ok=True)
                shutil.copy2(files[n.lower()], dest)
                extra.append(f"Its own third-party notices: notices/{dest.name}")
        parts += ["=" * 100, f"{name} {version} (NuGet package)", f"Project: {spec.get('projectUrl', 'n/a')}", *extra,
                  "", text]
    projects = sorted(k.split("/")[0] for k, v in libs.items() if v["type"] == "project" and not k.startswith(ADAPTER + "/"))
    for p in projects:  # every other project must be debugger-libs', whose licence is given below
        path = (ASSETS.parent.parent / assets["libraries"][f"{p}/{libs_version(libs, p)}"]["path"]).resolve()
        if DEBUGGER_LIBS.resolve() not in path.parents:
            fail(f"project {p} ({path}) isn't in {DEBUGGER_LIBS}: add its licence to the notices")
    if projects:
        git = ["git", "-C", str(DEBUGGER_LIBS)]
        commit = subprocess.run([*git, "rev-parse", "HEAD"], capture_output=True, text=True).stdout.strip() or "unknown"
        if subprocess.run([*git, "status", "--porcelain"], capture_output=True, text=True).stdout.strip():
            commit += "-dirty"
            print(f"warning: {DEBUGGER_LIBS} has uncommitted changes; the notices name {commit}", file=sys.stderr)
        parts += ["=" * 100, f"debugger-libs: {', '.join(projects)}",
                  f"Source: https://github.com/allisterb/debugger-libs (QCLR's fork of https://github.com/mono/debugger-libs),"
                  f" commit {commit}", "",
                  read_text(DEBUGGER_LIBS / "LICENSE")]
    (ext_dir / "THIRD-PARTY-NOTICES.txt").write_text("\n".join(parts), encoding="utf-8")


def libs_version(libs, name):
    return next(k.split("/")[1] for k in libs if k.split("/")[0] == name)


def read_text(path):
    try:
        return path.read_text(encoding="utf-8-sig").strip() + "\n"
    except (UnicodeDecodeError, OSError) as e:
        fail(f"can't read {path} as UTF-8 text: {e}")


def manifest(pkg):
    """extension.vsixmanifest, field for field as vsce 4.1.1 writes it for this package.json (task 0024 step 1)."""
    ns = "http://schemas.microsoft.com/developer/vsx-schema/2011"
    ET.register_namespace("", ns)
    root = ET.Element(f"{{{ns}}}PackageManifest", Version="2.0.0")
    meta = ET.SubElement(root, f"{{{ns}}}Metadata")
    # no TargetPlatform: VS Code runs the adapter with the user's own dotnet (package.json's "runtime")
    ET.SubElement(meta, f"{{{ns}}}Identity", Language="en-US", Id=pkg["name"], Version=pkg["version"],
                  Publisher=pkg["publisher"])
    ET.SubElement(meta, f"{{{ns}}}DisplayName").text = pkg["displayName"]
    ET.SubElement(meta, f"{{{ns}}}Description", {"xml:space": "preserve"}).text = pkg["description"]
    ET.SubElement(meta, f"{{{ns}}}Tags").text = ",".join(pkg.get("keywords", []))
    ET.SubElement(meta, f"{{{ns}}}Categories").text = ",".join(pkg.get("categories", []))
    ET.SubElement(meta, f"{{{ns}}}GalleryFlags").text = "Public Preview" if pkg.get("preview") else "Public"
    repo, homepage, bugs = pkg["repository"]["url"], pkg.get("homepage", ""), pkg.get("bugs", {}).get("url", "")
    banner = pkg.get("galleryBanner", {})
    props = ET.SubElement(meta, f"{{{ns}}}Properties")
    for k, v in (("Microsoft.VisualStudio.Code.Engine", pkg["engines"]["vscode"]),
                 ("Microsoft.VisualStudio.Code.ExtensionDependencies", ""),
                 ("Microsoft.VisualStudio.Code.ExtensionPack", ""),
                 ("Microsoft.VisualStudio.Code.ExtensionKind", ",".join(pkg.get("extensionKind", ["workspace"]))),
                 ("Microsoft.VisualStudio.Code.LocalizedLanguages", ""),
                 ("Microsoft.VisualStudio.Code.EnabledApiProposals", ""),
                 ("Microsoft.VisualStudio.Code.ExecutesCode", "true"),
                 ("Microsoft.VisualStudio.Services.Links.Source", repo),
                 ("Microsoft.VisualStudio.Services.Links.Getstarted", repo),
                 ("Microsoft.VisualStudio.Services.Links.GitHub", repo),
                 ("Microsoft.VisualStudio.Services.Links.Support", bugs),
                 ("Microsoft.VisualStudio.Services.Links.Learn", homepage),
                 ("Microsoft.VisualStudio.Services.Branding.Color", banner.get("color", "")),
                 ("Microsoft.VisualStudio.Services.Branding.Theme", banner.get("theme", "")),
                 ("Microsoft.VisualStudio.Services.GitHubFlavoredMarkdown", "true"),
                 ("Microsoft.VisualStudio.Services.Content.Pricing", "Free")):
        if v or k.startswith("Microsoft.VisualStudio.Code."):
            ET.SubElement(props, f"{{{ns}}}Property", Id=k, Value=v)
    ET.SubElement(meta, f"{{{ns}}}License").text = "extension/LICENSE.txt"
    if pkg.get("icon"):
        ET.SubElement(meta, f"{{{ns}}}Icon").text = f"extension/{pkg['icon']}"
    install = ET.SubElement(root, f"{{{ns}}}Installation")
    ET.SubElement(install, f"{{{ns}}}InstallationTarget", Id="Microsoft.VisualStudio.Code")
    ET.SubElement(root, f"{{{ns}}}Dependencies")
    assets = ET.SubElement(root, f"{{{ns}}}Assets")
    for t, p in (("Microsoft.VisualStudio.Code.Manifest", "extension/package.json"),
                 ("Microsoft.VisualStudio.Services.Content.Details", "extension/README.md"),
                 ("Microsoft.VisualStudio.Services.Content.Changelog", "extension/CHANGELOG.md"),
                 ("Microsoft.VisualStudio.Services.Content.License", "extension/LICENSE.txt"),
                 *((("Microsoft.VisualStudio.Services.Icons.Default", f"extension/{pkg['icon']}"),) if pkg.get("icon") else ())):
        ET.SubElement(assets, f"{{{ns}}}Asset", Type=t, Path=p, Addressable="true")
    ET.indent(root)
    return '<?xml version="1.0" encoding="utf-8"?>\n' + ET.tostring(root, encoding="unicode") + "\n"


def content_types(files):
    root = ET.Element("Types", xmlns="http://schemas.openxmlformats.org/package/2006/content-types")
    for ext in sorted({Path(f).suffix.lower() for f in files}):
        if ext not in CONTENT_TYPES:
            fail(f"no content type for {ext!r} files")
        ET.SubElement(root, "Default", Extension=ext, ContentType=CONTENT_TYPES[ext])
    ET.indent(root)
    return '<?xml version="1.0" encoding="utf-8"?>\n' + ET.tostring(root, encoding="unicode") + "\n"


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--out", type=Path)
    ap.add_argument("--work", type=Path, default=DEFAULT_WORK)
    ap.add_argument("--release", action="store_true",
                    help="the .vsix to publish: refuses uncommitted changes in src/QClr.Debug, src/QClr.VSCode and "
                         "ext/debugger-libs, and builds the adapter with ContinuousIntegrationBuild (no local paths)")
    a = ap.parse_args()
    pkg = json.loads((EXTENSION / "package.json").read_text(encoding="utf-8"))
    if not re.fullmatch(r"\d+\.\d+\.\d+", pkg.get("version", "")):
        fail(f"package.json's version {pkg.get('version')!r} isn't x.y.z")
    if shutil.which("dotnet") is None:
        fail("dotnet is not on PATH")
    check_icon(pkg)
    if a.release:
        check_release_trees()
    work = a.work.resolve()
    out = (a.out or work / f"{pkg['name']}-{pkg['version']}.vsix").resolve()
    if out.is_dir() or out.suffix.lower() != ".vsix":
        fail(f"--out {out} must name a .vsix file")
    prepare_work(work)

    published = publish(work, a.release)
    libs, names = libraries(published)
    stage = work / "stage"
    ext_dir = stage / "extension"
    stage_bin(published, ext_dir / "bin", names)
    for f in (*EXTENSION_FILES, *([pkg["icon"]] if pkg.get("icon") else [])):
        if not (EXTENSION / f).is_file():
            fail(f"{EXTENSION / f} is missing")
        (ext_dir / f).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(EXTENSION / f, ext_dir / f)
    shutil.copy2(REPO / "LICENSE", ext_dir / "LICENSE.txt")
    notices(libs, ext_dir)
    (stage / "extension.vsixmanifest").write_text(manifest(pkg), encoding="utf-8")
    files = sorted(p.relative_to(stage).as_posix() for p in stage.rglob("*") if p.is_file())
    (stage / "[Content_Types].xml").write_text(content_types(files), encoding="utf-8")

    out.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
        for rel in ["[Content_Types].xml", *files]:
            z.write(stage / rel, rel)
    with zipfile.ZipFile(out) as z:
        if z.testzip() is not None or not {"extension/bin/qclr-debug.dll", "extension/extension.js"} <= set(z.namelist()):
            fail(f"{out} didn't read back whole")
        count = len(z.namelist())
    print(f"{out} ({out.stat().st_size // 1024} KiB, {count} files)")


if __name__ == "__main__":
    main()
