"""Configure and build nanoCLR (ext/nf-interpreter, targets/posix) for QNX with the SDP toolchain.

Usage: python -I tools/nf_qnx_build.py [x86_64|aarch64] [configure|build|all] [--sdp DIR] [--cmake EXE]
                                       [--ninja EXE] [--config Debug|Release|...] [--variant NAME]
                                       [-- <extra cmake -D args>]

Derives QNX_HOST/QNX_TARGET from --sdp, the SDP install root (e.g. D:\\qnx800), else takes them from the
environment (as set by qnxsdp-env). cmake (3.20+) and ninja default to the ones on PATH; Visual Studio's copies
live under Common7/IDE/CommonExtensions/Microsoft/CMake. Builds into ext/nf-interpreter/build/posix-qnx-<arch>
(or posix-qnx-<arch>-<NAME> with --variant, so differently configured builds can coexist), which is gitignored
and short enough for CMAKE_OBJECT_PATH_MAX; keep NAME short. Output: <build>/nanoFramework.nanoCLR and
libnanoFramework.nanoCLR.so; QNX 8.0 does not expand $ORIGIN, so run it with LD_LIBRARY_PATH set.
"""
import argparse, os, platform, re, shutil, subprocess, sys
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
SRC = REPO / "ext" / "nf-interpreter" / "targets" / "posix"
# the options (all ON, with --config Release) of the nanoCLR build QCLR ships, as build/posix-qnx-<arch>-ipc has them;
# the packers (tools/qclr_sdk_pack.py, the runtime packages) import this list, so the SDK's native_assemblies.json and
# the shipped interpreter come from one set
SHIP_OPTIONS = ("NANO_POSIX_ALLOC_FIT_HINTS", "NANO_POSIX_DEADLINE_QUANTUM", "NANO_POSIX_ENABLE_SMOKE",
                "NANO_POSIX_GC_HOST_MARK_STACK", "NANO_POSIX_GC_INCREMENTAL", "NANO_POSIX_GC_NOGC_REGION",
                "NANO_POSIX_QNX_IPC", "NANO_POSIX_QNX_TIMER")


def qnx_env(sdp):
    env = dict(os.environ, PYTHONDONTWRITEBYTECODE="1")
    if sdp:  # an explicit --sdp wins over the environment
        host_os = {"Windows": "win64", "Linux": "linux"}.get(platform.system())  # the hosts SDP 8.0 ships for
        if not host_os:
            sys.exit(f"no QNX SDP host tools for {platform.system()}")
        env["QNX_HOST"] = (sdp / "host" / host_os / "x86_64").as_posix()
        env["QNX_TARGET"] = (sdp / "target" / "qnx").as_posix()
    elif not (env.get("QNX_HOST") and env.get("QNX_TARGET")):
        sys.exit("set QNX_HOST and QNX_TARGET (source qnxsdp-env) or pass --sdp <SDP root>")
    host = Path(env["QNX_HOST"])
    qcc = host / "usr" / "bin" / ("qcc.exe" if os.name == "nt" else "qcc")
    if not qcc.is_file() or not Path(env["QNX_TARGET"]).is_dir():
        sys.exit(f"not a QNX SDP: {qcc} or {env['QNX_TARGET']} is missing")
    env["PATH"] = os.pathsep.join([str(host / "usr" / "bin"), str(host.parent.parent / "common" / "bin"), env["PATH"]])
    env.setdefault("QNX_CONFIGURATION", (Path.home() / ".qnx").as_posix())  # licence lives here
    env.setdefault("QNX_CONFIGURATION_EXCLUSIVE", env["QNX_CONFIGURATION"])
    return env


def tool(given, name):
    path = given or shutil.which(name)
    if not path:
        sys.exit(f"{name} not found on PATH; pass --{name}")
    return Path(path)


def main():
    split = sys.argv.index("--") if "--" in sys.argv else len(sys.argv)
    argv, extra = sys.argv[1:split], sys.argv[split + 1:]
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("arch", nargs="?", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("step", nargs="?", default="all", choices=("configure", "build", "all"))
    ap.add_argument("--sdp", type=Path)
    ap.add_argument("--cmake")
    ap.add_argument("--ninja")
    ap.add_argument("--config", default="Debug", help="CMAKE_BUILD_TYPE (default Debug)")
    ap.add_argument("--variant", help="build into posix-qnx-<arch>-<VARIANT> instead, e.g. to keep an OFF baseline")
    a = ap.parse_args(argv)
    if a.variant and not re.fullmatch(r"[A-Za-z0-9-]+", a.variant):
        sys.exit("--variant: letters, digits and '-' only")
    if extra and a.step == "build":
        sys.exit("extra cmake arguments apply at configure; use step 'configure' or 'all'")
    env, cmake = qnx_env(a.sdp), tool(a.cmake, "cmake")
    build = SRC.parent.parent / "build" / (f"posix-qnx-{a.arch}" + (f"-{a.variant}" if a.variant else ""))

    def run(args):
        print("+", " ".join(map(str, args)), flush=True)
        if r := subprocess.run(list(map(str, args)), env=env).returncode:
            sys.exit(r)

    if a.step in ("configure", "all"):
        run([cmake, "-S", SRC, "-B", build, "-G", "Ninja", f"-DCMAKE_MAKE_PROGRAM={tool(a.ninja, 'ninja').as_posix()}",
             f"-DCMAKE_TOOLCHAIN_FILE={(SRC / f'toolchain-{a.arch}-qnx.cmake').as_posix()}",
             f"-DCMAKE_BUILD_TYPE={a.config}", *extra])
    if a.step in ("build", "all"):
        run([cmake, "--build", build])


if __name__ == "__main__":
    main()
