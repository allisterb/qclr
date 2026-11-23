"""Stage the Mono-on-QNX spike (QNX-built mono-sgen, libSystem.Native and the crypto shim with the SDP's OpenSSL,
Microsoft's Mono CoreLib and libraries) and run a managed app on a QNX target over SSH.

Usage: python -I tools/mono_qnx_run.py --host HOST --known-hosts FILE --pack DIR --app DLL [--app-file FILE ...]
                                       [--app-arg ARG ...] [--arch x86_64] [--out DIR] [--identity KEY] [--timeout S]
                                       [--env NAME=VALUE ...] [-- <mono-sgen options>]

--pack is the extracted Microsoft.NETCore.App.Runtime.Mono.<rid> package (its runtimes/<rid>/{native,lib/net10.0}).
Stages into <out>/stage-<arch> (default out D:\\qflat-runtime-build), copies it to /tmp/qflat-mono on the target, and
runs  cd .../lib && MONO_PATH=. LD_LIBRARY_PATH=. ../mono-sgen [opts] <app>  with invariant
globalization. Prints the output and the exit code.
"""
import argparse, re, shlex, shutil, subprocess, sys
from fnmatch import fnmatch
from pathlib import Path

# The QEMU guest's /tmp is a 61 MB partition (/data), barely enough for all the class libraries: use --exclude to
# leave out assemblies a test does not need. /dev/shmem cannot hold directories.
REMOTE = "/tmp/qflat-mono"
ENV = re.compile(r"[A-Z][A-Z0-9_]*=[A-Za-z0-9_.,:/=-]*")
OPENSSL_LIBS = ("libcrypto.so.3", "libssl.so.3")  # copied from the SDP by mono_qnx_build.py --component native


def native_files(out, arch, crypto=True):
    """The QNX-built native libraries a run stages: libSystem.Native, and with <crypto> the OpenSSL shim plus the
    SDP's libcrypto/libssl it links against (the guest image has none; about 6 MB of its small /tmp)."""
    native = out / f"native-qnx-{arch}"
    return [native / "System.Native" / "libSystem.Native.so",
            *([native / "System.Security.Cryptography.Native" / "libSystem.Security.Cryptography.Native.OpenSsl.so",
               *(native / "openssl" / n for n in OPENSSL_LIBS)] if crypto else [])]


def main():
    split = sys.argv.index("--") if "--" in sys.argv else len(sys.argv)
    argv, mono_opts = sys.argv[1:split], sys.argv[split + 1:]
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--pack", required=True, type=Path)
    ap.add_argument("--libs-pack", type=Path, help="take the class libraries (not CoreLib, which is runtime-specific) "
                    "from this extracted Microsoft.NETCore.App.Runtime.linux-<arch> package instead")
    ap.add_argument("--app", required=True, type=Path)
    ap.add_argument("--app-file", action="append", type=Path, default=[], help="extra files next to the app")
    ap.add_argument("--app-arg", action="append", default=[],
                    help="argument passed to the app (repeatable; write --app-arg=-x for one starting with '-', and no "
                    "bare '--', which starts the mono-sgen options)")
    ap.add_argument("--exclude", action="append", default=[], metavar="GLOB",
                    help="class-library file names to leave out (e.g. 'System.Private.Xml*'), to fit small targets")
    ap.add_argument("--arch", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--build", help="runtime build folder under --out (default mono-qnx-<arch>; mono_qnx_build.py "
                    "names others -boehm and -release)")
    ap.add_argument("--env", action="append", default=[], help="extra NAME=VALUE for the run")
    ap.add_argument("--timeout", type=int, default=120)
    ap.add_argument("--no-stage", action="store_true", help="reuse the copy already on the target")
    a = ap.parse_args(argv)
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        sys.exit("--host: a host name or address")
    bad = [e for e in a.env if not ENV.fullmatch(e)]
    if bad or any(not re.fullmatch(r"--?[A-Za-z0-9_=,.:-]+", o) for o in mono_opts):
        sys.exit(f"refusing unusual --env or mono option: {bad or mono_opts}")
    rid = {"x86_64": "android-x64", "aarch64": "android-arm64"}[a.arch]
    pack = a.pack / "runtimes" / rid
    if a.build and not re.fullmatch(r"mono-qnx-[a-z0-9_-]+", a.build):
        sys.exit("--build: a mono-qnx-... folder name")
    mono = a.out / (a.build or f"mono-qnx-{a.arch}") / "out" / "bin" / "mono-sgen"
    # The OpenSSL shim serves the linux class libraries' System.Security.Cryptography.dll; staged only with it.
    crypto = bool(a.libs_pack) and not any(fnmatch("System.Security.Cryptography.dll", g) for g in a.exclude)
    natives = native_files(a.out, a.arch, crypto)
    for f in (pack / "native" / "System.Private.CoreLib.dll", mono, *natives, a.app, *a.app_file):
        if not f.is_file():
            sys.exit(f"missing {f}")

    ssh_opts = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}",
                "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes"]
    target = f"root@{a.host}"

    if not a.no_stage:
        stage = (a.out / f"stage-{a.arch}").resolve()
        if stage.parent != a.out.resolve():
            sys.exit(f"refusing to replace {stage}")
        if stage.exists():
            shutil.rmtree(stage)  # our own staging folder under --out
        (stage / "lib").mkdir(parents=True)
        shutil.copy2(mono, stage)
        shutil.copy2(pack / "native" / "System.Private.CoreLib.dll", stage / "lib")
        libs = (a.libs_pack / "runtimes" / f"linux-{'x64' if a.arch == 'x86_64' else 'arm64'}" / "lib" / "net10.0"
                if a.libs_pack else pack / "lib" / "net10.0")
        if not libs.is_dir():
            sys.exit(f"missing {libs}")
        for dll in libs.glob("*.dll"):
            # CoreCLR's CoreLib is skipped (Mono's comes from --pack), as are --exclude matches.
            if dll.name != "System.Private.CoreLib.dll" and not any(fnmatch(dll.name, g) for g in a.exclude):
                shutil.copy2(dll, stage / "lib")
        for f in (*natives, a.app, *a.app_file):
            shutil.copy2(f, stage / "lib")
        remote = shlex.quote(REMOTE)
        r = subprocess.run(["ssh", *ssh_opts, target, f"rm -rf {remote} && sync && mkdir -p {remote}"],
                           timeout=60)  # sync: the QNX6 fs frees deleted blocks only at its next snapshot
        if r.returncode:
            sys.exit(f"ssh setup failed ({r.returncode})")
        # Relative sources: scp would read the "D:" of a Windows path as a host name.
        r = subprocess.run(["scp", "-q", "-r", *ssh_opts, "mono-sgen", "lib", f"{target}:{REMOTE}/"],
                           cwd=stage, timeout=600)
        if r.returncode:
            sys.exit(f"scp failed ({r.returncode})")

    env = " ".join(["MONO_PATH=.", "LD_LIBRARY_PATH=.", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1", *a.env])
    cmd = (f"cd {REMOTE}/lib && chmod +x ../mono-sgen && {env} ../mono-sgen {' '.join(mono_opts)} "
           f"{' '.join(map(shlex.quote, [a.app.name, *a.app_arg]))}; echo \"[exit=$?]\"")
    print("+", cmd, flush=True)
    try:
        r = subprocess.run(["ssh", *ssh_opts, target, cmd], timeout=a.timeout)
    except subprocess.TimeoutExpired:
        subprocess.run(["ssh", *ssh_opts, target, "slay -f mono-sgen"], timeout=30)
        sys.exit(f"timed out after {a.timeout} s; slayed mono-sgen")
    sys.exit(r.returncode)


if __name__ == "__main__":
    main()
