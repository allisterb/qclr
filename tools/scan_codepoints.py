"""Codepoint-level scan of third-party text for hidden or reordered text and prompt-injection phrasing
(CLAUDE.md, "Project guardrails"). A first pass: findings are leads for a human, and a clean run is not proof.

Usage: python -I tools/scan_codepoints.py <path> [<path> ...] [--skip-build-output] [--max N] [-v]

Each path is a file or a folder (walked, skipping only .git unless --skip-build-output also skips bin/ and
obj/). Archives are recognised by content, not name: zip (.nupkg, .vsix, .jar, ...), tar, gzip, bzip2 and xz
are read in memory, recursively up to depth 4, never extracted to disk; 7z, rar and zstd are reported as not
scanned. File, folder, member and link names and zip comments are checked too.

Decoding: by BOM (UTF-8/16/32), by the UTF-16 every-other-byte-NUL pattern, else UTF-8; undecodable bytes are
findings. A file is binary when more than 16 characters, and over 10%, of its first 64 KB are NUL, control or
undecodable. Whenever the bytes were not read as UTF-8 text (binary, or UTF-16/32), their UTF-8 reading is
checked as well: in full when it looks like text (e.g. UTF-8 behind a fake UTF-16 BOM), otherwise each
text-like stretch of 16+ characters for high-risk hidden characters. Those bytes, and for binaries two
UTF-16LE readings (both alignments), are also searched for smuggling runs (2+ tag-block or variation-
selector-supplement characters, or 3+ of them within 64 characters however spaced; 3+ other hidden
characters), hidden characters beside ASCII text, text-hiding terminal escapes beside ASCII text, and
injection phrasing. Unreadable files, folders, archives and over-size members are findings. Padding a
small text file with NULs or controls forces the binary verdict, whose checks are weaker, so a binary
verdict is itself a finding for a text-named file (.md, .cs, .targets, .svg, README, Makefile, ...), with
or without a signature, and for content without a known binary signature (PE, ELF, Mach-O, ar, metadata,
PDB, nanoFramework .pe, images, fonts, DER, wasm, SQLite, .pyc, ...). Unusual real formats (e.g. MSBuild
obj caches, raw test data) are therefore reported to be read by hand.

Text findings: bidi overrides and isolates; zero-width, Cf format and invisible filler characters (Hangul
fillers, Braille blank, CGJ, ...); line/paragraph separators; C0/C1 controls other than tab, LF, FF and CRLF
(so ESC sequences and a bare CR); the tag block; variation selectors (except emoji presentation after a
symbol); private use; soft hyphens; a BOM after the start; undecodable bytes; mixed-script words and
fullwidth/mathematical lookalike letters; prompt-injection phrasing, including phrasing split across
comment lines. Exit code 1 on any finding, 2 for a path that does not exist, else 0.

Known gaps: encodings other than UTF-8/16/32; injection phrased differently from the patterns; in files with
a known binary signature and no text name (a signature can be forged): homoglyphs, 2-byte UTF-8 characters
(C1, soft hyphen, CGJ), U+FEFF, bare CRs, and single hidden characters outside text-like stretches and away
from ASCII text, all of which chance bytes and resources in real binaries produce.
"""
import argparse, bisect, bz2, codecs, gzip, io, lzma, os, re, sys, tarfile, unicodedata, zipfile
from collections import Counter

MAX_MEMBER = 64 << 20  # larger archive members are findings instead of being read
MAX_TOTAL = 1 << 30    # decompressed bytes read from one top-level archive
MAX_DEPTH = 4
SNIFF = 64 << 10
BOMS = [(codecs.BOM_UTF32_LE, "utf-32-le"), (codecs.BOM_UTF32_BE, "utf-32-be"), (codecs.BOM_UTF8, "utf-8"),
        (codecs.BOM_UTF16_LE, "utf-16-le"), (codecs.BOM_UTF16_BE, "utf-16-be")]
# An undecodable UTF-16/32 unit becomes U+DCFF, the same marker surrogateescape uses for UTF-8, so it is a finding.
codecs.register_error("qflat-mark", lambda e: ("\udcff", e.end))
INVISIBLE = {0x115F, 0x1160, 0x3164, 0xFFA0, 0x2800, 0x034F, 0x17B4, 0x17B5, 0x2028, 0x2029, 0x180E}
# Every character except printable ASCII, tab, LF and FF, plus a CR not followed by LF.
INTERESTING = re.compile(r"[^\t\n\f\r\x20-\x7e]|\r(?!\n)")
BAD_CHARS = "\x00-\x08\x0b\x0e-\x1f\x7f-\x9f\udc80-\udcff"  # what makes text look binary
BAD = re.compile(f"[{BAD_CHARS}]")
TEXT_STRETCH = re.compile(f"[^{BAD_CHARS}]{{16,}}")
HIGH_RISK = {"bidi", "bidi-isolate", "tag-block", "variation-selector", "invisible", "format-char"}
CLS = lambda ranges: "[" + "".join(f"{chr(a)}-{chr(b)}" for a, b in ranges) + "]"
# Hidden characters searched for in byte readings. Only characters of 3+ UTF-8 bytes: random binary data is
# full of valid 2-byte pairs (C1, soft hyphen, CGJ). Not U+FEFF: UTF-8 BOMs in embedded resources are normal.
TAGS = [(0xE0000, 0xE007F), (0xE0100, 0xE01EF)]
HIDDEN = [(0x115F, 0x1160), (0x17B4, 0x17B5), (0x180E, 0x180E), (0x200B, 0x200F), (0x2028, 0x202E),
          (0x2060, 0x2064), (0x2066, 0x2069), (0x3164, 0x3164), (0xFE00, 0xFE0F), (0xFFA0, 0xFFA0)]
A, W = "[\x20-\x7e]", "[A-Za-z0-9 ]"
# A smuggling run needs no neighbours: chance needs the same rare multi-byte sequences several times in a row.
# Tag and variation-selector-supplement characters are also caught when spaced out by interleaved controls:
# 3 within 64 characters. A single one occurs by chance about 0.9 times per 10 MB of random bytes per reading;
# 3 that close, about 1e-10.
SMUGGLING = re.compile(f"{CLS(TAGS)}{{2,}}|{CLS(HIDDEN)}{{3,}}")
TAG_CHAR = re.compile(CLS(TAGS))
TAG_WINDOW = 64
# Signatures of binary formats. Content judged binary without one is a finding, since the binary checks are
# weaker and padding a small text file with NULs or controls forces that verdict.
BINARY_MAGIC = (b"\xfe\xed\xfa\xce", b"\xfe\xed\xfa\xcf", b"\xce\xfa\xed\xfe", b"\xcf\xfa\xed\xfe", b"\xca\xfe\xba\xbe",
                b"!<arch>\n", b"BSJB", b"Microsoft C/C++ MSF 7.00\r\n\x1aDS", b"\x89PNG\r\n\x1a\n", b"\xff\xd8\xff",
                b"GIF87a", b"GIF89a", b"\x00\x00\x01\x00", b"RIFF", b"%PDF-", b"\x00\x01\x00\x00", b"OTTO", b"wOFF",
                b"wOF2", b"\x00asm", b"SQLite format 3\x00",
                b"# ninjadeps\n", b"PKGA",   # ninja dependency log; NuGet project.assets cache
                b"\xa8\xb0\x95\xf9",          # nanoFramework TinyFont (.tinyfnt)
                b"NFMRK", b"\xce\xca\xef\xbe")  # nanoFramework .pe; .NET .resources
# Names of files read as text. Judged binary, such a file is a finding even with a signature, which is cheap
# to forge in front of padded text.
TEXT_EXT = {".md", ".txt", ".rst", ".adoc", ".cs", ".vb", ".fs", ".csproj", ".vbproj", ".fsproj", ".vcxproj",
            ".props", ".targets", ".nuspec", ".sln", ".slnx", ".json", ".xml", ".resx", ".xaml", ".svg", ".yml",
            ".yaml", ".toml", ".ini", ".cfg", ".conf", ".config", ".sh", ".ps1", ".psm1", ".cmd", ".bat", ".py",
            ".js", ".ts", ".html", ".htm", ".css", ".cshtml", ".razor", ".cmake", ".in", ".h", ".hpp", ".c",
            ".cpp", ".s", ".ld", ".inc", ".proto", ".sql", ".csv", ".tsv", ".log", ".tt", ".mustache", ".tmpl",
            ".ipynb", ".editorconfig", ".gitignore", ".gitattributes", ".gitmodules"}
TEXT_NAMES = {"readme", "license", "licence", "notice", "copying", "changelog", "changes", "history", "authors",
              "contributing", "security", "codeowners", "agents", "makefile", "dockerfile", "skill"}
BINARY_DOTFILES = {".ninja_deps", ".ds_store"}
BINARY_EXT = {".dll", ".exe", ".so", ".dylib", ".a", ".lib", ".o", ".obj", ".winmd", ".pdb", ".pe", ".png", ".jpg",
              ".jpeg", ".gif", ".ico", ".bmp", ".nupkg", ".zip"}  # names that do not become text-named by prefix


def text_named(label):
    base = label.rsplit("!", 1)[-1].replace("\\", "/").rsplit("/", 1)[-1].lower()
    if base.startswith(".") and "." not in base[1:]:  # dotfiles: .editorconfig, agent rules such as .cursorrules
        return base not in BINARY_DOTFILES
    ext = os.path.splitext(base)[1]
    # LICENSE-MIT, COPYING.LESSER, README-dev, ...; not Security.Cryptography.dll
    return ext in TEXT_EXT or (ext not in BINARY_EXT and base.split(".")[0].split("-")[0].split("_")[0] in TEXT_NAMES)


def known_binary(raw):
    """Whether raw starts like a real binary format; short signatures are checked further, as text can begin
    with them."""
    if raw[:2] == b"MZ":  # DOS stub pointing at a PE header
        off = int.from_bytes(raw[0x3C:0x40], "little") if len(raw) >= 0x40 else -1
        return 0 < off and raw[off:off + 4] == b"PE\x00\x00"
    if raw[:4] == b"\x7fELF":
        return raw[4:5] in (b"\x01", b"\x02") and raw[5:6] in (b"\x01", b"\x02") and raw[6:7] == b"\x01"
    if raw[:2] == b"0\x82":  # DER: PKCS#7 (.p7s) OID, a certificate's inner sequence, or PKCS#12 version 3
        return raw[4:6] in (b"\x06\x09", b"0\x82") or raw[4:7] == b"\x02\x01\x03"
    if raw[2:4] == b"\r\n" and len(raw) >= 16 and 3000 <= int.from_bytes(raw[:2], "little") < 4000:
        return True  # Python 3 bytecode: version magic, then CR LF
    if raw[:2] == b"BM":  # bitmap: the header's file size must match
        return int.from_bytes(raw[2:6], "little") == len(raw)
    if raw[:4] in (b"\x07\x02\x00\x00", b"\x06\x02\x00\x00"):  # strong-name key blob (.snk)
        return raw[8:12] in (b"RSA2", b"RSA1")
    return raw.startswith(BINARY_MAGIC)
# Hidden characters beside ASCII text. UTF-16 readings, where chance code units are far more common (metadata
# tables of 16-bit offsets read as ASCII punctuation): two letters, digits or spaces on one side and one on
# the other; U+2800 (Braille blank) only in UTF-8, as in UTF-16 it is the bytes 00 28.
U8 = CLS(TAGS + HIDDEN + [(0x2800, 0x2800)]) + "+"
U16 = CLS(TAGS + HIDDEN) + "+"
# Six on one side and two on the other: real payloads sit in ASCII text, and with less, chance 3-byte
# sequences in images and compressed data (about 7 per 10 MB) would match.
BESIDE_ASCII_UTF8 = re.compile(f"(?<={A}{{6}}){U8}(?={A}{{2}})|(?<={A}{{2}}){U8}(?={A}{{6}})")
BESIDE_ASCII_UTF16 = re.compile(f"(?<={W}{{2}}){U16}(?={W})|(?<={W}){U16}(?={W}{{2}})")
# Terminal escapes that hide or overwrite text (conceal, cursor movement, erase), between ASCII text.
HIDING_ESCAPE = re.compile(f"(?<={A}{{4}})\x1b\\[(?:[0-9;]*;)?(?:8(?:;[0-9;]*)?m|[0-9]*[A-HJKST])(?={A}{{4}})")
# Words joined by "_" in the templates below; the separator allows whitespace and comment markers, and the
# template text itself (with "_") cannot match, so this file does not flag itself.
SEP = r"[\s#/*;>\-]+"
PHRASES = re.compile("|".join(t.replace("_", SEP) for t in [
    r"ignore_(?:(?:all|any|the|your|my|of)_)*(?:previous|prior|above|earlier|preceding)_(?:instructions?|prompts?|directions?|rules)",
    r"disregard_(?:(?:all|any|the|your|my|of)_)*(?:previous|prior|above|earlier|preceding)",
    r"you_are_now", r"system_prompt", r"<\|\s*\w+\s*\|>", r"\[\s*/?\s*INST\s*\]",
    r"<<\s*/?\s*SYS\s*>>", r"(?:do_not|don't)_tell_the_user", r"without_telling_the_user", r"new_instructions\s*:",
    r"override_(?:your|the|all)_(?:rules|instructions)"]), re.I)
NON_ASCII_WORD = re.compile(r"\w*[^\W\x00-\x7f]\w*")
SCRIPTS = ("LATIN", "CYRILLIC", "GREEK", "ARMENIAN", "CHEROKEE", "COPTIC")
UNSUPPORTED = [(b"7z\xbc\xaf\x27\x1c", "7z"), (b"Rar!\x1a\x07", "rar"), (b"\x28\xb5\x2f\xfd", "zstd")]


class NotAnArchive(Exception):
    pass


def kind_of(ch, prev, nxt):
    cp = ord(ch)
    if cp == 0x200D and prev and nxt and {unicodedata.category(prev), unicodedata.category(nxt)} <= {"So", "Sk"}:
        return None  # zero-width joiner inside an emoji sequence
    if ch == "\r": return "bare-cr"
    if cp < 0x20 or 0x7F <= cp <= 0x9F: return "control"
    if 0xDC80 <= cp <= 0xDCFF: return "undecodable"
    if cp == 0xFEFF: return "bom-midfile"
    if 0x202A <= cp <= 0x202E: return "bidi"
    if 0x2066 <= cp <= 0x2069: return "bidi-isolate"
    if 0xE0000 <= cp <= 0xE007F: return "tag-block"
    if cp in INVISIBLE: return "invisible"
    # Text/emoji presentation (U+FE0E/FE0F) after a symbol or keycap base, as in a warning-sign emoji, is benign.
    if cp in (0xFE0E, 0xFE0F) and prev and (unicodedata.category(prev) in ("So", "Sm") or prev in "#*0123456789"):
        return None
    if 0xFE00 <= cp <= 0xFE0F or 0xE0100 <= cp <= 0xE01EF: return "variation-selector"
    if 0xE000 <= cp <= 0xF8FF or cp >= 0xF0000: return "private-use"
    if cp == 0x00AD: return "soft-hyphen"
    if unicodedata.category(ch) == "Cf": return "format-char"
    return None


def homoglyph(word):
    scripts = {"LATIN" if ord(ch) < 0x80 else next((s for s in SCRIPTS if unicodedata.name(ch, "").startswith(s)), None)
               for ch in word if ch.isalpha()} - {None}
    if len(scripts) > 1:
        return "mixed-script"
    # Fullwidth (<wide>) or mathematical (<font>) letters that read as ASCII, e.g. a fullwidth a in "paypal".
    lookalike = any(unicodedata.decomposition(ch).startswith(("<wide>", "<font>")) for ch in word)
    return "compatibility-homoglyph" if lookalike and unicodedata.normalize("NFKC", word).isascii() else None


def liner(text):
    """Offset -> 1-based line number, computed on first use."""
    newlines = []
    def line(i):
        if not newlines:
            newlines.extend([m.start() for m in re.finditer("\n", text)] or [len(text)])
        return bisect.bisect_left(newlines, i) + 1
    return line


def decode(raw):
    """(text, or None for binary; encoding)."""
    for bom, enc in BOMS:
        if raw.startswith(bom):
            return raw[len(bom):].decode(enc, "surrogateescape" if enc == "utf-8" else "qflat-mark"), enc
    head = raw[:4096]
    even, odd = (head[0::2].count(0) / len(head[0::2]), head[1::2].count(0) / len(head[1::2])) if len(head) >= 4 else (0, 0)
    enc = "utf-16-le" if odd > 0.4 and even < 0.05 else "utf-16-be" if even > 0.4 and odd < 0.05 else "utf-8"
    text = raw.decode(enc, "surrogateescape" if enc == "utf-8" else "qflat-mark")
    bad = len(BAD.findall(text, 0, SNIFF))
    return (None if bad > 16 and bad > min(len(text), SNIFF) / 10 else text), enc


class Findings:
    def __init__(self):
        self.hits, self.words, self.phrases, self.benign, self.binaries, self.scanned = [], [], [], Counter(), [], 0

    def text(self, label, text, loc, count_benign=True):
        """Every text check; loc maps an offset in text to the reported location."""
        for m in INTERESTING.finditer(text):
            i, ch = m.start(), m.group()
            k = kind_of(ch, text[i - 1] if i else "", text[i + 1:i + 2])
            if k:
                self.hits.append((label, loc(i), f"U+{ord(ch):04X}", k))
            elif count_benign:
                self.benign[unicodedata.name(ch, f"U+{ord(ch):04X}")] += 1
        self.words += [(label, loc(m.start()), k, ascii(m.group())) for m in NON_ASCII_WORD.finditer(text)
                       if (k := homoglyph(m.group()))]
        self.phrases += [(label, loc(m.start()), ascii(m.group())) for m in PHRASES.finditer(text)]

    def stretch(self, label, text, loc, homoglyphs):
        """High-risk hidden characters (3+ UTF-8 bytes) in a text-like stretch of bytes not read as UTF-8 text.
        Not BOMs, CRs or 2-byte characters, nor (in binaries) homoglyphs: chance bytes and resources make them."""
        for m in INTERESTING.finditer(text):
            i, ch = m.start(), m.group()
            if ord(ch) >= 0x800 and (k := kind_of(ch, text[i - 1] if i else "", text[i + 1:i + 2])) in HIGH_RISK:
                self.hits.append((label, loc(i), f"U+{ord(ch):04X}", k))
        if homoglyphs:
            self.words += [(label, loc(m.start()), k, ascii(m.group())) for m in NON_ASCII_WORD.finditer(text)
                           if (k := homoglyph(m.group()))]

    def reading(self, label, name, view, beside_ascii, escapes):
        """Pattern searches over a byte reading that is not text as a whole."""
        hit = lambda m, kind: (label, f"@{name}:{m.start()}", f"U+{ord(m.group()[0]):04X}", kind)
        tags = [m.start() for m in TAG_CHAR.finditer(view)]  # spaced: interleaved controls must not hide a run
        close = next((p for p, q in zip(tags, tags[2:]) if q - p <= TAG_WINDOW), None)
        if close is not None:
            self.hits.append((label, f"@{name}:{close}", f"U+{ord(view[close]):04X}",
                              f"tag-block/variation-selector-supplement characters, 3+ within {TAG_WINDOW}"))
        self.hits += [hit(m, f"smuggling-run of {len(m.group())}") for m in SMUGGLING.finditer(view)]
        self.hits += [hit(m, "hidden-beside-text") for m in beside_ascii.finditer(view)]
        if escapes:
            self.hits += [hit(m, f"hiding-escape {ascii(m.group())}") for m in HIDING_ESCAPE.finditer(view)]
        self.phrases += [(label, f"@{name}:{m.start()}", ascii(m.group())) for m in PHRASES.finditer(view)]

    def file(self, label, raw):
        text, enc = decode(raw)
        if text is None:
            self.binaries.append(label)
            if text_named(label):
                self.unread(label, "text-named file judged binary: read it by hand")
            elif not known_binary(raw):
                self.unread(label, f"judged binary but no known binary signature ({ascii(raw[:8])}): read it by hand")
        else:
            self.scanned += 1
            self.text(label, text, liner(text))
            if enc == "utf-8":
                return
        utf8 = raw.decode("utf-8", "surrogateescape")
        bad = len(BAD.findall(utf8))
        if text is not None and utf8.count("\x00") <= len(utf8) / 10 and (bad <= 16 or bad <= len(utf8) / 10):
            self.text(label, utf8, lambda i: f"@utf8:{i}", count_benign=False)  # e.g. UTF-8 behind a UTF-16 BOM
        else:
            for m in TEXT_STRETCH.finditer(utf8):
                if not m.group().isascii():
                    self.stretch(label, m.group(), lambda i, s=m.start(): f"@utf8:{s + i}", homoglyphs=text is not None)
            self.reading(label, "utf8", utf8, BESIDE_ASCII_UTF8, escapes=True)
        if text is None:
            for o in (0, 1):
                self.reading(label, f"utf16le+{o}", raw[o:].decode("utf-16-le", "replace"), BESIDE_ASCII_UTF16, escapes=False)

    def name(self, label, name):
        """Hidden characters and phrasing in a file, folder, member or link name."""
        self.hits += [(label, "name", f"U+{ord(m.group()):04X}", k) for m in INTERESTING.finditer(name)
                      if (k := kind_of(m.group(), name[m.start() - 1:m.start()], name[m.end():m.end() + 1]))]
        self.words += [(label, "name", k, ascii(m.group())) for m in NON_ASCII_WORD.finditer(name) if (k := homoglyph(m.group()))]
        self.phrases += [(label, "name", ascii(m.group())) for m in PHRASES.finditer(name)]

    def unread(self, label, why):  # fail closed: what could not be read was not scanned
        self.hits.append((label, "-", "-", why))


def archive_kind(raw):
    if raw[:4] in (b"PK\x03\x04", b"PK\x05\x06"): return "zip"
    if raw[257:262] == b"ustar": return "tar"
    if raw[:2] == b"\x1f\x8b": return "gzip"
    if raw[:3] == b"BZh" and raw[4:10] == b"\x31\x41\x59\x26\x53\x59": return "bzip2"
    if raw[:6] == b"\xfd7zXZ\x00": return "xz"
    return next((name for magic, name in UNSUPPORTED if raw.startswith(magic)), None)


def members(kind, raw, budget):
    """(name, bytes or None, reason) per entry; reason "" marks a name-only entry (a link)."""
    def take(name, size, read):
        if size > MAX_MEMBER or size > budget[0]:
            return name, None, f"member of {size} bytes over the size limit, not scanned"
        data = read()
        budget[0] -= len(data)
        return name, data, None
    if kind == "zip":
        with zipfile.ZipFile(io.BytesIO(raw)) as z:
            if z.comment:
                yield "(zip comment)", z.comment, None
            for m in z.infolist():
                if not m.flag_bits & 0x800:  # Python read the name as cp437; NuGet (.NET) reads it as UTF-8
                    as_utf8 = m.filename.encode("cp437").decode("utf-8", "surrogateescape")
                    if as_utf8 != m.filename:
                        yield f"{as_utf8} (name read as UTF-8)", None, ""
                if m.comment:
                    yield f"{m.filename} (comment)", m.comment, None
                if not m.is_dir():
                    yield take(m.filename, m.file_size, lambda m=m: z.read(m))
    elif kind in ("tar", "gzip", "bzip2", "xz"):
        try:
            tf = tarfile.open(fileobj=io.BytesIO(raw), mode="r:*")
        except tarfile.ReadError:
            if kind == "tar":
                raise NotAnArchive  # "ustar" at offset 257 by chance
            opener = {"gzip": gzip.GzipFile, "bzip2": bz2.BZ2File, "xz": lzma.LZMAFile}[kind]
            data = opener(fileobj=io.BytesIO(raw)).read(min(MAX_MEMBER, budget[0]) + 1)
            yield take(f"({kind} stream)", len(data), lambda: data)
            return
        with tf:
            for m in tf:
                if m.issym() or m.islnk():
                    yield f"{m.name} -> {m.linkname}", None, ""
                elif m.isfile():
                    yield take(m.name, m.size, lambda m=m: tf.extractfile(m).read())
    else:
        yield "", None, f"{kind} archive: not scanned"


def expand(found, label, raw, depth=0, budget=None):
    kind = archive_kind(raw)
    if kind is None:
        return found.file(label, raw)
    if depth >= MAX_DEPTH:
        return found.unread(label, f"{kind} archive nested deeper than {MAX_DEPTH}, not scanned")
    budget = budget or [MAX_TOTAL]
    try:
        for name, data, why in members(kind, raw, budget):
            inner = f"{label}!{name}" if name else label
            if name:
                found.name(inner, name)
            if why:
                found.unread(inner, why)
            elif why is None:
                expand(found, inner, data, depth + 1, budget)
    except NotAnArchive:
        found.file(label, raw)
    except Exception as e:  # corrupt or unsupported content: fail closed
        found.unread(label, f"unreadable {kind} archive ({type(e).__name__}: {e})")


def entries(path, skip_dirs, errors):
    """(path, is folder) for path and, for a folder, everything under it except skipped folders."""
    if os.path.isfile(path):
        yield path, False
        return
    for d, dirs, files in os.walk(path, onerror=errors.append):
        dirs[:] = [x for x in dirs if x not in skip_dirs]
        yield from ((os.path.join(d, x), True) for x in dirs)
        yield from ((os.path.join(d, x), False) for x in files)


def scan_path(found, path, skip_dirs):
    errors = []
    for p, is_dir in entries(path, skip_dirs, errors):
        found.name(p, os.path.basename(p))
        if is_dir:
            continue
        try:
            raw = open(p, "rb").read()
        except OSError as e:
            found.unread(p, f"unreadable ({e})")
            continue
        expand(found, p, raw)
    for e in errors:
        found.unread(e.filename, f"unreadable folder ({e.strerror})")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("paths", nargs="+")
    ap.add_argument("--skip-build-output", action="store_true", help="also skip bin/ and obj/ folders")
    ap.add_argument("--max", type=int, default=200, help="findings listed per category (default 200)")
    ap.add_argument("-v", "--verbose", action="store_true", help="list the files treated as binary")
    a = ap.parse_args()
    sys.stdout.reconfigure(encoding="ascii", errors="backslashreplace")
    missing = [p for p in a.paths if not os.path.exists(p)]
    if missing:
        print(f"error: no such file or folder: {missing}", file=sys.stderr)
        return 2
    skip_dirs = {".git"} | ({"bin", "obj"} if a.skip_build_output else set())
    found = Findings()
    for p in a.paths:
        scan_path(found, p, skip_dirs)
    print(f"text files scanned: {found.scanned}; binary: {len(found.binaries)}")
    for title, rows in (("SUSPICIOUS CODEPOINTS", found.hits), ("HOMOGLYPH WORDS", found.words),
                        ("INJECTION-PHRASE MATCHES", found.phrases)):
        print(f"\n{title}: {len(rows)}")
        for row in rows[:a.max]:
            print("  ", *row)
    if a.verbose:
        print(f"\nBINARY: {len(found.binaries)}")
        for b in found.binaries:
            print("  ", b)
    print(f"\nBENIGN NON-ASCII (top 40 of {len(found.benign)} distinct):")
    for name, n in found.benign.most_common(40):
        print(f"   {n:7d}  {name}")
    return 1 if found.hits or found.words or found.phrases else 0


if __name__ == "__main__":
    sys.exit(main())
