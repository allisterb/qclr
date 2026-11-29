"""Stage QNX's ONNX Runtime port on a QNX target: verify the apk packages, take the library closure of
libonnxruntime.so, and copy it (plus a model folder) to the target over SSH.

Usage: python -I tools/ort_qnx_stage.py --apks DIR --key FILE --index APKINDEX.tar.gz [--index ...]
                                        --arch x86_64|aarch64 --sdp DIR
                                        [--host HOST --known-hosts FILE [--identity KEY]] [--model DIR]
                                        [--stage DIR] [--remote DIR]

--apks holds the packages from https://repo.oss.qnx.com and the manifest.json written when they were fetched (file,
url, size, sha256, licence; task 0008). --key is QNX's qnxosd.rsa.pub, pinned here by SHA-256. Each --index (the
signed APKINDEX.tar.gz of a repository the packages came from) must carry a valid signature. Each package must:
match its manifest SHA-256; carry a valid .SIGN.RSA.qnxosd.rsa.pub signature over its control section (RSA/SHA-1,
checked in pure Python); be the package its file name says (.PKGINFO pkgname-pkgver) with the control hash a signed
index lists for it; and match its .PKGINFO datahash. Package member names, link targets and NEEDED entries must be
plain file names.

The usr/lib files are unpacked, and the NEEDED closure of libonnxruntime.so.1.24.4 (read with the SDP's readelf) is
copied into --stage (default <apks>/../stage-<arch>), with links.json listing the soname links and the system
libraries it needs. With --host, the system libraries the target lacks (e.g. libcatalog.so.1 on our Pi image) are
added from the SDP's target folder, the stage goes to <remote>/lib (default /data/qflat-ort; a folder this tool made,
marked by .qflat-ort-stage), the links and libonnxruntime.so are made there, and --model (a folder of .onnx and test
data) goes to <remote>/model/<name>. Nothing is downloaded.
"""
import argparse, base64, hashlib, io, json, platform, re, shlex, shutil, subprocess, sys, tarfile, tempfile, zlib
from pathlib import Path

ROOT_LIB = "libonnxruntime.so.1.24.4"
SIGN_NAME = ".SIGN.RSA.qnxosd.rsa.pub"
# SHA-256 of the key's DER SubjectPublicKeyInfo (repo.oss.qnx.com/keys/qnxosd.rsa.pub, 2025-12-09; 4096-bit).
KEY_SHA256 = "24ffd383fc055ac93094adf163b3b1894db2a5fe9338370e5929284691b6a5f7"
STAGE_MARK = ".qflat-ort-stage"
SHA1_DIGEST_INFO = bytes.fromhex("3021300906052b0e03021a05000414")
TARGET_LIB_DIRS = ("/proc/boot", "/lib", "/usr/lib")
PLAIN = re.compile(r"[A-Za-z0-9_+][A-Za-z0-9_+.-]*(?<!\.)")
WINDOWS_DEVICE = re.compile(r"(con|prn|aux|nul|com[0-9]|lpt[0-9])(\..*)?", re.IGNORECASE)


def fail(msg):
    sys.exit(f"ort_qnx_stage: {msg}")


def plain(name, what):
    """A name from a package or an ELF file, which must be a plain file name: no separators, drives, dot paths,
    trailing dot or Windows device name (the unpack runs on Windows too)."""
    if not PLAIN.fullmatch(name) or WINDOWS_DEVICE.fullmatch(name):
        fail(f"{what}: not a plain file name: {name!r}")
    return name


# --- RSA PKCS#1 v1.5 / SHA-1 signature check (apk's .SIGN.RSA.*) ---

def der(data, pos, tag):
    """The DER element with <tag> at pos: (content start, content end)."""
    if pos + 2 > len(data) or data[pos] != tag:
        fail("key: unexpected DER structure")
    n, pos = data[pos + 1], pos + 2
    if n & 0x80:
        k = n & 0x7F
        n, pos = int.from_bytes(data[pos:pos + k], "big"), pos + k
    if pos + n > len(data):
        fail("key: DER element runs past the end")
    return pos, pos + n


def rsa_public_key(pem):
    try:
        text = pem.decode("ascii")
        body = "".join(l.strip() for l in text.splitlines() if l.strip() and not l.startswith("-----"))
        spki = base64.b64decode(body, validate=True)
    except ValueError:  # UnicodeDecodeError and binascii.Error are both ValueErrors
        fail("the key is not a PEM public key")
    if hashlib.sha256(spki).hexdigest() != KEY_SHA256:
        fail("the key is not the pinned qnxosd.rsa.pub")
    s, _ = der(spki, 0, 0x30)               # SubjectPublicKeyInfo
    _, alg_end = der(spki, s, 0x30)         # AlgorithmIdentifier
    b, _ = der(spki, alg_end, 0x03)         # BIT STRING (then the unused-bits byte)
    k, _ = der(spki, b + 1, 0x30)           # RSAPublicKey
    ns, ne = der(spki, k, 0x02)
    es, ee = der(spki, ne, 0x02)
    n, e = int.from_bytes(spki[ns:ne], "big"), int.from_bytes(spki[es:ee], "big")
    if n.bit_length() < 2048 or e < 3:
        fail("key: too weak")
    return n, e


def rsa_sha1_valid(key, signature, message):
    n, e = key
    size = (n.bit_length() + 7) // 8
    if len(signature) != size:
        return False
    em = pow(int.from_bytes(signature, "big"), e, n).to_bytes(size, "big")
    tail = SHA1_DIGEST_INFO + hashlib.sha1(message).digest()
    return em == b"\x00\x01" + b"\xff" * (size - 3 - len(tail)) + b"\x00" + tail


# --- apk v2 files: signature stream, then control (or index) stream(s) ---

def gzip_streams(data):
    out, pos = [], 0
    while pos < len(data):
        d = zlib.decompressobj(31)
        d.decompress(data[pos:])
        end = len(data) - len(d.unused_data)
        out.append(data[pos:end])
        pos = end
    return out


def signed(streams, key, what):
    sig = tarfile.open(fileobj=io.BytesIO(zlib.decompress(streams[0], 31)))
    names = sig.getnames()
    if names != [SIGN_NAME] or not rsa_sha1_valid(key, sig.extractfile(SIGN_NAME).read(), streams[1]):
        fail(f"{what}: bad signature ({names})")


def index_controls(paths, key):
    """{(name, version): control hash} from signed APKINDEX files (the index signature covers its second stream)."""
    out = {}
    for p in paths:
        s = gzip_streams(p.read_bytes())
        if len(s) != 2:
            fail(f"{p}: {len(s)} gzip streams")
        signed(s, key, str(p))
        text = tarfile.open(fileobj=io.BytesIO(zlib.decompress(s[1], 31))).extractfile("APKINDEX").read().decode()
        for block in text.strip().split("\n\n"):
            rec = {l[0]: l[2:] for l in block.splitlines() if len(l) > 2 and l[1] == ":"}
            if {"P", "V", "C"} <= rec.keys():
                out.setdefault((rec["P"], rec["V"]), set()).add(rec["C"])
    return out


def verified_data_tar(path, entry, key, controls):
    """The data tar of a package, after checking it against the manifest, its signature, the indexes and its datahash."""
    data = path.read_bytes()
    if hashlib.sha256(data).hexdigest() != entry["sha256"] or len(data) != entry["size"]:
        fail(f"{path.name}: does not match manifest.json")
    s = gzip_streams(data)
    if len(s) < 3:
        fail(f"{path.name}: {len(s)} gzip streams")
    signed(s, key, path.name)
    info = tarfile.open(fileobj=io.BytesIO(zlib.decompress(s[1], 31))).extractfile(".PKGINFO").read().decode()
    fields = {}
    for l in info.splitlines():
        k, eq, v = l.partition(" = ")
        if eq:
            fields.setdefault(k, []).append(v)
    name, version = fields.get("pkgname", [""]), fields.get("pkgver", [""])
    if len(name) != 1 or len(version) != 1 or f"{name[0]}-{version[0]}.apk" != entry["file"]:
        fail(f"{path.name}: .PKGINFO says {name}-{version}")
    control = "Q1" + base64.b64encode(hashlib.sha1(s[1]).digest()).decode()
    if control not in controls.get((name[0], version[0]), ()):
        fail(f"{path.name}: control hash {control} is not in a signed index")
    if fields.get("datahash") != [hashlib.sha256(b"".join(s[2:])).hexdigest()]:
        fail(f"{path.name}: data does not match its datahash")
    return tarfile.open(fileobj=io.BytesIO(zlib.decompress(b"".join(s[2:]), 31)))


def unpack_libs(apks, key, controls, into):
    """Unpacks every package's usr/lib regular files into <into>; returns {link name: target name}."""
    manifest = json.loads((apks / "manifest.json").read_text())["packages"]
    links, seen = {}, set()
    for entry in manifest:
        body = verified_data_tar(apks / plain(entry["file"], "manifest"), entry, key, controls)
        for m in body.getmembers():
            if not m.name.startswith("usr/lib/") or "/" in m.name[len("usr/lib/"):] or not (m.isfile() or m.issym()):
                continue
            name = plain(m.name[len("usr/lib/"):], entry["file"])
            if name.lower() in seen:  # NTFS ignores case
                fail(f"{entry['file']}: usr/lib/{name} is also in another package")
            seen.add(name.lower())
            if m.isfile():
                (into / name).write_bytes(body.extractfile(m).read())
            else:
                links[name] = plain(m.linkname, f"{entry['file']}: link {name}")
    return links


def closure(readelf, libdir, links, system_dirs):
    """Walks NEEDED from ROOT_LIB: (staged files, {soname: file} links used, system sonames used, missing)."""
    def resolve(n):
        seen = set()
        while n in links and n not in seen:
            seen.add(n)
            n = links[n]
        return n if (libdir / n).is_file() else None

    files, used_links, system, missing, todo = set(), {}, set(), set(), [ROOT_LIB]
    while todo:
        f = todo.pop()
        if f in files:
            continue
        files.add(f)
        out = subprocess.run([str(readelf), "-d", str(libdir / f)], capture_output=True, text=True, check=True).stdout
        for n in re.findall(r"\(NEEDED\)\s+Shared library: \[([^\]]+)\]", out):
            plain(n, f"NEEDED by {f}")
            r = resolve(n)
            if r:
                if r != n:
                    used_links[n] = r
                todo.append(r)
            elif any((d / n).is_file() for d in system_dirs):
                system.add(n)
            else:
                missing.add(n)
    return files, used_links, system, missing


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--apks", required=True, type=Path)
    ap.add_argument("--key", required=True, type=Path)
    ap.add_argument("--index", required=True, action="append", type=Path)
    ap.add_argument("--arch", required=True, choices=("x86_64", "aarch64"))
    ap.add_argument("--sdp", required=True, type=Path, help="QNX SDP root (its readelf and target libraries)")
    ap.add_argument("--stage", type=Path)
    ap.add_argument("--host")
    ap.add_argument("--known-hosts", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--model", type=Path, help="a model folder to copy to <remote>/model/<its name>")
    ap.add_argument("--remote", default="/data/qflat-ort")
    a = ap.parse_args()
    if a.host and not (re.fullmatch(r"[A-Za-z0-9.-]+", a.host) and a.known_hosts):
        fail("--host: a host name or address, with --known-hosts")
    if not re.fullmatch(r"(/[A-Za-z0-9_][A-Za-z0-9_.-]*)+", a.remote):
        fail("--remote: an absolute path of plain names")
    if a.model and not (a.model.is_dir() and PLAIN.fullmatch(a.model.name)):
        fail("--model: a folder with a plain name")

    host_os = {"Windows": "win64", "Linux": "linux"}.get(platform.system()) or fail(f"no SDP host for {platform.system()}")
    triple = {"x86_64": "x86_64-pc-nto-qnx8.0.0", "aarch64": "aarch64-unknown-nto-qnx8.0.0"}[a.arch]
    readelf = a.sdp / "host" / host_os / "x86_64" / "usr" / "bin" / (triple + "-readelf" + (".exe" if host_os == "win64" else ""))
    target_dir = a.sdp / "target" / "qnx" / {"x86_64": "x86_64", "aarch64": "aarch64le"}[a.arch]
    system_dirs = (target_dir / "lib", target_dir / "usr" / "lib")
    if not readelf.is_file():
        fail(f"no {readelf}")
    key = rsa_public_key(a.key.read_bytes())
    controls = index_controls(a.index, key)

    stage = (a.stage or a.apks.parent / f"stage-{a.arch}").resolve()
    if stage.exists() and not (stage / STAGE_MARK).is_file():
        fail(f"refusing to replace {stage} (not made by this tool)")
    with tempfile.TemporaryDirectory() as t:
        libdir = Path(t) / "lib"
        libdir.mkdir()
        links = unpack_libs(a.apks, key, controls, libdir)
        files, used_links, system, missing = closure(readelf, libdir, links, system_dirs)
        if missing:
            fail(f"NEEDED by nothing staged or in the SDP: {sorted(missing)}")
        # Verified and complete: only now replace the old stage.
        if stage.exists():
            shutil.rmtree(stage)
        (stage / "lib").mkdir(parents=True)
        (stage / STAGE_MARK).write_text("")
        for f in files:
            shutil.copy2(libdir / f, stage / "lib" / f)
    used_links["libonnxruntime.so"] = ROOT_LIB  # what Mono probes for DllImport("onnxruntime")
    (stage / "links.json").write_text(json.dumps({"links": used_links, "system": sorted(system)}, indent=1))
    size = sum((stage / "lib" / f).stat().st_size for f in files)
    print(f"closure: {len(files)} files, {size} bytes, {len(used_links)} links; system: {sorted(system)}", flush=True)
    if not a.host:
        print(f"staged {stage} (system libraries not included; see links.json)")
        return

    ssh_opts = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}",
                "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes"]
    target = f"root@{a.host}"

    def ssh(cmd, timeout=120):
        r = subprocess.run(["ssh", *ssh_opts, target, cmd], capture_output=True, text=True, timeout=timeout)
        if r.returncode:
            fail(f"ssh failed ({r.returncode}): {cmd}\n{r.stderr}")
        return r.stdout

    have = set(ssh(" ".join(["ls"] + [f"{d}/{n}" for d in TARGET_LIB_DIRS for n in sorted(system)]) + " 2>/dev/null; true").split())
    lacking = sorted(n for n in system if not any(f"{d}/{n}" in have for d in TARGET_LIB_DIRS))
    for n in lacking:
        shutil.copy2(next(d / n for d in system_dirs if (d / n).is_file()), stage / "lib" / n)
    print(f"from the SDP (the target lacks them): {lacking}", flush=True)

    remote, mark = shlex.quote(a.remote), shlex.quote(f"{a.remote}/{STAGE_MARK}")
    # Replace only a folder this tool made; sync because QNX6 frees deleted blocks only at its next snapshot.
    ssh(f"if test -e {remote} && ! test -f {mark}; then echo 'not made by ort_qnx_stage.py' >&2; exit 3; fi; "
        f"rm -rf {remote}/lib && sync && mkdir -p {remote}/lib {remote}/model && touch {mark}")
    # Relative sources: scp would read the "D:" of a Windows path as a host name.
    r = subprocess.run(["scp", "-q", "-r", *ssh_opts, "lib", f"{target}:{a.remote}/"], cwd=stage, timeout=900)
    if r.returncode:
        fail(f"scp failed ({r.returncode})")
    ssh(f"cd {remote}/lib && " + " && ".join(f"ln -sf {shlex.quote(t)} {shlex.quote(n)}" for n, t in sorted(used_links.items())))
    if a.model:
        ssh(f"rm -rf {remote}/model/{shlex.quote(a.model.name)} && sync")
        r = subprocess.run(["scp", "-q", "-r", *ssh_opts, a.model.name, f"{target}:{a.remote}/model/"],
                           cwd=a.model.parent, timeout=600)
        if r.returncode:
            fail(f"scp of the model failed ({r.returncode})")
    count = ssh(f"ls {remote}/lib | wc -l").strip()
    print(f"staged {a.remote}/lib on {a.host}: {count} entries" + (f"; model {a.remote}/model/{a.model.name}" if a.model else ""))


if __name__ == "__main__":
    main()
