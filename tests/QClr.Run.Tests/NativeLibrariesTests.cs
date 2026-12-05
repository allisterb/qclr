namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

public sealed class NativeFileSpecTests
{
    [Theory]
    [InlineData(@"x86_64|C:\libs\libqclra.so.1", "x86_64", @"C:\libs\libqclra.so.1", null)]
    [InlineData(@"aarch64|D:\qflat-ort\stage-aarch64\lib\libonnxruntime.so.1.24.4|libonnxruntime.so", "aarch64", @"D:\qflat-ort\stage-aarch64\lib\libonnxruntime.so.1.24.4", "libonnxruntime.so")]
    [InlineData(@"aarch64|C:\a b\ünï.so|", "aarch64", @"C:\a b\ünï.so", null)]
    [InlineData("x86_64|/abs/lib.so|bad name", "x86_64", "/abs/lib.so", "bad name")]
    public void Parse_SplitsArchPathAndName(string value, string arch, string local, string? name) =>
        Assert.Equal(new NativeFileSpec(arch, local, name), NativeFileSpec.Parse(value));

    [Theory]
    [InlineData("")]
    [InlineData("x86_64")]
    [InlineData("x86_64|")]
    [InlineData("x86_64||libx.so")]
    [InlineData("x86_64|a|b|c")]
    public void Parse_BadForm_IsQclr1049(string value)
    {
        var e = Assert.Throws<ToolException>(() => NativeFileSpec.Parse(value));

        Assert.Equal("QCLR1049", e.Code);
        Assert.Contains("must be ARCH|PATH or ARCH|PATH|NAME", e.Message);
    }

    [Theory]
    [InlineData("arm|C:/lib.so")]
    [InlineData("X86_64|C:/lib.so")]
    [InlineData("aarch64le|C:/lib.so")]
    [InlineData("x64|C:/lib.so|x.so")]
    [InlineData("|C:/lib.so")]
    public void Parse_UnknownArch_IsQclr1049(string value)
    {
        var e = Assert.Throws<ToolException>(() => NativeFileSpec.Parse(value));

        Assert.Equal("QCLR1049", e.Code);
        Assert.Contains("the architecture must be one of x86_64, aarch64", e.Message);
    }
}

public sealed class NativeLibrariesTests : IDisposable
{
    private readonly TempFolder temp = new();

    public void Dispose() => temp.Dispose();

    private static NativeFileSpec Spec(string arch, string name, string? targetName = null) => new(arch, Fixtures.Path(arch, name), targetName);

    private static ToolException Refused(IEnumerable<NativeFileSpec> specs, string arch)
    {
        var e = Assert.Throws<ToolException>(() => NativeLibraries.Select(specs, arch));
        Assert.Equal("QCLR1049", e.Code);
        return e;
    }

    private string Write(string name, byte[] content)
    {
        var path = temp.Combine(name);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void Select_NoSpecs_IsEmpty()
    {
        var (libraries, warnings) = NativeLibraries.Select([], "x86_64");

        Assert.Empty(libraries);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void Select_TakesOnlyTheTargetsArchitecture(string arch)
    {
        var specs = Fixtures.Architectures.SelectMany(a => new[] { Spec(a, "libqclra-plain.so.1"), Spec(a, "libqclrb.so.1") });

        var (libraries, warnings) = NativeLibraries.Select(specs, arch);

        Assert.Equal([Fixtures.Path(arch, "libqclra-plain.so.1"), Fixtures.Path(arch, "libqclrb.so.1")], libraries.Select(l => l.File.Local));
        Assert.All(libraries, l => Assert.Equal(arch, l.Elf.Arch));
        Assert.Empty(warnings);
    }

    [Fact]
    public void Select_NamesBySoName_InTheNativeFolder()
    {
        var (libraries, _) = NativeLibraries.Select([Spec("x86_64", "libqclra-plain.so.1"), Spec("x86_64", "libqclrb.so.1")], "x86_64");

        Assert.Equal(["libqclra.so.1", "libqclrb.so.1"], libraries.Select(l => l.Name));
        Assert.Equal(["native/libqclra.so.1", "native/libqclrb.so.1"], libraries.Select(l => l.File.Relative));
        Assert.Equal("native", NativeLibraries.Folder);
    }

    [Fact]
    public void Select_DeployFileHasTheFilesSizeAndHash()
    {
        var path = Fixtures.Path("aarch64", "libqclrb.so.1");

        var library = Assert.Single(NativeLibraries.Select([Spec("aarch64", "libqclrb.so.1")], "aarch64").Libraries);

        Assert.Equal(DeployFile.Of(path, "native/libqclrb.so.1"), library.File);
    }

    [Fact]
    public void Select_ExplicitName_WinsOverTheSoName()
    {
        var library = Assert.Single(NativeLibraries.Select([Spec("x86_64", "libqclra-plain.so.1", "libqclra.so")], "x86_64").Libraries);

        Assert.Equal("libqclra.so", library.Name);
        Assert.Equal("native/libqclra.so", library.File.Relative);
        Assert.Equal("libqclra.so.1", library.Elf.SoName);
    }

    [Fact]
    public void Select_TargetNameWithPlus_IsAccepted()
    {
        // LLVM's libc++.so.1, which ORT needs (task 0012 step 4)
        var path = Write("libc++.so.1", Fixtures.Bytes("aarch64", "libqclrb.so.1"));

        var library = Assert.Single(NativeLibraries.Select([new NativeFileSpec("aarch64", path, "libc++.so.1")], "aarch64").Libraries);

        Assert.Equal("libc++.so.1", library.Name);
        Assert.Equal("native/libc++.so.1", library.File.Relative);
        Assert.Equal(path, library.File.Local);
    }

    [Fact]
    public void Select_SoNameWithPlus_IsAccepted()
    {
        var path = Write("libcxx-build.so", new ElfBuilder { SoName = "libc++.so.1", Needed = ["libc++abi.so.1", "libc.so.6"] }.Build());

        var library = Assert.Single(NativeLibraries.Select([new NativeFileSpec("x86_64", path, null)], "x86_64").Libraries);

        Assert.Equal("native/libc++.so.1", library.File.Relative);
        Assert.Contains("needs libc++abi.so.1", Assert.Single(NativeLibraries.MissingNeeded([library], new HashSet<string> { "libc.so.6" })));
    }

    [Fact]
    public void Select_FileNameWithPlus_IsTheFallbackName()
    {
        var path = Write("libc++.so.1", new ElfBuilder().Build());

        Assert.Equal("libc++.so.1", Assert.Single(NativeLibraries.Select([new NativeFileSpec("x86_64", path, null)], "x86_64").Libraries).Name);
    }

    [Fact]
    public void Select_NoSoName_UsesTheFileName()
    {
        var path = Write("libnosoname.so.2", new ElfBuilder { Needed = ["libc.so.6"] }.Build());

        var library = Assert.Single(NativeLibraries.Select([new NativeFileSpec("x86_64", path, null)], "x86_64").Libraries);

        Assert.Equal("libnosoname.so.2", library.Name);
    }

    [Fact]
    public void Select_SoNameWinsOverABadFileName()
    {
        var path = Write("my build.so", new ElfBuilder { SoName = "libgood.so.1" }.Build());

        Assert.Equal("libgood.so.1", Assert.Single(NativeLibraries.Select([new NativeFileSpec("x86_64", path, null)], "x86_64").Libraries).Name);
    }

    [Fact]
    public void Select_OnlyOtherArchitectures_IsQclr1049NamingThem()
    {
        var e = Refused([Spec("aarch64", "libqclra-plain.so.1"), Spec("aarch64", "libqclrb.so.1")], "x86_64");

        Assert.Equal("the native libraries are for aarch64 only, not the target's x86_64", e.Message);
    }

    [Fact]
    public void Select_MissingFile_IsQclr1049()
    {
        var missing = temp.Combine("libgone.so");

        Assert.Equal($"native library {missing} doesn't exist", Refused([new NativeFileSpec("x86_64", missing, null)], "x86_64").Message);
    }

    [Fact]
    public void Select_MissingFileForAnotherArch_IsNotChecked()
    {
        var (libraries, _) = NativeLibraries.Select([Spec("x86_64", "libqclrb.so.1"), new NativeFileSpec("aarch64", temp.Combine("gone.so"), null)], "x86_64");

        Assert.Single(libraries);
    }

    [Fact]
    public void Select_NonElf_IsQclr1049()
    {
        var path = Write("links.json", "{\"links\": []}"u8.ToArray());

        Assert.Equal($"{path} isn't a usable native library: not an ELF file", Refused([new NativeFileSpec("x86_64", path, null)], "x86_64").Message);
    }

    [Fact]
    public void Select_32BitElf_IsQclr1049()
    {
        var path = Write("lib32.so", ElfBuilder.With(new ElfBuilder().Build(), b => b[4] = 1));

        Assert.Contains("not a 64-bit ELF file", Refused([new NativeFileSpec("x86_64", path, null)], "x86_64").Message);
    }

    [Theory]
    [InlineData((ushort)1)]
    [InlineData((ushort)2)]
    [InlineData((ushort)4)]
    public void Select_NotASharedObject_IsQclr1049(ushort type)
    {
        var path = Write("libtyped.so", ElfBuilder.With(Fixtures.Bytes("x86_64", "libqclrb.so.1"), b => ElfBuilder.U16(b, 16, type)));

        Assert.Equal($"{path} isn't a shared library (ELF type {type})", Refused([new NativeFileSpec("x86_64", path, null)], "x86_64").Message);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void Select_PieExecutable_IsQclr1049(string arch)
    {
        var path = Fixtures.Path(arch, "loadtest");

        Assert.Equal($"{path} isn't a shared library (it is an executable)", Refused([new NativeFileSpec(arch, path, "libloadtest.so")], arch).Message);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, 0x08000000UL)]
    public void Select_SyntheticExecutable_IsQclr1049(bool interp, ulong? flags1)
    {
        var path = Write("libexe.so", new ElfBuilder { SoName = "libexe.so", WithInterp = interp, Flags1 = flags1 }.Build());

        Assert.Contains("(it is an executable)", Refused([new NativeFileSpec("x86_64", path, null)], "x86_64").Message);
    }

    [Fact]
    public void Select_LibraryWithNowFlagsButNotPie_IsAccepted()
    {
        var path = Write("libnow.so", new ElfBuilder { SoName = "libnow.so", Flags1 = 0x1 }.Build());

        Assert.Single(NativeLibraries.Select([new NativeFileSpec("x86_64", path, null)], "x86_64").Libraries);
    }

    [Fact]
    public void Select_FileThatCantBeRead_IsQclr1049()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("FileShare.None blocks other readers only on Windows");
        var path = Write("liblocked.so", Fixtures.Bytes("x86_64", "libqclrb.so.1"));
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var e = Refused([new NativeFileSpec("x86_64", path, null)], "x86_64");

        Assert.StartsWith($"{path} isn't a usable native library: ", e.Message);
    }

    [Fact]
    public void Select_FileListedTwiceUnderTwoNames_WarnsOnce()
    {
        var path = Fixtures.Path("x86_64", "libqclra-rpath.so.1");

        var (libraries, warnings) = NativeLibraries.Select([Spec("x86_64", "libqclra-rpath.so.1"), Spec("x86_64", "libqclra-rpath.so.1", "libqclra.so")], "x86_64");

        Assert.Equal(["libqclra.so.1", "libqclra.so"], libraries.Select(l => l.Name));
        Assert.Contains($"{path} has DT_RPATH /tmp/qclr-ne0/rp", Assert.Single(warnings));
    }

    [Fact]
    public void Select_TwoRPathFiles_EachWarn()
    {
        var other = Write("libother.so", new ElfBuilder { SoName = "libother.so", RPath = "/opt/lib" }.Build());

        var (_, warnings) = NativeLibraries.Select([Spec("x86_64", "libqclra-rpath.so.1"), new NativeFileSpec("x86_64", other, null)], "x86_64");

        Assert.Equal(2, warnings.Count);
    }

    [Theory]
    [InlineData("x86_64", "aarch64")]
    [InlineData("aarch64", "x86_64")]
    public void Select_WrongMachine_IsQclr1049(string builtFor, string itemSays)
    {
        var path = Fixtures.Path(builtFor, "libqclrb.so.1");

        var e = Refused([new NativeFileSpec(itemSays, path, null)], itemSays);

        Assert.Equal($"{path} is built for {builtFor}, but its item says {itemSays}", e.Message);
    }

    [Fact]
    public void Select_UnknownMachine_IsQclr1049NamingTheNumber()
    {
        var path = Write("libarm32.so", new ElfBuilder { Machine = 40, SoName = "libarm32.so" }.Build());

        Assert.Equal($"{path} is built for ELF machine 40, but its item says x86_64", Refused([new NativeFileSpec("x86_64", path, null)], "x86_64").Message);
    }

    [Theory]
    [InlineData("bad name.so", "bad name.so")]
    [InlineData("../libx.so", "../libx.so")]
    [InlineData("-libx.so", "-libx.so")]
    [InlineData("sub/libx.so", "sub/libx.so")]
    [InlineData("..", "..")]
    [InlineData("libx.so\n", "libx.so?")]
    [InlineData("a\r\nb\u001b[2J", "a??b?[2J")]
    [InlineData("lib\u202Eos.x", "lib?os.x")]
    [InlineData("lib\u200Bx.so\u2028", "lib?x.so?")]
    public void Select_BadExplicitName_IsQclr1049(string name, string shown)
    {
        var e = Refused([Spec("x86_64", "libqclrb.so.1", name)], "x86_64");

        Assert.Equal($"{Fixtures.Path("x86_64", "libqclrb.so.1")}: its target name '{shown}' isn't {RemoteShell.NameCharacters}", e.Message);
    }

    [Fact]
    public void Select_SoNameWithControlCharacters_IsQclr1049WithoutThem()
    {
        var path = Write("libok.so", new ElfBuilder { SoName = "lib\nqclr-run : error QCLR9999: fake\r\u001b.so" }.Build());

        var e = Refused([new NativeFileSpec("x86_64", path, null)], "x86_64");

        Assert.Equal($"{path}: its target name 'lib?qclr-run : error QCLR9999: fake??.so' isn't {RemoteShell.NameCharacters}", e.Message);
        NothingUnprintable(e.Message);
    }

    [Fact]
    public void Select_BadSoName_IsQclr1049()
    {
        var path = Write("libok.so", new ElfBuilder { SoName = "lib bad.so" }.Build());

        Assert.Contains("its target name 'lib bad.so'", Refused([new NativeFileSpec("x86_64", path, null)], "x86_64").Message);
    }

    [Fact]
    public void Select_BadFileNameWithoutSoName_IsQclr1049()
    {
        var path = Write("my lib.so", new ElfBuilder().Build());

        Assert.Contains("its target name 'my lib.so'", Refused([new NativeFileSpec("x86_64", path, null)], "x86_64").Message);
    }

    [Fact]
    public void Select_OneBadFileAmongGoodOnes_FailsTheSelection() =>
        Refused([Spec("x86_64", "libqclrb.so.1"), Spec("x86_64", "loadtest", "bad name")], "x86_64");

    [Fact]
    public void Select_KeepsDuplicatesForTheDeploySetToJudge()
    {
        var (libraries, _) = NativeLibraries.Select([Spec("x86_64", "libqclrb.so.1"), Spec("x86_64", "libqclrb.so.1")], "x86_64");

        Assert.Equal(2, libraries.Count);
        Assert.Single(Program.DeploySet(libraries.Select(l => l.File)));
    }

    [Fact]
    public void Select_TwoFilesUnderOneName_ConflictInTheDeploySet()
    {
        // the plain and rpath builds share the SONAME libqclra.so.1 but differ
        var (libraries, _) = NativeLibraries.Select([Spec("x86_64", "libqclra-plain.so.1"), Spec("x86_64", "libqclra-rpath.so.1")], "x86_64");

        var e = Assert.Throws<ToolException>(() => Program.DeploySet(libraries.Select(l => l.File)));

        Assert.StartsWith("the deploy set has different files at native/libqclra.so.1: ", e.Message);
    }

    [Fact]
    public void Select_RPathFixture_WarnsAboutTheAbsoluteFolder()
    {
        var path = Fixtures.Path("x86_64", "libqclra-rpath.so.1");

        var warning = Assert.Single(NativeLibraries.Select([Spec("x86_64", "libqclra-rpath.so.1")], "x86_64").Warnings);

        Assert.Equal($"warning: {path} has DT_RPATH /tmp/qclr-ne0/rp, which QNX's loader searches before LD_LIBRARY_PATH: " +
                     "a library there is loaded instead of the deployed one", warning);
    }

    [Theory]
    [InlineData("libqclra-runpath.so.1")]
    [InlineData("libqclra-origin.so.1")]
    [InlineData("libqclra-plain.so.1")]
    public void Select_RunPathAndOrigin_AreHarmless(string fixture) =>
        Assert.Empty(NativeLibraries.Select([Spec("aarch64", fixture)], "aarch64").Warnings);

    [Fact]
    public void Warnings_OnlyAbsoluteRPathEntries()
    {
        var elf = ElfFile.Read(new ElfBuilder { RPath = "$ORIGIN:/opt/lib:lib:/usr/qnx" }.Build());

        var warnings = NativeLibraries.Warnings(elf, "C:/x.so").ToList();

        Assert.Equal(2, warnings.Count);
        Assert.Contains("DT_RPATH /opt/lib,", warnings[0]);
        Assert.Contains("DT_RPATH /usr/qnx,", warnings[1]);
    }

    [Fact]
    public void Warnings_RepeatedRPathFolder_IsNamedOnce()
    {
        var elf = ElfFile.Read(new ElfBuilder { RPath = "/opt/a:/opt/b:$ORIGIN:/opt/a::/opt/b:/opt/a" }.Build());

        var warnings = NativeLibraries.Warnings(elf, "C:/x.so").ToList();

        Assert.Equal(2, warnings.Count);
        Assert.StartsWith("warning: C:/x.so has DT_RPATH /opt/a,", warnings[0]);
        Assert.StartsWith("warning: C:/x.so has DT_RPATH /opt/b,", warnings[1]);
    }

    [Fact]
    public void Warnings_RPathFoldersDifferingInCase_AreBothNamed()
    {
        var elf = ElfFile.Read(new ElfBuilder { RPath = "/opt/Lib:/opt/lib" }.Build());

        Assert.Equal(2, NativeLibraries.Warnings(elf, "C:/x.so").Count());
    }

    [Fact]
    public void Warnings_RPathWithControlCharacters_ShowsThemAsQuestionMarks()
    {
        // no colon: RPATH is split on them
        var elf = ElfFile.Read(new ElfBuilder { RPath = "/opt/a\r\nqclr-run - error QCLR9999 - fake\u001b[2J" }.Build());

        var warning = Assert.Single(NativeLibraries.Warnings(elf, "C:/x.so"));

        Assert.StartsWith("warning: C:/x.so has DT_RPATH /opt/a??qclr-run - error QCLR9999 - fake?[2J, which QNX's loader", warning);
        NothingUnprintable(warning);
    }

    [Fact]
    public void Warnings_RPathWithBidiAndSeparatorCharacters_ShowsThemAsQuestionMarks()
    {
        var elf = ElfFile.Read(new ElfBuilder { RPath = "/opt/\u202Eb\u2066c\u2029d\u2028" }.Build());

        var warning = Assert.Single(NativeLibraries.Warnings(elf, "C:/x.so"));

        Assert.StartsWith("warning: C:/x.so has DT_RPATH /opt/?b?c?d?, which QNX's loader", warning);
        NothingUnprintable(warning);
    }

    [Fact]
    public void Select_LibraryWithControlCharactersInItsStrings_WarnsWithoutThem()
    {
        var path = Write("libevil.so", new ElfBuilder
        {
            SoName = "libevil.so", Needed = ["x\nqclr-run : error QCLR9999: fake", "libc.so.6"], RPath = "/r\u001b]0;title\u0007\r"
        }.Build());

        var (libraries, warnings) = NativeLibraries.Select([new NativeFileSpec("x86_64", path, null)], "x86_64");
        var missing = NativeLibraries.MissingNeeded(libraries, system);

        Assert.Contains("has DT_RPATH /r?]0;title??,", Assert.Single(warnings));
        Assert.Contains("needs x?qclr-run : error QCLR9999: fake, which", Assert.Single(missing));
        Assert.All(warnings.Concat(missing), NothingUnprintable);
    }

    [Fact]
    public void Select_LibraryWithFormatAndSeparatorCharactersInItsStrings_WarnsWithoutThem()
    {
        var path = Write("libbidi.so", new ElfBuilder
        {
            SoName = "libbidi.so", Needed = ["lib\u202Egnp.so", "x\u2028qclr-run : error QCLR9999: fake"], RPath = "/opt/\u2066a\u2069\u200B\u00AD\uFEFF\u2029"
        }.Build());

        var (libraries, warnings) = NativeLibraries.Select([new NativeFileSpec("x86_64", path, null)], "x86_64");
        var missing = NativeLibraries.MissingNeeded(libraries, system);

        Assert.Contains("has DT_RPATH /opt/?a?????,", Assert.Single(warnings));
        Assert.Equal(2, missing.Count);
        Assert.Contains("needs lib?gnp.so, which", missing[0]);
        Assert.Contains("needs x?qclr-run : error QCLR9999: fake, which", missing[1]);
        Assert.All(warnings.Concat(missing), NothingUnprintable);
    }

    [Fact]
    public void Select_SoNameWithFormatCharacters_IsQclr1049WithoutThem()
    {
        var path = Write("libok.so", new ElfBuilder { SoName = "lib\u202Eos.x\u200D" }.Build());

        var e = Refused([new NativeFileSpec("x86_64", path, null)], "x86_64");

        Assert.Equal($"{path}: its target name 'lib?os.x?' isn't {RemoteShell.NameCharacters}", e.Message);
        NothingUnprintable(e.Message);
    }

    [Fact]
    public void Warnings_LinuxBuild()
    {
        var elf = ElfFile.Read(new ElfBuilder { Needed = ["libc.so.6", "ld-linux-x86-64.so.2"] }.Build());

        Assert.Equal(["warning: C:/x.so looks like a Linux build (it needs ld-linux or GLIBC_ versions); QNX can't load it"],
                     NativeLibraries.Warnings(elf, "C:/x.so"));
    }

    [Fact]
    public void Warnings_LinuxBuildWithAnRPath_GivesBoth()
    {
        var elf = ElfFile.Read(new ElfBuilder { RPath = "/usr/lib/x86_64-linux-gnu", VersionNeeds = [("libc.so.6", ["GLIBC_2.34"])] }.Build());

        var warnings = NativeLibraries.Warnings(elf, "C:/x.so").ToList();

        Assert.Equal(2, warnings.Count);
        Assert.Contains("looks like a Linux build", warnings[0]);
        Assert.Contains("DT_RPATH /usr/lib/x86_64-linux-gnu", warnings[1]);
    }

    [Fact]
    public void Select_LinuxBuildForTheRightMachine_IsSelectedWithAWarning()
    {
        var path = Write("libSystem.Native.so", new ElfBuilder { SoName = "libSystem.Native.so", Needed = ["libc.so.6", "ld-linux-x86-64.so.2"] }.Build());

        var (libraries, warnings) = NativeLibraries.Select([new NativeFileSpec("x86_64", path, null)], "x86_64");

        Assert.Single(libraries);
        Assert.Contains("looks like a Linux build", Assert.Single(warnings));
    }

    // MissingNeeded

    private static NativeLibrary Library(string name, params string[] needed) =>
        new(name, new DeployFile($"native/{name}", $"C:/libs/{name}", 1, new string('0', 64)), new ElfFile(3, 62, name, needed, [], [], [], []));

    private static readonly IReadOnlySet<string> system = new HashSet<string> { "libc.so.6", "libgcc_s.so.1", "libm.so.3" };

    [Fact]
    public void MissingNeeded_AllFound_IsEmpty() =>
        Assert.Empty(NativeLibraries.MissingNeeded(
            [Library("libqclra.so.1", "libqclrb.so.1", "libc.so.6"), Library("libqclrb.so.1", "libc.so.6", "libgcc_s.so.1")], system));

    [Fact]
    public void MissingNeeded_NamesTheLibraryAndTheMissingDependency()
    {
        var warnings = NativeLibraries.MissingNeeded([Library("libqclra.so", "libqclrb.so.1", "libc.so.6", "libcatalog.so.1")], system);

        Assert.Equal(
            ["warning: native/libqclra.so needs libqclrb.so.1, which is in neither the native set, the runtime nor the target's library path; loading libqclra.so will fail",
             "warning: native/libqclra.so needs libcatalog.so.1, which is in neither the native set, the runtime nor the target's library path; loading libqclra.so will fail"],
            warnings);
    }

    [Fact]
    public void MissingNeeded_MatchesByTargetName_NotTheFileName()
    {
        // a dependency deployed under a TargetName other than its soname isn't what NEEDED asks for
        var warnings = NativeLibraries.MissingNeeded([Library("libqclra.so", "libqclrb.so.1"), Library("libqclrb.so", "libc.so.6")], system);

        Assert.Contains("needs libqclrb.so.1", Assert.Single(warnings));
    }

    [Fact]
    public void MissingNeeded_FoundInTheAvailableSet()
    {
        var available = new HashSet<string>(system) { "libcatalog.so.1" };

        Assert.Empty(NativeLibraries.MissingNeeded([Library("libonnxruntime.so", "libcatalog.so.1", "libc.so.6")], available));
    }

    [Fact]
    public void MissingNeeded_SameLibraryListedTwice_WarnsOnce() =>
        Assert.Single(NativeLibraries.MissingNeeded([Library("liba.so", "libgone.so.1"), Library("liba.so", "libgone.so.1")], system));

    [Fact]
    public void MissingNeeded_RepeatedNeededEntry_WarnsOnce() =>
        Assert.Single(NativeLibraries.MissingNeeded([Library("liba.so", "libgone.so.1", "libgone.so.1")], system));

    [Fact]
    public void MissingNeeded_OneFileUnderTwoNames_WarnsForEachName() =>
        Assert.Equal(2, NativeLibraries.MissingNeeded([Library("liba.so.1", "libgone.so.1"), Library("liba.so", "libgone.so.1")], system).Count);

    [Fact]
    public void MissingNeeded_IsCaseSensitive() =>
        Assert.Single(NativeLibraries.MissingNeeded([Library("liba.so", "LIBC.so.6")], system));

    [Fact]
    public void MissingNeeded_NoLibraries_IsEmpty() => Assert.Empty(NativeLibraries.MissingNeeded([], system));

    [Theory]
    [InlineData("x\nqclr-run : error QCLR9999: fake", "x?qclr-run : error QCLR9999: fake")]
    [InlineData("libx.so\r", "libx.so?")]
    [InlineData("\u001b[31mlibx.so\u001b[0m", "?[31mlibx.so?[0m")]
    [InlineData("lib\0x.so", "lib?x.so")]
    [InlineData("x\u2028qclr-run : error QCLR9999: fake", "x?qclr-run : error QCLR9999: fake")]
    [InlineData("x\u2029y", "x?y")]
    [InlineData("lib\u202Egnp.so", "lib?gnp.so")]
    [InlineData("\uFEFFlib\u200Bx.so\u00AD", "?lib?x.so?")]
    public void MissingNeeded_NeededWithControlCharacters_ShowsThemAsQuestionMarks(string needed, string shown)
    {
        var warning = Assert.Single(NativeLibraries.MissingNeeded([Library("liba.so", needed)], system));

        Assert.Equal($"warning: native/liba.so needs {shown}, which is in neither the native set, the runtime nor the target's library path; loading liba.so will fail", warning);
        NothingUnprintable(warning);
    }

    [Fact]
    public void MissingNeeded_NeededWithControlCharacters_IsMatchedRaw()
    {
        // Printable is for the message only: the shown name isn't what is looked up
        Assert.Single(NativeLibraries.MissingNeeded([Library("liba.so", "libx.so\n")], new HashSet<string> { "libx.so?" }));
        Assert.Empty(NativeLibraries.MissingNeeded([Library("liba.so", "libx.so\n")], new HashSet<string> { "libx.so\n" }));
    }

    // Printable

    // Control, format (bidi, zero-width, soft hyphen, BOM, the Tag block) and line/paragraph separator code points: what a
    // message mustn't carry
    private static bool Unprintable(Rune r) =>
        Rune.IsControl(r) || Rune.GetUnicodeCategory(r) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    // by code point, so a format character outside the BMP is seen whole
    private static void NothingUnprintable(string message) => Assert.DoesNotContain(message.EnumerateRunes(), Unprintable);

    // Every scalar value (no surrogates) whose category isn't private use or unassigned, as one-code-point strings
    private static IEnumerable<Rune> Assigned() =>
        Enumerable.Range(0, 0x110000).Where(Rune.IsValid).Select(i => new Rune(i))
                  .Where(r => Rune.GetUnicodeCategory(r) is not (UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned));

    private static string Text(params int[] codePoints) => string.Concat(codePoints.Select(char.ConvertFromUtf32));

    [Theory]
    [InlineData("", "")]
    [InlineData("libc++.so.1", "libc++.so.1")]
    [InlineData("/opt/a b/$ORIGIN", "/opt/a b/$ORIGIN")]
    [InlineData("libünï.so", "libünï.so")]
    [InlineData("a\nb", "a?b")]
    [InlineData("a\r\nb", "a??b")]
    [InlineData("\u001b[2J", "?[2J")]
    [InlineData("\t\0\u0007\u0008\u007f", "?????")]
    [InlineData("\u0085\u009b", "??")]
    public void Printable_ReplacesControlCharacters(string value, string expected) => Assert.Equal(expected, NativeLibraries.Printable(value));

    [Theory]
    [InlineData("lib\u202Eos.x", "lib?os.x")]
    [InlineData("\u202A\u202B\u202C\u202D\u202E", "?????")]
    [InlineData("\u2066x\u2067y\u2068z\u2069", "?x?y?z?")]
    [InlineData("\u200E\u200F\u061C", "???")]
    [InlineData("a\u200Bb\u200Cc\u200Dd", "a?b?c?d")]
    [InlineData("\uFEFFlibx.so", "?libx.so")]
    [InlineData("lib\u00ADx.so", "lib?x.so")]
    [InlineData("a\u2028b\u2029c", "a?b?c")]
    public void Printable_ReplacesFormatAndSeparatorCharacters(string value, string expected) => Assert.Equal(expected, NativeLibraries.Printable(value));

    [Theory]
    [InlineData("libünï.so")]
    [InlineData("lib\u03BB\u5E93.so")]
    [InlineData("e\u0301")]
    [InlineData("a\u00A0b\u3000c")]
    [InlineData("\u20AC\u00B1\u00A9\u00B0")]
    [InlineData("\u05D0\u0627")]
    public void Printable_KeepsOrdinaryNonAscii(string value) => Assert.Equal(value, NativeLibraries.Printable(value));

    [Fact]
    public void Printable_KeepsSurrogatePairs() => Assert.Equal("lib\U0001F600.so\U00010437", NativeLibraries.Printable("lib\U0001F600.so\U00010437"));

    [Fact]
    public void Printable_EveryControlCharacter_BecomesAQuestionMark()
    {
        var controls = new string(Enumerable.Range(0, 0x10000).Select(i => (char)i).Where(char.IsControl).ToArray());

        Assert.Equal(new string('?', controls.Length), NativeLibraries.Printable(controls));
        Assert.Equal(65, controls.Length);
    }

    [Fact]
    public void Printable_EveryFormatAndSeparatorCodePoint_BecomesOneQuestionMark()
    {
        // all of Unicode, astral planes included: one '?' per code point, not one per UTF-16 unit
        var runes = Enumerable.Range(0, 0x110000).Where(Rune.IsValid).Select(i => new Rune(i)).Where(r => Unprintable(r) && !Rune.IsControl(r)).ToList();

        Assert.Equal(new string('?', runes.Count), NativeLibraries.Printable(string.Concat(runes)));
        Assert.All(new[] { 0x00AD, 0x200B, 0x2028, 0x2029, 0x202E, 0x2066, 0xFEFF, 0x1D173, 0xE0001, 0xE0041, 0xE007F }, cp => Assert.Contains(new Rune(cp), runes));
    }

    [Fact]
    public void Printable_EveryOtherAssignedCodePoint_IsKept()
    {
        // letters, marks, numbers, punctuation, symbols and spaces in every plane: what a name in another script is made of
        var kept = string.Concat(Assigned().Where(r => !Unprintable(r)));

        Assert.Equal(kept, NativeLibraries.Printable(kept));
        Assert.True(kept.EnumerateRunes().Count() > 100_000);
    }

    [Fact]
    public void Printable_TagBlock_EachTagCharacterIsOneQuestionMark()
    {
        // U+E0001 LANGUAGE TAG and U+E0020-U+E007F are format characters; U+E0000 and U+E0002-U+E001F are unassigned and kept
        foreach (var cp in Enumerable.Range(0xE0000, 0x80))
        {
            var tag = cp == 0xE0001 || cp >= 0xE0020;

            Assert.Equal(tag ? "lib?.so" : "lib" + char.ConvertFromUtf32(cp) + ".so", NativeLibraries.Printable("lib" + char.ConvertFromUtf32(cp) + ".so"));
        }
    }

    [Fact]
    public void Printable_TagCharactersSpellingText_AreQuestionMarks()
    {
        // TAG LATIN CAPITAL LETTER I, G: invisible text
        Assert.Equal("lib??.so", NativeLibraries.Printable(Text('l', 'i', 'b', 0xE0049, 0xE0047, '.', 's', 'o')));
        Assert.Equal("?", NativeLibraries.Printable(Text(0xE0001)));
    }

    [Theory]
    [InlineData(0xE0001)]
    [InlineData(0xE0020)]
    [InlineData(0xE007F)]
    [InlineData(0x1D173)]
    [InlineData(0x110BD)]
    [InlineData(0x13430)]
    [InlineData(0x1BCA0)]
    public void Printable_AstralFormatCharacter_IsOneQuestionMark(int codePoint) =>
        Assert.Equal("a?b", NativeLibraries.Printable(Text('a', codePoint, 'b')));

    [Theory]
    [InlineData(0x1F600)]
    [InlineData(0x10437)]
    [InlineData(0x20000)]
    [InlineData(0x1D11E)]
    [InlineData(0x1F1FA)]
    [InlineData(0x1F3FB)]
    public void Printable_AstralLettersAndSymbols_AreKept(int codePoint) =>
        Assert.Equal(Text('a', codePoint, 'b'), NativeLibraries.Printable(Text('a', codePoint, 'b')));

    [Fact]
    public void Printable_ZeroWidthJoinerInAnEmojiSequence_IsAQuestionMark() =>
        Assert.Equal(Text(0x1F468, '?', 0x1F469), NativeLibraries.Printable(Text(0x1F468, 0x200D, 0x1F469)));

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDBFF)]
    [InlineData(0xDC00)]
    [InlineData(0xDFFF)]
    public void Printable_LoneSurrogate_BecomesTheReplacementCharacter(int surrogate)
    {
        // EnumerateRunes gives U+FFFD (OtherSymbol) for an unpaired surrogate, which is kept
        var shown = NativeLibraries.Printable(new string(['a', (char)surrogate, 'b']));

        Assert.Equal(Text('a', 0xFFFD, 'b'), shown);
        Assert.Equal(UnicodeCategory.OtherSymbol, Rune.GetUnicodeCategory(Rune.ReplacementChar));
    }

    [Fact]
    public void Printable_SurrogatesInTheWrongOrder_AreTwoReplacementCharacters() =>
        Assert.Equal(Text(0xFFFD, 0xFFFD), NativeLibraries.Printable(new string([(char)0xDC00, (char)0xD800])));

    [Fact]
    public void MissingNeeded_NeededWithTagCharacters_ShowsOneQuestionMarkEach()
    {
        var warning = Assert.Single(NativeLibraries.MissingNeeded([Library("liba.so", Text('l', 'i', 'b', 0xE0049, 0xE0047, '.', 's', 'o'))], system));

        Assert.Contains("needs lib??.so, which", warning);
        NothingUnprintable(warning);
    }

    [Fact]
    public void Warnings_RPathWithTagCharacters_ShowsOneQuestionMarkEach()
    {
        var elf = ElfFile.Read(new ElfBuilder { RPath = Text('/', 'o', 'p', 't', '/', 0xE0001, 0xE0041, 'x') }.Build());

        var warning = Assert.Single(NativeLibraries.Warnings(elf, "C:/x.so"));

        Assert.StartsWith("warning: C:/x.so has DT_RPATH /opt/??x, which", warning);
        NothingUnprintable(warning);
    }

    // SearchFolders: the folders CheckNeeded lists besides the default path

    private static NativeLibrary Searching(string name, string[] rpath, string[] runpath) =>
        new(name, new DeployFile($"native/{name}", $"C:/libs/{name}", 1, new string('0', 64)), new ElfFile(3, 62, name, [], rpath, runpath, [], []));

    [Fact]
    public void SearchFolders_NothingGiven_IsEmpty() => Assert.Empty(NativeLibraries.SearchFolders([], []));

    [Fact]
    public void SearchFolders_LdLibraryPathThenEachLibrarysRPathAndRunPath_InOrder()
    {
        var folders = NativeLibraries.SearchFolders(
            [new("LD_LIBRARY_PATH", "/u1:/u2")],
            [Searching("liba.so", ["/a-rp"], ["/a-rn"]), Searching("libb.so", ["/b-rp1", "/b-rp2"], ["/b-rn"])]);

        Assert.Equal(["/u1", "/u2", "/a-rp", "/a-rn", "/b-rp1", "/b-rp2", "/b-rn"], folders);
    }

    [Fact]
    public void SearchFolders_EveryLdLibraryPathEntry_Counts()
    {
        var folders = NativeLibraries.SearchFolders([new("LD_LIBRARY_PATH", "/u1"), new("X", "/x"), new("LD_LIBRARY_PATH", "/u2")], []);

        Assert.Equal(["/u1", "/u2"], folders);
    }

    [Theory]
    [InlineData("ld_library_path")]
    [InlineData("LD_LIBRARY_PATH ")]
    [InlineData("MONO_PATH")]
    [InlineData("PATH")]
    public void SearchFolders_OtherVariables_AreIgnored(string name) =>
        Assert.Empty(NativeLibraries.SearchFolders([new(name, "/opt/lib")], []));

    [Theory]
    [InlineData("$ORIGIN/lib")]
    [InlineData("$ORIGIN")]
    [InlineData("lib")]
    [InlineData("./lib")]
    [InlineData("")]
    [InlineData("/a//b")]
    [InlineData("/a/b/")]
    [InlineData("//")]
    [InlineData("/a/../b")]
    [InlineData("/a/./b")]
    [InlineData("/opt/a b")]
    [InlineData("/opt/-x")]
    [InlineData("/opt/x\n")]
    [InlineData("/opt/it's")]
    [InlineData(@"\opt\lib")]
    public void SearchFolders_NonAbsoluteOrInvalidFolders_AreDropped(string folder)
    {
        Assert.Equal(["/kept"], NativeLibraries.SearchFolders([new("LD_LIBRARY_PATH", $"{folder}:/kept")], []));
        Assert.Equal(["/kept"], NativeLibraries.SearchFolders([], [Searching("liba.so", [folder, "/kept"], [])]));
        Assert.Equal(["/kept"], NativeLibraries.SearchFolders([], [Searching("liba.so", [], ["/kept", folder])]));
    }

    [Fact]
    public void SearchFolders_EmptyLdLibraryPathEntries_AreDropped() =>
        Assert.Equal(["/a", "/b"], NativeLibraries.SearchFolders([new("LD_LIBRARY_PATH", "::/a::/b:"), new("LD_LIBRARY_PATH", "")], []));

    [Fact]
    public void SearchFolders_WindowsPathInLdLibraryPath_SplitsAtItsColon() =>
        Assert.Equal(["/libs"], NativeLibraries.SearchFolders([new("LD_LIBRARY_PATH", "C:/libs")], []));

    [Fact]
    public void SearchFolders_Root_IsKept() => Assert.Equal(["/"], NativeLibraries.SearchFolders([new("LD_LIBRARY_PATH", "/")], []));

    [Fact]
    public void SearchFolders_Duplicates_AreListedOnceAtTheirFirstPlace()
    {
        var folders = NativeLibraries.SearchFolders(
            [new("LD_LIBRARY_PATH", "/b:/a:/b")],
            [Searching("liba.so", ["/a", "/c"], ["/b", "/c"]), Searching("libb.so", ["/c"], ["/a", "/d"])]);

        Assert.Equal(["/b", "/a", "/c", "/d"], folders);
    }

    [Fact]
    public void SearchFolders_Distinct_IsOrdinal() =>
        Assert.Equal(["/opt/Lib", "/opt/lib"], NativeLibraries.SearchFolders([new("LD_LIBRARY_PATH", "/opt/Lib:/opt/lib")], []));

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void SearchFolders_OnRealFixtures_TakesAbsoluteRPathAndRunPathButNotOrigin(string arch)
    {
        var (libraries, _) = NativeLibraries.Select(
            [Spec(arch, "libqclra-rpath.so.1", "libr.so"), Spec(arch, "libqclra-runpath.so.1", "libn.so"), Spec(arch, "libqclra-origin.so.1", "libo.so")], arch);

        Assert.Equal(["/tmp/qclr-ne0/rp"], NativeLibraries.SearchFolders([], libraries));
    }

    // Available: the names MissingNeeded takes as present

    private static DeployFile Runtime(string relative) => new(relative, "C:/rt/" + relative, 1, new string('0', 64));

    [Fact]
    public void Available_NothingGiven_IsEmpty() => Assert.Empty(NativeLibraries.Available("", []));

    [Fact]
    public void Available_ListingLines_AreTrimmedAndBlanksDropped()
    {
        var available = NativeLibraries.Available("libc.so.6\nlibm.so.3\r\n  libx.so \t\n\n\r\n   \nlast.so", []);

        Assert.Equal(["last.so", "libc.so.6", "libm.so.3", "libx.so"], available.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Available_RepeatedListingLines_AreOneName() =>
        Assert.Equal(["libc.so.6"], NativeLibraries.Available("libc.so.6\nlibc.so.6\r\nlibc.so.6", []));

    [Fact]
    public void Available_RuntimeLibFiles_WithoutTheirPrefix()
    {
        var available = NativeLibraries.Available("", [Runtime("lib/libmonosgen-2.0.so"), Runtime("lib/sub/x.so"), Runtime("lib/System.Native.so")]);

        Assert.Equal(["System.Native.so", "libmonosgen-2.0.so", "sub/x.so"], available.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("bin/mono-sgen")]
    [InlineData("LIB/libx.so")]
    [InlineData("Lib/libx.so")]
    [InlineData("lib")]
    [InlineData("libx.so")]
    [InlineData("native/libx.so")]
    [InlineData("x/lib/libx.so")]
    public void Available_RuntimeFilesOutsideLib_DontCount(string relative) => Assert.Empty(NativeLibraries.Available("", [Runtime(relative)]));

    [Fact]
    public void Available_ListingAndRuntime_Together()
    {
        var available = NativeLibraries.Available("libc.so.6\nlibmonosgen-2.0.so\n", [Runtime("lib/libmonosgen-2.0.so"), Runtime("lib/libz.so"), Runtime("bin/mono")]);

        Assert.Equal(["libc.so.6", "libmonosgen-2.0.so", "libz.so"], available.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Available_IsOrdinal()
    {
        var available = NativeLibraries.Available("libc.so.6", [Runtime("lib/LibZ.so")]);

        Assert.Contains("libc.so.6", available);
        Assert.DoesNotContain("LIBC.so.6", available);
        Assert.DoesNotContain("libz.so", available);
        Assert.Contains("LibZ.so", available);
    }

    [Fact]
    public void Available_FeedsMissingNeeded()
    {
        // as Runner.CheckNeeded combines them: a name in the listing or the runtime's lib/ is found, any other isn't
        var available = NativeLibraries.Available("libc.so.6\r\nlibcatalog.so.1\r\n", [Runtime("lib/libmonosgen-2.0.so")]);

        var warning = Assert.Single(NativeLibraries.MissingNeeded([Library("libonnxruntime.so", "libc.so.6", "libcatalog.so.1", "libmonosgen-2.0.so", "libgone.so")], available));

        Assert.Contains("needs libgone.so,", warning);
    }

    [Fact]
    public void MissingNeeded_OnRealFixtures_FlagsOnlyTheAbsentDependency()
    {
        var (libraries, _) = NativeLibraries.Select([Spec("aarch64", "libqclra-plain.so.1", "libqclra.so")], "aarch64");

        var warning = Assert.Single(NativeLibraries.MissingNeeded(libraries, system));

        Assert.StartsWith("warning: native/libqclra.so needs libqclrb.so.1,", warning);
    }

    // ListCommand

    [Fact]
    public void ListCommand_GoldenString() =>
        Assert.Equal("for d in $(getconf _CS_LIBPATH | tr ':' ' ') '/opt/lib' '/data/it'\\''s'; do ls -1 \"$d\" 2>/dev/null; done; true",
                     NativeLibraries.ListCommand(["/opt/lib", "/data/it's"]));

    [Fact]
    public void ListCommand_NoFolders_GoldenString() =>
        Assert.Equal("for d in $(getconf _CS_LIBPATH | tr ':' ' ') ; do ls -1 \"$d\" 2>/dev/null; done; true", NativeLibraries.ListCommand([]));

    [Fact]
    public void ListCommand_WhenRun_ListsTheGivenFoldersAndSkipsMissingOnes()
    {
        LocalShell.RequireShell();
        temp.File(Path.Combine("a", "libone.so.1"), "");
        temp.File(Path.Combine("b", "libtwo.so"), "");

        var (code, output, error) = LocalShell.Run(NativeLibraries.ListCommand(
            [LocalShell.ShellPath(temp.Combine("a")), LocalShell.ShellPath(temp.Combine("missing")), LocalShell.ShellPath(temp.Combine("b"))]));

        Assert.True(code == 0, error);
        var names = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("libone.so.1", names);
        Assert.Contains("libtwo.so", names);
    }
}
