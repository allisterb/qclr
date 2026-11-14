#!/usr/bin/env python3
"""Run a qflat QNX 8 x86_64 test image under QEMU/KVM on a Linux host, headless, bridged onto the LAN.

Usage: python3 -I qnx_qemu.py {start|stop|status} [--dir DIR] [--bridge br0] [--ram 2G] [--cpus 2]

DIR holds the mkqnximage --type=qemu output copied from the build machine: ifs.bin, disk-qemu.vmdk, disk-qemu and
options (for OPT_MACADDR). The serial console goes to DIR/serial.log and the pid to DIR/qemu.pid.

Mirrors the SDP's mkqnximage qemu/runimage for x86_64, except that it runs detached (-daemonize, no stdio console)
and refuses to start without KVM, since emulated timing is not comparable. Needs qemu-system-x86_64, write access
to /dev/kvm (the kvm group) and a qemu-bridge-helper that allows the bridge (/etc/qemu/bridge.conf).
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


def mac_of(d):
    m = re.search(r"^OPT_MACADDR='([0-9a-f:]{17})'", (d / "options").read_text(), re.M)
    if not m:
        fail(f"no OPT_MACADDR in {d / 'options'}")
    return m.group(1)


def start(a, d):
    if pid_of(d):
        fail(f"already running (pid {pid_of(d)})")
    for f in ("ifs.bin", "disk-qemu.vmdk", "disk-qemu", "options"):
        if not (d / f).is_file():
            fail(f"missing {d / f}")
    if not os.access("/dev/kvm", os.R_OK | os.W_OK):
        fail("no write access to /dev/kvm: add yourself to the kvm group and log in again")
    cmd = ["qemu-system-x86_64", "-enable-kvm", "-cpu", "host", "-smp", str(a.cpus), "-m", a.ram,
           "-drive", f"file={d / 'disk-qemu.vmdk'},if=ide,id=drv0",
           "-netdev", f"bridge,br={a.bridge},id=net0",
           "-device", f"virtio-net-pci,netdev=net0,mac={mac_of(d)}",
           "-object", "rng-random,filename=/dev/urandom,id=rng0", "-device", "virtio-rng-pci,rng=rng0",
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
