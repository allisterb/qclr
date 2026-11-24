"""Configure and build Mono (ext/runtime/src/mono, dotnet/runtime) for QNX 8.0 with the SDP's GCC (spike).

Usage: python -I tools/mono_qnx_build.py [x86_64|aarch64] [configure|build|all] [--sdp DIR] [--out DIR]
                                          [--config Debug|Release] [--cmake EXE] [--ninja EXE] [-- <cmake -D args>]

Builds into <out>/mono-qnx-<arch>[-boehm][-release] (default out: D:\\qflat-runtime-build, kept off the system
drive; --gc boehm compiles Unity's bdwgc from ext/bdwgc into a static-only runtime instead of SGen), with
cooperative GC suspend (QNX has no SA_RESTART), static components, and perf tracing over TCP without a default
listen port as on Android. The managed side comes from Microsoft's Mono android-x64 runtime pack, so the runtime's
feature set mirrors Android's. The installed mono-sgen's main-thread stack is set to 8 MB, as on Linux (QNX's default
is 512 KB, which the build-tree binary keeps), through its QNT_STACK ELF note with the SDP's elfnote. Output: <build>/out/bin/mono-sgen (the name is kept for Boehm builds too), and for SGen
also <build>/out/lib/libmonosgen-2.0.so.
--component native builds libSystem.Native, libSystem.IO.Compression.Native (vendored zlib-ng and Brotli) and
libSystem.Security.Cryptography.Native.OpenSsl (linked against the SDP's OpenSSL 3, whose libcrypto.so.3 and libssl.so.3
are copied to <build>/openssl for staging) into <out>/native-qnx-<arch>[-release], and checks their exports.
"""
import argparse, os, platform, re, shutil, subprocess, sys
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
SRC = REPO / "ext" / "runtime" / "src" / "mono"
TOOLCHAINS = REPO / "tools" / "cmake"
MAIN_STACK = "8M"  # mono-sgen's main-thread stack, as on Linux
# The SDP's OpenSSL 3, which the crypto shim links against (mono_qnx_run.OPENSSL_LIBS stages the same names).
OPENSSL_LIBS = ("libcrypto.so.3", "libssl.so.3")
# --component native: (src/native/libs folder, lib<CMake target>.so). Compression vendors zlib-ng and Brotli.
NATIVE_LIBS = (("System.Native", "libSystem.Native.so"),
               ("System.Security.Cryptography.Native", "libSystem.Security.Cryptography.Native.OpenSsl.so"),
               ("System.IO.Compression.Native", "libSystem.IO.Compression.Native.so"))


def qnx_env(sdp):
    env = dict(os.environ, PYTHONDONTWRITEBYTECODE="1")
    if sdp:
        host_os = {"Windows": "win64", "Linux": "linux"}.get(platform.system())
        if not host_os:
            sys.exit(f"no QNX SDP host tools for {platform.system()}")
        env["QNX_HOST"] = (sdp / "host" / host_os / "x86_64").as_posix()
        env["QNX_TARGET"] = (sdp / "target" / "qnx").as_posix()
    elif not (env.get("QNX_HOST") and env.get("QNX_TARGET")):
        sys.exit("set QNX_HOST and QNX_TARGET (source qnxsdp-env) or pass --sdp <SDP root>")
    host = Path(env["QNX_HOST"])
    if not (host / "usr" / "bin").is_dir() or not Path(env["QNX_TARGET"]).is_dir():
        sys.exit(f"not a QNX SDP: {host} or {env['QNX_TARGET']} is missing")
    env["PATH"] = os.pathsep.join([str(host / "usr" / "bin"), str(host.parent.parent / "common" / "bin"), env["PATH"]])
    env.setdefault("QNX_CONFIGURATION", (Path.home() / ".qnx").as_posix())
    env.setdefault("QNX_CONFIGURATION_EXCLUSIVE", env["QNX_CONFIGURATION"])
    return env


def build_name(component, arch, gc="sgen", config="Debug"):
    """Build folder under --out: <component>-qnx-<arch>, plus -boehm and -release when they apply."""
    return (f"{component}-qnx-{arch}" + ("-boehm" if gc == "boehm" else "")
            + ("-release" if config == "Release" else ""))


VS_CMAKE = Path("C:/Program Files/Microsoft Visual Studio/2022/Preview/Common7/IDE/CommonExtensions/Microsoft/CMake")


def tool(given, name):
    """--<name>, else Visual Studio's copy (PATH may hold an MSYS2 cmake without its modules), else PATH."""
    vs = VS_CMAKE / ("CMake/bin/cmake.exe" if name == "cmake" else "Ninja/ninja.exe")
    path = given or (vs if os.name == "nt" and vs.is_file() else shutil.which(name))
    if not path:
        sys.exit(f"{name} not found; pass --{name}")
    return Path(path)


def main():
    split = sys.argv.index("--") if "--" in sys.argv else len(sys.argv)
    argv, extra = sys.argv[1:split], sys.argv[split + 1:]
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--component", default="mono", choices=("mono", "native"),
                    help="mono: the runtime (src/mono); native: " + ", ".join(lib for _, lib in NATIVE_LIBS)
                         + " (src/native/libs; the crypto shim links the SDP's OpenSSL 3)")
    ap.add_argument("arch", nargs="?", default="x86_64", choices=("x86_64", "aarch64"))
    ap.add_argument("step", nargs="?", default="all", choices=("configure", "build", "all"))
    ap.add_argument("--sdp", type=Path)
    ap.add_argument("--out", type=Path, default=Path("D:/qflat-runtime-build"))
    ap.add_argument("--config", default="Debug", choices=("Debug", "Release"))
    ap.add_argument("--cmake")
    ap.add_argument("--ninja")
    ap.add_argument("--keep-going", action="store_true", help="build as much as possible (ninja -k 0)")
    ap.add_argument("--gc", default="sgen", choices=("sgen", "boehm"),
                    help="boehm: Unity's bdwgc from ext/bdwgc, compiled into a static-only runtime")
    a = ap.parse_args(argv)
    if a.gc == "boehm" and a.component != "mono":
        sys.exit("--gc applies to --component mono")
    if extra and a.step == "build":
        sys.exit("extra cmake arguments apply at configure; use step 'configure' or 'all'")
    if not SRC.is_dir():
        sys.exit(f"{SRC} is missing; check out dotnet/runtime under ext/runtime")
    env, cmake = qnx_env(a.sdp), tool(a.cmake, "cmake")
    build = a.out / build_name(a.component, a.arch, a.gc, a.config)
    src = SRC if a.component == "mono" else SRC.parent / "native" / "libs"
    env["__CMakeBinDir"] = (build / "out").as_posix()  # src/native/libs installs here
    if not re.fullmatch(r"[A-Za-z0-9:/\\_.-]+", str(build)):
        sys.exit(f"build path {build} has characters CMake/Ninja handle badly")

    def run(args):
        print("+", " ".join(map(str, args)), flush=True)
        if r := subprocess.run(list(map(str, args)), env=env).returncode:
            sys.exit(r)

    common = [cmake, "-S", src, "-B", build, "-G", "Ninja", f"-DCMAKE_MAKE_PROGRAM={tool(a.ninja, 'ninja').as_posix()}",
              f"-DCMAKE_TOOLCHAIN_FILE={(TOOLCHAINS / f'qnx-{a.arch}-gcc.cmake').as_posix()}",
              f"-DCMAKE_BUILD_TYPE={a.config}", f"-DCMAKE_INSTALL_PREFIX={(build / 'out').as_posix()}"]
    if a.step in ("configure", "all"):
        if a.component == "mono":
            gc = ([] if a.gc == "sgen" else
                  ["-DMONO_GC=boehm", f"-DMONO_BDWGC_DIR={(REPO / 'ext' / 'bdwgc').as_posix()}", "-DDISABLE_SHARED_LIBS=1"])
            run([*common, "-DCMAKE_INSTALL_LIBDIR=lib", "-DGC_SUSPEND=coop", "-DSTATIC_COMPONENTS=1",
                 "-DFEATURE_PERFTRACING_PAL_TCP=1", "-DFEATURE_PERFTRACING_DISABLE_DEFAULT_LISTEN_PORT=1", *gc, *extra])
        else:
            # No RPATH: CMake would bake this machine's SDP library folder into the crypto shim; the target finds
            # libcrypto/libssl through LD_LIBRARY_PATH (mono_qnx_run.py stages them next to it).
            run([*common, "-C", (TOOLCHAINS / "qnx-tryrun.cmake").as_posix(), "-DCMAKE_SKIP_RPATH=ON",
                 f"-DCLR_CMAKE_TARGET_ARCH={'x64' if a.arch == 'x86_64' else 'arm64'}", *extra])
    if a.step in ("build", "all"):
        keep = ["--", "-k", "0"] if a.keep_going else []
        if a.component == "mono":
            run([cmake, "--build", build, *keep])
            run([cmake, "--install", build])
            # QNX gives a main thread 512 KB unless the binary's QNT_STACK note says otherwise; .NET code expects
            # Linux's 8 MB (Mono's own threads already get 2 MB). Written as qcc -N does: size, 4 KB pre-allocated
            # (the rest grows on demand; elfnote -S would pre-allocate all of it), not executable.
            run([Path(env["QNX_HOST"]) / "usr" / "bin" / "elfnote", "-nQNX", "-tQNT_STACK", "-Fn", "-m",
                 f"{MAIN_STACK},4k,1", build / "out" / "bin" / "mono-sgen"])
        else:
            run([cmake, "--build", build, "--target", *(lib[3:-3] for _, lib in NATIVE_LIBS), *keep])  # lib<target>.so
            nm = Path(env["QNX_HOST"]) / "usr" / "bin" / f"nto{a.arch}-nm"
            for folder, lib in NATIVE_LIBS:
                check_entrypoints(nm, build / folder / lib, src / folder / "entrypoints.c", env)
            # The QEMU guest image has no OpenSSL: keep copies of the ones the shim linked against (the SDP's) with the
            # build, for mono_qnx_run.py to stage.
            cache = (build / "CMakeCache.txt").read_text(encoding="utf-8", errors="replace")
            linked = re.search(r"^OPENSSL_CRYPTO_LIBRARY:FILEPATH=(.+)$", cache, re.M)
            if not linked:
                sys.exit("CMakeCache.txt has no OPENSSL_CRYPTO_LIBRARY")
            ssl = build / "openssl"
            ssl.mkdir(exist_ok=True)
            for lib in OPENSSL_LIBS:
                shutil.copy2(Path(linked.group(1).strip()).parent / lib, ssl / lib)


def check_entrypoints(nm, lib, entries, env):
    """What src/native/libs/verify-entrypoints.sh checks (it is skipped on Windows hosts): the library exports exactly
    the DllImportEntry names of its entrypoints.c."""
    r = subprocess.run([str(nm), "-D", "--defined-only", str(lib)], capture_output=True, text=True, env=env)
    if r.returncode:
        sys.exit(f"{nm} failed on {lib}:\n{r.stderr}")
    # Libraries linked with a version script (compression) print versioned names: Name@@V1.0.
    exported = {m.group(1) for m in re.finditer(r"^[0-9A-Fa-f]+ T _?(\w+)(?:@@?[\w.]+)?$", r.stdout, re.M)}
    exported -= {"init", "fini", "etext", "btext"}  # C runtime symbols (btext: QNX's start files)
    wanted = set(re.findall(r"^\s+DllImportEntry\((\w+)\)", entries.read_text(encoding="utf-8"), re.M))
    if exported != wanted:
        sys.exit(f"{lib.name} exports do not match {entries}: missing {sorted(wanted - exported)}, "
                 f"extra {sorted(exported - wanted)}")
    print(f"{lib.name}: {len(wanted)} entry points match", flush=True)


if __name__ == "__main__":
    main()
