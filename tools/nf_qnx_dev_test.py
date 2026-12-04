"""Build and run the I2C, GPIO and Robot HAT test (tests/qnxdev, task 0007) on a QNX target, on nanoCLR and Mono.

Usage: python -I tools/nf_qnx_dev_test.py --host HOST --known-hosts FILE --nanoclr BUILD [--arch x86_64|aarch64]
                                          [--sdp DIR] [--corelib DIR] [--mdp DLL] [--work DIR] [--identity KEY]
                                          [--timeout S] [--gpio] [--bus absent|nack|hat] [--drivers REMOTE_DIR]
                                          [--mono-pack DIR [--mono-libs-pack DIR [--mono-libs-rid RID]]
                                           [--mono-build NAME] [--mono-out DIR]]

Builds QClr.Qnx (src/QClr.Qnx, checking its native contract hash against the fork's), QClr.RobotHat
(src/QClr.RobotHat) and tests/qnxdev/DevTest.cs for nanoCLR as nf_qnx_ipc_test.py does, and the fake Robot HAT
(tools/qnx-i2c/fake_i2c.c) with the SDP's qcc. Copies them, the nanoCLR build and the SDP's libgpio.so.1 to
/tmp/qclr-dev on the target, starts the fake at /dev/qclr-i2c-fake, and runs DevTest on nanoCLR; with --mono-pack
also on Mono (src/QClr.Qnx.Mono, src/QClr.RobotHat.Mono, staged through mono_qnx_run.py --stage-only). Saves each
run's output under --work, prints the "[DEV]" lines, and exits 1 unless every expected check passed.

What the target has decides the expected checks:
  --gpio       a GPIO driver at /dev/io-gpio0 (the Pi): the gpio_* and hat_motor* checks (else gpio_absent);
  --bus        /dev/i2c1: absent (default on x86_64), nack (nothing at 0x14; default on aarch64) or hat (a fitted
               Robot HAT, read-only);
  --drivers    a folder on the target with the BSP's i2c-bcm2711, gpio_hw_bcm2711.so and the SDP's io-gpio and
               libgpio.so.1: starts the I2C and GPIO drivers first if /dev/i2c1 or /dev/io-gpio0 is missing.
"""
import argparse, re, shlex, subprocess, sys
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the import below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import nf_qnx_ipc_test as ipc  # noqa: E402  (its build, MetadataProcessor and staging helpers)
import qnx_procs  # noqa: E402  (stops only this tool's own processes on the target)

REPO = ipc.REPO
HAT_PROJ = REPO / "src" / "QClr.RobotHat" / "QClr.RobotHat.csproj"
HAT_MONO_PROJ = REPO / "src" / "QClr.RobotHat.Mono" / "QClr.RobotHat.Mono.csproj"
TEST = REPO / "tests" / "qnxdev" / "DevTest.cs"
FAKE = REPO / "tools" / "qnx-i2c" / "fake_i2c.c"
REMOTE = "/tmp/qclr-dev"
SDP_LIB = {"x86_64": "x86_64", "aarch64": "aarch64le"}
PATH_ARG = re.compile(r"/[A-Za-z0-9._/-]+")

I2C = {"i2c_open_missing", "i2c_open_bus_number", "i2c_open", "i2c_write_readback", "i2c_write_count",
       "i2c_writeread_counts", "i2c_read_count", "i2c_read_sequence", "i2c_large", "i2c_large_counted",
       "i2c_large_writeread", "i2c_large_read", "i2c_bus_speed", "i2c_bus_speed_refused", "i2c_bus_speed_zero",
       "i2c_threads", "i2c_nack", "i2c_nack_read", "i2c_dispose_twice", "i2c_disposed", "i2c_disposed_calls",
       *(f"i2c_args_{n}" for n in ("path_null", "bus_negative", "address_negative", "address_high", "write_null",
                                   "count_zero", "count_over", "count_max", "read_empty", "writeread_null",
                                   "writeread_count"))}
HAT = {"hat_timer_of", "hat_timer", "hat_pulse_19", "hat_servo", "hat_servo_one_write", "hat_servo_release",
       "hat_servo_pulse_clamp", "hat_servo_timer_high", "hat_adc", "hat_battery", "hat_millivolts", "hat_threads",
       "hat_disposed",
       *(f"hat_args_{n}" for n in ("channel", "counts", "timer", "prescaler", "period", "adc", "servo"))}
GPIO = {"gpio_open_missing", "gpio_bad_pin", "gpio_led", "gpio_pull", "gpio_mode_unchanged",
        "gpio_dispose_twice", "gpio_disposed", "gpio_disposed_set_mode", "hat_motor", "hat_motor_clamp",
        "hat_motor_stop", "hat_motor_writes", *(f"gpio_args_{n}" for n in ("path", "pin", "bank", "mode"))}
BUS = {"absent": {"bus_absent"}, "nack": {"bus_nack", "bus_open_default"},
       "hat": {"hat_real_adc", "bus_open_default"}}


def fail(msg):
    sys.exit(f"nf_qnx_dev_test: {msg}")


def expected(gpio, bus):
    return I2C | HAT | (GPIO if gpio else {"gpio_absent"}) | BUS[bus]


def build(a, work):
    mscorlib = a.corelib / "mscorlib.dll"
    for f in (mscorlib, a.corelib / "mscorlib.pe", a.mdp, ipc.QNX_PROJ, ipc.NATIVE_TABLE, HAT_PROJ, TEST, FAKE):
        if not f.is_file():
            fail(f"missing {f}")

    lib = work / "qnx"
    r = ipc.run_tool(["dotnet", "build", ipc.QNX_PROJ, "-nologo", "-v", "q", "-c", "Release",
                      f"-p:NfMscorlib={mscorlib}", "-o", lib], REPO)
    if r.returncode:
        fail(f"QClr.Qnx did not compile: {r.stdout.strip()[-800:]}")
    out = ipc.mdp(a, work, lib / "QClr.Qnx.dll", lib / "QClr.Qnx.pe", {"mscorlib": mscorlib},
                  ["-generateskeleton", lib / "stubs", "QClr_Qnx", "QClr.Qnx", "true"])
    hash_pe = re.search(r"Native contract hash: (0x[0-9A-Fa-f]{8})", out)
    hash_fork = re.search(r'"QClr\.Qnx",\s*(0x[0-9A-Fa-f]{8})', ipc.NATIVE_TABLE.read_text(encoding="utf-8-sig"))
    if not hash_pe or not hash_fork or hash_pe[1].upper() != hash_fork[1].upper():
        fail(f"QClr.Qnx contract hash {hash_pe and hash_pe[1]} does not match the fork's "
                 f"{hash_fork and hash_fork[1]}; regenerate the native stubs (-generateskeleton)")

    hat = work / "robothat"
    r = ipc.run_tool(["dotnet", "build", HAT_PROJ, "-nologo", "-v", "q", "-c", "Release", f"-p:NfMscorlib={mscorlib}",
                      f"-p:QClrQnx={lib / 'QClr.Qnx.dll'}", "-o", hat], REPO)
    if r.returncode:
        fail(f"QClr.RobotHat did not compile: {r.stdout.strip()[-800:]}")
    refs = {"mscorlib": mscorlib, "QClr.Qnx": lib / "QClr.Qnx.dll"}
    ipc.mdp(a, work, hat / "QClr.RobotHat.dll", hat / "QClr.RobotHat.pe", refs)
    refs["QClr.RobotHat"] = hat / "QClr.RobotHat.dll"
    dll = ipc.build_program(work, "devtest", TEST, refs)
    pe = work / "devtest" / "devtest.pe"
    ipc.mdp(a, work, dll, pe, refs)
    pes = [a.corelib / "mscorlib.pe", lib / "QClr.Qnx.pe", hat / "QClr.RobotHat.pe", pe]

    if a.mono_pack:
        mono_lib = work / "robothat-mono"
        r = ipc.run_tool(["dotnet", "build", HAT_MONO_PROJ, "-nologo", "-v", "q", "-c", "Release", "-o", mono_lib],
                         REPO)
        if r.returncode:
            fail(f"QClr.RobotHat for Mono did not compile: {r.stdout.strip()[-800:]}")
        libs = [mono_lib / "QClr.Qnx.dll", mono_lib / "QClr.RobotHat.dll"]
        a.mono_files = [ipc.build_program(work, "devtest", TEST, {p.stem: p for p in libs}, mono=True), *libs]

    env, qcc = ipc.qnx_env(a.sdp)
    fake = work / "fake_i2c"
    r = ipc.run_tool([qcc, f"-V{ipc.QCC_TARGET[a.arch]}", "-O2", "-Wall", "-o", fake, FAKE], work, env)
    if r.returncode or not fake.is_file():
        fail(f"qcc failed: {(r.stdout + r.stderr).strip()[-800:]}")
    libgpio = Path(env["QNX_TARGET"]) / SDP_LIB[a.arch] / "lib" / "libgpio.so.1"
    if not libgpio.is_file():
        fail(f"missing {libgpio}")
    return pes, fake, libgpio


def scenario(a, runtime):
    """The target-side script: drivers (--drivers), the fake HAT, then DevTest on one runtime."""
    t = int(a.timeout)
    drivers = ""
    if a.drivers:
        d = shlex.quote(a.drivers)
        drivers = f"""[ -e /dev/i2c1 ] || {d}/i2c-bcm2711 -p0xfe804000 --b100000 --u1 < /dev/null > /dev/null 2>&1
[ -e /dev/io-gpio0 ] || LD_LIBRARY_PATH={d} {d}/io-gpio -d {d}/gpio_hw_bcm2711.so -p 0xFE200000 < /dev/null > /dev/null 2>&1
i=0; while [ ! -e /dev/i2c1 -o ! -e /dev/io-gpio0 ] && [ $i -lt 10 ]; do sleep 1; i=$((i + 1)); done
"""
    if runtime == "mono":
        # libgpio.so.1 is in REMOTE/lib.
        env = ipc.MONO_ENV.replace("LD_LIBRARY_PATH=.", f"LD_LIBRARY_PATH=.:{REMOTE}/lib")
        if env == ipc.MONO_ENV:
            fail("nf_qnx_ipc_test.MONO_ENV no longer sets LD_LIBRARY_PATH=.")
        run = f"(cd {ipc.MONO_REMOTE}/lib && timeout -s KILL {t} env {env} ../mono-sgen devtest.dll)"
    else:
        run = (f"timeout -s KILL {t} env LD_LIBRARY_PATH=lib NANOCLR_HEAP_SIZE={16 << 20} ./{ipc.RUNNER} "
               "mscorlib.pe QClr.Qnx.pe QClr.RobotHat.pe devtest.pe")
    return f"""cd {shlex.quote(REMOTE)} || exit 1
chmod +x ./{ipc.RUNNER} ./fake_i2c {f"{ipc.MONO_REMOTE}/mono-sgen" if runtime == "mono" else ""}
{drivers}{qnx_procs.kill_from("KILL", REMOTE)}
./fake_i2c > fake.txt 2>&1 &
FAKE=$!
i=0; while [ ! -e /dev/qclr-i2c-fake ] && [ $i -lt 10 ]; do sleep 1; i=$((i + 1)); done
[ -e /dev/qclr-i2c-fake ] || echo "[DEV] check name=fake_started pass=0"
{run} > test.txt 2>&1
echo "[exit $?]"
kill $FAKE
cat test.txt fake.txt
"""


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", required=True, type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--nanoclr", required=True)
    ap.add_argument("--arch", default="x86_64", choices=tuple(ipc.QCC_TARGET))
    ap.add_argument("--sdp", type=Path)
    ap.add_argument("--corelib", type=Path, default=ipc.DEFAULT_CORELIB)
    ap.add_argument("--mdp", type=Path, default=ipc.DEFAULT_MDP)
    ap.add_argument("--work", type=Path, default=Path.home() / "AppData" / "Local" / "Temp" / "qclr-dev")
    ap.add_argument("--timeout", type=int, default=300)
    ap.add_argument("--gpio", action="store_true", help="the target has a GPIO driver at /dev/io-gpio0")
    ap.add_argument("--bus", choices=tuple(BUS), help="what /dev/i2c1 has (default: absent on x86_64, nack on aarch64)")
    ap.add_argument("--drivers", help="folder on the target with the BSP's I2C and GPIO drivers, started if missing")
    ap.add_argument("--mono-pack", type=Path, help="extracted Mono runtime pack: also runs DevTest on Mono")
    ap.add_argument("--mono-libs-pack", type=Path, help="mono_qnx_run.py --libs-pack")
    ap.add_argument("--mono-libs-rid", choices=("linux-x64", "linux-arm64"), help="mono_qnx_run.py --libs-rid")
    ap.add_argument("--mono-build", help="Mono build folder under --mono-out (default mono-qnx-<arch>-release)")
    ap.add_argument("--mono-out", type=Path, default=Path("D:/qflat-runtime-build"))
    a = ap.parse_args()
    a.bus = a.bus or ("nack" if a.arch == "aarch64" else "absent")
    if (a.mono_libs_pack or a.mono_build) and not a.mono_pack:
        fail("--mono-libs-pack and --mono-build need --mono-pack")
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):
        fail("--host: a host name or address")
    if a.drivers and not PATH_ARG.fullmatch(a.drivers):
        fail("--drivers: an absolute path of letters, digits, '.', '_', '-' and '/'")
    if not 30 <= a.timeout <= 3600:
        fail("--timeout: 30-3600")
    work = a.work.resolve()
    if work == REPO or REPO in work.parents:
        fail("--work must be outside the repository")
    build_dir = ipc.BUILDS / a.nanoclr if ipc.NAME.fullmatch(a.nanoclr) else Path(a.nanoclr)
    runner, lib = build_dir / "bin" / ipc.RUNNER, build_dir / "lib" / "nanoFramework.nanoCLR.so"
    if not runner.is_file() or not lib.is_file():
        fail(f"{build_dir} has no bin/{ipc.RUNNER} and lib/nanoFramework.nanoCLR.so")

    a.mono_files = []
    pes, fake, libgpio = build(a, work)
    print("built: " + ", ".join(f"{p.name} ({p.stat().st_size} bytes)" for p in [*pes, fake, *a.mono_files]),
          flush=True)
    if a.mono_pack:
        ipc.stage_mono(a)

    ssh = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o",
           "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
    target = "root" + "@" + a.host
    remote = shlex.quote(REMOTE)
    if subprocess.run(["ssh", *ssh, target, f"rm -rf {remote} && mkdir -p {remote}/lib"], timeout=60).returncode:
        fail("cannot create the remote folder")
    for files, dest in (([runner], REMOTE), ([lib, libgpio], f"{REMOTE}/lib"), ([*pes, fake], REMOTE)):
        # One file at a time from its own folder: scp reads the "D:" of a Windows path as a host.
        for f in files:
            if subprocess.run(["scp", "-q", *ssh, f.name, f"{target}:{dest}/"], cwd=f.parent, timeout=300).returncode:
                fail(f"scp of {f} failed")

    ok = True
    want = expected(a.gpio, a.bus)
    for runtime in ("nanoclr", "mono") if a.mono_pack else ("nanoclr",):
        script = work / f"run-{runtime}.sh"
        script.write_bytes(scenario(a, runtime).encode("utf-8"))
        if subprocess.run(["scp", "-q", *ssh, script.name, f"{target}:{REMOTE}/run.sh"], cwd=work,
                          timeout=60).returncode:
            fail("scp of the scenario failed")
        print(f"+ {runtime}: sh {REMOTE}/run.sh", flush=True)
        try:
            r = subprocess.run(["ssh", *ssh, target, f"sh {remote}/run.sh 2>&1"], capture_output=True, text=True,
                               encoding="utf-8", errors="replace", timeout=a.timeout + 120)
            text = r.stdout + r.stderr
        except subprocess.TimeoutExpired as e:
            text = (e.stdout or b"").decode("utf-8", "replace") if isinstance(e.stdout, bytes) else (e.stdout or "")
            text += "\n[DEV] check name=ssh_timeout pass=0\n"
            # this test's processes only (the runner, fake_i2c, mono-sgen), by their folders: never by name
            folders = (REMOTE, ipc.MONO_REMOTE) if runtime == "mono" else (REMOTE,)
            subprocess.run(["ssh", *ssh, target, qnx_procs.kill_from("KILL", *folders)], timeout=60)
        (work / f"output-{runtime}.txt").write_text(text, encoding="utf-8")
        print("\n".join(l for l in text.splitlines()
                        if l.startswith(("[DEV] check", "[DEV] measure", "[DEV] summary", "[exit"))))
        checks = re.findall(r"^\[DEV\] check name=(\S+) pass=(\d)", text, re.M)
        failed = [n for n, p in checks if p != "1"]
        missing = sorted(want - {n for n, _ in checks})
        extra = sorted({n for n, _ in checks} - want - set(failed))
        summary = re.search(r"^\[DEV\] summary pass=(\d+) fail=(\d+)", text, re.M)
        run_ok = not failed and not missing and not extra and summary is not None and summary[2] == "0" \
            and "[exit 0]" in text
        print(f"{runtime}: {len(checks)} checks, {len(failed)} failed{': ' + ' '.join(failed) if failed else ''}"
              f"{', missing: ' + ' '.join(missing) if missing else ''}"
              f"{', unexpected: ' + ' '.join(extra) if extra else ''}{'' if summary else ', no summary'}; "
              f"output: {work / f'output-{runtime}.txt'}", flush=True)
        ok = ok and run_ok
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
