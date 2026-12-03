"""Build nanoFramework's mscorlib from the pinned ext/CoreLibrary sources with Roslyn and the .NET 10 MetadataProcessor.

Usage:
  python -I tools/nf_corelib_build.py [--out DIR] [--mdp DLL] [--no-reflection]

Reads ext/CoreLibrary/nanoFramework.CoreLibrary/CoreLibrary.nfproj (or the NoReflection project) and compiles the
same sources as a core assembly (NoStdLib, signed with its key.snk, Release, C# 13), then converts it with the
MetadataProcessor as the core library. As in nf_tests.py, an SDK-style project is generated as an XML tree with every
value validated or escaped: nothing from the third-party project is evaluated as MSBuild. Unknown properties, items
or imports stop the build; the NuGet imports (Nerdbank.GitVersioning, SourceLink) and the package-check target are
skipped, so nothing is restored. Nerdbank's version is replaced by AssemblyVersion 2.0.0.0, the version CoreLibrary's
2.0.0-preview packages carry (version.json, precision "build").

--out (default %TEMP%\\qclr-corelib, must be outside the repository) receives mscorlib.dll, .pdb, .pe and .pdbx: the
layout the other tools take as --corelib. Prints the PE's native contract hash and string table version, and exits 1
if the hash differs from the fork's src/CLR/CorLib/corlib_native.cpp (or nanoCLR would refuse to load it).
"""
import argparse, os, re, shutil, struct, subprocess, sys, tempfile
import xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
CORELIB = REPO / "ext" / "CoreLibrary"
CORLIB_NATIVE = REPO / "ext" / "nf-interpreter" / "src" / "CLR" / "CorLib" / "corlib_native.cpp"
DEFAULT_MDP = (REPO / "ext" / "metadata-processor" / "MetadataProcessor.Console.Net" / "bin" / "Release" / "net10.0"
               / "nanoFramework.Tools.MetadataProcessor.dll")
DEFAULT_OUT = Path(tempfile.gettempdir()) / "qclr-corelib"
NS = "{http://schemas.microsoft.com/developer/msbuild/2003}"
ASSEMBLY_VERSION = "2.0.0.0"
LANG = re.compile(r"\d+(\.\d+)?")
ALLOWED_PROPS = {
    "AllowUnsafeBlocks", "AllowedOutputExtensionsInPackageBuildOutputFolder", "AssemblyName",
    "AssemblyOriginatorKeyFile", "Configuration", "ContinuousIntegrationBuild", "DebugSymbols", "DebugType",
    "DefineConstants", "DelaySign", "Deterministic", "DocumentationFile", "EmbedUntrackedSources", "FileAlignment",
    "IncludeSymbols", "IsCoreAssembly", "IsMscorlib", "LangVersion", "NF_GenerateSkeletonProjectName",
    "NF_GenerateStubsDirectory", "NF_IsCoreLibrary", "NFMDP_PE_NoBitmapCompression", "NFMDP_STUB_SkeletonWithoutInterop",
    "NFMDP_STUB_Verbose", "NanoFrameworkProjectSystemPath", "OutputName", "OutputType", "Platform", "ProjectGuid",
    "ProjectTypeGuids", "PublishRepositoryUrl", "RestoreLockedMode", "RestorePackagesWithLockFile", "RootNamespace",
    "SignAssembly", "SymbolPackageFormat", "TargetFrameworkVersion"}
ALLOWED_ITEMS = {"Compile", "None", "Content"}
NF_IMPORTS = {f"$(NanoFrameworkProjectSystemPath){n}" for n in
              ("NFProjectSystem.Default.props", "NFProjectSystem.props", "NFProjectSystem.CSharp.targets")}
PACKAGE_IMPORT = re.compile(r"\.\.\\packages\\(Nerdbank\.GitVersioning|Microsoft\.Build\.Tasks\.Git|"
                            r"Microsoft\.SourceLink\.(Common|GitHub))\.[0-9.*]+\\build\\[A-Za-z.]+\.(props|targets)")
SKIPPED_TARGETS = {"EnsureNuGetPackageBuildImports"}
DEFINE = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
WORK_MARKER = "<!-- written by QCLR tools/nf_corelib_build.py -->"
CHILD_ENV = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1",
                 DOTNET_NOLOGO="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")


def fail(msg):
    print(f"error: {msg}", file=sys.stderr)
    sys.exit(2)


def msbuild_escape(text):
    """Escape MSBuild's special characters so a value is taken literally (XML escaping is ElementTree's job)."""
    text = text.replace("%", "%25")
    for ch, code in (("$", "%24"), ("@", "%40"), (";", "%3B"), ("'", "%27"), ("*", "%2A"), ("?", "%3F")):
        text = text.replace(ch, code)
    return text


def read_project(nfproj):
    """Sources, key file, defines and language version of the core library project, validated."""
    try:
        root = ET.parse(nfproj).getroot()
    except ET.ParseError as e:
        fail(f"{nfproj}: {e}")
    base, where, props = nfproj.parent, nfproj.name, {}
    for child in root:
        tag = child.tag.replace(NS, "")
        if tag == "Target" and child.get("Name") in SKIPPED_TARGETS:
            continue
        if tag not in ("PropertyGroup", "ItemGroup", "Import", "ProjectExtensions"):
            fail(f"{where}: unsupported element <{tag}>")
    top = lambda name: root.findall(NS + name)  # never inside the skipped target
    for group in top("PropertyGroup"):
        for p in group:
            tag = p.tag.replace(NS, "")
            if tag not in ALLOWED_PROPS:
                fail(f"{where}: unsupported property <{tag}>")
            if tag in props and tag not in ("Configuration", "Platform"):  # those two are conditional defaults
                fail(f"{where}: property <{tag}> set more than once")
            props[tag] = (p.text or "").strip()
    for imp in top("Import"):
        proj = imp.get("Project") or ""
        if proj not in NF_IMPORTS and not PACKAGE_IMPORT.fullmatch(proj):
            fail(f"{where}: unsupported import {proj!r}")
    sources = []
    for item in (i for g in top("ItemGroup") for i in g):
        tag, inc = item.tag.replace(NS, ""), item.get("Include") or ""
        if tag not in ALLOWED_ITEMS:
            fail(f"{where}: unsupported item <{tag} Include={inc!r}>")
        if tag == "Compile":
            if not inc or "$(" in inc or "*" in inc:
                fail(f"{where}: unsupported Compile item {inc!r}")
            path = (base / inc.replace("\\", "/")).resolve()
            if base.resolve() not in path.parents:
                fail(f"{where}: Compile item outside the project folder: {inc!r}")
            sources.append(path)
    if props.get("AssemblyName") != "mscorlib":
        fail(f"{where}: AssemblyName is {props.get('AssemblyName')!r}, not mscorlib")
    defines = [d for d in (props.get("DefineConstants") or "").split(";") if d and d != "$(DefineConstants)"]
    bad = [d for d in defines if not DEFINE.fullmatch(d)]
    if bad:
        fail(f"{where}: DefineConstants {bad[0]!r}")
    lang = props.get("LangVersion") or ""
    if not LANG.fullmatch(lang):
        fail(f"{where}: LangVersion {lang!r}")
    if props.get("SignAssembly") != "true" and props.get("SignAssembly") != "True":
        fail(f"{where}: mscorlib is expected to be signed")
    key = (base / (props.get("AssemblyOriginatorKeyFile") or "").replace("\\", "/")).resolve()
    if CORELIB.resolve() not in key.parents:
        fail(f"{where}: the key file is outside ext/CoreLibrary")
    missing = [s for s in sources + [key] if not s.is_file()]
    if missing:
        fail(f"{where}: missing {missing[0]}")
    return dict(sources=sources, key=key, defines=defines, lang=lang,
                unsafe=(props.get("AllowUnsafeBlocks") or "").lower() == "true")


def csproj(p, version_file):
    proj = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    group = ET.SubElement(proj, "PropertyGroup")
    props = dict(OutputType="Library", TargetFramework="net10.0", AssemblyName="mscorlib", LangVersion=p["lang"],
                 NoStdLib="true", NoCompilerStandardLib="true", NoConfig="true",
                 DisableImplicitFrameworkReferences="true", GenerateAssemblyInfo="false",
                 GenerateTargetFrameworkAttribute="false", RuntimeMetadataVersion="v4.0.30319",
                 ImplicitUsings="disable", Nullable="disable", DefineConstants=";".join(p["defines"]),
                 Optimize="true", AllowUnsafeBlocks="true" if p["unsafe"] else "false", DebugType="portable",
                 GenerateDocumentationFile="false", EnableDefaultCompileItems="false", Deterministic="true",
                 SignAssembly="true", AssemblyOriginatorKeyFile=msbuild_escape(str(p["key"])), OutDir="bin/",
                 NoWarn="CS1591;CS0618;CS0436")
    for k, v in props.items():
        ET.SubElement(group, k).text = v
    items = ET.SubElement(proj, "ItemGroup")
    for s in p["sources"] + [version_file]:
        ET.SubElement(items, "Compile", Include=msbuild_escape(str(s)), Link=msbuild_escape(s.name))
    ET.indent(proj)
    return ET.tostring(proj, encoding="unicode") + "\n"


def expected_hash(reflection):
    """The contract hash corlib_native.cpp compiles in for this flavour (the #if / #elif pair before method_lookup)."""
    text = CORLIB_NATIVE.read_text(encoding="utf-8-sig", errors="replace")
    m = re.search(r"#if CONFIG_NF_FEATURE_SUPPORT_REFLECTION\s+(0x[0-9A-Fa-f]{8}),\s+"
                  r"#elif !CONFIG_NF_FEATURE_SUPPORT_REFLECTION\s+(0x[0-9A-Fa-f]{8}),", text)
    if not m:
        fail(f"no contract hash pair found in {CORLIB_NATIVE}")
    return int(m.group(1 if reflection else 2), 16)


def run_tool(args, cwd):
    return subprocess.run(args, cwd=cwd, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          env=CHILD_ENV)


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--out", type=Path, default=DEFAULT_OUT)
    ap.add_argument("--mdp", type=Path, default=DEFAULT_MDP)
    ap.add_argument("--no-reflection", action="store_true", help="build nanoFramework.CoreLibrary.NoReflection")
    a = ap.parse_args()
    out = a.out.resolve()
    if out == REPO or REPO in out.parents:
        fail(f"--out must be outside the repository ({out})")
    if out.exists() and not out.is_dir():
        fail(f"--out {out} is not a folder")
    if not a.mdp.is_file():
        fail(f"MetadataProcessor not found: {a.mdp}")
    folder = "nanoFramework.CoreLibrary.NoReflection" if a.no_reflection else "nanoFramework.CoreLibrary"
    nfproj = next((CORELIB / folder).glob("*.nfproj"), None)
    if nfproj is None:
        fail(f"no .nfproj in {CORELIB / folder}")
    p = read_project(nfproj)
    head = run_tool(["git", "-C", str(CORELIB), "rev-parse", "HEAD"], REPO).stdout.strip()
    print(f"CoreLibrary sources at {head or '?'}: {len(p['sources'])} files, defines {p['defines'] or '-'}")

    build = out / "build"
    config = out / "nuget.config"
    # never replace files in a folder this tool didn't make, such as a vetted package's lib folder
    owned = config.is_file() and WORK_MARKER in config.read_text(encoding="utf-8", errors="replace")
    if out.exists() and any(out.iterdir()) and not owned:
        fail(f"--out {out} is not empty and was not written by this tool")
    shutil.rmtree(build, ignore_errors=True)
    build.mkdir(parents=True)
    config.write_text(f'<?xml version="1.0" encoding="utf-8"?>\n{WORK_MARKER}\n<configuration>\n  <packageSources>\n'
                      '    <clear />\n  </packageSources>\n</configuration>\n', encoding="utf-8")
    version_file = build / "QClrCoreLibraryVersion.cs"
    version_file.write_text(f'[assembly: System.Reflection.AssemblyVersion("{ASSEMBLY_VERSION}")]\n', encoding="utf-8")
    (build / "mscorlib.csproj").write_text(csproj(p, version_file), encoding="utf-8")
    r = run_tool(["dotnet", "build", str(build / "mscorlib.csproj"), "-nologo", "-v", "q", "-c", "Release",
                  "-noAutoResponse", "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                  "-p:ImportDirectoryPackagesProps=false"], out)
    dll = build / "bin" / "mscorlib.dll"
    if r.returncode or not dll.is_file():
        errors = sorted({l.strip() for l in r.stdout.splitlines() if ": error " in l})
        print(f"FAIL compile: {len(errors)} error(s)\n  " + "\n  ".join(e[-220:] for e in errors[:10]))
        return 1
    for ext in (".dll", ".pdb"):
        shutil.copy(build / "bin" / f"mscorlib{ext}", out / f"mscorlib{ext}")
    pe = out / "mscorlib.pe"
    for old in (pe, pe.with_suffix(".pdbx")):
        old.unlink(missing_ok=True)
    r = run_tool(["dotnet", str(a.mdp), "-parse", str(out / "mscorlib.dll"), "-compile", str(pe), "true"], out)
    if r.returncode or not pe.is_file():
        print(f"FAIL metadata-processor (exit {r.returncode}): {(r.stdout + r.stderr).strip()[-600:]}")
        return 1
    header = pe.read_bytes()[:0x24]
    contract, string_table = struct.unpack_from("<I", header, 0x14)[0], struct.unpack_from("<H", header, 0x22)[0]
    want = expected_hash(not a.no_reflection)
    print(f"mscorlib.pe {pe.stat().st_size} bytes: marker {header[:6].decode('ascii', 'replace')}, "
          f"contract hash 0x{contract:08X} (fork expects 0x{want:08X}), string table v{string_table}")
    print(f"--corelib {out}")
    return 0 if contract == want else 1


if __name__ == "__main__":
    sys.exit(main())
