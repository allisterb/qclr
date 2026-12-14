"""Packs QCLR's libraries for nuget.org: QClr.Qnx, QClr.PiHw.Framebuffer, QClr.PiHw.RobotHat and QClr.TFLite (Mono,
net10.0) and QClr.Usb (Tier 0, netrt1.0), at QClr.Sdk's version, from committed sources, then checks each .nupkg.

Usage: python -I tools/qclr_lib_pack.py --version 0.2.2-preview --out DIR [--allow-dirty]

  --version      the packages' version (QClr.Sdk's); it must have a prerelease label
  --out          folder for the .nupkg files, outside the repository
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
     QClr.Usb.targets in build/ and buildTransitive/),
     and that its dependencies are the expected QCLR packages at --version (QClr.PiHw.RobotHat: QClr.Qnx) and nothing
     else.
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
)
# compiled or packed by wildcard (the shared sources, *.cs): an ignored file there would ship too; the analyzer checks
# them, and QClr.Usb compiles against QClr.Rt and QClr.Sdk from source
TREES = ("src/QClr.Qnx", "src/QClr.Qnx.Mono", "src/QClr.PiHw.Framebuffer", "src/QClr.PiHw.Framebuffer.Mono",
         "src/QClr.RobotHat", "src/QClr.RobotHat.Mono", "src/QClr.TFLite", "src/QClr.Usb", "src/QClr.Usb.Package",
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
    ns = root.tag[:root.tag.index("}") + 1] if root.tag.startswith("{") else ""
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
    ap.add_argument("--allow-dirty", action="store_true")
    a = ap.parse_args()
    if "-" not in a.version:
        fail(f"--version {a.version} has no prerelease label")
    out = a.out.resolve()
    if out == REPO or REPO in out.parents:
        fail("--out must be outside the repository")
    out.mkdir(parents=True, exist_ok=True)
    for package_id, *_ in LIBRARIES:
        if (out / f"{package_id}.{a.version}.nupkg").exists():
            fail(f"{out / f'{package_id}.{a.version}.nupkg'} exists: remove it first")
    if not a.allow_dirty:
        sdkpack.check_clean(trees=TREES, submodules=(), wildcard_submodules=())
    for package_id, built, build_args, packed, files, depends_on in LIBRARIES:
        pack(built, build_args, packed, a.version, out)
        nupkg = out / f"{package_id}.{a.version}.nupkg"
        if not nupkg.is_file():
            fail(f"dotnet pack gave no {nupkg}")
        check_contents(nupkg, package_id, files, depends_on, a.version)
        sdkpack.check_package(nupkg, a.version, release=not a.allow_dirty, package_id=package_id, local_paths=[out])


if __name__ == "__main__":
    main()
