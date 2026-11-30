"""Check nanoCLR's decimal-to-double parser (NanoClr_StrToDouble) on a QNX target against correctly rounded results.

Usage: python -I tools/nf_strtod_test.py --host HOST --known-hosts FILE [--arch x86_64|aarch64] [--sdp DIR]
                                         [--identity KEY] [--work DIR] [--n N] [--seed S]

QNX 8 libc strtod misrounds (about half of all 17-digit strings, +inf for DBL_MAX's string, stale-stack dependence on
x86_64), so on QNX nanoCLR's Convert.NativeToDouble uses the fork's ext/nf-interpreter/src/CLR/Include/
nanoCLR_StrToDouble.h. This builds tools/qnx-strtod/strtod_probe.c, which includes that header, twice with the SDP's
qcc: as shipped, and with QCLR_BAD_GUESS (a deliberately wrong first guess, so decimal parses take the stepping loop
and, when it does not converge, bisection; hex, inf and nan, which the header leaves to strtold, are then checked for
end pointers only).
Generates a corpus of --n x about 20 strings (seeded): round-trip and short forms, exact halfway points and strings
just either side of them at 17-60 digits, 1000-digit ties past the 800 kept digits, subnormals, and grammar cases
(signs, whitespace, missing exponent digits, hex, inf, nan). Runs both probes in /tmp/qclr-strtod over SSH and
compares every result with Python's float()/float.fromhex(), which round correctly, and every end pointer with libc
strtod's. Prints libc strtod's own error count for reference. Exits 1 on any wrong value or end pointer.
"""
import argparse, os, random, re, shlex, struct, subprocess, sys
from collections import Counter
from decimal import Decimal, getcontext
from math import copysign, inf, isnan, nextafter
from pathlib import Path

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import nf_qnx_ipc_test as ipc  # noqa: E402  (qnx_env)

REPO = ipc.REPO
PROBE = REPO / "tools" / "qnx-strtod" / "strtod_probe.c"
INCLUDE = REPO / "ext" / "nf-interpreter" / "src" / "CLR" / "Include"
REMOTE = "/tmp/qclr-strtod"
VARIANT = {"x86_64": "gcc_ntox86_64", "aarch64": "gcc_ntoaarch64le"}
WS = r"[ \t\n\v\f\r]*"
HEX = re.compile(WS + r"([+-]?0[xX](?:[0-9a-fA-F]+\.?[0-9a-fA-F]*|\.[0-9a-fA-F]+)(?:[pP][+-]?\d+)?)")
SPECIAL = re.compile(WS + r"([+-]?(?:infinity|inf|nan(?:\([0-9A-Za-z_]*\))?))", re.I)
DEC = re.compile(WS + r"([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)")
GRAMMAR = [
    " 1.5", "\t+1.5", "-0", "1e", "1e+", "1.5x", ".5", "5.", "0x1p3", "-0x1.8p-2", "0x", "inf", "-INF", "nan",
    "infinity", "nan(123)", "-nan()", "infinit", "0x1p2000", "-0x1.fffffffffffff8p1023", "00000123.4500e-2",
    "1E+05", "0.0000000000000000000000000001", "1e-324000", "1e999999999",
    "0e999999", "123abc", "-.5e-3", "+.e5", "1..2", "1e5.5", "  -0.0", "0.", "0000", "1.7976931348623157E+308",
    "-1.7976931348623157E+308", "1.7976931348623158e308", "1.7976931348623159e308", "2e308",
    "4.9406564584124654E-324", "2.4703282292062327e-324", "2.4703282292062328e-324",
    "2.4703282292062327208828439643411068618252990130716238221279284125033775364e-324", "62.501", "6250100e-5",
    "9007199254740993", "1" + "0" * 400 + "e-400", "0." + "0" * 340 + "5e340", "1" + "0" * 309, "1" + "0" * 308]


def fail(msg):
    sys.exit(f"nf_strtod_test: {msg}")


def corpus(n, seed):
    rng = random.Random(seed)
    getcontext().prec = 1500

    def rnd_double(lo=1, hi=2046):
        return struct.unpack("<d", struct.pack("<Q", (rng.randint(lo, hi) << 52) | rng.getrandbits(52)))[0]

    def sig(d, k):  # d to k significant digits, truncated
        return format(d.quantize(Decimal(1).scaleb(d.adjusted() - k + 1), rounding="ROUND_DOWN"), "E")

    def pad(s, k, last):  # s's mantissa padded with zeros to k significant digits, the last one `last`
        mant, exp = s.split("E")
        have = len(mant.replace(".", "").replace("-", ""))
        return mant + ("" if "." in mant else ".") + "0" * (k - have - 1) + last + "E" + exp

    out = [("grammar", s) for s in GRAMMAR]
    # the exact overflow tie (DBL_MAX to 2^1024: rounds to inf) and underflow tie (0 to 2^-1074: rounds to 0), and
    # integers or 1000-digit strings just either side of them
    over, under = (2 ** 54 - 1) * 2 ** 970, format(Decimal(1) / Decimal(2 ** 1075), "E")
    out += [("edge-tie", str(over)), ("edge-tie", str(over - 1)), ("edge-tie", str(over + 1)), ("edge-tie", under),
            ("edge-tie", pad(under, 1000, "1"))]
    for _ in range(n):
        x = rnd_double()
        out += [("repr", repr(x)), ("17e", "%.17e" % x), ("15g", "%.15g" % x), ("negative", repr(-x)),
                ("short", f"{rng.randint(1, 999999)}e{rng.randint(-330, 310)}"),
                ("fixed", f"{rng.randint(0, 99999)}.{rng.randint(0, 999999):06d}")]
    for _ in range(n):
        x = rnd_double(1, 2045) if rng.random() < .85 else rnd_double(0, 40)
        m = (Decimal(x) + Decimal(nextafter(x, inf))) / 2
        out.append(("halfway", format(m, "E")))
        for k in (17, 19, 20, 25, 40, 60):
            out.append(("near-halfway", sig(m, k)))
            out.append(("near-halfway", format(Decimal(sig(m, k)) + Decimal(1).scaleb(m.adjusted() - k + 1), "E")))
        if rng.random() < .2:  # past the 800 kept digits: a tie, and a nonzero digit just above it
            out += [("long-tie", pad(format(m, "E"), 1000, "0")), ("long-sticky", pad(format(m, "E"), 1000, "1"))]
    for _ in range(n // 3):
        x = rnd_double(0, 0) or 5e-324
        out += [("subnormal", repr(x)), ("subnormal", "%.17e" % x)]
    return out


def reference(s):
    """(bits or None for nan, end offset, decimal?) as C strtod should give them."""
    for rx, conv in ((HEX, float.fromhex), (SPECIAL, float), (DEC, float)):
        m = rx.match(s)
        if m:
            text = m.group(1)
            if text.lower().lstrip("+-").startswith("nan"):  # also C99's nan(n-char-sequence), which float() rejects
                return None, m.end(), False
            try:
                d = conv(text)
            except OverflowError:  # float.fromhex past DBL_MAX; C gives inf
                d = copysign(inf, -1 if text.startswith("-") else 1)
            return (None if isnan(d) else struct.unpack("<Q", struct.pack("<d", d))[0]), m.end(), rx is DEC
    return 0, 0, False


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", type=Path, required=True)
    ap.add_argument("--arch", default="x86_64", choices=VARIANT)
    ap.add_argument("--sdp", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--work", type=Path, default=Path.home() / "AppData" / "Local" / "Temp" / "qclr-strtod")
    ap.add_argument("--n", type=int, default=3000)
    ap.add_argument("--seed", type=int, default=1)
    a = ap.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9.-]+", a.host):  # a ":" or "@" would change the scp destination
        fail("--host: a host name or address")
    a.work = a.work.resolve()
    if a.work == REPO or REPO in a.work.parents:
        fail("--work must be outside the repository")

    env, qcc = ipc.qnx_env(a.sdp)
    a.work.mkdir(parents=True, exist_ok=True)
    cases = corpus(a.n, a.seed)
    (a.work / "corpus.txt").write_text("".join(s + "\n" for _, s in cases), encoding="ascii", newline="\n")
    refs = [reference(s) for _, s in cases]
    probes = {"guess": "strtod_probe", "bad-guess": "strtod_probe_bad"}
    for mode, exe in probes.items():
        r = subprocess.run([str(qcc), f"-V{VARIANT[a.arch]}", "-O2", "-Wall", "-Wextra", f"-I{INCLUDE}",
                            *(["-DQCLR_BAD_GUESS"] if mode == "bad-guess" else []), "-o", exe, str(PROBE)],
                           cwd=a.work, env=env, capture_output=True, text=True)
        if r.returncode or r.stderr.strip():
            fail(f"qcc ({mode}): {(r.stdout + r.stderr).strip()[-800:]}")
    print(f"{len(cases)} strings (seed {a.seed}), longest {max(len(s) for _, s in cases)}", flush=True)

    ssh = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o",
           "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
    target = "root" + "@" + a.host
    remote = shlex.quote(REMOTE)
    if subprocess.run(["ssh", *ssh, target, f"rm -rf {remote} && mkdir -p {remote}"], timeout=60).returncode:
        fail("cannot create the remote folder")
    for f in ["corpus.txt", *probes.values()]:  # relative names: scp reads a Windows "D:" as a host
        if subprocess.run(["scp", "-q", *ssh, f, f"{target}:{REMOTE}/"], cwd=a.work, timeout=300).returncode:
            fail(f"scp of {f} failed")

    ok = True
    for mode, exe in probes.items():
        r = subprocess.run(["ssh", *ssh, target, f"chmod +x {remote}/{exe} && {remote}/{exe} {remote}/corpus.txt"],
                           capture_output=True, text=True, timeout=1800, stdin=subprocess.DEVNULL)
        (a.work / f"{a.arch}-{mode}.txt").write_text(r.stdout, encoding="ascii")
        lines = r.stdout.splitlines()
        if r.returncode or len(lines) != len(cases):
            fail(f"{mode} probe: exit {r.returncode}, {len(lines)} of {len(cases)} lines; {r.stderr.strip()[-400:]}")
        wrong, libc_wrong, ends, examples = Counter(), 0, 0, []
        for line in lines:
            no, bits, end, libc_bits, libc_end = line.split()
            i = int(no) - 1
            (cat, s), (want, want_end, decimal) = cases[i], refs[i]
            got, libc = int(bits, 16), int(libc_bits, 16)
            right = (got & 0x7FFFFFFFFFFFFFFF) > 0x7FF0000000000000 if want is None else got == want
            libc_wrong += not ((libc & 0x7FFFFFFFFFFFFFFF) > 0x7FF0000000000000 if want is None else libc == want)
            if mode == "bad-guess" and not decimal:
                right = True  # hex, inf and nan are strtold's (the guess's) alone
            if not right:
                wrong[cat] += 1
            if int(end) != want_end or end != libc_end:
                ends += 1
            if (not right or int(end) != want_end or end != libc_end) and len(examples) < 10:
                shown = "nan" if want is None else f"{want:016X}"
                examples.append(f"    {cat} {s[:60]!r}: {bits} end {end} (want {shown} end {want_end}; "
                                f"libc end {libc_end})")
        bad = sum(wrong.values())
        ok &= not bad and not ends
        print(f"{a.arch} {mode}: {len(lines)} parsed, {bad} wrong"
              + (" (" + ", ".join(f"{c} {k}" for c, k in sorted(wrong.items())) + ")" if bad else "")
              + f", {ends} end-pointer differences; libc strtod wrong on {libc_wrong}")
        if examples:
            print("\n".join(examples))
    subprocess.run(["ssh", *ssh, target, f"rm -rf {remote}"], timeout=60)
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
