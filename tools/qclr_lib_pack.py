"""Packs QCLR's libraries for nuget.org: QClr.Qnx, QClr.PiHw.Framebuffer, QClr.PiHw.RobotHat and QClr.TFLite (Mono,
net10.0), QClr.Usb (Tier 0, netrt1.0) and QClr.Templates (dotnet new templates), at QClr.Sdk's version, from committed
sources, then checks each .nupkg.

Usage: python -I tools/qclr_lib_pack.py --version 0.2.2-preview --out DIR [--only ID ...] [--allow-dirty]

  --version      the packages' version (QClr.Sdk's); it must have a prerelease label
  --out          folder for the .nupkg files, outside the repository
  --only         pack only these package IDs (a package added to a release already published)
  --allow-dirty  a trial pack: skips the uncommitted-changes check (never for the packages that are uploaded)

Steps:
  1. refuses uncommitted changes in the repository and ignored files in the libraries' source trees, and a HEAD on no
     remote branch (tools/qclr_sdk_pack.py's check);
  2. a full rebuild (dotnet build --no-incremental) of each library (Release, ContinuousIntegrationBuild, locked
     restore; QClr.Usb: src/QClr.Usb -f netrt1.0), then dotnet pack --no-build of its package project (the Mono
     projects src/QClr.<name>.Mono themselves; QClr.Usb: src/QClr.Usb.Package), whose metadata comes from
     src/QClr.Library.Packages.props;
  3. checks each .nupkg as tools/qclr_sdk_pack.py does (nuspec metadata, repository commit = HEAD, no local paths in
     any file, tools/scan_codepoints.py), that its files besides NuGet's own are exactly the expected ones
     (lib/net10.0/<assembly>.dll; QClr.Usb: tier0/QClr.Usb.dll, tier0/native/qclr_usbdi.c, and
     QClr.Usb.targets in build/ and buildTransitive/; QClr.Templates: content/<template>/ with its template.json,
     Program.cs and QClrApp.csproj),
     and that its dependencies are the expected QCLR packages at --version (QClr.PiHw.RobotHat: QClr.Qnx) and nothing
     else; QClr.Templates: its package type is Template and every template project's Sdk is QClr.Sdk/--version.
"""
import argparse, re, sys, zipfile
import xml.etree.ElementTree as ET
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import qclr_sdk_pack as sdkpack  # noqa: E402  (its clean, package and codepoint checks)
from qclr_sdk_pack import REPO, fail, run  # noqa: E402

# (package id, the project built and its extra build arguments, the project packed, its files besides NuGet's own,
# the QCLR packages it depends on)
LIBRARIES = (
    ("QClr.Qnx", "src/QClr.Qnx.Mono/QClr.Qnx.Mono.csproj", (), "src/QClr.Qnx.Mono/QClr.Qnx.Mono.csproj",
     ["lib/net10.0/QClr.Qnx.dll"], ()),
    ("QClr.PiHw.Framebuffer", "src/QClr.PiHw.Framebuffer.Mono/QClr.PiHw.Framebuffer.Mono.csproj", (),
     "src/QClr.PiHw.Framebuffer.Mono/QClr.PiHw.Framebuffer.Mono.csproj", ["lib/net10.0/QClr.PiHw.Framebuffer.dll"], ()),
    ("QClr.PiHw.RobotHat", "src/QClr.RobotHat.Mono/QClr.RobotHat.Mono.csproj", (),
     "src/QClr.RobotHat.Mono/QClr.RobotHat.Mono.csproj", ["lib/net10.0/QClr.RobotHat.dll"], ("QClr.Qnx",)),
    # no native libraries: the target provides TFLite (QNX's tflite-runtime package, or tools/tflite_qnx_stage.py)
    ("QClr.TFLite", "src/QClr.TFLite/QClr.TFLite.csproj", (), "src/QClr.TFLite/QClr.TFLite.csproj",
     ["lib/net10.0/QClr.TFLite.dll"], ()),
    ("QClr.Usb", "src/QClr.Usb/QClr.Usb.csproj", ("-f", "netrt1.0"), "src/QClr.Usb.Package/QClr.Usb.Package.csproj",
     ["build/QClr.Usb.targets", "buildTransitive/QClr.Usb.targets", "tier0/QClr.Usb.dll",
      "tier0/native/qclr_usbdi.c"], ()),
    # no build output: content/<template>/, each project's Sdk stamped with the version at pack
    ("QClr.Templates", "src/QClr.Templates/QClr.Templates.csproj", (), "src/QClr.Templates/QClr.Templates.csproj",
     [f"content/{t}/{f}" for t in ("qclr-rt", "qclr-nano", "qclr-net10")
      for f in (".template.config/template.json", "Program.cs", "QClrApp.csproj")], ()),
)
# compiled or packed by wildcard (the shared sources, *.cs): an ignored file there would ship too; the analyzer checks
# them, and QClr.Usb compiles against QClr.Rt and QClr.Sdk from source
TREES = ("src/QClr.Qnx", "src/QClr.Qnx.Mono", "src/QClr.PiHw.Framebuffer", "src/QClr.PiHw.Framebuffer.Mono",
         "src/QClr.RobotHat", "src/QClr.RobotHat.Mono", "src/QClr.TFLite", "src/QClr.Usb", "src/QClr.Usb.Package",
         "src/QClr.Templates",
         "src/QClr.Rt", "src/QClr.Sdk",
         "src/QClr.Analyzers")
# what a package may hold besides its code: NuGet's own parts, the README and the icon
PACKAGE_PARTS = re.compile(r"^(\[Content_Types\]\.xml|_rels/\.rels|package/services/metadata/core-properties/[0-9a-f]+\.psmdcp|"
                           r"README\.md|icon\.png|[^/]+\.nuspec)$")


def pack(built, build_args, packed, version, out):
    # a full rebuild (dotnet pack has no --no-incremental), so nothing an earlier non-CI build left in bin/obj ships
    props = [f"-p:Version={version}", "-p:ContinuousIntegrationBuild=true", "-p:RestoreLockedMode=true"]
    for project, extra in ((built, build_args), *(((packed, ()),) if packed != built else ())):
        run(["dotnet", "build", REPO / project, "-c", "Release", *extra, "--no-incremental", "-nologo", "-tl:off",
             "-nodeReuse:false", *props], log=out / f"build-{Path(project).stem}.log")
    run(["dotnet", "pack", REPO / packed, "-c", "Release", "-o", out, "--no-build", "-nologo", "-tl:off", "-nodeReuse:false",
         *props], log=out / f"pack-{Path(packed).stem}.log")


def check_contents(nupkg, package_id, files, depends_on, version):
    """Exactly files besides NuGet's own parts, and the dependencies expected (each at version)."""
    problems = []
    with zipfile.ZipFile(nupkg) as z:
        names = z.namelist()
        code = sorted(n for n in names if not PACKAGE_PARTS.match(n))
        if code != sorted(files):
            problems.append(f"files besides NuGet's own: {code}, expected {sorted(files)}")
        root = ET.fromstring(z.read(f"{package_id}.nuspec"))
        if package_id == "QClr.Templates":
            for n in names:
                if n.endswith(".csproj"):
                    sdks = re.findall(r'Sdk="QClr\.Sdk/([^"]*)"', z.read(n).decode("utf-8-sig"))
                    if sdks != [version]:
                        problems.append(f"{n}: QClr.Sdk versions {sdks}, expected [{version!r}]")
            # the README's install line names this release
            readme = z.read("README.md").decode("utf-8-sig") if "README.md" in names else ""
            if (installs := set(re.findall(r"QClr\.Templates::(\S+)", readme))) != {version}:
                problems.append(f"README.md installs QClr.Templates {sorted(installs)}, expected [{version!r}]")
    ns = root.tag[:root.tag.index("}") + 1] if root.tag.startswith("{") else ""
    if package_id == "QClr.Templates":
        types = [t.get("name") for t in root.iter(f"{ns}packageType")]
        if types != ["Template"]:
            problems.append(f"package types {types}, expected ['Template']")
    deps = {(d.get("id"), d.get("version")) for d in root.iter(f"{ns}dependency")}
    expected = {(d, version) for d in depends_on}
    if deps != expected:
        problems.append(f"dependencies {sorted(deps)}, expected {sorted(expected)}")
    if problems:
        fail(f"{nupkg.name}:\n  " + "\n  ".join(problems))


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--version", required=True)
    ap.add_argument("--out", required=True, type=Path)
    ap.add_argument("--only", nargs="+", metavar="ID")
    ap.add_argument("--allow-dirty", action="store_true")
    a = ap.parse_args()
    if "-" not in a.version:
        fail(f"--version {a.version} has no prerelease label")
    known = [package_id for package_id, *_ in LIBRARIES]
    if a.only and (unknown := sorted(set(a.only) - set(known))):
        fail(f"--only: no such package {unknown} (known: {', '.join(known)})")
    libraries = [lib for lib in LIBRARIES if not a.only or lib[0] in a.only]
    out = a.out.resolve()
    if out == REPO or REPO in out.parents:
        fail("--out must be outside the repository")
    out.mkdir(parents=True, exist_ok=True)
    for package_id, *_ in libraries:
        if (out / f"{package_id}.{a.version}.nupkg").exists():
            fail(f"{out / f'{package_id}.{a.version}.nupkg'} exists: remove it first")
    if not a.allow_dirty:
        sdkpack.check_clean(trees=TREES, submodules=(), wildcard_submodules=())
    for package_id, built, build_args, packed, files, depends_on in libraries:
        pack(built, build_args, packed, a.version, out)
        nupkg = out / f"{package_id}.{a.version}.nupkg"
        if not nupkg.is_file():
            fail(f"dotnet pack gave no {nupkg}")
        check_contents(nupkg, package_id, files, depends_on, a.version)
        sdkpack.check_package(nupkg, a.version, release=not a.allow_dirty, package_id=package_id, local_paths=[out])


if __name__ == "__main__":
    main()
