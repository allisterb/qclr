"""Build a QCLR Tier 0 program (task 0017) into a native QNX executable, and optionally run it on a target.

Usage: python -I tools/qclr_native_build.py --program DIR [--arch x86_64|aarch64] [--sdp DIR] [--work DIR]
                                            [--expect-link-error SYMBOL]
                                            [--host HOST --known-hosts FILE [--identity KEY] [--expect-exit N]
                                             [-- ARG ...]]

Steps: Roslyn builds src/QClr.Rt (the system module) and the program (every .cs file in --program) against it with no
other library; ILCompiler (the vetted host package, tests/tier0/Ilc.csproj) compiles both with -O
--systemmodule:QClr.Rt --directpinvoke:libc into an object, writing a map and its verbose log; the SDP's qcc links that
object with src/QClr.Rt/native (qclr_rt.c and qclr_rt_<arch>.S) and libm. Generated projects and outputs go under --work
(outside the repository; no Directory.Build.* imported). --expect-link-error SYMBOL turns a link failure that names
SYMBOL into success (and a successful link into failure), for the "allocation fails at link time" check. With --host,
the executable is copied to /tmp/qclr-tier0 on the target (keys pinned by --known-hosts) and run with the arguments
after --; its output is printed, and the run fails unless it exits --expect-exit (default 0). Lines starting "[T0] check"
must all say pass=1. Exit code 0 on success.
"""
import argparse, os, re, shlex, subprocess, sys, tempfile, xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
RT_PROJ = REPO / "src" / "QClr.Rt" / "QClr.Rt.csproj"
NATIVE = REPO / "src" / "QClr.Rt" / "native"
ILC_VERSION = "10.0.15"  # tests/tier0/Ilc.csproj
ILC = (Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget" / "packages"))
       / "runtime.win-x64.microsoft.dotnet.ilcompiler" / ILC_VERSION / "tools" / "ilc.exe")
ARCHES = {"x86_64": ("x64", "gcc_ntox86_64", "qclr_rt_x64.S"), "aarch64": ("arm64", "gcc_ntoaarch64le", "qclr_rt_arm64.S")}
REMOTE = "/tmp/qclr-tier0"
CHILD_ENV = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")


def fail(msg):
    print(f"qclr_native_build: {msg}", file=sys.stderr)
    sys.exit(1)


def run(args, cwd=None, env=None, check=True):
    r = subprocess.run([str(a) for a in args], cwd=cwd, env=env or CHILD_ENV, capture_output=True, text=True,
                       encoding="utf-8", errors="replace")
    if check and r.returncode:
        fail(f"{Path(str(args[0])).name} failed (exit {r.returncode}):\n{(r.stdout + r.stderr).strip()[-3000:]}")
    return r


def build_program(program, rt_dll, out):
    """The program's .cs files, compiled against QClr.Rt alone."""
    out.mkdir(parents=True, exist_ok=True)
    proj = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = dict(OutputType="Exe", TargetFramework="net10.0", AssemblyName=program.name, NoStdLib="true",
                 NoConfig="true", NoCompilerStandardLib="true", DisableImplicitFrameworkReferences="true",
                 GenerateAssemblyInfo="false", GenerateTargetFrameworkAttribute="false",
                 RuntimeMetadataVersion="v4.0.30319", ImplicitUsings="disable", Nullable="disable",
                 AllowUnsafeBlocks="true", LangVersion="latest", Optimize="true", UseAppHost="false",
                 GenerateRuntimeConfigurationFiles="false", EnableDefaultCompileItems="false", OutDir="bin/")
    group = ET.SubElement(proj, "PropertyGroup")
    for k, v in props.items():
        ET.SubElement(group, k).text = v
    items = ET.SubElement(proj, "ItemGroup")
    for cs in sorted(program.glob("*.cs")):
        ET.SubElement(items, "Compile", Include=str(cs), Link=cs.name)
    ET.SubElement(ET.SubElement(items, "Reference", Include="QClr.Rt"), "HintPath").text = str(rt_dll)
    ET.indent(proj)
    (out / f"{program.name}.csproj").write_text(ET.tostring(proj, encoding="unicode") + "\n", encoding="utf-8")
    run(["dotnet", "build", out / f"{program.name}.csproj", "-nologo", "-v", "q", "-c", "Release",
         "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
         "-p:ImportDirectoryPackagesProps=false"], cwd=out)
    return out / "bin" / f"{program.name}.dll"


def qnx_env(sdp):
    host = sdp / "host" / "win64" / "x86_64"
    env = dict(CHILD_ENV, QNX_HOST=host.as_posix(), QNX_TARGET=(sdp / "target" / "qnx").as_posix())
    env["PATH"] = os.pathsep.join([str(host / "usr" / "bin"), str(sdp / "host" / "common" / "bin"), env["PATH"]])
    env.setdefault("QNX_CONFIGURATION", (Path.home() / ".qnx").as_posix())
    env.setdefault("QNX_CONFIGURATION_EXCLUSIVE", env["QNX_CONFIGURATION"])
    return env


def main():
    split = sys.argv.index("--") if "--" in sys.argv else len(sys.argv)
    argv, program_args = sys.argv[1:split], sys.argv[split + 1:]
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--program", required=True, type=Path)
    ap.add_argument("--arch", choices=sorted(ARCHES), default="x86_64")
    ap.add_argument("--sdp", type=Path, default=Path("D:/qnx800"))
    ap.add_argument("--work", type=Path, default=Path(tempfile.gettempdir()) / "qclr-tier0")
    ap.add_argument("--expect-link-error")
    ap.add_argument("--host")
    ap.add_argument("--known-hosts", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--expect-exit", type=int, default=0)
    a = ap.parse_args(argv)
    program = a.program.resolve()
    work = a.work.resolve()
    if work == REPO or REPO in work.parents:
        fail("--work must be outside the repository")
    if not ILC.is_file():
        fail(f"no {ILC}: restore tests/tier0/Ilc.csproj")
    if a.host and (not re.fullmatch(r"[A-Za-z0-9.-]+", a.host) or not a.known_hosts):
        fail("--host needs a host name or address and --known-hosts")
    target_arch, qcc_variant, stubs = ARCHES[a.arch]
    out = work / f"{program.name}-{a.arch}"
    out.mkdir(parents=True, exist_ok=True)

    rt = work / "rt"
    run(["dotnet", "build", RT_PROJ, "-nologo", "-v", "q", "-c", "Release", "-o", rt], cwd=REPO)
    dll = build_program(program, rt / "QClr.Rt.dll", work / f"{program.name}-il")

    obj = out / f"{program.name}.o"
    r = run([ILC, dll, "-r", rt / "QClr.Rt.dll", "--systemmodule:QClr.Rt", "--targetos:linux",
             f"--targetarch:{target_arch}", "-O", "--directpinvoke:libc", f"--map:{out / (program.name + '.map.xml')}",
             "--verbose", "-o", obj], check=False)
    (out / "ilc.log").write_text(r.stdout + r.stderr, encoding="utf-8")
    if r.returncode:
        fail(f"ilc failed (exit {r.returncode}); log {out / 'ilc.log'}:\n{(r.stdout + r.stderr).strip()[-3000:]}")
    not_preinit = sorted(set(re.findall(r"Could not preinitialize '([^']+)'", r.stdout + r.stderr)))
    if not_preinit:
        print("not pre-initialized (their constructors run eagerly at start-up): " + ", ".join(not_preinit))

    exe = out / program.name
    # The full path: Windows resolves a bare name against this process's PATH, not the child's.
    qcc = a.sdp / "host" / "win64" / "x86_64" / "usr" / "bin" / "qcc.exe"
    link = run([qcc, f"-V{qcc_variant}", "-O2", "-o", exe, obj, NATIVE / "qclr_rt.c", NATIVE / stubs, "-lm"],
               env=qnx_env(a.sdp), check=False)
    if a.expect_link_error:
        text = link.stdout + link.stderr
        if link.returncode and a.expect_link_error in text:
            print(f"link failed as expected, naming {a.expect_link_error}")
            for line in text.splitlines():
                if a.expect_link_error in line:
                    print("  " + line.strip()[:200])
                    break
            return
        fail(f"expected a link error naming {a.expect_link_error}; the link {'succeeded' if not link.returncode else 'failed otherwise'}:\n{text[-2000:]}")
    if link.returncode:
        fail(f"link failed:\n{(link.stdout + link.stderr).strip()[-3000:]}")
    print(f"built {exe} ({exe.stat().st_size} bytes)")
    if not a.host:
        return

    ssh = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o", "StrictHostKeyChecking=yes",
           "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
    target = "root" + "@" + a.host
    if subprocess.run(["ssh", *ssh, target, f"mkdir -p {REMOTE}"], timeout=60).returncode:
        fail("cannot create the remote folder")
    if subprocess.run(["scp", "-q", *ssh, exe.name, f"{target}:{REMOTE}/"], cwd=exe.parent, timeout=300).returncode:
        fail("scp failed")
    cmd = (f"cd {REMOTE} && chmod +x {shlex.quote(exe.name)} && ./{shlex.quote(exe.name)} "
           + " ".join(shlex.quote(x) for x in program_args) + "; echo \"[exit $?]\"")
    try:
        res = subprocess.run(["ssh", *ssh, target, cmd], capture_output=True, text=True, encoding="utf-8",
                             errors="replace", timeout=300)
    except subprocess.TimeoutExpired:
        fail("the program did not finish within 300 s")
    output = res.stdout + res.stderr
    print(output.rstrip())
    # The last match: the shell's own line comes after anything the program printed.
    codes = re.findall(r"\[exit (\d+)\]", output)
    code = codes[-1] if codes else None
    bad = [l for l in output.splitlines() if l.startswith("[T0] check") and "pass=1" not in l]
    if code is None or int(code) != a.expect_exit or bad:
        fail(f"expected exit {a.expect_exit}" + (f", got {code}" if code is not None else ", no exit code") +
             (f"; failed checks: {len(bad)}" if bad else ""))
    print(f"exit {code} as expected")


if __name__ == "__main__":
    main()
