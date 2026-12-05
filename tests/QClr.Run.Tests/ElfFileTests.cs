namespace QClr.Run.Tests;

using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text;
using Xunit;

public sealed class ElfFileTests
{
    // The fixtures (Fixtures/README.md), with the facts the SDP's readelf prints for them

    [Theory]
    [InlineData("x86_64", 62)]
    [InlineData("aarch64", 183)]
    public void Read_PlainFixture_GivesTypeMachineSoNameAndNeeded(string arch, ushort machine)
    {
        var elf = ElfFile.Read(Fixtures.Path(arch, "libqclra-plain.so.1"));

        Assert.Equal(ElfFile.TypeShared, elf.Type);
        Assert.Equal(machine, elf.Machine);
        Assert.Equal(arch, elf.Arch);
        Assert.Equal("libqclra.so.1", elf.SoName);
        Assert.Equal(["libqclrb.so.1", "libc.so.6", "libgcc_s.so.1"], elf.Needed);
        Assert.Empty(elf.RPath);
        Assert.Empty(elf.RunPath);
        Assert.False(elf.LooksLinux);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void Read_DependencyFixture_HasItsOwnSoName(string arch)
    {
        var elf = ElfFile.Read(Fixtures.Path(arch, "libqclrb.so.1"));

        Assert.Equal("libqclrb.so.1", elf.SoName);
        Assert.Equal(["libc.so.6", "libgcc_s.so.1"], elf.Needed);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void Read_SearchPathFixtures_SeparateRPathFromRunPath(string arch)
    {
        Assert.Equal(["/tmp/qclr-ne0/rp"], ElfFile.Read(Fixtures.Path(arch, "libqclra-rpath.so.1")).RPath);
        Assert.Empty(ElfFile.Read(Fixtures.Path(arch, "libqclra-rpath.so.1")).RunPath);
        Assert.Equal(["/tmp/qclr-ne0/rp"], ElfFile.Read(Fixtures.Path(arch, "libqclra-runpath.so.1")).RunPath);
        Assert.Empty(ElfFile.Read(Fixtures.Path(arch, "libqclra-runpath.so.1")).RPath);
        Assert.Equal(["$ORIGIN"], ElfFile.Read(Fixtures.Path(arch, "libqclra-origin.so.1")).RunPath);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void Read_PieExecutable_IsAlsoEtDyn(string arch)
    {
        // why a type check alone can't tell a position-independent executable from a library
        var elf = ElfFile.Read(Fixtures.Path(arch, "loadtest"));

        Assert.Equal(ElfFile.TypeShared, elf.Type);
        Assert.Null(elf.SoName);
        Assert.Equal(["libc.so.6", "libgcc_s.so.1"], elf.Needed);
    }

    [Fact]
    public void Read_PathAndBytes_Agree()
    {
        var path = Fixtures.Path("x86_64", "libqclra-plain.so.1");

        var (fromPath, fromBytes) = (ElfFile.Read(path), ElfFile.Read(System.IO.File.ReadAllBytes(path)));

        Assert.Equal(fromPath.SoName, fromBytes.SoName);
        Assert.Equal(fromPath.Needed, fromBytes.Needed);
    }

    [Theory]
    [InlineData((ushort)62, "x86_64")]
    [InlineData((ushort)183, "aarch64")]
    [InlineData((ushort)40, null)]
    [InlineData((ushort)3, null)]
    [InlineData((ushort)0, null)]
    public void MachineArch_MapsOnlyTheTwoArchitectures(ushort machine, string? arch) => Assert.Equal(arch, ElfFile.MachineArch(machine));

    // Synthetic images (ElfBuilder), built independently of the reader

    [Fact]
    public void Read_Synthetic_ReadsEveryField()
    {
        var image = new ElfBuilder
        {
            Machine = 183, SoName = "libx.so.2", Needed = ["liby.so.1", "libc.so.6"], RPath = "/opt/a:$ORIGIN", RunPath = "/opt/b",
            VersionNeeds = [("libc.so.6", ["QNX_1", "QNX_2"]), ("liby.so.1", ["Y_1.0"])]
        }.Build();

        var elf = ElfFile.Read(image);

        Assert.Equal(new ushort[] { 3, 183 }, new[] { elf.Type, elf.Machine });
        Assert.Equal("libx.so.2", elf.SoName);
        Assert.Equal(["liby.so.1", "libc.so.6"], elf.Needed);
        Assert.Equal(["/opt/a", "$ORIGIN"], elf.RPath);
        Assert.Equal(["/opt/b"], elf.RunPath);
        Assert.Equal(["libc.so.6", "liby.so.1"], elf.VersionNeedFiles);
        Assert.Equal(["QNX_1", "QNX_2", "Y_1.0"], elf.VersionNeedNames);
        Assert.False(elf.LooksLinux);
    }

    [Fact]
    public void Read_SearchPaths_SkipEmptyEntries() =>
        Assert.Equal(["/a", "/b"], ElfFile.Read(new ElfBuilder { RunPath = "::/a::/b:" }.Build()).RunPath);

    [Fact]
    public void Read_NoDynamicSegment_GivesTypeAndMachineOnly()
    {
        var elf = ElfFile.Read(new ElfBuilder { Type = 2, WithDynamic = false, SoName = "ignored.so" }.Build());

        Assert.Equal(2, elf.Type);
        Assert.Null(elf.SoName);
        Assert.Empty(elf.Needed);
        Assert.Empty(elf.VersionNeedNames);
    }

    [Fact]
    public void Read_WithoutStrSz_StillReadsStrings() =>
        Assert.Equal(["liba.so"], ElfFile.Read(new ElfBuilder { Needed = ["liba.so"], WithStrSz = false }.Build()).Needed);

    [Fact]
    public void Read_NonAsciiNames_AreUtf8() =>
        Assert.Equal("libünï.so", ElfFile.Read(new ElfBuilder { SoName = "libünï.so" }.Build()).SoName);

    [Theory]
    [InlineData("ld-linux-x86-64.so.2")]
    [InlineData("ld-linux-aarch64.so.1")]
    [InlineData("ld-musl-x86_64.so.1")]
    [InlineData("ld-musl-aarch64.so.1")]
    public void LooksLinux_WhenItNeedsTheLinuxLoader(string loader) =>
        Assert.True(ElfFile.Read(new ElfBuilder { Needed = ["libc.so.6", loader] }.Build()).LooksLinux);

    [Fact]
    public void LooksLinux_WhenItNeedsGlibcVersions() =>
        Assert.True(ElfFile.Read(new ElfBuilder { Needed = ["libc.so.6"], VersionNeeds = [("libc.so.6", ["GLIBC_2.2.5"])] }.Build()).LooksLinux);

    [Theory]
    [InlineData("GLIBCXX_3.4")]
    [InlineData("CXXABI_1.3")]
    [InlineData("QNX_8.0")]
    [InlineData("glibc_2.17")]
    public void LooksLinux_NotForOtherVersionNames(string version) =>
        Assert.False(ElfFile.Read(new ElfBuilder { Needed = ["libc.so.6"], VersionNeeds = [("libc.so.6", [version])] }.Build()).LooksLinux);

    [Fact]
    public void LooksLinux_NotForANameThatOnlyContainsTheLoaderName() =>
        Assert.False(ElfFile.Read(new ElfBuilder { Needed = ["libld-linux-compat.so", "my-ld-musl.so"] }.Build()).LooksLinux);

    [Fact]
    public void LooksLinux_NotForQnxsOwnLibcSo6() =>
        Assert.False(ElfFile.Read(new ElfBuilder { Needed = ["libc.so.6", "libm.so.3"] }.Build()).LooksLinux);

    // Malformed input: always a FormatException saying what is wrong

    private static string Fails(byte[] image) => Assert.Throws<FormatException>(() => ElfFile.Read(image)).Message;

    private static readonly byte[] valid = new ElfBuilder
    {
        SoName = "libx.so.1", Needed = ["liby.so.1"], RunPath = "/opt", VersionNeeds = [("liby.so.1", ["Y_1"])]
    }.Build();

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(63)]
    public void Read_ShorterThanAHeader_IsNotElf(int length) => Assert.Equal("not an ELF file", Fails(valid[..length]));

    [Fact]
    public void Read_OtherFormats_AreNotElf()
    {
        Assert.Equal("not an ELF file", Fails(Encoding.ASCII.GetBytes("{\"links\": []}" + new string(' ', 80))));
        Assert.Equal("not an ELF file", Fails(ElfBuilder.With(valid, b => { b[0] = (byte)'M'; b[1] = (byte)'Z'; })));
        Assert.Equal("not an ELF file", Fails(ElfBuilder.With(valid, b => b[3] = (byte)'f')));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void Read_NotClass64_IsRefused(byte elfClass) =>
        Assert.Equal("not a 64-bit ELF file", Fails(ElfBuilder.With(valid, b => b[4] = elfClass)));

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Read_NotLittleEndian_IsRefused(byte data) =>
        Assert.Equal("not a little-endian ELF file", Fails(ElfBuilder.With(valid, b => b[5] = data)));

    [Theory]
    [InlineData(0xFFFFFFFFFFFFFFFFUL)]
    [InlineData(0xFFFFFFFFFFFFFFC8UL)]
    [InlineData(0x8000000000000000UL)]
    [InlineData(0x100000000UL)]
    public void Read_ProgramHeadersOutOfRange_AreTruncated(ulong phoff) =>
        Assert.Equal("truncated ELF file", Fails(ElfBuilder.With(valid, b => ElfBuilder.U64(b, 32, phoff))));

    [Fact]
    public void Read_ProgramHeaderOverrunningTheFile_IsTruncated() =>
        Assert.Equal("truncated ELF file", Fails(ElfBuilder.With(valid, b => ElfBuilder.U64(b, 32, (ulong)b.Length - 40))));

    [Fact]
    public void Read_HugeProgramHeaderCount_IsTruncated() =>
        Assert.Equal("truncated ELF file", Fails(ElfBuilder.With(valid, b => ElfBuilder.U16(b, 56, ushort.MaxValue))));

    [Theory]
    [InlineData(0xFFFFFFFFFFFFFFFFUL)]
    [InlineData(0x7FFFFFFFFFFFFFFFUL)]
    public void Read_DynamicOffsetOutOfRange_IsTruncated(ulong offset)
    {
        var builder = new ElfBuilder { Needed = ["a.so"] };
        var image = builder.Build();

        Assert.Equal("truncated ELF file", Fails(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.Layout.DynamicPhdr + 8, offset))));
    }

    [Theory]
    [InlineData(ulong.MaxValue)]
    [InlineData(ulong.MaxValue - 0x1000)]
    [InlineData(1UL << 40)]
    public void Read_DynamicSizePastTheFile_ReadsTheEntriesUpToDtNull(ulong fileSize)
    {
        // as readelf does: a PT_DYNAMIC longer than the file is read up to the end of the file
        var builder = new ElfBuilder { SoName = "libx.so", Needed = ["a.so", "b.so"], VersionNeeds = [("a.so", ["A_1"])] };
        var image = builder.Build();

        var elf = ElfFile.Read(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.Layout.DynamicPhdr + 32, fileSize)));

        Assert.Equal("libx.so", elf.SoName);
        Assert.Equal(["a.so", "b.so"], elf.Needed);
        Assert.Equal(["A_1"], elf.VersionNeedNames);
    }

    [Fact]
    public void Read_DynamicSizePastTheFile_WithoutDtNull_StopsAtTheEndOfTheFile()
    {
        // the dynamic entries are last in the file, and the final DT_NULL is cut off
        var builder = new ElfBuilder { SoName = "libx.so", Needed = ["a.so"], RunPath = "/r", DynamicLast = true };
        var image = builder.Build()[..^16];

        var elf = ElfFile.Read(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.Layout.DynamicPhdr + 32, ulong.MaxValue)));

        Assert.Equal("libx.so", elf.SoName);
        Assert.Equal(["a.so"], elf.Needed);
        Assert.Equal(["/r"], elf.RunPath);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(15)]
    public void Read_DynamicEntryCutByTheEndOfTheFile_IsIgnored(int cut)
    {
        // the last whole entry is kept; the partial one after it isn't read
        var builder = new ElfBuilder { SoName = "libx.so", Needed = ["a.so"], DynamicLast = true };
        var image = builder.Build()[..^cut];

        var elf = ElfFile.Read(image);

        Assert.Equal("libx.so", elf.SoName);
        Assert.Equal(["a.so"], elf.Needed);
    }

    [Fact]
    public void Read_DynamicLayoutLast_ReadsTheSameAsTheUsualOne()
    {
        var usual = ElfFile.Read(new ElfBuilder { SoName = "libx.so", Needed = ["a.so"], RPath = "/p", VersionNeeds = [("a.so", ["A_1"])] }.Build());
        var last = ElfFile.Read(new ElfBuilder { SoName = "libx.so", Needed = ["a.so"], RPath = "/p", VersionNeeds = [("a.so", ["A_1"])], DynamicLast = true }.Build());

        Assert.Equal((usual.SoName, usual.Needed.Single(), usual.RPath.Single(), usual.VersionNeedNames.Single()),
                     (last.SoName, last.Needed.Single(), last.RPath.Single(), last.VersionNeedNames.Single()));
    }

    [Fact]
    public void Read_NoStrTab_IsRefused() =>
        Assert.Equal("no DT_STRTAB", Fails(new ElfBuilder { Needed = ["a.so"], WithStrTab = false }.Build()));

    [Fact]
    public void Read_StrTabOutsideEveryLoadSegment_IsRefused()
    {
        var builder = new ElfBuilder { Needed = ["a.so"] };
        var image = builder.Build();
        var strtab = Array.FindIndex(Enumerable.Range(0, builder.Layout.DynamicCount).ToArray(), i => Tag(image, builder, i) == 5);

        var message = Fails(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.DynamicValue(strtab), 0x10)));

        Assert.Equal("dynamic address 0x10 is in no loadable segment", message);
    }

    [Fact]
    public void Read_LoadSegmentPointingPastTheFile_IsTruncated()
    {
        var builder = new ElfBuilder { Needed = ["a.so"] };
        var image = builder.Build();

        Assert.Equal("truncated ELF file", Fails(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.Layout.LoadPhdr + 8, 1UL << 40))));
    }

    [Fact]
    public void Read_StringOffsetPastStrSz_IsRefused()
    {
        var builder = new ElfBuilder { Needed = ["a.so"] };
        var image = builder.Build();

        var message = Fails(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.DynamicValue(0), (ulong)builder.Layout.StrSz)));

        Assert.Equal("string offset outside DT_STRTAB", message);
    }

    [Fact]
    public void Read_HugeStringOffsetWithoutStrSz_IsRefused()
    {
        var builder = new ElfBuilder { Needed = ["a.so"], WithStrSz = false };
        var image = builder.Build();

        Assert.Equal("string offset outside DT_STRTAB", Fails(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.DynamicValue(0), 1UL << 40))));
    }

    [Fact]
    public void Read_StringOffsetThatWouldWrapAround_IsRefused()
    {
        // strtab + offset would wrap to a small, valid offset if it were added unchecked
        var builder = new ElfBuilder { Needed = ["a.so"], WithStrSz = false };
        var image = builder.Build();

        var message = Fails(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.DynamicValue(0), ulong.MaxValue - (ulong)builder.Layout.StrTab + 2)));

        Assert.Equal("string offset outside DT_STRTAB", message);
    }

    [Theory]
    [InlineData(ulong.MaxValue)]
    [InlineData(ulong.MaxValue - 0x3F)]
    [InlineData(0x8000000000000000UL)]
    public void Read_LoadOffsetThatWouldWrapAround_IsTruncated(ulong offset)
    {
        // p_offset + (address - p_vaddr) would wrap to a small offset if it were added unchecked
        var builder = new ElfBuilder { Needed = ["a.so"] };
        var image = builder.Build();

        Assert.Equal("truncated ELF file", Fails(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.Layout.LoadPhdr + 8, offset))));
    }

    [Fact]
    public void Read_StrSzPastTheEndOfTheFile_IsRefused()
    {
        // the string table is last in the file: cutting its final NUL leaves DT_STRSZ one byte past the end
        var image = new ElfBuilder { Needed = ["liblast.so"] }.Build();

        Assert.Equal("DT_STRSZ runs past the end of the file", Fails(image[..^1]));
    }

    [Fact]
    public void Read_HugeStrSz_IsRefused()
    {
        var builder = new ElfBuilder { Needed = ["a.so"] };
        var image = builder.Build();
        var strsz = Enumerable.Range(0, builder.Layout.DynamicCount).First(i => Tag(image, builder, i) == 10);

        Assert.Equal("DT_STRSZ runs past the end of the file", Fails(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.DynamicValue(strsz), ulong.MaxValue))));
    }

    [Fact]
    public void Read_StringUnterminatedWithinStrSz_IsRefused()
    {
        // STRSZ ends just before the last string's NUL: the NUL is in the file but outside the table
        var builder = new ElfBuilder { Needed = ["liblast.so"] };
        var image = builder.Build();
        var strsz = Enumerable.Range(0, builder.Layout.DynamicCount).First(i => Tag(image, builder, i) == 10);

        var message = Fails(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.DynamicValue(strsz), (ulong)builder.Layout.StrSz - 1)));

        Assert.Equal("a string is unterminated or longer than 4096 bytes", message);
    }

    [Fact]
    public void Read_StringUnterminatedWithoutStrSz_IsRefused()
    {
        // no STRSZ: the table runs to the end of the file, where the last string's NUL has been cut
        var image = new ElfBuilder { Needed = ["liblast.so"], WithStrSz = false }.Build();

        Assert.Equal("a string is unterminated or longer than 4096 bytes", Fails(image[..^1]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4095)]
    [InlineData(4096)]
    public void Read_StringUpTo4096Bytes_IsRead(int length) =>
        Assert.Equal(length, ElfFile.Read(new ElfBuilder { SoName = new string('s', length) }.Build()).SoName!.Length);

    [Theory]
    [InlineData(4097)]
    [InlineData(100_000)]
    public void Read_StringLongerThan4096Bytes_IsRefused(int length) =>
        Assert.Equal("a string is unterminated or longer than 4096 bytes", Fails(new ElfBuilder { SoName = new string('s', length) }.Build()));

    [Fact]
    public void Read_VersionNeedChainPastTheFile_OnTheLastEntry_IsNotFollowed()
    {
        // as readelf does, the walk follows the counts: the last entry's vn_next isn't used
        var builder = new ElfBuilder { Needed = ["a.so"], VersionNeeds = [("a.so", ["A_1"])] };
        var image = builder.Build();

        var elf = ElfFile.Read(ElfBuilder.With(image, b => ElfBuilder.U32(b, builder.Layout.VerNeed + 12, 0x7FFFFFFF)));

        Assert.Equal(["a.so"], elf.VersionNeedFiles);
        Assert.Equal(["A_1"], elf.VersionNeedNames);
    }

    [Fact]
    public void Read_VersionNeedChainPastTheFile_WhenTheCountIsHigher_IsTruncated()
    {
        var builder = new ElfBuilder { Needed = ["a.so"], VersionNeeds = [("a.so", ["A_1"])] };
        var image = builder.Build();
        var num = Enumerable.Range(0, builder.Layout.DynamicCount).First(i => Tag(image, builder, i) == 0x6fffffff);

        var message = Fails(ElfBuilder.With(image, b =>
        {
            ElfBuilder.U32(b, builder.Layout.VerNeed + 12, 0x7FFFFFFF);
            ElfBuilder.U64(b, builder.DynamicValue(num), 2);
        }));

        Assert.Equal("truncated ELF file", message);
    }

    [Fact]
    public void Read_VersionAuxChainPastTheFile_OnTheLastName_IsNotFollowed()
    {
        var builder = new ElfBuilder { Needed = ["a.so"], VersionNeeds = [("a.so", ["A_1", "A_2"])] };
        var image = builder.Build();

        var elf = ElfFile.Read(ElfBuilder.With(image, b => ElfBuilder.U32(b, builder.Layout.VerNeed + 16 + 16 + 12, 0x7FFFFFFF)));

        Assert.Equal(["A_1", "A_2"], elf.VersionNeedNames);
    }

    [Fact]
    public void Read_VersionAuxChainPastTheFile_WhenTheCountIsHigher_IsTruncated()
    {
        var builder = new ElfBuilder { Needed = ["a.so"], VersionNeeds = [("a.so", ["A_1", "A_2"])] };
        var image = builder.Build();

        var message = Fails(ElfBuilder.With(image, b =>
        {
            ElfBuilder.U32(b, builder.Layout.VerNeed + 16 + 16 + 12, 0x7FFFFFFF);
            ElfBuilder.U16(b, builder.Layout.VerNeed + 2, 3);
        }));

        Assert.Equal("truncated ELF file", message);
    }

    [Theory]
    [InlineData(0x80000000UL)]
    [InlineData(uint.MaxValue)]
    [InlineData(ulong.MaxValue)]
    public void Read_VersionNeedCountAboveIntMax_IsClampedAndTheWalkRuns(ulong count)
    {
        var builder = new ElfBuilder { Needed = ["a.so"], VersionNeeds = [("a.so", ["A_1"]), ("b.so", ["B_1"])] };
        var image = builder.Build();
        var num = Enumerable.Range(0, builder.Layout.DynamicCount).First(i => Tag(image, builder, i) == 0x6fffffff);

        var elf = ElfFile.Read(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.DynamicValue(num), count)));

        Assert.Equal(["a.so", "b.so"], elf.VersionNeedFiles);
        Assert.Equal(["A_1", "B_1"], elf.VersionNeedNames);
    }

    [Fact]
    public void Read_4096VersionNeedsInAll_IsRead()
    {
        // one budget for the whole walk: a file and its 4095 names are 4096
        var elf = ElfFile.Read(new ElfBuilder { VersionNeeds = [("a.so", Enumerable.Range(0, 4095).Select(i => $"V{i}").ToArray())] }.Build());

        Assert.Equal(4095, elf.VersionNeedNames.Count);
    }

    [Fact]
    public void Read_MoreThan4096VersionNeeds_IsRefused() =>
        Assert.Equal("more than 4096 version needs",
                     Fails(new ElfBuilder { VersionNeeds = [("a.so", Enumerable.Range(0, 4096).Select(i => $"V{i}").ToArray())] }.Build()));

    [Fact]
    public void Read_ManyVersionNeedsSharingOneLongAuxChain_IsRefusedQuickly()
    {
        // 63 entries, each patched to walk the 64th entry's 100-name aux chain: 6300 names from a small file
        const int shared = 100;
        var needs = Enumerable.Range(0, 63).Select(i => ($"f{i}.so", new[] { $"F{i}" }))
                              .Append(("long.so", Enumerable.Range(0, shared).Select(i => $"L{i}").ToArray())).ToArray();
        var builder = new ElfBuilder { VersionNeeds = needs };
        var image = builder.Build();
        var chain = builder.Layout.VerNeed + 63 * 32 + 16;
        var crafted = ElfBuilder.With(image, b =>
        {
            for (var i = 0; i < 63; i++)
            {
                var entry = builder.Layout.VerNeed + i * 32;
                ElfBuilder.U16(b, entry + 2, shared);
                ElfBuilder.U32(b, entry + 8, (uint)(chain - entry));
            }
        });
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal("more than 4096 version needs", Fails(crafted));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
    }

    // Dynamic entries: at most 4096 that aren't DT_NULL (DT_STRTAB and DT_STRSZ are two of them here)

    [Fact]
    public void Read_4096DynamicEntries_AreRead()
    {
        var elf = ElfFile.Read(new ElfBuilder { Needed = Enumerable.Range(0, 4094).Select(i => $"n{i}").ToArray() }.Build());

        Assert.Equal(4094, elf.Needed.Count);
    }

    [Fact]
    public void Read_4097DynamicEntries_AreRefused() =>
        Assert.Equal("more than 4096 dynamic entries", Fails(new ElfBuilder { Needed = Enumerable.Range(0, 4095).Select(i => $"n{i}").ToArray() }.Build()));

    [Fact]
    public void Read_ThousandsOfNeededEntriesSharingOneLongString_AreRefusedQuickly()
    {
        // 10,000 DT_NEEDED entries all naming one 4096-byte string would decode 40 MB of strings from a 180 KB file
        const int count = 10_000;
        var builder = new ElfBuilder { Needed = Enumerable.Repeat("n", count).ToArray(), SoName = new string('s', 4096) };
        var image = builder.Build();
        var longString = 1 + 2 * count;
        var crafted = ElfBuilder.With(image, b =>
        {
            for (var i = 0; i < count; i++) ElfBuilder.U64(b, builder.DynamicValue(i), (ulong)longString);
        });
        Assert.Equal(new string('s', 4096), System.Text.Encoding.ASCII.GetString(crafted, builder.Layout.StrTab + longString, 4096));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal("more than 4096 dynamic entries", Fails(crafted));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
    }

    [Fact]
    public void Read_DtNullBeforeTheCap_EndsTheEntries()
    {
        // entries after DT_NULL don't count, however many there are
        var builder = new ElfBuilder { Needed = Enumerable.Range(0, 5000).Select(i => $"n{i}").ToArray() };
        var image = builder.Build();
        // move DT_STRTAB and DT_STRSZ to the front and end the table after them
        var crafted = ElfBuilder.With(image, b =>
        {
            var strtab = Enumerable.Range(0, builder.Layout.DynamicCount).First(i => Tag(image, builder, i) == 5);
            var strsz = Enumerable.Range(0, builder.Layout.DynamicCount).First(i => Tag(image, builder, i) == 10);
            image.AsSpan(builder.Layout.Dynamic + strtab * 16, 16).CopyTo(b.AsSpan(builder.Layout.Dynamic + 16));
            image.AsSpan(builder.Layout.Dynamic + strsz * 16, 16).CopyTo(b.AsSpan(builder.Layout.Dynamic + 32));
            b.AsSpan(builder.Layout.Dynamic + 48, 16).Clear();
        });

        Assert.Equal(["n0"], ElfFile.Read(crafted).Needed);
    }

    // DT_RPATH and DT_RUNPATH folders: at most 4096 of them together

    // An image whose DT_RPATH and DT_RUNPATH entries hold rpath and runpath "/" folders, 2048 (4095 bytes) to a string:
    // the strings are built as NEEDED entries, then re-tagged
    private static byte[] WithFolders(int rpath, int runpath)
    {
        static string[] Strings(int folders) =>
            Enumerable.Range(0, (folders + 2047) / 2048).Select(i => string.Join(':', Enumerable.Repeat("/", Math.Min(2048, folders - i * 2048)))).ToArray();
        var (rp, rn) = (Strings(rpath), Strings(runpath));
        var builder = new ElfBuilder { Needed = [.. rp, .. rn] };
        var image = builder.Build();
        return ElfBuilder.With(image, b =>
        {
            for (var i = 0; i < rp.Length + rn.Length; i++) ElfBuilder.U64(b, builder.Layout.Dynamic + i * 16, i < rp.Length ? 15UL : 29UL);
        });
    }

    [Theory]
    [InlineData(4096, 0)]
    [InlineData(0, 4096)]
    [InlineData(2048, 2048)]
    [InlineData(1, 4095)]
    [InlineData(4095, 1)]
    public void Read_4096FoldersInAll_AreRead(int rpath, int runpath)
    {
        var elf = ElfFile.Read(WithFolders(rpath, runpath));

        Assert.Equal(rpath, elf.RPath.Count);
        Assert.Equal(runpath, elf.RunPath.Count);
        Assert.All(elf.RPath.Concat(elf.RunPath), f => Assert.Equal("/", f));
        Assert.Empty(elf.Needed);
    }

    [Theory]
    [InlineData(4097, 0)]
    [InlineData(0, 4097)]
    [InlineData(2049, 2048)]
    [InlineData(2048, 2049)]
    [InlineData(4096, 1)]
    [InlineData(1, 4096)]
    public void Read_MoreThan4096FoldersInAll_AreRefused(int rpath, int runpath) =>
        Assert.Equal("more than 4096 DT_RPATH and DT_RUNPATH folders", Fails(WithFolders(rpath, runpath)));

    [Fact]
    public void Read_EmptyEntries_DontCountAgainstTheFolderBudget()
    {
        // 4096 folders, plus an RPATH of colons only: 2047 empty entries that aren't folders
        var builder = new ElfBuilder { Needed = [string.Join(':', Enumerable.Repeat("/", 2048)), string.Join(':', Enumerable.Repeat("/", 2048)), new string(':', 2046)] };
        var image = builder.Build();
        var crafted = ElfBuilder.With(image, b =>
        {
            for (var i = 0; i < 3; i++) ElfBuilder.U64(b, builder.Layout.Dynamic + i * 16, i == 1 ? 29UL : 15UL);
        });

        var elf = ElfFile.Read(crafted);

        Assert.Equal((2048, 2048), (elf.RPath.Count, elf.RunPath.Count));
    }

    [Fact]
    public void Read_ThousandsOfRPathEntriesSharingOneLongString_AreRefusedCheaply()
    {
        // 4094 DT_RPATH entries (with DT_STRTAB and DT_STRSZ, the 4096-entry cap) all naming one 4095-byte "/:/:...:/"
        // string would split into 8.4 million folders (hundreds of MiB) if the folders had no budget of their own
        const int count = 4093;
        var longString = string.Join(':', Enumerable.Repeat("/", 2048));
        var builder = new ElfBuilder { Needed = Enumerable.Repeat("n", count).ToArray(), RPath = longString };
        var image = builder.Build();
        var offset = 1 + 2 * count;
        var crafted = ElfBuilder.With(image, b =>
        {
            for (var i = 0; i < count; i++)
            {
                ElfBuilder.U64(b, builder.Layout.Dynamic + i * 16, 15);
                ElfBuilder.U64(b, builder.DynamicValue(i), (ulong)offset);
            }
        });
        Assert.Equal(longString, Encoding.ASCII.GetString(crafted, builder.Layout.StrTab + offset, longString.Length));
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal("more than 4096 DT_RPATH and DT_RUNPATH folders", Fails(crafted));
        // the 4094 strings themselves are about 32 MiB of UTF-16; splitting all of them would be ten times that
        var used = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.True(used < 128L << 20, $"allocated {used >> 20} MiB");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    // Executables: a PIE is ET_DYN too, so a program interpreter or DF_1_PIE marks it

    [Fact]
    public void Read_Interp_IsAnExecutable() => Assert.True(ElfFile.Read(new ElfBuilder { WithInterp = true, Needed = ["libc.so.6"] }.Build()).Executable);

    [Fact]
    public void Read_InterpWithoutDynamic_IsAnExecutable() => Assert.True(ElfFile.Read(new ElfBuilder { WithInterp = true, WithDynamic = false }.Build()).Executable);

    [Theory]
    [InlineData(0x08000000UL)]
    [InlineData(0x08000001UL)]
    [InlineData(ulong.MaxValue)]
    public void Read_Flags1WithPie_IsAnExecutable(ulong flags) => Assert.True(ElfFile.Read(new ElfBuilder { Flags1 = flags }.Build()).Executable);

    [Theory]
    [InlineData(0x1UL)]
    [InlineData(0x0UL)]
    [InlineData(0xF7FFFFFFUL)]
    public void Read_Flags1WithoutPie_IsNotAnExecutable(ulong flags) => Assert.False(ElfFile.Read(new ElfBuilder { Flags1 = flags }.Build()).Executable);

    [Fact]
    public void Read_NeitherInterpNorFlags1_IsNotAnExecutable() => Assert.False(ElfFile.Read(new ElfBuilder { SoName = "libx.so" }.Build()).Executable);

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void Read_LoadtestFixture_IsAnExecutable_AndTheLibrariesAreNot(string arch)
    {
        Assert.True(ElfFile.Read(Fixtures.Path(arch, "loadtest")).Executable);
        Assert.All(Fixtures.Names.Where(n => n != "loadtest"), n => Assert.False(ElfFile.Read(Fixtures.Path(arch, n)).Executable, n));
    }

    // Program header entry size

    [Theory]
    [InlineData((ushort)0)]
    [InlineData((ushort)32)]
    [InlineData((ushort)64)]
    public void Read_ProgramHeaderEntriesNot56Bytes_AreRefused(ushort size) =>
        Assert.Equal($"program header entries are {size} bytes, not 56", Fails(ElfBuilder.With(valid, b => ElfBuilder.U16(b, 54, size))));

    [Theory]
    [InlineData((ushort)0)]
    [InlineData((ushort)64)]
    public void Read_NoProgramHeaders_AnyEntrySize_GivesTypeAndMachineOnly(ushort size)
    {
        var elf = ElfFile.Read(ElfBuilder.With(valid, b => { ElfBuilder.U16(b, 56, 0); ElfBuilder.U16(b, 54, size); }));

        Assert.Null(elf.SoName);
        Assert.False(elf.Executable);
    }

    [Fact]
    public void Read_VersionNeedAuxPastTheFile_IsTruncated()
    {
        var builder = new ElfBuilder { Needed = ["a.so"], VersionNeeds = [("a.so", ["A_1"])] };
        var image = builder.Build();

        Assert.Equal("truncated ELF file", Fails(ElfBuilder.With(image, b => ElfBuilder.U32(b, builder.Layout.VerNeed + 8, uint.MaxValue))));
    }

    [Fact]
    public void Read_VersionNeedFileNamePastStrSz_IsRefused()
    {
        var builder = new ElfBuilder { Needed = ["a.so"], VersionNeeds = [("a.so", ["A_1"])] };
        var image = builder.Build();

        Assert.Equal("string offset outside DT_STRTAB", Fails(ElfBuilder.With(image, b => ElfBuilder.U32(b, builder.Layout.VerNeed + 4, 0xFFFFFF))));
    }

    [Fact]
    public void Read_HugeVersionNeedCount_StopsAtTheEndOfTheChain()
    {
        var builder = new ElfBuilder { Needed = ["a.so"], VersionNeeds = [("a.so", ["A_1"])] };
        var image = builder.Build();
        var num = Enumerable.Range(0, builder.Layout.DynamicCount).First(i => Tag(image, builder, i) == 0x6fffffff);

        var elf = ElfFile.Read(ElfBuilder.With(image, b => ElfBuilder.U64(b, builder.DynamicValue(num), 1_000_000)));

        Assert.Equal(["a.so"], elf.VersionNeedFiles);
    }

    [Fact]
    public void Read_HugeVersionAuxCount_StopsAtTheEndOfTheChain()
    {
        var builder = new ElfBuilder { Needed = ["a.so"], VersionNeeds = [("a.so", ["A_1", "A_2"])] };
        var image = builder.Build();

        var elf = ElfFile.Read(ElfBuilder.With(image, b => ElfBuilder.U16(b, builder.Layout.VerNeed + 2, ushort.MaxValue)));

        Assert.Equal(["A_1", "A_2"], elf.VersionNeedNames);
    }

    private static long Tag(byte[] image, ElfBuilder builder, int index) =>
        (long)BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(builder.Layout.Dynamic + index * 16));

    // Robustness: every prefix and seeded random corruption either parses or throws FormatException

    private static void ParsesOrFormatException(byte[] image, string what)
    {
        try { ElfFile.Read(image); }
        catch (FormatException) { }
        catch (Exception e) { Assert.Fail($"{what}: {e.GetType().Name}: {e.Message}"); }
    }

    public static TheoryData<string, string> FixtureCases() =>
        new(Fixtures.Architectures.SelectMany(a => Fixtures.Names.Select(n => (a, n))));

    [Theory]
    [MemberData(nameof(FixtureCases))]
    public void Read_EveryPrefixOfAFixture_ParsesOrThrowsFormatException(string arch, string name)
    {
        var image = Fixtures.Bytes(arch, name);

        for (var length = 0; length < image.Length; length += length < 512 ? 1 : 7)
            ParsesOrFormatException(image[..length], $"{arch}/{name} cut to {length} bytes");
    }

    [Fact]
    public void Read_EveryPrefixOfASyntheticImage_ParsesOrThrowsFormatException()
    {
        for (var length = 0; length < valid.Length; length++)
            ParsesOrFormatException(valid[..length], $"cut to {length} bytes");
    }

    [Fact]
    public void Read_TruncatedBeforeTheStringTable_Throws()
    {
        var builder = new ElfBuilder { SoName = "libx.so" };
        var image = builder.Build();

        Fails(image[..(builder.Layout.StrTab + 1)]);
    }

    [Theory]
    [InlineData("x86_64", 1)]
    [InlineData("aarch64", 2)]
    public void Read_RandomByteCorruptionOfAFixture_ParsesOrThrowsFormatException(string arch, int seed)
    {
        var original = Fixtures.Bytes(arch, "libqclra-plain.so.1");
        var random = new Random(seed);

        for (var i = 0; i < 3000; i++)
        {
            var image = (byte[])original.Clone();
            for (var k = random.Next(1, 5); k > 0; k--)
                // mostly the header, the program headers and the dynamic data, where offsets live
                image[random.Next(0, random.Next(2) == 0 ? Math.Min(image.Length, 1024) : image.Length)] = (byte)random.Next(256);
            ParsesOrFormatException(image, $"seed {seed}, iteration {i}");
        }
    }

    [Fact]
    public void Read_RandomFieldValuesInASyntheticImage_ParseOrThrowFormatException()
    {
        var builder = new ElfBuilder { SoName = "libx.so", Needed = ["a.so", "b.so"], RPath = "/r", VersionNeeds = [("a.so", ["A_1", "A_2"]), ("b.so", ["B_1"])] };
        var image = builder.Build();
        var random = new Random(3);
        ulong Wild() => random.Next(4) switch
        {
            0 => (ulong)random.NextInt64(),
            1 => ulong.MaxValue - (ulong)random.Next(64),
            2 => (ulong)random.Next(image.Length + 64),
            _ => builder.Base + (ulong)random.Next(image.Length + 64)
        };
        // every 4-byte-aligned word in the header, program headers, dynamic entries and version needs
        var words = Enumerable.Range(0, builder.Layout.StrTab / 4).Select(i => i * 4).ToArray();

        for (var i = 0; i < 5000; i++)
        {
            var offset = words[random.Next(words.Length)];
            var corrupted = ElfBuilder.With(image, b =>
            {
                var v = Wild();
                if (offset + 8 <= b.Length && random.Next(2) == 0) ElfBuilder.U64(b, offset, v);
                else ElfBuilder.U32(b, offset, (uint)v);
            });
            ParsesOrFormatException(corrupted, $"iteration {i}, offset {offset}");
        }
    }
}

/// <summary><see cref="ElfFile.Read(string)"/>: the magic is checked through a stream before the file is read whole.</summary>
public sealed class ElfFilePathTests : IDisposable
{
    private readonly TempFolder temp = new();

    public void Dispose() => temp.Dispose();

    private string Write(string name, byte[] content)
    {
        var path = temp.Combine(name);
        System.IO.File.WriteAllBytes(path, content);
        return path;
    }

    private static string Fails(string path) => Assert.Throws<FormatException>(() => ElfFile.Read(path)).Message;

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Read_FileShorterThanTheMagic_IsNotElf(int length) =>
        Assert.Equal("not an ELF file", Fails(Write("short.so", new byte[] { 0x7f, (byte)'E', (byte)'L' }[..length])));

    [Fact]
    public void Read_EmptyFile_IsNotElf() => Assert.Equal("not an ELF file", Fails(Write("empty.so", [])));

    [Fact]
    public void Read_MagicOnly_IsNotElf() => Assert.Equal("not an ELF file", Fails(Write("magic.so", [0x7f, (byte)'E', (byte)'L', (byte)'F'])));

    [Fact]
    public void Read_MagicThenLessThanAHeader_IsNotElf() =>
        Assert.Equal("not an ELF file", Fails(Write("cut.so", new ElfBuilder { SoName = "libx.so" }.Build()[..63])));

    [Theory]
    [InlineData("{\"links\": []}")]
    [InlineData("MZ\x90\0\x03\0\0\0")]
    [InlineData("\x7f" + "ELf")]
    [InlineData("ELF\x7f")]
    [InlineData("!<arch>\n")]
    public void Read_OtherFormats_AreNotElf(string start) =>
        Assert.Equal("not an ELF file", Fails(Write("other.so", [.. Encoding.Latin1.GetBytes(start), .. new byte[4096]])));

    [Fact]
    public void Read_LargeNonElfFile_IsNotElf()
    {
        // a wildcard can catch a big file that isn't a library; it is refused on its first bytes (8 MiB keeps the test light)
        var path = temp.Combine("model.onnx");
        using (var stream = System.IO.File.Create(path)) stream.SetLength(8 << 20);
        Fails(Write("warm-up.so", [0x4d, 0x5a, 0, 0]));
        var allocated = GC.GetAllocatedBytesForCurrentThread();

        var message = Fails(path);

        // reading the file whole would allocate its 8 MiB
        var used = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal("not an ELF file", message);
        Assert.True(used < 256 << 10, $"allocated {used} bytes");
    }

    [Fact]
    public void Read_SyntheticImageOnDisk_ReadsLikeTheBytes()
    {
        var image = new ElfBuilder { SoName = "libx.so.1", Needed = ["liby.so.1"], RPath = "/opt/a", RunPath = "/opt/b" }.Build();

        var elf = ElfFile.Read(Write("libx.so.1", image));

        Assert.Equal(("libx.so.1", "liby.so.1", "/opt/a", "/opt/b"), (elf.SoName, elf.Needed.Single(), elf.RPath.Single(), elf.RunPath.Single()));
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void Read_Fixture_StillReads(string arch) =>
        Assert.Equal("libqclrb.so.1", ElfFile.Read(Fixtures.Path(arch, "libqclrb.so.1")).SoName);

    [Fact]
    public void Read_MissingFile_IsNotAFormatException() =>
        Assert.ThrowsAny<System.IO.IOException>(() => ElfFile.Read(temp.Combine("gone.so")));
}
