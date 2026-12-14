"""Stage the Mono-on-QNX spike (QNX-built mono-sgen, libSystem.Native, the compression library and the crypto shim with
the SDP's OpenSSL, Microsoft's Mono CoreLib and libraries) and run a managed app on a QNX target over SSH.

Usage: python -I tools/mono_qnx_run.py --host HOST --known-hosts FILE --pack DIR --app DLL [--app-file FILE ...]
                                       [--app-file-in DIR=FILE ...] [--app-link NAME=PATH ...] [--app-arg ARG ...]
                                       [--libs-pack DIR [--libs-rid RID]] [--exclude GLOB ...] [--build NAME]
                                       [--no-stage | --stage-only] [--arch x86_64|aarch64] [--out DIR]
                                       [--identity KEY] [--timeout S] [--env NAME=VALUE ...] [-- <mono-sgen options>]

--pack is the extracted Microsoft.NETCore.App.Runtime.Mono.<rid> package (its runtimes/<rid>/{native,lib/net10.0}).
Stages into <out>/stage-<arch> (default out D:\\qflat-runtime-build), copies it to /tmp/qclr-mono on the target, and
runs  cd .../lib && MONO_PATH=. LD_LIBRARY_PATH=. ../mono-sgen [opts] <app>  with invariant
globalization. Prints the output and the exit code.

       python -I tools/mono_qnx_run.py --runtime-only --pack DIR --libs-pack DIR [--libs-rid RID]
                                       [--exclude GLOB ...] [--build NAME] [--runtime-name NAME]
                                       [--arch x86_64|aarch64] [--out DIR]
stages the runtime alone (mono-sgen and lib/, no app) into <out>/runtime-<arch>, <out>/runtime-<build> with --build, or
<out>/runtime-<NAME> with --runtime-name, and copies nothing: the folder qclr-run uploads for Mono programs
(QClrMonoRuntime, task 0011). No app in it, so its content hash, which names its folder on the target, changes only
with the runtime. It needs --libs-pack, and it writes a .qclr-mono-runtime marker, which qclr-run requires.
"""
import argparse, re, shlex, shutil, subprocess, sys
from fnmatch import fnmatch
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
sys.dont_write_bytecode = True  # no tools/__pycache__ from the import below
import qnx_procs  # noqa: E402  (stops only this tool's own processes on the target)

# The QEMU guest's /tmp is a 61 MB partition (/data), barely enough for all the class libraries: use --exclude to
# leave out assemblies a test does not need. /dev/shmem cannot hold directories.
REMOTE = "/tmp/qclr-mono"
ENV = re.compile(r"[A-Za-z_][A-Za-z0-9_]*=[A-Za-z0-9_.,:/=-]*")  # mixed case too: DOTNET_DiagnosticPorts
OPENSSL_LIBS = ("libcrypto.so.3", "libssl.so.3")  # copied from the SDP by mono_qnx_build.py --component native
# The class libraries that P/Invoke libSystem.IO.Compression.Native (zlib-ng and Brotli).
COMPRESSION_USERS = ("System.IO.Compression.dll", "System.IO.Compression.Brotli.dll", "System.Net.WebSockets.dll")


def native_files(out, arch, crypto=True, compression=True):
    """The QNX-built native libraries a run stages: libSystem.Native; with <crypto> the OpenSSL shim plus the SDP's
    libcrypto/libssl it links against (the guest image has none; about 6 MB of its small /tmp); with <compression>
    libSystem.IO.Compression.Native (4 MB as a Debug build)."""
    native = out / f"native-qnx-{arch}"
    return [native / "System.Native" / "libSystem.Native.so",
            *([native / "System.Security.Cryptography.Native" / "libSystem.Security.Cryptography.Native.OpenSsl.so",
               *(native / "openssl" / n for n in OPENSSL_LIBS)] if crypto else []),
            *([native / "System.IO.Compression.Native" / "libSystem.IO.Compression.Native.so"] if compression else [])]


def main():
    split = sys.argv.index("--") if "--" in sys.argv else len(sys.argv)
    argv, mono_opts = sys.argv[1:split], sys.argv[split + 1:]
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host")
    ap.add_argument("--known-hosts", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--pack", required=True, type=Path)
    ap.add_argument("--libs-pack", type=Path, help="take the class libraries (not CoreLib, which is runtime-specific) "
                    "from this extracted Microsoft.NETCore.App.Runtime.linux-<arch> package instead")
    ap.add_argument("--libs-rid", choices=("linux-x64", "linux-arm64"),
                    help="the --libs-pack's RID (default: the target's). Its libraries are IL plus ReadyToRun code "
                    "that Mono ignores, so linux-x64's serve an aarch64 target too")
    ap.add_argument("--app", type=Path)
    ap.add_argument("--app-file", action="append", type=Path, default=[], help="extra files next to the app")
    ap.add_argument("--app-file-in", action="append", default=[], metavar="DIR=FILE",
                    help="an extra file in a folder under the app's (e.g. a satellite assembly in its culture folder)")
    ap.add_argument("--app-link", action="append", default=[], metavar="NAME=PATH",
                    help="a symbolic link NAME in the app's folder to PATH, an absolute path on the target (e.g. test "
                    "data kept outside the small /tmp)")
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
    ap.add_argument("--stage-only", action="store_true", help="stage and copy, but do not run the app (for tools that "
                    "run it themselves, e.g. nf_qnx_ipc_test.py)")
    ap.add_argument("--runtime-only", action="store_true", help="stage the runtime alone into <out>/runtime-<arch> (or "
                    "runtime-<build>), copy nothing (qclr-run's QClrMonoRuntime)")
    ap.add_argument("--runtime-name", help="with --runtime-only: stage into <out>/runtime-<NAME> instead (e.g. a variant "
                    "with --exclude for a small target)")
    a = ap.parse_args(argv)
    if a.libs_rid and not a.libs_pack:
        ap.error("--libs-rid needs --libs-pack")
    if a.runtime_only:
        # the android pack's own class libraries write the console through Android's log (CachedConsoleStream), so
        # Console.WriteLine fails on QNX: a runtime for programs needs the linux pack's
        if not a.libs_pack:
            ap.error("--runtime-only needs --libs-pack (the linux-<arch> runtime pack): the android pack's class "
                     "libraries can't write the console on QNX")
        if (a.app or a.host or a.app_file or a.app_file_in or a.app_link or a.app_arg or a.env or a.no_stage
                or a.stage_only or mono_opts):
            ap.error("--runtime-only takes only --pack, --libs-pack, --libs-rid, --exclude, --build, --runtime-name, "
                     "--arch and --out")
    elif not (a.host and a.known_hosts and a.app):
        ap.error("--host, --known-hosts and --app are required (unless --runtime-only)")
    if a.runtime_name and not (a.runtime_only and re.fullmatch(r"[a-z0-9][a-z0-9_-]*", a.runtime_name)):
        ap.error("--runtime-name: with --runtime-only, a lower-case name of [a-z0-9_-]")
    if a.stage_only and (a.no_stage or a.app_link or a.app_arg or mono_opts):
        ap.error("--stage-only takes no --no-stage, --app-link, --app-arg or mono-sgen options")
    if not a.runtime_only and not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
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
    # The compression library serves either pack's class libraries; staged only with one that uses it.
    compression = not all(any(fnmatch(u, g) for g in a.exclude) for u in COMPRESSION_USERS)
    natives = native_files(a.out, a.arch, crypto, compression)
    sub_files = [(d, Path(f)) for d, eq, f in (x.partition("=") for x in a.app_file_in) if eq and f]
    if len(sub_files) != len(a.app_file_in) or any(not re.fullmatch(r"[A-Za-z0-9_-][A-Za-z0-9_.-]*", d)
                                                   for d, _ in sub_files):
        sys.exit(f"--app-file-in: DIR=FILE with a plain folder name: {a.app_file_in}")
    links = [x.partition("=")[::2] for x in a.app_link]
    if any(not re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.-]*", n) or not re.fullmatch(r"(/[A-Za-z0-9_][A-Za-z0-9_.-]*)+", p)
           for n, p in links):
        sys.exit(f"--app-link: NAME=PATH with a plain name and an absolute path: {a.app_link}")
    # Every native library a run can stage, not just this one's: --no-stage reuses an earlier run's folder.
    apps = [] if a.runtime_only else [a.app, *a.app_file]
    staged_names = {f.name.lower() for f in (*apps, *native_files(a.out, a.arch))} | {d.lower() for d, _ in sub_files}
    if any(n.lower() in staged_names or n.lower().endswith(".dll") for n, _ in links):  # each run replaces NAME
        sys.exit(f"--app-link: a NAME that is (or could be) a staged file: {a.app_link}")
    for f in (pack / "native" / "System.Private.CoreLib.dll", mono, *natives, *apps, *(f for _, f in sub_files)):
        if not f.is_file():
            sys.exit(f"missing {f}" + (" (build it with mono_qnx_build.py --component native)" if f in natives else ""))

    ssh_opts = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={(a.known_hosts or Path()).as_posix()}",
                "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes"]
    target = "root" + "@" + str(a.host)

    if not a.no_stage:
        stage = (a.out / (f"runtime-{a.runtime_name or a.build or a.arch}" if a.runtime_only else f"stage-{a.arch}")).resolve()
        if stage.parent != a.out.resolve():
            sys.exit(f"refusing to replace {stage}")
        if stage.exists():
            shutil.rmtree(stage)  # our own staging folder under --out
        (stage / "lib").mkdir(parents=True)
        shutil.copy2(mono, stage)
        shutil.copy2(pack / "native" / "System.Private.CoreLib.dll", stage / "lib")
        libs_rid = a.libs_rid or f"linux-{'x64' if a.arch == 'x86_64' else 'arm64'}"
        libs = a.libs_pack / "runtimes" / libs_rid / "lib" / "net10.0" if a.libs_pack else pack / "lib" / "net10.0"
        if not libs.is_dir():
            sys.exit(f"missing {libs}")
        for dll in libs.glob("*.dll"):
            # CoreCLR's CoreLib is skipped (Mono's comes from --pack), as are --exclude matches.
            if dll.name != "System.Private.CoreLib.dll" and not any(fnmatch(dll.name, g) for g in a.exclude):
                shutil.copy2(dll, stage / "lib")
        for f in (*natives, *apps):
            shutil.copy2(f, stage / "lib")
        for d, f in sub_files:
            (stage / "lib" / d).mkdir(exist_ok=True)
            shutil.copy2(f, stage / "lib" / d)
        if a.runtime_only:
            # qclr-run accepts only folders with this marker: an ordinary stage-<arch> holds an app, so its content hash,
            # which names the runtime's folder on the target, would change with every app
            (stage / ".qclr-mono-runtime").write_text("runtime-only stage from mono_qnx_run.py\n")
            size = sum(f.stat().st_size for f in stage.rglob("*") if f.is_file())
            print(f"staged the Mono runtime in {stage} ({size >> 20} MiB); set QClrMonoRuntime to it", flush=True)
            return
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
        if a.stage_only:
            print(f"staged {REMOTE} on {a.host}", flush=True)
            return

    env = " ".join(["MONO_PATH=.", "LD_LIBRARY_PATH=.", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1", *a.env])
    # Made on every run, --no-stage too (rm -f replaces a link, and rm -rf at the next staging removes it, not what it
    # points to).
    link = "".join(f"rm -f {n} && ln -s {p} {n} && " for n, p in links)
    cmd = (f"cd {REMOTE}/lib && {link}chmod +x ../mono-sgen && {env} ../mono-sgen {' '.join(mono_opts)} "
           f"{' '.join(map(shlex.quote, [a.app.name, *a.app_arg]))}; echo \"[exit=$?]\"")
    print("+", cmd, flush=True)
    try:
        r = subprocess.run(["ssh", *ssh_opts, target, cmd], timeout=a.timeout)
    except subprocess.TimeoutExpired:
        # the mono-sgen run from this tool's folder only: other Mono programs (qclr-run's, a deployed app) survive
        subprocess.run(["ssh", *ssh_opts, target, qnx_procs.kill_from("TERM", REMOTE)], timeout=30)
        sys.exit(f"timed out after {a.timeout} s; stopped the mono-sgen run from {REMOTE}")
    sys.exit(r.returncode)


if __name__ == "__main__":
    main()
