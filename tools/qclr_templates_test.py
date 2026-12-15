"""Checks QClr.Templates (task 0032), the dotnet new templates: install, create, build and, with --host, run each.

Usage:
  python -I tools/qclr_templates_test.py --nupkg D:/qclr-templates/pack/QClr.Templates.0.2.2-preview.nupkg
      --work D:/qclr-templates/work --qnx-sdp D:/qnx800
      [--host 192.168.8.129 --known-hosts D:/qclr-e2e/known_hosts-pi --arch aarch64 [--identity ~/.ssh/qflat_qnx_vm]]

--work must be outside the repository and new or empty (so nothing above it, such as the repository's
Directory.Build.props, shapes the created projects, and nothing is left from an earlier run). The package is installed
into a template hive in --work (dotnet new's --debug:custom-hive), so the user's own dotnet new templates are
untouched. Each project's QClr.Sdk (the package's version) comes from the NuGet sources as for any user.
Checks:
  install       dotnet new install succeeds and dotnet new list shows qclr-rt, qclr-nano and qclr-net10
  <template>    dotnet new <template> -n <a name with a hyphen> creates <name>.csproj with Sdk="QClr.Sdk/<version>",
                the name in place of QClrApp (a namespace-safe form in the C#), no file left named QClrApp;
                dotnet build succeeds (qclr-rt with --qnx-sdp); with --host, dotnet run on the target prints the
                hello line (qclr-rt: and its two arguments)
Exit status: 0 when every check passes.
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
import zipfile
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
# short name -> (project name given to -n, the namespace-safe form expected in the C#, run arguments, output expected)
TEMPLATES = {
    "qclr-rt": ("rt-app", "rt_app", ["one", "two"],
                [r"hello from QCLR Tier 0 on QNX", r"argument 1: one", r"argument 2: two"]),
    "qclr-nano": ("nano-app", "nano_app", [], [r"hello from nanoCLR \(mscorlib \S+\) on QNX"]),
    "qclr-net10": ("net10-app", None, [], [r"hello from \.NET.* on QNX"]),
}


def run(args, cwd=None, timeout=900):
    r = subprocess.run(args, cwd=cwd, capture_output=True, text=True, encoding="utf-8", errors="replace",
                       timeout=timeout)
    return r.returncode, r.stdout + r.stderr


def report(name, ok, detail):
    print(f"[TPL] {'PASS' if ok else 'FAIL'} {name}: {detail}")
    return ok


def install(nupkg, hive):
    code, out = run(["dotnet", "new", "install", str(nupkg), "--debug:custom-hive", str(hive)])
    if code:
        return report("install", False, f"exit {code}: {out[-800:]!r}")
    code, out = run(["dotnet", "new", "list", "qclr", "--debug:custom-hive", str(hive)])
    missing = [t for t in TEMPLATES if not re.search(rf"\b{re.escape(t)}\b", out)]
    return report("install", code == 0 and not missing, f"listed; missing {missing}" if missing else "all three listed")


def check_template(short, hive, work, version, sdp, target):
    name, safe, run_args, expected = TEMPLATES[short]
    folder = work / name
    code, out = run(["dotnet", "new", short, "-n", name, "-o", str(folder), "--debug:custom-hive", str(hive)])
    if code:
        return report(short, False, f"dotnet new exit {code}: {out[-800:]!r}")
    problems = []
    project = folder / f"{name}.csproj"
    if not project.is_file():
        problems.append(f"no {project.name}")
    else:
        sdk = re.search(r'Sdk="QClr\.Sdk/([^"]+)"', project.read_text(encoding="utf-8"))
        if not sdk or sdk.group(1) != version:
            problems.append(f"Sdk version {sdk.group(1) if sdk else None}, expected {version}")
    leftover = [p.name for p in folder.rglob("*") if "QClrApp" in p.name]
    if leftover:
        problems.append(f"files still named QClrApp: {leftover}")
    for source in folder.glob("*.cs"):
        text = source.read_text(encoding="utf-8")
        if "QClrApp" in text:
            problems.append(f"{source.name} still says QClrApp")
        if safe and f"namespace {safe};" not in text:
            problems.append(f"{source.name} has no namespace {safe}")
    if problems:
        return report(short, False, "; ".join(problems))

    props = [f"-p:QClrQnxSdp={sdp}"] if short == "qclr-rt" else []
    code, out = run(["dotnet", "build", str(project), "-nologo", "-v:q", *props])
    warnings = sorted({m.strip() for m in re.findall(r"warning(?: [A-Z]+\d+)? ?:", out)})
    if code:
        errors = "\n".join(l for l in out.splitlines() if " error " in l) or out[-1500:]
        return report(short, False, f"build failed:\n{errors}")
    if warnings:
        return report(short, False, f"build warnings {warnings}")
    if not target:
        return report(short, True, f"created and built ({project.name}, QClr.Sdk {version})")

    targets_file, target_name = target
    code, out = run(["dotnet", "run", "--project", str(project), "--no-build", f"-p:QClrTargetsFile={targets_file}",
                     f"-p:QClrTarget={target_name}", *props, "--", *run_args], timeout=300)
    missing = [e for e in expected if not re.search(e, out)]
    if code or missing:
        return report(short, False, f"run exit {code}, missing {missing}: {out[-800:]!r}")
    hello = next(l for l in out.splitlines() if re.search(expected[0], l))
    return report(short, True, f"created, built and ran: {hello.strip()!r}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--nupkg", required=True, type=Path)
    ap.add_argument("--work", required=True, type=Path)
    ap.add_argument("--qnx-sdp", required=True, type=Path)
    ap.add_argument("--host")
    ap.add_argument("--known-hosts", type=Path)
    ap.add_argument("--arch", choices=("aarch64", "x86_64"), default="aarch64")
    ap.add_argument("--identity", type=Path, default=Path.home() / ".ssh" / "qflat_qnx_vm")
    a = ap.parse_args()

    nupkg, work = a.nupkg.resolve(), a.work.resolve()
    if work == REPO or REPO in work.parents:
        sys.exit("qclr_templates_test: --work must be outside the repository")
    if work.exists() and (not work.is_dir() or any(work.iterdir())):
        sys.exit(f"qclr_templates_test: {work} isn't an empty folder")
    if a.host and not (a.known_hosts and a.known_hosts.is_file() and a.identity.is_file()):
        sys.exit("qclr_templates_test: --host needs --known-hosts and --identity files")
    if not nupkg.is_file():
        sys.exit(f"qclr_templates_test: no {nupkg}")
    with zipfile.ZipFile(nupkg) as z:
        nuspecs = [n for n in z.namelist() if n.endswith(".nuspec")]
        found = re.search(r"<version>([^<]+)</version>", z.read(nuspecs[0]).decode("utf-8-sig")) if nuspecs else None
    if not found:
        sys.exit(f"qclr_templates_test: {nupkg.name} has no nuspec version")
    version = found.group(1)
    work.mkdir(parents=True, exist_ok=True)
    hive = work / "hive"

    target = None
    if a.host:
        targets_file = work / "qclr-templates-targets.json"
        entry = {"name": "templates", "host": a.host, "port": 22, "user": "root", "identity": a.identity.resolve().as_posix(),
                 "knownHosts": a.known_hosts.resolve().as_posix(), "arch": a.arch, "root": "/tmp/qclr", "default": True}
        targets_file.write_text(json.dumps({"version": 1, "targets": [entry]}, indent=2), encoding="utf-8")
        target = (targets_file, "templates")

    results = [install(nupkg, hive)]
    if results[0]:
        results += [check_template(t, hive, work, version, a.qnx_sdp, target) for t in TEMPLATES]
    print(f"qclr_templates_test: {sum(results)}/{len(TEMPLATES) + 1} passed (QClr.Templates {version})")
    sys.exit(0 if all(results) and len(results) == len(TEMPLATES) + 1 else 1)


if __name__ == "__main__":
    main()
