namespace QClr.Run.Tests;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// Builds small synthetic 64-bit little-endian ELF images, written independently of <see cref="ElfFile"/>: a header,
/// a PT_LOAD covering the whole file at <see cref="Base"/>, a PT_DYNAMIC, the dynamic entries, the version needs and,
/// last in the file, the string table (or, with DynamicLast, the dynamic entries). <see cref="Layout"/> gives the offsets so tests can corrupt them.
/// </summary>
public sealed class ElfBuilder
{
    public ushort Type { get; init; } = 3;

    public ushort Machine { get; init; } = 62;

    public string? SoName { get; init; }

    public string[] Needed { get; init; } = [];

    public string? RPath { get; init; }

    public string? RunPath { get; init; }

    public (string File, string[] Names)[] VersionNeeds { get; init; } = [];

    public bool WithStrSz { get; init; } = true;

    public bool WithStrTab { get; init; } = true;

    public bool WithDynamic { get; init; } = true;

    /// <summary>Adds a PT_INTERP segment naming /usr/lib/ldqnx-64.so.2, as an executable has.</summary>
    public bool WithInterp { get; init; }

    /// <summary>A DT_FLAGS_1 entry with this value, if set.</summary>
    public ulong? Flags1 { get; init; }

    /// <summary>Puts the dynamic entries last in the file instead of the string table.</summary>
    public bool DynamicLast { get; init; }

    public ulong Base { get; init; } = 0x400000;

    public sealed record Offsets(int PhOff, int LoadPhdr, int DynamicPhdr, int Dynamic, int DynamicCount, int VerNeed, int StrTab, int StrSz);

    public Offsets Layout { get; private set; } = null!;

    public const int PhdrSize = 56;

    private const string Interp = "/usr/lib/ldqnx-64.so.2";

    public byte[] Build()
    {
        var strings = new List<byte> { 0 };
        int Add(string s)
        {
            var offset = strings.Count;
            strings.AddRange(Encoding.UTF8.GetBytes(s));
            strings.Add(0);
            return offset;
        }
        var needed = Needed.Select(Add).ToList();
        int? soname = SoName is null ? null : Add(SoName);
        int? rpath = RPath is null ? null : Add(RPath);
        int? runpath = RunPath is null ? null : Add(RunPath);
        var vn = VersionNeeds.Select(v => (File: Add(v.File), Names: v.Names.Select(Add).ToList())).ToList();

        const int phoff = 64;
        var phnum = 1 + (WithDynamic ? 1 : 0) + (WithInterp ? 1 : 0);
        var interpOff = phoff + phnum * PhdrSize;
        var interpLen = WithInterp ? Interp.Length + 1 : 0;
        var dynCount = needed.Count + (soname is null ? 0 : 1) + (rpath is null ? 0 : 1) + (runpath is null ? 0 : 1)
                       + (WithStrTab ? 1 : 0) + (WithStrSz ? 1 : 0) + (vn.Count > 0 ? 2 : 0) + (Flags1 is null ? 0 : 1) + 1;
        var dynLen = dynCount * 16;
        var verLen = vn.Sum(v => 16 + 16 * v.Names.Count);
        var first = (interpOff + interpLen + 7) / 8 * 8;
        int dynOff, verOff, strOff, total;
        if (DynamicLast)
        {
            verOff = first;
            strOff = verOff + verLen;
            dynOff = (strOff + strings.Count + 7) / 8 * 8;
            total = dynOff + dynLen;
        }
        else
        {
            dynOff = first;
            verOff = dynOff + dynLen;
            strOff = verOff + verLen;
            total = strOff + strings.Count;
        }

        var dyn = new List<(long Tag, ulong Value)>();
        dyn.AddRange(needed.Select(n => (1L, (ulong)n)));
        if (soname is { } so) dyn.Add((14, (ulong)so));
        if (rpath is { } rp) dyn.Add((15, (ulong)rp));
        if (runpath is { } rn) dyn.Add((29, (ulong)rn));
        if (WithStrTab) dyn.Add((5, Base + (ulong)strOff));
        if (WithStrSz) dyn.Add((10, (ulong)strings.Count));
        if (vn.Count > 0)
        {
            dyn.Add((0x6ffffffe, Base + (ulong)verOff));
            dyn.Add((0x6fffffff, (ulong)vn.Count));
        }
        if (Flags1 is { } flags) dyn.Add((0x6ffffffb, flags));
        dyn.Add((0, 0));

        var b = new byte[total];
        b[0] = 0x7f; b[1] = (byte)'E'; b[2] = (byte)'L'; b[3] = (byte)'F';
        b[4] = 2; b[5] = 1; b[6] = 1;
        U16(b, 16, Type); U16(b, 18, Machine); U32(b, 20, 1);
        U64(b, 32, phoff); U16(b, 52, 64); U16(b, 54, PhdrSize); U16(b, 56, (ushort)phnum);
        // PT_LOAD over the whole file, then PT_DYNAMIC and PT_INTERP
        Phdr(b, phoff, 1, 0, Base, (ulong)total);
        var next = phoff + PhdrSize;
        var dynamicPhdr = next;
        if (WithDynamic)
        {
            Phdr(b, next, 2, (ulong)dynOff, Base + (ulong)dynOff, (ulong)dynLen);
            next += PhdrSize;
        }
        if (WithInterp)
        {
            Phdr(b, next, 3, (ulong)interpOff, Base + (ulong)interpOff, (ulong)interpLen);
            Encoding.ASCII.GetBytes(Interp).CopyTo(b, interpOff);
        }
        for (var i = 0; i < dyn.Count; i++)
        {
            U64(b, dynOff + i * 16, (ulong)dyn[i].Tag);
            U64(b, dynOff + i * 16 + 8, dyn[i].Value);
        }
        var o = verOff;
        for (var i = 0; i < vn.Count; i++)
        {
            var size = 16 + 16 * vn[i].Names.Count;
            U16(b, o, 1); U16(b, o + 2, (ushort)vn[i].Names.Count); U32(b, o + 4, (uint)vn[i].File); U32(b, o + 8, 16);
            U32(b, o + 12, i == vn.Count - 1 ? 0u : (uint)size);
            for (var j = 0; j < vn[i].Names.Count; j++)
            {
                var a = o + 16 + j * 16;
                U32(b, a, 0x1234); U16(b, a + 4, 0); U16(b, a + 6, (ushort)(j + 2)); U32(b, a + 8, (uint)vn[i].Names[j]);
                U32(b, a + 12, j == vn[i].Names.Count - 1 ? 0u : 16u);
            }
            o += size;
        }
        strings.CopyTo(b, strOff);
        Layout = new(phoff, phoff, dynamicPhdr, dynOff, dyn.Count, verOff, strOff, strings.Count);
        return b;
    }

    private static void Phdr(byte[] b, int o, uint type, ulong offset, ulong vaddr, ulong size)
    {
        U32(b, o, type); U32(b, o + 4, 4); U64(b, o + 8, offset); U64(b, o + 16, vaddr); U64(b, o + 24, vaddr);
        U64(b, o + 32, size); U64(b, o + 40, size); U64(b, o + 48, 8);
    }

    public static void U16(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v);

    public static void U32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);

    public static void U64(byte[] b, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o), v);

    /// <summary>The file offset of dynamic entry <paramref name="index"/>'s value.</summary>
    public int DynamicValue(int index) => Layout.Dynamic + index * 16 + 8;

    /// <summary>A copy of <paramref name="image"/> with <paramref name="change"/> applied.</summary>
    public static byte[] With(byte[] image, Action<byte[]> change)
    {
        var copy = (byte[])image.Clone();
        change(copy);
        return copy;
    }
}

/// <summary>The probe libraries in Fixtures/ (Fixtures/README.md).</summary>
public static class Fixtures
{
    public static string Path(string arch, string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", arch, name);

    public static byte[] Bytes(string arch, string name) => System.IO.File.ReadAllBytes(Path(arch, name));

    public static readonly string[] Architectures = ["x86_64", "aarch64"];

    public static readonly string[] Names = ["libqclrb.so.1", "libqclra-plain.so.1", "libqclra-origin.so.1", "libqclra-runpath.so.1", "libqclra-rpath.so.1", "loadtest"];
}
