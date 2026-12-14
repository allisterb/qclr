"""Inventory of QCLR's trusted computing base: the code whose memory safety the compiler doesn't check.

For each C# project found under the given roots (default: src/QClr.Rt, src/QClr.Usb and ext/qclr-examples), counts
non-blank lines of code and, of those, the unchecked ones: inside an `unsafe` type, member or block, or a native
import. Also counts unsafe sites, how many carry a `SAFETY:` comment (QCLR2011's convention), native imports,
`Unsafe`/`MemoryMarshal`/`Marshal`/`CollectionsMarshal`/`NativeMemory` calls (no unsafe context needed, so not inside
the count; Marshal's error-code members aren't counted), `[Allocates]` marks, and the C
and assembly it links (a project's native/ folder and its QClrNativeSource items). Tier 0 and safety-only projects
that switch the analyzer off (QClrTier0Analyzer/RunAnalyzers false) are trusted whole. QClr.Sdk adds the analyzer to netrt1.0
builds only, so its Mono (net10.0) and nanoCLR (netnano1.0) projects are listed as "C# compiler only": the compiler
checks their safe code, but nothing enforces SAFETY comments there.

A lexer strips comments and strings before looking for `unsafe`, so the counts are close but not exact (raw string
literals and nested interpolations are approximated). The analyzer (QCLR2011) is the authority for missing comments.
Projects that import src/QClr.Analyzers/QClr.Safety.targets (QClr.Rt, QClr.Qnx.Mono: QCLR's own trusted libraries,
task 0025) run QCLR2011 as an error, so they're checked by it rather than trusted whole.

--check (ADR 0006): in those projects (linked Compile items included), every C# file with unchecked code (an unsafe
site, a native import, or an unchecked call, as QCLR2011 counts them) and every native file must carry a "SAFETY MODULE:" header naming its one task, and each
test its "Tests:" list names (path:check, the path relative to the repository: a file, or a folder searched for
.cs and .py files) must exist as a quoted "check" there. Exit 1 on any problem.

    python -I tools/qclr_tcb.py [roots...] [--json] [--check]
"""

import argparse
import json
import re
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
DEFAULT_ROOTS = ["src/QClr.Rt", "src/QClr.Usb", "src/QClr.Qnx.Mono", "src/QClr.PiHw.Framebuffer.Mono",
                 "src/QClr.TFLite", "ext/qclr-examples"]
# QCLR2011's unchecked calls (Tier0Analyzer.Safety.cs): no unsafe context needed; Marshal's error-code members exempt
UNCHECKED_API = re.compile(r"\b(Unsafe|MemoryMarshal|Marshal|CollectionsMarshal|NativeMemory)\s*\.\s*([A-Z]\w*)")
ERROR_CODE_MEMBERS = {"GetLastPInvokeError", "SetLastPInvokeError", "GetLastWin32Error", "GetLastSystemError",
                      "SetLastSystemError"}
SAFETY_TARGETS = re.compile(r'<Import\s+Project="[^"]*QClr\.Safety\.targets"')
MODULE_HEADER = "SAFETY MODULE:"
# a test reference in a module header's Tests: list: path:check
TEST_REF = re.compile(r"([\w./-]+):([\w-]+)")
SKIP_DIRS = {"bin", "obj", ".git", ".vs", "node_modules"}
NATIVE_SUFFIXES = {".c", ".h", ".S", ".s"}


def strip(text):
    """The text with comments and string/char literals blanked (newlines kept), so offsets and lines still match."""
    out = list(text)
    i, n = 0, len(text)

    def blank(a, b):
        for k in range(a, b):
            if out[k] != "\n":
                out[k] = " "

    while i < n:
        c = text[i]
        if text.startswith("//", i):
            j = text.find("\n", i)
            j = n if j < 0 else j
            blank(i, j)
            i = j
        elif text.startswith("/*", i):
            j = text.find("*/", i + 2)
            j = n if j < 0 else j + 2
            blank(i, j)
            i = j
        elif text.startswith('"""', i):
            j = text.find('"""', i + 3)
            j = n if j < 0 else j + 3
            blank(i, j)
            i = j
        elif c == '"' or (c in "@$" and i + 1 < n and text[i + 1] in '"@$'):
            k = i
            verbatim = False
            while k < n and text[k] in "@$":
                verbatim |= text[k] == "@"
                k += 1
            if k >= n or text[k] != '"':
                i += 1
                continue
            k += 1
            while k < n:
                if verbatim and text.startswith('""', k):
                    k += 2
                elif not verbatim and text[k] == "\\":
                    k += 2
                elif text[k] == '"':
                    k += 1
                    break
                elif text[k] == "\n" and not verbatim:
                    break
                else:
                    k += 1
            blank(i, k)
            i = k
        elif c == "'":
            m = re.match(r"'(\\.|[^'\\\n])+'", text[i:])
            if m:
                blank(i, i + m.end())
                i += m.end()
            else:
                i += 1
        else:
            i += 1
    return "".join(out)


def match_brace(code, start):
    """Offset after the '}' matching the '{' at start."""
    depth = 0
    for k in range(start, len(code)):
        if code[k] == "{":
            depth += 1
        elif code[k] == "}":
            depth -= 1
            if depth == 0:
                return k + 1
    return len(code)


def match_bracket(code, start):
    """Offset after the ']' matching the '[' at start."""
    depth = 0
    for k in range(start, len(code)):
        if code[k] == "[":
            depth += 1
        elif code[k] == "]":
            depth -= 1
            if depth == 0:
                return k + 1
    return len(code)


def attribute_list_start(code, pos):
    """Offset of the unmatched '[' that opens the attribute list containing pos, or -1."""
    depth = 0
    for k in range(pos - 1, -1, -1):
        if code[k] == "]":
            depth += 1
        elif code[k] == "[":
            if depth == 0:
                return k
            depth -= 1
        elif code[k] in ";{}" and depth == 0:
            return -1
    return -1


def declaration_end(code, start):
    """End of the declaration whose modifier is at start: its body's closing brace, or the ';' of an extern or
    expression-bodied member (skipping parentheses, brackets and braces inside the expression)."""
    depth = 0
    k = start
    arrow = False
    while k < len(code):
        ch = code[k]
        if ch in "([":
            depth += 1
        elif ch in ")]":
            depth -= 1
        elif depth == 0 and code.startswith("=>", k):
            arrow = True
            k += 2
            continue
        elif ch == "{":
            if depth == 0 and not arrow:
                return match_brace(code, k)
            k = match_brace(code, k)
            continue
        elif ch == ";" and depth == 0:
            return k + 1
        k += 1
    return len(code)


def leading_start(code, pos):
    """Start of the trivia and attributes before the declaration or block at pos: after the previous ';', '{' or '}'
    (or '#endif'-style directive lines, which the stripped code keeps)."""
    k = pos - 1
    while k >= 0 and code[k] not in ";{}":
        k -= 1
    return k + 1


def first_line(text, start, end):
    """Line of the first non-blank character in text[start:end] (comments count, unlike in the stripped code), so a
    range doesn't take in the previous declaration's last line."""
    k = start
    while k < end and text[k].isspace():
        k += 1
    return line_of(text, k)


def line_of(text, offset):
    return text.count("\n", 0, offset)


def analyse_cs(path):
    return analyse_text(path.read_text(encoding="utf-8-sig", errors="replace"))


# --self-test: one import and three ordinary methods; only the import's two lines are unchecked
SELF_TEST = """static class P
{
    [Allocates, DllImport("libc", EntryPoint = "getpid")]
    static extern int GetPid();
    static int A() => 1;
    static int B() { return [1][0]; }
    // SAFETY: a pointer to a local
    static unsafe int C() { int x = 1; int* p = &x; return *p; }
}
"""


def classify(xml):
    """How a project's C# is checked, from its .csproj text: analyzed (the Tier 0 analyzer, or QCLR2011 alone through
    QClr.Safety.targets), compiler_only (a QClr.Sdk project with no netrt1.0 leg) or neither (trusted whole).

    QClr.Sdk adds the analyzer to netrt1.0 builds only (Sdk.targets imports QClr.Native.targets for the native runtime
    alone). A multi-targeted project counts as analyzed by its netrt1.0 leg, though code its other legs compile under
    #if !QCLR_TIER0 isn't seen. Switching analyzers off makes a netrt1.0 or safety-only project trusted whole; it
    changes nothing for a project that never had the analyzer. Target frameworks set through $(...) or a Condition
    aren't resolved."""
    off = bool(re.search(r"<(QClrTier0Analyzer|RunAnalyzers|RunAnalyzersDuringBuild)>\s*false\s*<", xml))
    qclr_sdk = bool(re.search(r'<Import\s+Project="\$\(QClrSdkDir\)Sdk\.props"|Sdk="QClr\.Sdk', xml))
    frameworks = {f.strip().lower() for m in re.finditer(r"<TargetFrameworks?>([^<]*)<", xml) for f in m.group(1).split(";")}
    tier0 = qclr_sdk and "netrt1.0" in frameworks
    safety_only = bool(SAFETY_TARGETS.search(xml))
    return dict(safety_only=safety_only, analyzed=(tier0 or safety_only) and not off,
                compiler_only=qclr_sdk and not tier0 and not safety_only)


CLASSIFY_TESTS = [
    ('<Project Sdk="QClr.Sdk/0.2.1-preview"><PropertyGroup><TargetFramework>net10.0</TargetFramework>', (False, True)),
    ('<Project Sdk="QClr.Sdk"><PropertyGroup><TargetFramework>netnano1.0</TargetFramework>'
     '<RunAnalyzers>false</RunAnalyzers>', (False, True)),
    ('<Project Sdk="QClr.Sdk"><PropertyGroup><TargetFramework>NetRt1.0</TargetFramework>', (True, False)),
    ('<Import Project="$(QClrSdkDir)Sdk.props" /><TargetFrameworks>netrt1.0;net10.0</TargetFrameworks>', (True, False)),
    ('<Project Sdk="QClr.Sdk"><PropertyGroup><TargetFramework>netrt1.0</TargetFramework>'
     '<QClrTier0Analyzer>false</QClrTier0Analyzer>', (False, False)),
    ('<Project Sdk="Microsoft.NET.Sdk"><TargetFramework>net10.0</TargetFramework>'
     '<Import Project="..\\QClr.Analyzers\\QClr.Safety.targets" />', (True, False)),
    ('<Project Sdk="Microsoft.NET.Sdk"><TargetFramework>net10.0</TargetFramework>', (False, False)),
]


def self_test():
    r = analyse_text(SELF_TEST)
    want = dict(lines=8, unchecked=3, unsafe_sites=1, documented=1, imports=1, unsafe_api=0, allocates=1)
    bad = {k: (r[k], v) for k, v in want.items() if r[k] != v}
    for i, (xml, expected) in enumerate(CLASSIFY_TESTS):
        c = classify(xml)
        if (c["analyzed"], c["compiler_only"]) != expected:
            bad[f"classify[{i}]"] = ((c["analyzed"], c["compiler_only"]), expected)
    print("self-test " + ("ok" if not bad else f"FAILED (got, want): {bad}"))
    return 1 if bad else 0


def analyse_text(text):
    code = strip(text)
    lines = text.split("\n")
    nonblank = {i for i, l in enumerate(lines) if l.strip() and not l.strip().startswith("//")}
    unchecked_lines = set()
    sites = documented = 0
    for m in re.finditer(r"\bunsafe\b", code):
        sites += 1
        after = code[m.end():].lstrip()
        block = after.startswith("{")
        lead = leading_start(code, m.start())
        if "SAFETY:" in text[lead:m.start()]:
            documented += 1
        if block:
            end = match_brace(code, code.index("{", m.end()))
        else:
            end = declaration_end(code, m.end())
        unchecked_lines.update(range(first_line(text, lead, m.start()) if not block else line_of(text, m.start()),
                                     line_of(text, end) + 1))
    imports = 0
    # any attribute in a list: [DllImport(...)], [Allocates, DllImport(...)], [DllImportAttribute(...)]
    for m in re.finditer(r"\b(?:DllImport|LibraryImport)(?:Attribute)?\s*\(", code):
        start = attribute_list_start(code, m.start())
        if start < 0:
            continue
        imports += 1
        end = declaration_end(code, match_bracket(code, start))
        unchecked_lines.update(range(line_of(text, start), line_of(text, end) + 1))
    return {
        "lines": len(nonblank),
        "unchecked": len(unchecked_lines & nonblank),
        "unsafe_sites": sites,
        "documented": documented,
        "imports": imports,
        "unsafe_api": len([m for m in UNCHECKED_API.finditer(code) if m.group(2) not in ERROR_CODE_MEMBERS]),
        "allocates": len(re.findall(r"\[\s*(?:QClr\.Rt\.)?Allocates(?:Attribute)?\s*[\],(]", code)),
    }


def native_lines(path):
    text = path.read_text(encoding="utf-8", errors="replace")
    code = re.sub(r"/\*.*?\*/", lambda m: "\n" * m.group(0).count("\n"), text, flags=re.S)
    return sum(1 for l in code.split("\n") if l.strip() and not l.strip().startswith("//"))


def walk(folder, suffixes, stop_at_projects, project_dir):
    for p in sorted(folder.iterdir()):
        if p.is_dir():
            if p.name in SKIP_DIRS:
                continue
            if stop_at_projects and p != project_dir and any(p.glob("*.csproj")):
                continue
            yield from walk(p, suffixes, stop_at_projects, project_dir)
        elif p.suffix in suffixes:
            yield p


def analyse_project(csproj):
    folder = csproj.parent
    xml = csproj.read_text(encoding="utf-8-sig", errors="replace")
    totals = dict(lines=0, unchecked=0, unsafe_sites=0, documented=0, imports=0, unsafe_api=0, allocates=0)
    for f in walk(folder, {".cs"}, True, folder):
        for k, v in analyse_cs(f).items():
            totals[k] += v
    natives = set(walk(folder, NATIVE_SUFFIXES, True, folder))
    for m in re.finditer(r'<QClrNativeSource\s+Include="([^"]+)"', xml):
        include = m.group(1)
        for prop, value in (("$(QClrUsbDir)", str(REPO / "src" / "QClr.Usb") + "/"),):
            include = include.replace(prop, value)
        if "$(" not in include:
            p = (folder / include).resolve()
            if p.exists():
                natives.add(p)
    totals["native_files"] = sorted(str(p.relative_to(REPO)) if p.is_relative_to(REPO) else str(p) for p in natives)
    totals["native_lines"] = sum(native_lines(p) for p in natives)
    totals.update(classify(xml))
    totals["unsafe_allowed"] = not re.search(r"<AllowUnsafeBlocks>\s*false\s*<", xml)
    totals["project"] = str(csproj.relative_to(REPO)) if csproj.is_relative_to(REPO) else str(csproj)
    return totals


TESTS_LINE = re.compile(r"\bTests\b[^:\n]*:")
# where a C# file's code starts (the header must come before it), and a native file's
CS_CODE = re.compile(r"^\s*(?:namespace|internal|public|static|sealed|unsafe|class|struct)\b", re.M)
NATIVE_CODE = re.compile(r"^\s*(?:#include|\.text|\.intel_syntax|\.globl)\b", re.M)
SUPPRESSED = re.compile(r"SuppressMessage(?:Attribute)?\s*\([^)]*(?:QCLR2011|QClr\.Tier0)|#pragma\s+warning\s+disable[^\n]*QCLR2011")


def header_tests(header):
    """The test references in a module header's Tests: list (up to its Mitigations: line)."""
    m = TESTS_LINE.search(header)
    if not m:
        return []
    end = header.find("Mitigations:", m.end())
    return TEST_REF.findall(header[m.end():end if end >= 0 else len(header)])


def test_exists(path, name):
    """The check named in the file at path, or in a .cs or .py file under that folder: in C# the first argument of a
    call (Check("name", ...)) or an xUnit [Fact]/[Theory] method of that name, in Python a quoted string."""
    target = REPO / path
    files = [target] if target.is_file() else ([p for p in target.rglob("*") if p.suffix in (".cs", ".py")
                                                 and not SKIP_DIRS & set(p.parts)] if target.is_dir() else [])
    cs = re.compile(r'\(\s*"' + re.escape(name) + r'"|\[(?:Fact|Theory)\b[^\]]*\]\s*(?:\[[^\]]*\]\s*|//[^\n]*\n\s*)*public\s+'
                    r'(?:async\s+\w+|void)\s+' + re.escape(name) + r'\s*\(')
    py = re.compile(r'(?<![\w-])"' + re.escape(name) + r'"')
    return any((cs if f.suffix == ".cs" else py).search(f.read_text(encoding="utf-8-sig", errors="replace")) for f in files)


def compiled_files(csproj):
    """The project's own .cs files and its linked Compile items (Include globs outside its folder, less Exclude)."""
    folder = csproj.parent
    files = set(walk(folder, {".cs"}, True, folder))
    xml = csproj.read_text(encoding="utf-8-sig", errors="replace")
    for m in re.finditer(r'<Compile\s+Include="([^"]+)"(?:\s+Exclude="([^"]*)")?', xml):
        if "$(" in m.group(1):
            continue
        excluded = {(folder / e.strip().replace("\\", "/")).resolve() for e in (m.group(2) or "").split(";") if e.strip()}
        for include in m.group(1).split(";"):
            files.update(p.resolve() for p in folder.glob(include.strip().replace("\\", "/"))
                         if p.suffix == ".cs" and p.resolve() not in excluded and not SKIP_DIRS & set(p.parts))
    return sorted(files)


def check_modules(csproj):
    """--check's problems for one project that imports QClr.Safety.targets."""
    folder = csproj.parent
    problems = []
    sources = [(f, f.read_text(encoding="utf-8-sig", errors="replace")) for f in compiled_files(csproj)]
    unchecked = [(f, t) for f, t in sources if any(v for k, v in analyse_text(t).items()
                                                   if k in ("unsafe_sites", "imports", "unsafe_api"))]
    natives = [(f, f.read_text(encoding="utf-8-sig", errors="replace")) for f in walk(folder, NATIVE_SUFFIXES, True, folder)]
    for f, text in sources:
        if SUPPRESSED.search(text):
            problems.append(f"{rel_path(f)}: suppresses QCLR2011 ([SuppressMessage] or #pragma): ADR 0006 allows no suppression")
    for f, text in unchecked + natives:
        rel = rel_path(f)
        header = text.find(MODULE_HEADER)
        code = (NATIVE_CODE if f.suffix in NATIVE_SUFFIXES else CS_CODE).search(text)
        if header < 0:
            problems.append(f"{rel}: no '{MODULE_HEADER}' header (ADR 0006: the module's one task, preconditions, tests, mitigations)")
            continue
        if code and header > code.start():
            problems.append(f"{rel}: the '{MODULE_HEADER}' header must come before the code")
        block = text[header:code.start() if code and code.start() > header else len(text)]
        problems += [f"{rel}: its module header has no '{part}' line" for part in ("Preconditions:", "Mitigations:")
                     if part not in block]
        refs = header_tests(block)
        if not refs:
            problems.append(f"{rel}: its module header names no tests (path:check)")
        problems += [f"{rel}: test {path}:{name} not found" for path, name in refs if not test_exists(path, name)]
    return problems


def rel_path(f):
    return f.relative_to(REPO) if f.is_relative_to(REPO) else f


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("roots", nargs="*", default=DEFAULT_ROOTS, help="folders to search for .csproj files")
    ap.add_argument("--json", action="store_true", help="print JSON instead of a Markdown table")
    ap.add_argument("--self-test", action="store_true", help="check the counting on a built-in sample and exit")
    ap.add_argument("--check", action="store_true",
                    help="check module headers and their tests in projects that import QClr.Safety.targets (exit 1 on problems)")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    projects = []
    for root in args.roots:
        r = (REPO / root) if not Path(root).is_absolute() else Path(root)
        projects += sorted(p for p in r.rglob("*.csproj") if not SKIP_DIRS & set(p.parts))
    if args.check:
        checked = [p for p in projects if SAFETY_TARGETS.search(p.read_text(encoding="utf-8-sig", errors="replace"))]
        problems = [problem for p in checked for problem in check_modules(p)]
        for problem in problems:
            print(problem)
        print(f"--check: {len(checked)} project(s) under QClr.Safety.targets, {len(problems)} problem(s)")
        return 1 if problems or not checked else 0
    rows = [analyse_project(p) for p in projects]
    if args.json:
        json.dump(rows, sys.stdout, indent=2)
        print()
        return 0

    print("| Project | C# lines | unchecked C# | unsafe sites (SAFETY) | imports | unchecked calls | [Allocates] | C/asm lines | checked by |")
    print("|---|---:|---:|---:|---:|---:|---:|---:|---|")
    for r in rows:
        trusted_whole = not r["analyzed"] and not r["compiler_only"]
        unchecked = f"{r['lines']} (all)" if trusted_whole else str(r["unchecked"])
        by = ("trusted whole" if trusted_whole else "C# compiler only" if r["compiler_only"]
              else "QCLR2011 (error)" if r["safety_only"]
              else "analyzer, no unsafe" if not r["unsafe_allowed"] else "analyzer")
        print(f"| {r['project']} | {r['lines']} | {unchecked} | {r['unsafe_sites']} ({r['documented']}) | {r['imports']} "
              f"| {r['unsafe_api']} | {r['allocates']} | {r['native_lines']} | {by} |")
    analysed = [r for r in rows if r["analyzed"]]
    compiler_only = [r for r in rows if r["compiler_only"]]
    trusted = [r for r in rows if not r["analyzed"] and not r["compiler_only"]]
    print()
    native = {f for r in rows for f in r["native_files"]}
    print(f"Checked projects: {sum(r['lines'] for r in analysed)} C# lines, {sum(r['unchecked'] for r in analysed)} unchecked; "
          f"C# compiler only (Mono, nanoCLR): {sum(r['lines'] for r in compiler_only)} C# lines, "
          f"{sum(r['unchecked'] for r in compiler_only)} unchecked; "
          f"trusted whole: {sum(r['lines'] for r in trusted)} C# lines; C/asm: "
          f"{sum(native_lines(REPO / f if not Path(f).is_absolute() else Path(f)) for f in native)} lines in {len(native)} files "
          f"(the table counts a shim in each project that links it).")
    missing = sum(r["unsafe_sites"] - r["documented"] for r in analysed)
    if missing:
        print(f"Unsafe sites without a SAFETY: comment in checked projects: {missing} (QCLR2011 names them).")
    unchecked_missing = sum(r["unsafe_sites"] - r["documented"] for r in compiler_only)
    if unchecked_missing:
        print(f"Unsafe sites without a SAFETY: comment in compiler-only projects: {unchecked_missing} (nothing enforces it there).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
