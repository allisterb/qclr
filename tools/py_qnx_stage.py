"""Stage QNX's Python 3 and TFLite ports on a QNX target without apk: resolve the packages' dependencies from signed
APKINDEX files, fetch the packages from https://repo.oss.qnx.com, verify them, unpack them into a tree, and copy the
tree to the target over SSH. For comparing C# with QNX's Python ML codelab (MobileNet v2 on tflite-runtime).

Usage: python -I tools/py_qnx_stage.py --work DIR --index REPO=APKINDEX.tar.gz [--index ...] --key FILE
                                       [--arch aarch64|x86_64] [--package NAME ...] [--resolve-only]
                                       [--host HOST --known-hosts FILE [--identity KEY]] [--remote DIR]
                                       [--sdp DIR] [--extra-lib FILE ...] [--image-mb N [--inodes N]] [--mount-only]

--index pairs a repository base URL (e.g. https://repo.oss.qnx.com/8.0.5/core/aarch64) with its signed index; the
first repository that provides a name wins, at its highest version. Packages named qnx-* are the OS's own (io-sock,
fd-notify) and are never staged: the target's own must be used. --package defaults to the codelab's four.

Packages go to <work>/apks-<arch> (fetched once, ~1 request a second; manifest.json records url, size, sha256,
licence, build time). Each is checked as tools/ort_qnx_stage.py does (signature with the pinned key, control hash in a
signed index, datahash). Member names must be relative paths of plain names; links must stay inside the tree. The
tree is unpacked into <work>/stage-<arch> and goes to <remote> (default /data/qclr-py; a folder this tool made, marked
by .qclr-py-stage). With --image-mb it goes into a qnx6 volume of its own instead: <remote>.img, served by
devb-loopback as /dev/<prefix>0 (the folder name's letters, starting "qclr": /dev/qclrpy0 for /data/qclr-py, so each
staged folder has its own) and formatted with the SDP's mkqnx6fs (--sdp) with --inodes inodes, mounted at <remote>
(our Pi's /data has only 3072 inodes; Python is ~4700 files). After a reboot, --mount-only serves and mounts it again;
neither mounts a device that serves another image.

With --sdp, every staged ELF file's NEEDED is checked (the SDP's readelf): a library that isn't staged or in the SDP's
target folders is looked up as so:<name> in the indexes and its package added, until nothing more resolves (Pillow's
package declares none of its libraries). --extra-lib adds files no repository has: Python NEEDS libepoll.so.1 and
libeventfd.so.1 from the SDP's com.qnx.qnx800.target.notify_fd package (from QNX Software Center), not in our SDP.
Run Python there with LD_LIBRARY_PATH=<remote>/usr/lib PYTHONHOME=<remote>/usr <remote>/usr/bin/python3.
"""
import argparse, datetime, hashlib, json, re, shlex, shutil, subprocess, sys, tarfile, time, urllib.request
from pathlib import Path, PurePosixPath

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import ort_qnx_stage as ort  # noqa: E402  (key pinning, signature, index and package checks)

DEFAULT_PACKAGES = ("python3", "python3-numpy", "python3-pillow", "python3-tflite-runtime",
                    # Pillow's libraries: python3-pillow doesn't depend on them, and these packages don't declare
                    # their so: names either, so --sdp's NEEDED check can only report them (the SDP's own libjpeg and
                    # libtiff are other sonames, .10 and .9)
                    "libjpeg-turbo", "tiff", "openjpeg", "libxcb", "lcms2", "freetype", "libwebp", "libwebpdemux",
                    "libwebpmux")
STAGE_MARK = ".qclr-py-stage"
MKFS_TMP = "/tmp/qclr-py-mkqnx6fs"
SYSTEM_PREFIX = "qnx-"


def fail(msg):
    sys.exit(f"py_qnx_stage: {msg}")


def read_index(path, key):
    """Records of a signed APKINDEX (signature checked)."""
    import io, zlib
    s = ort.gzip_streams(path.read_bytes())
    ort.signed(s, key, str(path))
    text = tarfile.open(fileobj=io.BytesIO(zlib.decompress(s[1], 31))).extractfile("APKINDEX").read().decode()
    return [{l[0]: l[2:] for l in b.splitlines() if len(l) > 2 and l[1] == ":"} for b in text.strip().split("\n\n")]


SUFFIX_RANK = {"alpha": 0, "beta": 1, "pre": 2, "rc": 3}  # below a release; _p, _git and the like rank above (5)


def vkey(v):
    """A sort key for apk versions (x.y.z[letter][_suffix[N]]...-rN), enough to pick the newest of one name in one
    repository: numbers compare as numbers, pre-release suffixes rank below the plain release."""
    main, _, rel = v.partition("-r")
    base, *suffixes = main.split("_")
    parts = tuple((1, int(x), "") if x.isdigit() else (1, int(re.match(r"\d*", x).group() or 0), x.lstrip("0123456789"))
                  for x in base.split("."))
    tail = []
    for s in suffixes:
        m = re.fullmatch(r"([a-z]+)(\d*)", s)
        name, num = (m.group(1), int(m.group(2) or 0)) if m else (s, 0)
        tail.append((SUFFIX_RANK.get(name, 5), num))
    return parts, tuple(tail) or ((4, 0),), int(rel) if rel.isdigit() else 0


def resolve(repos, wanted):
    """{name: (repo url, record)} for wanted and its dependencies; deps given as so:/cmd:/py3.x: are matched to
    providers."""
    names, provides = {}, {}
    for url, records in repos:  # the first repository with a name wins, at its highest version there
        for r in records:
            held = names.get(r["P"])
            if held is None or held[0] == url and vkey(r["V"]) > vkey(held[1]["V"]):
                names[r["P"]] = (url, r)
    for n, (_, r) in names.items():
        for p in r.get("p", "").split():
            provides.setdefault(p.split("=")[0], n)
    out, todo = {}, list(wanted)
    while todo:
        dep = re.split(r"[<>=~]", todo.pop())[0]
        if not dep or dep.startswith("!") or dep.startswith(SYSTEM_PREFIX):
            continue
        n = dep if dep in names else provides.get(dep)
        if not n:
            fail(f"nothing provides {dep}")
        if n in out or n.startswith(SYSTEM_PREFIX):
            continue
        out[n] = names[n]
        todo += names[n][1].get("D", "").split()
    return out


def fetch(resolved, apks):
    manifest_path = apks / "manifest.json"
    manifest = {e["file"]: e for e in json.loads(manifest_path.read_text())["packages"]} if manifest_path.exists() else {}
    for n, (url, r) in sorted(resolved.items()):
        file = ort.plain(f"{n}-{r['V']}.apk", "package")
        path = apks / file
        fetched = manifest.get(file, {}).get("fetched")
        if not path.exists():
            req = urllib.request.Request(f"{url}/{file}", headers={"User-Agent": "qclr-stage"})
            part = path.with_name(file + ".part")  # a download cut short never looks like a package
            with urllib.request.urlopen(req, timeout=120) as resp:
                part.write_bytes(resp.read())
            part.replace(path)
            fetched = datetime.date.today().isoformat()
            time.sleep(1)
        data = path.read_bytes()
        manifest[file] = {"file": file, "url": f"{url}/{file}", "fetched": fetched or "unknown", "size": len(data),
                          "sha256": hashlib.sha256(data).hexdigest(), "license": r.get("L", ""),
                          "origin": r.get("o", ""), "commit": r.get("c", ""),
                          "built": datetime.datetime.fromtimestamp(int(r.get("t", 0)), datetime.UTC).date().isoformat()}
    manifest_path.write_text(json.dumps({"packages": sorted(manifest.values(), key=lambda e: e["file"])}, indent=1))
    return [manifest[f"{n}-{r['V']}.apk"] for n, (_, r) in sorted(resolved.items())]


def sdp_target(sdp, arch):
    return sdp / "target" / "qnx" / {"x86_64": "x86_64", "aarch64": "aarch64le"}[arch]


def elf(path):
    with path.open("rb") as f:
        return f.read(4) == b"\x7fELF"


def missing_sonames(stage, sdp, arch, sdp_used=None):
    """Sonames that staged ELF files NEED but neither the stage's usr/lib nor the SDP's target libraries hold
    (packages such as python3-pillow don't declare their so: dependencies). Those the SDP holds go into sdp_used: the
    target image may lack them (our Pi has no libzstd.so.1)."""
    host = {"win32": "win64", "linux": "linux"}.get(sys.platform) or fail(f"no SDP host for {sys.platform}")
    triple = {"x86_64": "x86_64-pc-nto-qnx8.0.0", "aarch64": "aarch64-unknown-nto-qnx8.0.0"}[arch]
    readelf = sdp / "host" / host / "x86_64" / "usr" / "bin" / (triple + "-readelf" + (".exe" if host == "win64" else ""))
    target = sdp_target(sdp, arch)
    staged = {p.name for p in (stage / "usr" / "lib").iterdir()}
    staged |= {l.split("\t")[0].rsplit("/", 1)[-1] for l in (stage / "links.txt").read_text().splitlines()} \
        if (stage / "links.txt").exists() else set()
    in_sdp = {p.name for d in (target / "lib", target / "usr" / "lib") if d.is_dir() for p in d.iterdir()}
    have = staged | in_sdp
    need = set()
    for p in stage.rglob("*"):
        if p.is_file() and p.stat().st_size > 64 and elf(p):
            out = subprocess.run([str(readelf), "-d", str(p)], capture_output=True, text=True).stdout
            need |= set(re.findall(r"\(NEEDED\)\s+Shared library: \[([^\]]+)\]", out))
    if sdp_used is not None:
        sdp_used |= (need - staged) & in_sdp
    return sorted(need - have)


def safe_member(name, what):
    p = PurePosixPath(name)
    if p.is_absolute() or not p.parts:
        fail(f"{what}: bad member {name!r}")
    for part in p.parts:
        ort.plain(part, f"{what}: {name}")
    return p


def inside(folder, link):
    """Whether a relative link from folder (a tree-relative path) stays inside the tree."""
    if PurePosixPath(link).is_absolute():
        return False
    depth = len(folder.parts)
    for part in PurePosixPath(link).parts:
        depth += -1 if part == ".." else 0 if part == "." else 1
        if depth < 0:
            return False
    return True


def unpack(entries, apks, key, controls, stage):
    seen = {}
    for e in entries:
        body = ort.verified_data_tar(apks / e["file"], e, key, controls)
        for m in body.getmembers():
            if m.name.startswith("."):
                continue  # .PKGINFO and signatures live in the control stream; nothing hidden at the top
            rel = safe_member(m.name, e["file"])
            if rel.as_posix().lower() in seen and not m.isdir():
                fail(f"{e['file']}: {rel} is also in {seen[rel.as_posix().lower()]}")
            dest = stage.joinpath(*rel.parts)
            if m.isdir():
                dest.mkdir(parents=True, exist_ok=True)
                continue
            seen[rel.as_posix().lower()] = e["file"]
            dest.parent.mkdir(parents=True, exist_ok=True)
            if m.isfile():
                dest.write_bytes(body.extractfile(m).read())
                if m.mode & 0o111:  # Windows keeps no execute bits: the target gets them back from this list
                    with (stage / "executables.txt").open("a", newline="\n") as f:  # LF: the target's shell reads it
                        f.write(rel.as_posix() + "\n")
            elif m.issym():
                if not inside(rel.parent, m.linkname):
                    fail(f"{e['file']}: link {rel} -> {m.linkname} leaves the tree")
                with (stage / "links.txt").open("a", newline="\n") as f:
                    f.write(f"{rel.as_posix()}\t{m.linkname}\n")
            else:
                fail(f"{e['file']}: {rel} is neither a file, a folder nor a link")
    check_links(stage, seen)
    return seen


def check_links(stage, seen):
    """Links are made only on the target, and each is checked alone by inside(), so a chain could still leave the tree
    (x -> .., y -> x/../../..). So no link's path may step through another link before its last component (a link to
    a link, as libz.so -> libz.so.1, is fine), and no staged path may lie under a link."""
    lines = (stage / "links.txt").read_text().splitlines() if (stage / "links.txt").exists() else []
    links = {l.split("\t")[0].lower() for l in lines}
    for path in seen:
        parts = PurePosixPath(path).parts
        for i in range(1, len(parts)):
            if "/".join(parts[:i]) in links:
                fail(f"{path} lies under the link {'/'.join(parts[:i])}")
    for line in lines:
        name, target = line.split("\t")
        here = list(PurePosixPath(name).parent.parts)
        steps = PurePosixPath(target).parts
        for i, part in enumerate(steps):
            if part == "..":
                here.pop()  # inside() already refused a target that climbs out of the tree
            elif part != ".":
                here.append(part)
                if i < len(steps) - 1 and "/".join(here).lower() in links:
                    fail(f"link {name} -> {target} passes through the link {'/'.join(here)}")


def loop_dev(remote):
    """The devb-loopback prefix for <remote>.img, one per staged folder: its name's letters, starting "qclr"
    (/data/qclr-py -> qclrpy, so /dev/qclrpy0 as before; /data/qclr-tflite -> qclrtflite)."""
    name = re.sub(r"[^a-z]", "", PurePosixPath(remote).name.lower())
    return (name if name.startswith("qclr") else "qclr" + name)[:24]


def owner_check(a):
    """Shell that exits 8 if /dev/<prefix>0 is served for an image other than <remote>.img (two folders whose names
    share their letters), so nothing mounts another volume."""
    dev, image = loop_dev(a.remote), a.remote + ".img"
    fd, note = shlex.quote(f"fd={image}"), shlex.quote(f"/dev/{dev}0 serves another image than {image}")
    return (f"if pidin -p devb-loopback arg 2>/dev/null | grep -F 'prefix={dev},' | grep -v -F {fd} | grep -q .; "
            f"then echo {note} >&2; exit 8; fi")


def volume_commands(a):
    """Shell for serving <remote>.img through devb-loopback and mounting it at <remote> (sync=ignore: qnx6 refuses a
    read-write mount on a device without a hardware sync; the tree can be staged again after a power cut)."""
    image, dev = shlex.quote(a.remote + ".img"), loop_dev(a.remote)
    return image, (f"devb-loopback loopback async,prefix={dev},fd={image} </dev/null >/dev/null 2>&1 && "
                   f"waitfor /dev/{dev}0 10"), f"mkdir -p {shlex.quote(a.remote)} && mount -t qnx6 -o sync=ignore /dev/{dev}0 {shlex.quote(a.remote)}"


def volume_down(a, ssh):
    """Unmounts <remote> and stops the devb-loopback serving <remote>.img (found by its fd= argument)."""
    image = a.remote + ".img"
    own = re.compile(rf"fd={re.escape(image)}(?=[\s,]|$)")  # not fd=<image>.bak
    pids = " ".join(l.split()[0] for l in ssh("pidin -p devb-loopback arg 2>/dev/null; true").splitlines()
                    if own.search(l) and l.split()[0].isdigit())
    ssh(f"umount {shlex.quote(a.remote)} 2>/dev/null; " + (f"kill {pids}; i=0; while [ -e /dev/{loop_dev(a.remote)}0 ] && "
                                                           f"[ $i -lt 10 ]; do sleep 1; i=$((i+1)); done; " if pids else "") + "true")


def volume_up(a, ssh, ssh_opts, target):
    """A fresh qnx6 volume in <remote>.img with room for many small files (/data on our Pi has only 3072 inodes)."""
    image, serve, mount = volume_commands(a)
    remote, mark = shlex.quote(a.remote), shlex.quote(f"{a.remote}/{STAGE_MARK}")
    image_mark = shlex.quote(a.remote + ".img" + STAGE_MARK)  # beside the image: its own marker is inside it
    # before anything is unmounted or stopped: an image this tool didn't make is left alone, volume and all
    ssh(f"if test -e {image} && ! test -f {image_mark}; then echo '{a.remote}.img not made by py_qnx_stage.py' >&2; "
        f"exit 3; fi")
    volume_down(a, ssh)
    ssh(f"if test -e {remote} && ! test -f {mark} && [ -n \"$(ls -A {remote} 2>/dev/null)\" ]; then "
        f"echo 'not made by py_qnx_stage.py' >&2; exit 3; fi; "
        f"if test -e {image} && ! test -f {image_mark}; then echo '{a.remote}.img not made by py_qnx_stage.py' >&2; "
        f"exit 3; fi; {owner_check(a)}; [ ! -e /dev/{loop_dev(a.remote)}0 ] || exit 9; rm -rf {remote} {image} {image_mark} && sync")
    mkfs = sdp_target(a.sdp, a.arch) / "sbin" / "mkqnx6fs"
    if not mkfs.is_file():
        fail(f"no {mkfs}")
    r = subprocess.run(["scp", "-q", *ssh_opts, mkfs.name, f"{target}:{MKFS_TMP}"], cwd=mkfs.parent, timeout=120)
    if r.returncode:
        fail("scp of mkqnx6fs failed")
    ssh(f"chmod 700 {MKFS_TMP} && truncate -s {a.image_mb}m {image} && touch {image_mark} && {serve} && "
        f"{MKFS_TMP} -q -i {a.inodes} /dev/{loop_dev(a.remote)}0 && {mount} && touch {mark}; rc=$?; rm -f {MKFS_TMP}; exit $rc")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--work", required=True, type=Path)
    ap.add_argument("--index", required=True, action="append", help="REPO-URL=APKINDEX.tar.gz")
    ap.add_argument("--key", required=True, type=Path)
    ap.add_argument("--arch", default="aarch64", choices=("aarch64", "x86_64"))
    ap.add_argument("--package", action="append")
    ap.add_argument("--resolve-only", action="store_true")
    ap.add_argument("--host")
    ap.add_argument("--known-hosts", type=Path)
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    ap.add_argument("--remote", default="/data/qclr-py")
    ap.add_argument("--image-mb", type=int, help="stage into a qnx6 volume in <remote>.img of this size (needs --sdp)")
    ap.add_argument("--inodes", type=int, default=32768)
    ap.add_argument("--sdp", type=Path, help="QNX SDP root, for mkqnx6fs")
    ap.add_argument("--mount-only", action="store_true", help="remount <remote>.img at <remote> (after a reboot)")
    ap.add_argument("--extra-lib", action="append", type=Path, default=[],
                    help="a library to add to usr/lib that no repository has (libepoll.so.1, libeventfd.so.1)")
    a = ap.parse_args()
    if a.image_mb and not a.sdp:
        fail("--image-mb needs --sdp")
    if a.host and not (re.fullmatch(r"[A-Za-z0-9.-]+", a.host) and a.known_hosts):
        fail("--host: a host name or address, with --known-hosts")
    if not re.fullmatch(r"(/[A-Za-z0-9_][A-Za-z0-9_.-]*)+", a.remote):
        fail("--remote: an absolute path of plain names")
    if a.host:
        ssh_opts = ["-i", str(a.identity), "-o", f"UserKnownHostsFile={a.known_hosts.as_posix()}",
                    "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes"]
        target = "root" + "@" + a.host

        def ssh(cmd, timeout=300):
            r = subprocess.run(["ssh", *ssh_opts, target, cmd], capture_output=True, text=True, timeout=timeout)
            if r.returncode:
                fail(f"ssh failed ({r.returncode}): {cmd}\n{r.stderr}")
            return r.stdout
    if a.mount_only:
        if not a.host:
            fail("--mount-only needs --host")
        image, serve, mount = volume_commands(a)
        ssh(f"{owner_check(a)}; [ -e /dev/{loop_dev(a.remote)}0 ] || {{ test -f {image} && {serve}; }} && "
            f"{{ test -f {shlex.quote(a.remote + '/' + STAGE_MARK)} || {{ {mount}; }}; }}")  # mount is "mkdir && mount"
        print(f"mounted {a.remote} on {a.host}")
        return

    key = ort.rsa_public_key(a.key.read_bytes())
    repos, index_paths = [], []
    for spec in a.index:
        url, eq, path = spec.partition("=")
        if not eq or not re.fullmatch(r"https://repo\.oss\.qnx\.com/[0-9.]+/[a-z]+/" + a.arch, url):
            fail(f"--index {spec}: REPO-URL=PATH with a repo.oss.qnx.com URL for {a.arch}")
        repos.append((url, read_index(Path(path), key)))
        index_paths.append(Path(path))
    provided = {p.split("=")[0] for _, records in repos for r in records for p in r.get("p", "").split()}
    wanted = list(a.package or DEFAULT_PACKAGES)
    apks = a.work / f"apks-{a.arch}"
    stage = (a.work / f"stage-{a.arch}").resolve()
    controls = None
    while True:  # until every staged ELF file's NEEDED is staged, in the SDP, or in no repository
        resolved = resolve(repos, wanted)
        for n, (url, r) in sorted(resolved.items()):
            built = datetime.datetime.fromtimestamp(int(r.get("t", 0)), datetime.UTC).date()
            print(f"  {n} {r['V']}  {int(r.get('S', 0)) // 1024} KiB  built {built}  {r.get('L', '')}  {url}")
        print(f"{len(resolved)} packages, {sum(int(r.get('S', 0)) for _, r in resolved.values()) // 1024} KiB", flush=True)
        if a.resolve_only:
            return
        apks.mkdir(parents=True, exist_ok=True)
        entries = fetch(resolved, apks)
        controls = controls or ort.index_controls(index_paths, key)
        if stage.exists() and not (stage / STAGE_MARK).is_file():
            fail(f"refusing to replace {stage} (not made by this tool)")
        if stage.exists():
            shutil.rmtree(stage)
        stage.mkdir(parents=True)
        (stage / STAGE_MARK).write_text("")
        seen = unpack(entries, apks, key, controls, stage)
        for lib in a.extra_lib:  # e.g. libepoll.so.1 from the SDP's notify_fd package, which no repository has
            if f"usr/lib/{lib.name}".lower() in seen:
                fail(f"--extra-lib {lib.name}: a package already stages usr/lib/{lib.name}")
            shutil.copy2(lib, stage / "usr" / "lib" / ort.plain(lib.name, "--extra-lib"))
            with (stage / "executables.txt").open("a", newline="\n") as f:
                f.write(f"usr/lib/{lib.name}\n")
        if not a.sdp:
            break
        sdp_used = set()
        missing = missing_sonames(stage, a.sdp, a.arch, sdp_used)
        new = [f"so:{n}" for n in missing if f"so:{n}" in provided and f"so:{n}" not in wanted]
        if not new:
            if missing:
                print(f"NEEDED but in no repository, the SDP or --extra-lib: {missing}", flush=True)
            break
        print(f"undeclared NEEDED, adding: {new}", flush=True)
        wanted += new
    print(f"staged {stage}", flush=True)
    if not a.host:
        return
    if a.sdp and sdp_used:  # SDP libraries the target image lacks (e.g. libzstd.so.1, for libtiff) go into usr/lib
        dirs = ("/proc/boot", "/lib", "/usr/lib")
        have = set(ssh(" ".join(["ls"] + [shlex.quote(f"{d}/{n}") for d in dirs for n in sorted(sdp_used)])
                       + " 2>/dev/null; true").split())
        lacking = sorted(n for n in sdp_used if not any(f"{d}/{n}" in have for d in dirs))
        target_dir = sdp_target(a.sdp, a.arch)
        for n in lacking:
            src = next(d / n for d in (target_dir / "lib", target_dir / "usr" / "lib") if (d / n).exists())
            shutil.copyfile(src.resolve(), stage / "usr" / "lib" / n)
            with (stage / "executables.txt").open("a", newline="\n") as f:
                f.write(f"usr/lib/{n}\n")
        print(f"from the SDP (the target lacks them): {lacking}", flush=True)

    remote, mark = shlex.quote(a.remote), shlex.quote(f"{a.remote}/{STAGE_MARK}")
    if a.image_mb:
        volume_up(a, ssh, ssh_opts, target)
    else:
        ssh(f"if test -e {remote} && ! test -f {mark}; then echo 'not made by py_qnx_stage.py' >&2; exit 3; fi; "
            f"rm -rf {remote} && sync && mkdir -p {remote} && touch {mark}")
    # a tar stream keeps the tree's layout; relative cwd because scp/tar would read "D:" as a host
    tops = sorted(p.name for p in stage.iterdir() if p.name not in (STAGE_MARK, "links.txt", "executables.txt"))
    with subprocess.Popen(["tar", "-cf", "-", *tops], cwd=stage, stdout=subprocess.PIPE) as tar:
        r = subprocess.run(["ssh", *ssh_opts, target, f"cd {remote} && tar -xf -"], stdin=tar.stdout, timeout=1800)
    if r.returncode or tar.returncode:
        fail(f"copy failed ({r.returncode}, {tar.returncode})")
    exe = stage / "executables.txt"
    if exe.exists():
        r = subprocess.run(["ssh", *ssh_opts, target, f"cd {remote} && while read -r f; do chmod 755 \"$f\" || exit 1; done"],
                           input=exe.read_bytes(), capture_output=True, timeout=600)
        if r.returncode:
            fail(f"chmod failed: {r.stderr.decode(errors='replace')}")
    links = (stage / "links.txt").read_text().splitlines() if (stage / "links.txt").exists() else []
    if links:
        ssh(" && ".join(f"ln -sf {shlex.quote(t)} {shlex.quote(a.remote + '/' + n)}"
                        for n, t in (l.split("\t") for l in links)))
    print(f"staged {a.remote} on {a.host}: {len(entries)} packages, {len(links)} links")


if __name__ == "__main__":
    main()
