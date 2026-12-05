namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    [InlineData("bad name.so")]
    [InlineData("../libx.so")]
    [InlineData("-libx.so")]
    [InlineData("sub/libx.so")]
    [InlineData("..")]
    [InlineData("libx.so\n")]
    public void Select_BadExplicitName_IsQclr1049(string name)
    {
        var e = Refused([Spec("x86_64", "libqclrb.so.1", name)], "x86_64");

        Assert.Equal($"{Fixtures.Path("x86_64", "libqclrb.so.1")}: its target name '{name}' isn't {RemoteShell.NameCharacters}", e.Message);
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
