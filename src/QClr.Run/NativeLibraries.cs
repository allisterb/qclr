namespace QClr.Run;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// What qclr-run needs from a 64-bit little-endian ELF file (task 0012): its type and machine, and from its dynamic
/// section the SONAME, NEEDED, RPATH and RUNPATH entries and the version needs (<c>.gnu.version_r</c>).
/// </summary>
public sealed record ElfFile(ushort Type, ushort Machine, string? SoName, IReadOnlyList<string> Needed, IReadOnlyList<string> RPath,
                             IReadOnlyList<string> RunPath, IReadOnlyList<string> VersionNeedFiles, IReadOnlyList<string> VersionNeedNames,
                             bool Executable = false)
{
    #region Properties
    /// <summary>The architecture name of <see cref="Machine"/> (<c>x86_64</c>, <c>aarch64</c>), or null.</summary>
    public string? Arch => MachineArch(Machine);

    /// <summary>
    /// Linked against a Linux C library: a NEEDED <c>ld-linux*</c> or <c>ld-musl*</c>, or a <c>GLIBC_*</c> version need
    /// (QNX's libc is <c>libc.so.6</c> too, so that name says nothing).
    /// </summary>
    public bool LooksLinux => Needed.Any(n => n.StartsWith("ld-linux", StringComparison.Ordinal) || n.StartsWith("ld-musl", StringComparison.Ordinal)) ||
                              VersionNeedNames.Any(v => v.StartsWith("GLIBC_", StringComparison.Ordinal));
    #endregion

    #region Methods
    public static string? MachineArch(ushort machine) => machine switch { MachineX86_64 => "x86_64", MachineAArch64 => "aarch64", _ => null };

    /// <summary>Reads an ELF file, checking its magic before reading it whole (a wildcard can catch large non-ELF files).</summary>
    public static ElfFile Read(string path)
    {
        using (var stream = File.OpenRead(path))
        {
            var magic = new byte[4];
            if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) < 4 || !magic.AsSpan().SequenceEqual(Magic)) throw new FormatException("not an ELF file");
        }
        return Read(File.ReadAllBytes(path));
    }

    /// <summary>Parses an ELF image; throws <see cref="FormatException"/> saying what is wrong.</summary>
    public static ElfFile Read(byte[] elf)
    {
        if (elf.Length < 64 || !elf.AsSpan(0, 4).SequenceEqual(Magic)) throw new FormatException("not an ELF file");
        if (elf[4] != 2) throw new FormatException("not a 64-bit ELF file");
        if (elf[5] != 1) throw new FormatException("not a little-endian ELF file");
        var type = U16(elf, 16);
        var machine = U16(elf, 18);
        var (phoff, phentsize, phnum) = (U64(elf, 32), U16(elf, 54), U16(elf, 56));
        if (phnum > 0 && phentsize != 56) throw new FormatException($"program header entries are {phentsize} bytes, not 56");
        var segments = Enumerable.Range(0, phnum).Select(i => Checked(elf, phoff + (ulong)i * phentsize, 56))
                                 .Select(o => (Type: U32(elf, o), Offset: U64(elf, o + 8), VAddr: U64(elf, o + 16), FileSize: U64(elf, o + 32)))
                                 .ToList();
        var dynamic = segments.FirstOrDefault(s => s.Type == SegmentDynamic);
        if (dynamic.Type != SegmentDynamic) return new(type, machine, null, [], [], [], [], [], segments.Any(g => g.Type == SegmentInterp));

        // the dynamic section's addresses are virtual: map them through the loadable segments (offsets are compared
        // with the file's length before they are added, so nothing can wrap)
        int FileOffset(ulong address) =>
            segments.Where(s => s.Type == SegmentLoad && address >= s.VAddr && address - s.VAddr < s.FileSize)
                    .Select(s => (int?)Offset(elf, s.Offset, address - s.VAddr, 0)).FirstOrDefault()
            ?? throw new FormatException($"dynamic address 0x{address:x} is in no loadable segment");

        var dynamicStart = Checked(elf, dynamic.Offset, 0);
        var dynamicEnd = dynamic.FileSize <= (ulong)(elf.Length - dynamicStart) ? dynamicStart + (int)dynamic.FileSize : elf.Length;
        var entries = new List<(long Tag, ulong Value)>();
        for (var o = dynamicStart; o + 16 <= dynamicEnd; o += 16)
        {
            var tag = (long)U64(elf, o);
            if (tag == 0) break;
            // each NEEDED or path entry decodes a string, so their number bounds the memory a crafted file costs
            if (entries.Count == MaxDynamicEntries) throw new FormatException($"more than {MaxDynamicEntries} dynamic entries");
            entries.Add((tag, U64(elf, o + 8)));
        }
        ulong? Value(long tag) => entries.Where(e => e.Tag == tag).Select(e => (ulong?)e.Value).FirstOrDefault();
        var strtab = Value(TagStrTab) is { } s ? FileOffset(s) : throw new FormatException("no DT_STRTAB");
        var strsz = Value(TagStrSz) ?? 0;
        if (strsz > (ulong)(elf.Length - strtab)) throw new FormatException("DT_STRSZ runs past the end of the file");
        var strEnd = strsz == 0 ? elf.Length : strtab + (int)strsz;
        string Str(ulong offset) => offset < (ulong)(strEnd - strtab) ? CString(elf, strtab + (int)offset, strEnd)
                                                                       : throw new FormatException("string offset outside DT_STRTAB");
        IReadOnlyList<string> All(long tag) => entries.Where(e => e.Tag == tag).Select(e => Str(e.Value)).ToList();
        // one entry splits into up to 2048 folders, so the folders have a budget of their own
        IReadOnlyList<string> Paths(long tag) => All(tag).SelectMany(p => p.Split(':', StringSplitOptions.RemoveEmptyEntries)).Take(MaxSearchFolders + 1).ToList();
        var (rpath, runpath) = (Paths(TagRPath), Paths(TagRunPath));
        if (rpath.Count + runpath.Count > MaxSearchFolders) throw new FormatException($"more than {MaxSearchFolders} DT_RPATH and DT_RUNPATH folders");

        // .gnu.version_r: Elf64_Verneed (cnt @2, file @4, aux @8, next @12) and Elf64_Vernaux (name @8, next @12), with
        // one budget for the whole walk, since a crafted file can share one aux chain among many entries
        var (files, names) = (new List<string>(), new List<string>());
        void Add(List<string> list, string value)
        {
            if (files.Count + names.Count >= MaxVersionNeeds) throw new FormatException($"more than {MaxVersionNeeds} version needs");
            list.Add(value);
        }
        if (Value(TagVerNeed) is { } verneed)
        {
            var count = (int)Math.Min(Value(TagVerNeedNum) ?? 0, MaxVersionNeeds);
            var entry = Checked(elf, (ulong)FileOffset(verneed), 16);
            for (var i = 0; i < count; i++)
            {
                Add(files, Str(U32(elf, entry + 4)));
                var cnt = U16(elf, entry + 2);
                var a = cnt > 0 ? Offset(elf, (ulong)entry, U32(elf, entry + 8), 16) : 0;
                for (var j = 0; j < cnt; j++)
                {
                    Add(names, Str(U32(elf, a + 8)));
                    var next = U32(elf, a + 12);
                    if (j + 1 == cnt || next == 0) break;
                    a = Offset(elf, (ulong)a, next, 16);
                }
                var nextEntry = U32(elf, entry + 12);
                if (i + 1 == count || nextEntry == 0) break;
                entry = Offset(elf, (ulong)entry, nextEntry, 16);
            }
        }
        // a position-independent executable is ET_DYN too: it has a program interpreter or DF_1_PIE
        var executable = segments.Any(g => g.Type == SegmentInterp) || ((Value(TagFlags1) ?? 0) & Flag1Pie) != 0;
        return new(type, machine, All(TagSoName).FirstOrDefault(), All(TagNeeded), rpath, runpath, files, names, executable);
    }

    // An offset that leaves room for length bytes
    private static int Checked(byte[] elf, ulong offset, int length) =>
        offset <= (ulong)elf.Length && (ulong)elf.Length - offset >= (ulong)length ? (int)offset : throw new FormatException("truncated ELF file");

    // start + delta, checked like Checked; delta is compared with the length first, so the sum can't wrap
    private static int Offset(byte[] elf, ulong start, ulong delta, int length) =>
        start <= (ulong)elf.Length && delta <= (ulong)elf.Length ? Checked(elf, start + delta, length) : throw new FormatException("truncated ELF file");

    private static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(Checked(b, (ulong)o, 2)));

    private static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(Checked(b, (ulong)o, 4)));

    private static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(Checked(b, (ulong)o, 8)));

    // A NUL-terminated string at o, inside the string table (which ends at limit) and at most MaxString bytes
    private static string CString(byte[] b, int o, int limit)
    {
        var end = Array.IndexOf(b, (byte)0, o, Math.Min(limit - o, MaxString + 1));
        return end < 0 ? throw new FormatException($"a string is unterminated or longer than {MaxString} bytes") : Encoding.UTF8.GetString(b, o, end - o);
    }
    #endregion

    #region Fields
    public const ushort TypeShared = 3;

    public const ushort MachineX86_64 = 62;

    public const ushort MachineAArch64 = 183;

    private static readonly byte[] Magic = [0x7f, (byte)'E', (byte)'L', (byte)'F'];

    private const uint SegmentLoad = 1;

    private const uint SegmentDynamic = 2;

    private const uint SegmentInterp = 3;

    private const long TagNeeded = 1, TagStrTab = 5, TagStrSz = 10, TagSoName = 14, TagRPath = 15, TagRunPath = 29;

    private const long TagFlags1 = 0x6ffffffb, TagVerNeed = 0x6ffffffe, TagVerNeedNum = 0x6fffffff;

    private const ulong Flag1Pie = 0x08000000;

    // Limits that real libraries are far below (PATH_MAX; ORT's largest has 22 version needs and about 100 dynamic
    // entries), so crafted input costs little
    private const int MaxString = 4096, MaxVersionNeeds = 4096, MaxDynamicEntries = 4096, MaxSearchFolders = 4096;
    #endregion
}

/// <summary>One <c>--native-file ARCH|LOCAL|NAME</c>: a library built for ARCH, and its name on the target (empty: the SONAME).</summary>
public sealed record NativeFileSpec(string Arch, string Local, string? Name)
{
    #region Methods
    public static NativeFileSpec Parse(string value)
    {
        var parts = value.Split('|');
        if (parts.Length is < 2 or > 3 || parts[1].Length == 0)
            throw new ToolException($"--native-file '{value}' must be ARCH|PATH or ARCH|PATH|NAME", "QCLR1049");
        if (!Target.Architectures.Contains(parts[0]))
            throw new ToolException($"--native-file '{value}': the architecture must be one of {string.Join(", ", Target.Architectures)}", "QCLR1049");
        return new(parts[0], parts[1], parts.Length == 3 && parts[2].Length > 0 ? parts[2] : null);
    }
    #endregion
}

/// <summary>A native library chosen for the target: its name in <c>native/</c>, the file to upload and its ELF facts.</summary>
public sealed record NativeLibrary(string Name, DeployFile File, ElfFile Elf);

/// <summary>Choosing, checking and naming the native libraries of a Mono app for the target's architecture (task 0012).</summary>
public static class NativeLibraries
{
    #region Methods
    /// <summary>
    /// The libraries built for <paramref name="arch"/>, checked (an ELF shared library for that machine) and named
    /// (the spec's name, else the SONAME, else the file name), with the warnings about them. Fails with QCLR1049 when
    /// libraries are given for other architectures only.
    /// </summary>
    public static (IReadOnlyList<NativeLibrary> Libraries, IReadOnlyList<string> Warnings) Select(IEnumerable<NativeFileSpec> specs, string arch)
    {
        var all = specs.ToList();
        var chosen = all.Where(s => s.Arch == arch).ToList();
        if (all.Count > 0 && chosen.Count == 0)
            throw new ToolException($"the native libraries are for {string.Join(" and ", all.Select(s => s.Arch).Distinct())} only, not the target's {arch}", "QCLR1049");
        var libraries = chosen.Select(s => Check(s, arch)).ToList();
        // a file listed twice (two TargetNames) warns once
        var warnings = libraries.DistinctBy(l => l.File.Local).SelectMany(l => Warnings(l.Elf, l.File.Local)).ToList();
        return (libraries, warnings);
    }

    /// <summary>Warnings about one library: a Linux build, or a DT_RPATH folder searched before LD_LIBRARY_PATH.</summary>
    public static IEnumerable<string> Warnings(ElfFile elf, string local) =>
        (elf.LooksLinux ? [$"warning: {local} looks like a Linux build (it needs ld-linux or GLIBC_ versions); QNX can't load it"] : Array.Empty<string>())
        .Concat(elf.RPath.Where(p => p.StartsWith('/')).Distinct(StringComparer.Ordinal).Select(p =>
            $"warning: {local} has DT_RPATH {Printable(p)}, which QNX's loader searches before LD_LIBRARY_PATH: a library there is loaded instead of the deployed one"));

    /// <summary>
    /// Warnings for each NEEDED name that is neither another of <paramref name="libraries"/> nor in
    /// <paramref name="available"/> (the runtime's libraries and the target's library folders): QNX then reports the
    /// library that needs it as "cannot be found", so the DllNotFoundException names the wrong file.
    /// </summary>
    public static IReadOnlyList<string> MissingNeeded(IReadOnlyList<NativeLibrary> libraries, IReadOnlySet<string> available)
    {
        var names = libraries.Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
        return libraries.SelectMany(l => l.Elf.Needed.Where(n => !names.Contains(n) && !available.Contains(n))
                                          .Select(n => $"warning: native/{l.Name} needs {Printable(n)}, which is in neither the native set, the runtime nor the target's library path; loading {l.Name} will fail"))
                        .Distinct().ToList();
    }

    /// <summary>Shell text listing the file names in the target's default library path (<c>getconf _CS_LIBPATH</c>) and in <paramref name="folders"/>.</summary>
    public static string ListCommand(IEnumerable<string> folders) =>
        $"for d in $(getconf _CS_LIBPATH | tr ':' ' ') {RemoteShell.QuoteAll(folders)}; do ls -1 \"$d\" 2>/dev/null; done; true";

    /// <summary>
    /// The folders <see cref="ListCommand"/> lists besides the default path: the absolute ones in the user's
    /// LD_LIBRARY_PATH and in the libraries' RPATH and RUNPATH. One RUNPATH strictly serves only its own library's
    /// NEEDED, so merging them can hide a missing library, never invent one.
    /// </summary>
    public static IReadOnlyList<string> SearchFolders(IEnumerable<KeyValuePair<string, string>> environment, IEnumerable<NativeLibrary> libraries) =>
        environment.Where(e => e.Key == "LD_LIBRARY_PATH").SelectMany(e => e.Value.Split(':'))
                   .Concat(libraries.SelectMany(l => l.Elf.RPath.Concat(l.Elf.RunPath)))
                   .Where(RemoteShell.IsAbsolutePath).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The library names <see cref="MissingNeeded"/> takes as present: <see cref="ListCommand"/>'s lines and the runtime's <c>lib/</c> files.</summary>
    public static IReadOnlySet<string> Available(string listing, IEnumerable<DeployFile> runtimeFiles) =>
        listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Concat(runtimeFiles.Select(f => f.Relative).Where(r => r.StartsWith("lib/", StringComparison.Ordinal)).Select(r => r[4..]))
               .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// A string from an ELF file, fit for a message: control, format (bidi, zero-width, the Tag block) and line or
    /// paragraph separator characters become <c>?</c>, one per code point.
    /// </summary>
    public static string Printable(string s) =>
        string.Concat(s.EnumerateRunes().Select(r => Rune.IsControl(r) || Rune.GetUnicodeCategory(r) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                                                                                                  or UnicodeCategory.ParagraphSeparator ? "?" : r.ToString()));

    private static NativeLibrary Check(NativeFileSpec spec, string arch)
    {
        if (!File.Exists(spec.Local)) throw new ToolException($"native library {spec.Local} doesn't exist", "QCLR1049");
        ElfFile elf;
        try { elf = ElfFile.Read(spec.Local); }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"{spec.Local} isn't a usable native library: {e.Message}", "QCLR1049");
        }
        if (elf.Type != ElfFile.TypeShared || elf.Executable)
            throw new ToolException($"{spec.Local} isn't a shared library ({(elf.Executable ? "it is an executable" : $"ELF type {elf.Type}")})", "QCLR1049");
        if (elf.Arch != arch)
            throw new ToolException($"{spec.Local} is built for {elf.Arch ?? $"ELF machine {elf.Machine}"}, but its item says {arch}", "QCLR1049");
        var name = spec.Name ?? elf.SoName ?? Path.GetFileName(spec.Local);
        if (!RemoteShell.IsName(name)) throw new ToolException($"{spec.Local}: its target name '{Printable(name)}' isn't {RemoteShell.NameCharacters}", "QCLR1049");
        return new(name, DeployFile.Of(spec.Local, $"{Folder}/{name}"), elf);
    }
    #endregion

    #region Fields
    /// <summary>The app subfolder native libraries go to, put first on LD_LIBRARY_PATH.</summary>
    public const string Folder = "native";
    #endregion
}
