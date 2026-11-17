"""Build and run the no-GC region test (tests/nogc/NoGcRegion.cs) on a QNX target.

Usage: python -I tools/nf_nogc_test.py --host HOST --known-hosts FILE --nanoclr BUILD [--corelib DIR] [--mdp DLL]
                                       [--work DIR] [--identity KEY] [--heap-mib N] [--timeout S]
                                       [--env NANOCLR_NAME=VALUE ...]

Builds QFlat.Device (src/QFlat.Device) and the test against nanoFramework's mscorlib.dll (--corelib: a
nanoFramework.CoreLibrary package's lib/netnano1.0 folder) with Roslyn, converts both with the .NET 10
MetadataProcessor, and checks that QFlat.Device's native contract hash matches the one compiled into the fork
(ext/nf-interpreter/src/QFlat.Device/QFlat_Device.cpp). Then copies a posix nanoCLR build (--nanoclr: a directory
with bin/ and lib/, or a build name under ext/nf-interpreter/build) and the .pe files to /tmp/qflat-nogc on the
target, runs the test there, saves its output under --work, prints the "[NOGC]" check lines, and exits 1 unless
every check passed.
"""
import argparse, re, shlex, subprocess, sys, xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
FORK = REPO / "ext" / "nf-interpreter"
BUILDS = FORK / "build"
DEVICE_PROJ = REPO / "src" / "QFlat.Device" / "QFlat.Device.csproj"
NATIVE_TABLE = FORK / "src" / "QFlat.Device" / "QFlat_Device.cpp"
TEST = REPO / "tests" / "nogc" / "NoGcRegion.cs"
DEFAULT_CORELIB = Path("D:/qflat-runtime-build/packages/corelibrary-2.0.0-preview.67/lib/netnano1.0")
DEFAULT_MDP = (FORK.parent / "metadata-processor" / "MetadataProcessor.Console.Net" / "bin" / "Release" / "net10.0"
               / "nanoFramework.Tools.MetadataProcessor.dll")
REMOTE = "/tmp/qflat-nogc"
RUNNER = "nanoFramework.nanoCLR.test"
ENV = re.compile(r"NANOCLR_[A-Z0-9_]+=[A-Za-z0-9_.,:-]*")
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]*")


def fail(msg):
    sys.exit(f"nf_nogc_test: {msg}")


def run_tool(args, cwd):
    return subprocess.run([str(a) for a in args], cwd=cwd, capture_output=True, text=True, encoding="utf-8",
                          errors="replace")


def mdp(a, work, dll, pe, hints, extra=()):
    args = ["dotnet", a.mdp]
    for name, path in hints.items():
        args += ["-loadHints", name, path]
    r = run_tool([*args, "-parse", dll, "-compile", pe, "false", *extra], work)
    if r.returncode or not pe.is_file():
        fail(f"metadata-processor failed on {dll.name} (exit {r.returncode}): {(r.stdout + r.stderr).strip()[-400:]}")
    return r.stdout


def build(a, work):
    mscorlib = a.corelib / "mscorlib.dll"
    for f in (mscorlib, a.corelib / "mscorlib.pe", a.mdp, DEVICE_PROJ, TEST, NATIVE_TABLE):
        if not f.is_file():
            fail(f"missing {f}")

    device = work / "device"
    r = run_tool(["dotnet", "build", DEVICE_PROJ, "-nologo", "-v", "q", "-c", "Release", f"-p:NfMscorlib={mscorlib}",
                  "-o", device], REPO)
    if r.returncode:
        fail(f"QFlat.Device did not compile: {r.stdout.strip()[-600:]}")
    # The MetadataProcessor prints the native contract hash only when it writes the skeleton (core style here).
    out = mdp(a, work, device / "QFlat.Device.dll", device / "QFlat.Device.pe", {"mscorlib": mscorlib},
              ["-generateskeleton", device / "stubs", "QFlat_Device", "QFlat.Device", "true"])
    hash_pe = re.search(r"Native contract hash: (0x[0-9A-Fa-f]{8})", out)
    hash_fork = re.search(r'"QFlat\.Device",\s*(0x[0-9A-Fa-f]{8})', NATIVE_TABLE.read_text(encoding="utf-8-sig"))
    if not hash_pe or not hash_fork or hash_pe[1].upper() != hash_fork[1].upper():
        fail(f"QFlat.Device contract hash {hash_pe and hash_pe[1]} does not match the fork's {hash_fork and hash_fork[1]};"
             " regenerate the native stubs (-generateskeleton)")

    test = work / "test"
    test.mkdir(parents=True, exist_ok=True)
    proj = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = dict(OutputType="Exe", TargetFramework="net10.0", AssemblyName="nogc", NoStdLib="true", NoConfig="true",
                 DisableImplicitFrameworkReferences="true", GenerateAssemblyInfo="false",
                 GenerateTargetFrameworkAttribute="false", RuntimeMetadataVersion="v4.0.30319",
                 ImplicitUsings="disable", Nullable="disable", Optimize="true", UseAppHost="false",
                 DefineConstants="DEBUG",  # Debug.WriteLine, which prints the [NOGC] lines, is [Conditional("DEBUG")]
                 GenerateRuntimeConfigurationFiles="false", EnableDefaultCompileItems="false", OutDir="bin/")
    group = ET.SubElement(proj, "PropertyGroup")
    for k, v in props.items():
        ET.SubElement(group, k).text = v
    items = ET.SubElement(proj, "ItemGroup")
    ET.SubElement(items, "Compile", Include=str(TEST), Link=TEST.name)
    for name, path in (("mscorlib", mscorlib), ("QFlat.Device", device / "QFlat.Device.dll")):
        ET.SubElement(ET.SubElement(items, "Reference", Include=name), "HintPath").text = str(path)
    ET.indent(proj)
    (test / "nogc.csproj").write_text(ET.tostring(proj, encoding="unicode") + "\n", encoding="utf-8")
    # The generated project lives outside the repository: keep the repo's Directory.Build.* and lock policy out.
    r = run_tool(["dotnet", "build", test / "nogc.csproj", "-nologo", "-v", "q", "-c", "Release",
                  "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                  "-p:ImportDirectoryPackagesProps=false"], test)
    if r.returncode:
        fail(f"test did not compile: {r.stdout.strip()[-600:]}")
    mdp(a, work, test / "bin" / "nogc.dll", test / "nogc.pe",
        {"mscorlib": mscorlib, "QFlat.Device": device / "QFlat.Device.dll"})
    return [a.corelib / "mscorlib.pe", device / "QFlat.Device.pe", test / "nogc.pe"]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--nanoclr", required=True)
    ap.add_argument("--corelib", type=Path, default=DEFAULT_CORELIB)
    ap.add_argument("--mdp", type=Path, default=DEFAULT_MDP)
    ap.add_argument("--work", type=Path, default=Path.home() / "AppData" / "Local" / "Temp" / "qflat-nogc")
    ap.add_argument("--heap-mib", type=int, default=10)
    ap.add_argument("--timeout", type=int, default=300)
    ap.add_argument("--env", action="append", default=[])
    a = ap.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        fail("--host: a host name or address")
    if bad := [e for e in a.env if not ENV.fullmatch(e)]:
        fail(f"--env {bad[0]!r} is not NANOCLR_NAME=VALUE")
    if not 1 <= a.heap_mib <= 1024:
        fail("--heap-mib: 1-1024")
    work = a.work.resolve()
    if work == REPO or REPO in work.parents:
        fail("--work must be outside the repository")
    build_dir = BUILDS / a.nanoclr if NAME.fullmatch(a.nanoclr) else Path(a.nanoclr)
    runner, lib = build_dir / "bin" / RUNNER, build_dir / "lib" / "nanoFramework.nanoCLR.so"
    if not runner.is_file() or not lib.is_file():
        fail(f"{build_dir} has no bin/{RUNNER} and lib/nanoFramework.nanoCLR.so")

    pes = build(a, work)
    print("built: " + ", ".join(f"{p.name} ({p.stat().st_size} bytes)" for p in pes), flush=True)

    ssh = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o",
           "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
    target = "root" + "@" + a.host
    remote = shlex.quote(REMOTE)
    if subprocess.run(["ssh", *ssh, target, f"rm -rf {remote} && mkdir -p {remote}/lib"], timeout=60).returncode:
        fail("cannot create the remote folder")
    for files, dest in (([runner], REMOTE), ([lib], f"{REMOTE}/lib"), (pes, REMOTE)):
        # Copied one folder at a time from each file's own folder: scp reads the "D:" of a Windows path as a host.
        for f in files:
            if subprocess.run(["scp", "-q", *ssh, f.name, f"{target}:{dest}/"], cwd=f.parent, timeout=300).returncode:
                fail(f"scp of {f} failed")

    env = " ".join([f"NANOCLR_HEAP_SIZE={a.heap_mib << 20}", "LD_LIBRARY_PATH=lib", *a.env])
    cmd = (f"cd {remote} && chmod +x {RUNNER} && {env} timeout -s KILL {a.timeout} ./{RUNNER} "
           f"mscorlib.pe QFlat.Device.pe nogc.pe 2>&1; echo \"[exit $?]\"")
    print("+ " + cmd, flush=True)
    r = subprocess.run(["ssh", *ssh, target, cmd], capture_output=True, text=True, encoding="utf-8", errors="replace",
                       timeout=a.timeout + 60)
    (work / "output.txt").write_text(r.stdout + r.stderr, encoding="utf-8")
    lines = [l for l in r.stdout.splitlines() if l.startswith(("[NOGC]", "[GCN]", "[exit"))]
    print("\n".join(lines))
    summary = re.search(r"\[NOGC\] summary pass=(\d+) fail=(\d+)", r.stdout)
    checks = len(re.findall(r"^\[NOGC\] check ", r.stdout, re.M))
    print(f"output: {work / 'output.txt'}")
    # Every check printed must have passed, and the runner must have exited cleanly.
    ok = summary and int(summary[2]) == 0 and int(summary[1]) == checks > 0 and "[exit 0]" in r.stdout
    # The startup profile GcPolicy.Profile reported must be the one this run asked for (an incremental build; the
    # stop-the-world build reports no original=).
    env = dict(e.split("=", 1) for e in a.env)
    profile = env.get("NANOCLR_GC_PROFILE", "").lower()
    incremental = env.get("NANOCLR_GC_INCREMENTAL")
    expected = ({"batch": 0, "interactive": 1, "lowlatency": 2}.get(profile, 0) if incremental is None
                else (0 if incremental in ("", "0") else (1 if profile == "interactive" else 2)))
    original = re.search(r"^\[NOGC\] check name=profile_switch .*\boriginal=(\d+)", r.stdout, re.M)
    if original and int(original[1]) != expected:
        print(f"nf_nogc_test: startup profile {original[1]}, expected {expected} for this --env")
        ok = False
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
