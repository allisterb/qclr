#!/usr/bin/env python3
"""Run a qflat QNX 8 test image under QEMU on a Linux host, headless, bridged onto the LAN.

Usage: python3 -I qnx_qemu.py {start|stop|status} [--dir DIR] [--bridge br0] [--ram 2G] [--cpus 2]

DIR holds the mkqnximage --type=qemu output copied from the build machine: ifs.bin, disk-qemu.vmdk, disk-qemu and
options (for OPT_MACADDR and OPT_ARCH). The serial console goes to DIR/serial.log and the pid to DIR/qemu.pid.

Mirrors the SDP's mkqnximage qemu/runimage, except that it runs detached (-daemonize, no stdio console).
- x86_64 images run under KVM, and it refuses to start without it, since emulated timing is not comparable.
- aarch64le images run emulated (TCG) with runimage's ARMv8.0 preset (-machine virt-4.2 -cpu cortex-a57, like
  the Pi 4's A72): for correctness, never timing. The image needs startup-qemu-virt (package
  com.qnx.qnx800.target.qemuvirt) and the devb-virtio disk driver (com.qnx.qnx800.target.driver.virtio.devb) in the
  SDP; without the driver the kernel boots but mounts nothing. runimage's QVM and IPL variants are not supported.
Needs qemu-system-x86_64 or -aarch64, write access to /dev/kvm (the kvm group) for x86_64, and a qemu-bridge-helper
that allows the bridge (/etc/qemu/bridge.conf).
"""
import argparse, os, re, signal, subprocess, sys, time
from pathlib import Path


def fail(msg):
    sys.exit(f"error: {msg}")


def pid_of(d):
    try:
        pid = int((d / "qemu.pid").read_text().strip())
        os.kill(pid, 0)
        return pid
    except (OSError, ValueError):
        return None


def option(d, name, pattern):
    m = re.search(rf"^OPT_{name}='({pattern})'", (d / "options").read_text(), re.M)
    if not m:
        fail(f"no OPT_{name} in {d / 'options'}")
    return m.group(1)


def machine(a, d, mac):
    """qemu binary and the architecture-specific arguments, as runimage gives them."""
    rng = ["-object", "rng-random,filename=/dev/urandom,id=rng0"]
    net = ["-netdev", f"bridge,br={a.bridge},id=net0"]
    if option(d, "ARCH", r"x86_64|aarch64le") == "x86_64":
        if not os.access("/dev/kvm", os.R_OK | os.W_OK):
            fail("no write access to /dev/kvm: add yourself to the kvm group and log in again")
        return ["qemu-system-x86_64", "-enable-kvm", "-cpu", "host",
                "-drive", f"file={d / 'disk-qemu.vmdk'},if=ide,id=drv0",
                *net, "-device", f"virtio-net-pci,netdev=net0,mac={mac}", *rng, "-device", "virtio-rng-pci,rng=rng0"]
    if option(d, "AARCH64_VERSION", r"[0-9.]+") != "8":
        fail("only --aarch64-version=8 images are supported (virt-4.2, cortex-a57; older QEMU has no virt-7.2)")
    if option(d, "QVM", r"yes|no") == "yes" or (d / "ipl-armv8_fm-ifs").exists():
        fail("QVM and IPL images are not supported")
    return ["qemu-system-aarch64", "-machine", "virt-4.2", "-cpu", "cortex-a57",
            "-drive", f"file={d / 'disk-qemu.vmdk'},if=none,id=drv0", "-device", "virtio-blk-device,drive=drv0",
            *net, "-device", f"virtio-net-device,netdev=net0,mac={mac}", *rng, "-device", "virtio-rng-device,rng=rng0"]


def start(a, d):
    if pid_of(d):
        fail(f"already running (pid {pid_of(d)})")
    for f in ("ifs.bin", "disk-qemu.vmdk", "disk-qemu", "options"):
        if not (d / f).is_file():
            fail(f"missing {d / f}")
    qemu, *args = machine(a, d, option(d, "MACADDR", r"[0-9a-f:]{17}"))
    cmd = [qemu, *args, "-smp", str(a.cpus), "-m", a.ram,
           "-kernel", str(d / "ifs.bin"),
           "-display", "none", "-monitor", "none", "-serial", f"file:{d / 'serial.log'}",
           "-pidfile", str(d / "qemu.pid"), "-daemonize"]
    print(" ".join(cmd))
    r = subprocess.run(cmd)
    if r.returncode != 0:
        fail(f"qemu exited {r.returncode}")
    print(f"started, pid {pid_of(d)}; console: {d / 'serial.log'}")


def stop(d):
    pid = pid_of(d)
    if not pid:
        print("not running")
        return
    # A hard power-off, like VMware's Power Off: shut the guest down first (ssh ... 'shutdown -b') if it matters.
    os.kill(pid, signal.SIGTERM)
    for _ in range(50):
        if not pid_of(d):
            print("stopped")
            return
        time.sleep(0.1)
    fail(f"pid {pid} did not exit")


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("action", choices=["start", "stop", "status"])
    p.add_argument("--dir", type=Path, default=Path.home() / "qflat-qemu")
    p.add_argument("--bridge", default="br0")
    p.add_argument("--ram", default="2G")
    p.add_argument("--cpus", type=int, default=2)
    a = p.parse_args()
    d = a.dir.resolve()
    if a.action == "start":
        start(a, d)
    elif a.action == "stop":
        stop(d)
    else:
        pid = pid_of(d)
        print(f"running, pid {pid}" if pid else "not running")


if __name__ == "__main__":
    main()
