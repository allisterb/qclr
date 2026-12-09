namespace QClr.Run.Tests;

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// Builds minimal .NET assemblies with chosen names and assembly references, independently of the code under test, so a
/// Tier 0 reference set can be arranged exactly (task 0017, QCLR1065).
/// </summary>
public static class AssemblyFixtures
{
    /// <summary>Writes an assembly named <paramref name="name"/> referencing <paramref name="references"/> to <paramref name="path"/>.</summary>
    public static string Assembly(string path, string name, params string[] references) => Write(path, name, isAssembly: true, references);

    /// <summary>Writes a module with metadata but no assembly definition (a netmodule).</summary>
    public static string Module(string path, string name) => Write(path, name, isAssembly: false, []);

    private static string Write(string path, string name, bool isAssembly, string[] references)
    {
        var md = new MetadataBuilder();
        md.AddModule(0, md.GetOrAddString(name + (isAssembly ? ".dll" : ".netmodule")), md.GetOrAddGuid(new Guid(0x0017, 0, 0, new byte[8])), default, default);
        if (isAssembly)
            md.AddAssembly(md.GetOrAddString(name), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.Sha1);
        foreach (var r in references)
            md.AddAssemblyReference(md.GetOrAddString(r), new Version(1, 0, 0, 0), default, default, 0, default);
        md.AddTypeDefinition(default, default, md.GetOrAddString("<Module>"), default,
                             MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(md), new BlobBuilder()).Serialize(image);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        image.WriteContentTo(stream);
        return path;
    }
}

/// <summary><see cref="Tier0References.Check"/>: the QCLR1065 messages for a Tier 0 program's compile references.</summary>
public sealed class Tier0ReferencesTests : IDisposable
{
    private readonly TempFolder temp = new();

    public void Dispose() => temp.Dispose();

    private string Rt() => AssemblyFixtures.Assembly(temp.Combine("QClr.Rt.dll"), "QClr.Rt");

    private string Lib(string name = "Tier0Lib", params string[] references) =>
        AssemblyFixtures.Assembly(temp.Combine(name + ".dll"), name, references.Length == 0 ? ["QClr.Rt"] : references);

    // the sentence every message ends with, and the outside-reference message's text after the names
    private const string Rule = "A Tier 0 (netrt1.0) program can use only QClr.Rt and libraries built on it";

    private const string Tail = ", outside Tier 0 (an ordinary .NET library is built on .NET's base library; a Tier 0 library it uses must be referenced too). " + Rule;

    private const string CoreLibrary = " is a core library of its own (it references no other assembly), whose System types would clash with QClr.Rt's. " + Rule;

    [Fact]
    public void Check_NoReferences_HasNoMessages() =>
        Assert.Empty(Tier0References.Check([]));

    [Fact]
    public void Check_RtAlone_HasNoMessages() =>
        Assert.Empty(Tier0References.Check([Rt()]));

    [Fact]
    public void Check_RtAndALibraryBuiltOnIt_HasNoMessages() =>
        Assert.Empty(Tier0References.Check([Rt(), Lib()]));

    [Fact]
    public void Check_LibraryListedBeforeRt_HasNoMessages() =>
        Assert.Empty(Tier0References.Check([Lib(), Rt()]));

    [Fact]
    public void Check_LibraryChainInsideTheSet_HasNoMessages()
    {
        var (rt, a) = (Rt(), Lib("LibA"));
        var b = Lib("LibB", "LibA", "QClr.Rt");

        Assert.Empty(Tier0References.Check([b, a, rt]));
    }

    [Fact]
    public void Check_LibrariesReferencingEachOther_HasNoMessages()
    {
        var a = Lib("LibA", "QClr.Rt", "LibB");
        var b = Lib("LibB", "QClr.Rt", "LibA");

        Assert.Empty(Tier0References.Check([Rt(), a, b]));
    }

    [Fact]
    public void Check_NamesMatchCaseInsensitively()
    {
        var lib = Lib("Tier0Lib", "qclr.rt");

        Assert.Empty(Tier0References.Check([Rt(), lib]));
    }

    [Fact]
    public void Check_MatchesTheAssemblyNameNotTheFileName()
    {
        // a file named Other.dll whose assembly is QClr.Rt satisfies the reference; a file named QClr.Rt.dll that isn't
        // doesn't (the impostor references the library, so it is a plain Tier 0 assembly rather than a core library)
        var renamedRt = AssemblyFixtures.Assembly(temp.Combine("Other.dll"), "QClr.Rt");
        var impostor = AssemblyFixtures.Assembly(temp.Combine("sub", "QClr.Rt.dll"), "NotRt", "Tier0Lib");

        Assert.Empty(Tier0References.Check([renamedRt, Lib()]));
        Assert.Equal([$"Tier0Lib.dll isn't a Tier 0 assembly: it references QClr.Rt{Tail}"], Tier0References.Check([impostor, Lib()]));
    }

    [Fact]
    public void Check_LibraryWithoutRtInTheSet_NamesRt()
    {
        Assert.Equal([$"Tier0Lib.dll isn't a Tier 0 assembly: it references QClr.Rt{Tail}"], Tier0References.Check([Lib()]));
    }

    [Fact]
    public void Check_OrdinaryLibrary_IsOneMessageNamingItsReference()
    {
        var net = AssemblyFixtures.Assembly(temp.Combine("NetLib.dll"), "NetLib", "System.Runtime");

        var messages = Tier0References.Check([Rt(), net]);

        Assert.Equal([$"NetLib.dll isn't a Tier 0 assembly: it references System.Runtime{Tail}"], messages);
    }

    [Fact]
    public void Check_OutsideReference_NamesTheFileNotItsFolder()
    {
        var net = AssemblyFixtures.Assembly(temp.Combine("deep", "folder", "NetLib.dll"), "NetLib", "mscorlib");

        var message = Assert.Single(Tier0References.Check([Rt(), net]));

        Assert.StartsWith("NetLib.dll isn't a Tier 0 assembly", message);
        Assert.DoesNotContain("folder", message);
    }

    [Fact]
    public void Check_OnlyTheOutsideReferencesAreNamed()
    {
        var mixed = AssemblyFixtures.Assembly(temp.Combine("Mixed.dll"), "Mixed", "QClr.Rt", "netstandard");

        Assert.Equal([$"Mixed.dll isn't a Tier 0 assembly: it references netstandard{Tail}"], Tier0References.Check([Rt(), mixed]));
    }

    [Fact]
    public void Check_ThreeOutsideReferences_NamesAllThreeWithNoRemainder()
    {
        var net = AssemblyFixtures.Assembly(temp.Combine("NetLib.dll"), "NetLib", "A", "B", "C");

        Assert.Equal([$"NetLib.dll isn't a Tier 0 assembly: it references A, B, C{Tail}"], Tier0References.Check([Rt(), net]));
    }

    [Fact]
    public void Check_FourOutsideReferences_NamesThreeAndOneMore()
    {
        var net = AssemblyFixtures.Assembly(temp.Combine("NetLib.dll"), "NetLib", "A", "B", "C", "D");

        Assert.Equal([$"NetLib.dll isn't a Tier 0 assembly: it references A, B, C and 1 more{Tail}"], Tier0References.Check([Rt(), net]));
    }

    [Fact]
    public void Check_ManyOutsideReferences_CapsTheNamesAtThreeInReferenceOrder()
    {
        var net = AssemblyFixtures.Assembly(temp.Combine("NetLib.dll"), "NetLib", "System.Runtime", "QClr.Rt", "System.Console", "System.Linq", "System.Memory", "netstandard");

        var message = Assert.Single(Tier0References.Check([Rt(), net]));

        Assert.Equal($"NetLib.dll isn't a Tier 0 assembly: it references System.Runtime, System.Console, System.Linq and 2 more{Tail}", message);
    }

    [Fact]
    public void Check_Label_FollowsTheFileName()
    {
        var net = AssemblyFixtures.Assembly(temp.Combine("NetLib.dll"), "NetLib", "System.Runtime");

        var message = Assert.Single(Tier0References.Check([Rt(), net + "|project reference"]));

        Assert.StartsWith("NetLib.dll (project reference) isn't a Tier 0 assembly: it references System.Runtime", message);
    }

    [Fact]
    public void Check_LabelledReferenceInsideTheSet_HasNoMessages() =>
        Assert.Empty(Tier0References.Check([Rt() + "|QClr.Rt", Lib() + "|project reference"]));

    [Fact]
    public void Check_EmptyLabel_AddsNoParentheses()
    {
        var net = AssemblyFixtures.Assembly(temp.Combine("NetLib.dll"), "NetLib", "System.Runtime");

        var message = Assert.Single(Tier0References.Check([Rt(), net + "|"]));

        Assert.StartsWith("NetLib.dll isn't a Tier 0 assembly", message);
    }

    [Fact]
    public void Check_OneMessagePerOffendingAssembly_InInputOrder()
    {
        var b = AssemblyFixtures.Assembly(temp.Combine("B.dll"), "B", "System.Runtime");
        var a = AssemblyFixtures.Assembly(temp.Combine("A.dll"), "A", "mscorlib");

        var messages = Tier0References.Check([b, Rt(), Lib(), a]);

        Assert.Equal(2, messages.Count);
        Assert.StartsWith("B.dll ", messages[0]);
        Assert.StartsWith("A.dll ", messages[1]);
    }

    [Fact]
    public void Check_RealDotnetAssembly_IsRefused()
    {
        // qclr-run.dll is an ordinary .NET 10 assembly: it references System.Runtime and more
        var real = typeof(Tier0References).Assembly.Location;

        var message = Assert.Single(Tier0References.Check([Rt(), real]));

        Assert.StartsWith($"{Path.GetFileName(real)} isn't a Tier 0 assembly: it references ", message);
        Assert.Contains("System.Runtime", message);
    }

    [Fact]
    public void Check_BuiltQclrRt_ReferencesNothing()
    {
        // the repo's own QClr.Rt, if it has been built: it must pass on its own
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var built = Directory.Exists(Path.Combine(root, "src", "QClr.Rt", "bin"))
            ? Directory.EnumerateFiles(Path.Combine(root, "src", "QClr.Rt", "bin"), "QClr.Rt.dll", SearchOption.AllDirectories).FirstOrDefault()
            : null;
        if (built is null) Assert.Skip("src/QClr.Rt hasn't been built");

        Assert.Empty(Tier0References.Check([built!]));
        Assert.Empty(Tier0References.Check([built!, Lib()]));
    }

    [Fact]
    public void Check_TextFile_IsNotAnAssembly_NamedByFileName()
    {
        var text = temp.File(Path.Combine("deep", "notes.dll"), "not a PE file at all");

        var message = Assert.Single(Tier0References.Check([Rt(), text]));

        Assert.Equal($"notes.dll isn't a .NET assembly. {Rule}", message);
    }

    [Fact]
    public void Check_EmptyFile_IsNotAnAssembly() =>
        Assert.Equal([$"empty.dll isn't a .NET assembly. {Rule}"], Tier0References.Check([Rt(), temp.File("empty.dll", "")]));

    [Fact]
    public void Check_ElfFile_IsNotAnAssembly() =>
        Assert.Equal([$"loadtest isn't a .NET assembly. {Rule}"], Tier0References.Check([Rt(), Fixtures.Path("x86_64", "loadtest")]));

    [Fact]
    public void Check_NativePeWithoutMetadata_IsNotAnAssembly()
    {
        // the test project's apphost is a native PE on Windows
        var apphost = Path.ChangeExtension(typeof(Tier0ReferencesTests).Assembly.Location, ".exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(apphost)) Assert.Skip("no native PE apphost here");

        var message = Assert.Single(Tier0References.Check([Rt(), apphost]));

        Assert.Equal($"{Path.GetFileName(apphost)} isn't a .NET assembly. {Rule}", message);
    }

    [Fact]
    public void Check_NetModule_IsNotAnAssembly()
    {
        var module = AssemblyFixtures.Module(temp.Combine("Part.netmodule"), "Part");

        Assert.Equal([$"Part.netmodule isn't a .NET assembly. {Rule}"], Tier0References.Check([Rt(), module]));
    }

    [Fact]
    public void Check_NonAssemblyWithALabel_NamesTheFileAndLabel()
    {
        var text = temp.File("notes.dll", "text");

        Assert.Equal([$"notes.dll (project reference) isn't a .NET assembly. {Rule}"], Tier0References.Check([text + "|project reference"]));
    }

    [Fact]
    public void Check_NonAssemblyDoesNotJoinTheSet()
    {
        // a text file can't stand in for QClr.Rt: the library still reports its reference
        var fake = temp.File("QClr.Rt.dll", "text");

        var messages = Tier0References.Check([fake, Lib()]);

        Assert.Equal([$"QClr.Rt.dll isn't a .NET assembly. {Rule}", $"Tier0Lib.dll isn't a Tier 0 assembly: it references QClr.Rt{Tail}"], messages);
    }

    [Fact]
    public void Check_MissingFile_Throws() =>
        Assert.ThrowsAny<IOException>(() => Tier0References.Check([temp.Combine("missing.dll")]));

    [Fact]
    public void SystemModule_IsQclrRt() =>
        Assert.Equal("QClr.Rt", Tier0References.SystemModule);

    [Fact]
    public void Check_SecondCoreLibrary_IsRefused()
    {
        // nanoFramework's mscorlib references nothing, like QClr.Rt: its System types would clash
        var mscorlib = AssemblyFixtures.Assembly(temp.Combine("mscorlib.dll"), "mscorlib");

        Assert.Equal([$"mscorlib.dll{CoreLibrary}"], Tier0References.Check([Rt(), mscorlib]));
    }

    [Fact]
    public void Check_SecondCoreLibraryAlone_IsRefused() =>
        Assert.Equal([$"mscorlib.dll{CoreLibrary}"], Tier0References.Check([AssemblyFixtures.Assembly(temp.Combine("mscorlib.dll"), "mscorlib")]));

    [Fact]
    public void Check_SecondCoreLibrary_LabelFollowsTheFileName()
    {
        var core = AssemblyFixtures.Assembly(temp.Combine("MyCore.dll"), "MyCore");

        Assert.Equal([$"MyCore.dll (project reference){CoreLibrary}"], Tier0References.Check([Rt(), core + "|project reference"]));
    }

    [Fact]
    public void Check_SystemModuleNameMatchesCaseInsensitively()
    {
        // an assembly named qclr.rt that references nothing is the system module, not a second core library
        var rt = AssemblyFixtures.Assembly(temp.Combine("qclr.rt.dll"), "qclr.rt");

        Assert.Empty(Tier0References.Check([rt, Lib()]));
    }

    [Fact]
    public void Check_RtUnderAnotherFileName_IsNotACoreLibraryClash()
    {
        // the system module is recognised by its assembly name, not its file name
        var rt = AssemblyFixtures.Assembly(temp.Combine("runtime.dll"), "QClr.Rt");

        Assert.Empty(Tier0References.Check([rt]));
    }

    [Fact]
    public void Check_FileNamedQclrRtWithAnotherCoreLibrary_IsRefused()
    {
        // a file named QClr.Rt.dll whose assembly is something else and references nothing is a second core library
        var other = AssemblyFixtures.Assembly(temp.Combine("x", "QClr.Rt.dll"), "System.Private.CoreLib");

        Assert.Equal([$"QClr.Rt.dll{CoreLibrary}"], Tier0References.Check([Rt(), other]));
    }

    [Fact]
    public void Check_RealNanoFrameworkMscorlib_IsACoreLibraryOfItsOwn()
    {
        // tools/nf_corelib_build.py's mscorlib.dll, if it has been built here
        var mscorlib = Path.Combine(Path.GetTempPath(), "qclr-corelib", "mscorlib.dll");
        if (!File.Exists(mscorlib)) Assert.Skip("no nanoFramework mscorlib.dll at " + mscorlib);

        Assert.Equal([$"mscorlib.dll{CoreLibrary}"], Tier0References.Check([Rt(), mscorlib]));
    }

    [Fact]
    public void Check_TransitiveLibraryMissing_NamesItAndSaysToReferenceIt()
    {
        // App -> LibA -> LibB with only LibA in the set: LibA's reference to LibB is outside it
        var libA = Lib("LibA", "QClr.Rt", "LibB");

        var message = Assert.Single(Tier0References.Check([Rt(), libA]));

        Assert.Equal($"LibA.dll isn't a Tier 0 assembly: it references LibB{Tail}", message);
        Assert.Contains("a Tier 0 library it uses must be referenced too", message);
    }

    [Fact]
    public void Check_TransitiveLibraryPresent_HasNoMessages() =>
        Assert.Empty(Tier0References.Check([Rt(), Lib("LibA", "QClr.Rt", "LibB") + "|project reference", Lib("LibB") + "|project reference"]));

    [Fact]
    public void Check_EveryMessageEndsWithTheRule()
    {
        var messages = Tier0References.Check([Lib("LibA", "System.Runtime"), temp.File("t.dll", "x"),
                                              AssemblyFixtures.Assembly(temp.Combine("Core.dll"), "Core")]);

        Assert.Equal(3, messages.Count);
        Assert.All(messages, m => Assert.EndsWith(Rule, m));
    }
}

/// <summary><c>qclr-run check-references</c> through <see cref="Program.Main"/>, as QClr.Sdk's QCLR1065 target runs it.</summary>
[Collection(EnvironmentCollection.Name)]
public sealed class CheckReferencesCommandTests : IDisposable
{
    private readonly EnvironmentScope environment = new();

    private readonly TempFolder temp = new();

    public void Dispose()
    {
        temp.Dispose();
        environment.Dispose();
    }

    private static async Task<(int Code, string Out, string Error)> RunTool(params string[] args)
    {
        var (oldOut, oldError) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try { return (await Program.Main(args), output.ToString(), error.ToString()); }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }

    private static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private string Rt() => AssemblyFixtures.Assembly(temp.Combine("QClr.Rt.dll"), "QClr.Rt");

    private string Lib() => AssemblyFixtures.Assembly(temp.Combine("Tier0Lib.dll"), "Tier0Lib", "QClr.Rt");

    private string NetLib(string name, params string[] references) => AssemblyFixtures.Assembly(temp.Combine(name + ".dll"), name, references);

    // as the SDK writes it: the command, then one reference per line, CRLF and blank lines tolerated
    private string Rsp(params string[] lines) => temp.File("qclr-references.rsp", string.Join("\r\n", ["check-references", .. lines, "", ""]));

    [Fact]
    public async Task CheckReferences_AllTier0_Exits0Silently()
    {
        var (code, output, error) = await RunTool("@" + Rsp(Rt(), Lib() + "|project reference"));

        Assert.Equal(0, code);
        Assert.Equal("", output);
        Assert.Equal("", error);
    }

    [Fact]
    public async Task CheckReferences_DirectArguments_Exits0()
    {
        var (code, _, error) = await RunTool("check-references", Rt(), Lib());

        Assert.Equal(0, code);
        Assert.Equal("", error);
    }

    [Fact]
    public async Task CheckReferences_NoReferences_Exits0()
    {
        var (code, _, error) = await RunTool("@" + Rsp());

        Assert.Equal(0, code);
        Assert.Equal("", error);
    }

    [Fact]
    public async Task CheckReferences_OutsideReference_Exits1WithOneCanonicalQclr1065Line()
    {
        var net = NetLib("NetLib", "System.Runtime", "System.Console", "System.Linq", "System.Collections");

        var (code, output, error) = await RunTool("@" + Rsp(Rt(), net));

        Assert.Equal(1, code);
        Assert.Equal("", output);
        var line = Assert.Single(Lines(error));
        Assert.Equal("qclr-run : error QCLR1065: NetLib.dll isn't a Tier 0 assembly: it references System.Runtime, System.Console, System.Linq and 1 more, " +
                     "outside Tier 0 (an ordinary .NET library is built on .NET's base library; a Tier 0 library it uses must be referenced too). " +
                     "A Tier 0 (netrt1.0) program can use only QClr.Rt " +
                     "and libraries built on it", line);
    }

    [Fact]
    public async Task CheckReferences_ProjectReferenceLabel_AppearsInTheLine()
    {
        var net = NetLib("NetLib", "System.Runtime");

        var (code, _, error) = await RunTool("@" + Rsp(Rt(), net + "|project reference"));

        Assert.Equal(1, code);
        Assert.StartsWith("qclr-run : error QCLR1065: NetLib.dll (project reference) isn't a Tier 0 assembly", Assert.Single(Lines(error)));
    }

    [Fact]
    public async Task CheckReferences_SeveralProblems_OneLineEach()
    {
        var text = temp.File("notes.dll", "text");

        var (code, _, error) = await RunTool("@" + Rsp(Rt(), NetLib("A", "mscorlib"), text, NetLib("B", "netstandard")));

        Assert.Equal(1, code);
        var lines = Lines(error);
        Assert.Equal(3, lines.Length);
        Assert.All(lines, l => Assert.StartsWith("qclr-run : error QCLR1065: ", l));
        Assert.Contains("A.dll isn't a Tier 0 assembly", lines[0]);
        Assert.Contains("notes.dll isn't a .NET assembly", lines[1]);
        Assert.Contains("B.dll isn't a Tier 0 assembly", lines[2]);
    }

    [Fact]
    public async Task CheckReferences_NonAssembly_Exits1()
    {
        var elf = Fixtures.Path("aarch64", "loadtest");

        var (code, _, error) = await RunTool("check-references", Rt(), elf);

        Assert.Equal(1, code);
        Assert.Equal("qclr-run : error QCLR1065: loadtest isn't a .NET assembly. A Tier 0 (netrt1.0) program can use only QClr.Rt and libraries built on it",
                     Assert.Single(Lines(error)));
    }

    [Fact]
    public async Task CheckReferences_SecondCoreLibrary_Exits1()
    {
        var (code, _, error) = await RunTool("check-references", Rt(), NetLib("mscorlib"));

        Assert.Equal(1, code);
        Assert.Equal("qclr-run : error QCLR1065: mscorlib.dll is a core library of its own (it references no other assembly), whose System types " +
                     "would clash with QClr.Rt's. A Tier 0 (netrt1.0) program can use only QClr.Rt and libraries built on it", Assert.Single(Lines(error)));
    }

    [Fact]
    public async Task CheckReferences_RspPlusTrailingArguments_ChecksBoth()
    {
        var net = NetLib("NetLib", "System.Runtime");

        var (code, _, error) = await RunTool("@" + Rsp(Rt()), net);

        Assert.Equal(1, code);
        Assert.Contains("NetLib.dll isn't a Tier 0 assembly", Assert.Single(Lines(error)));
    }

    [Fact]
    public async Task CheckReferences_MissingResponseFile_IsAToolError()
    {
        var (code, _, error) = await RunTool("@" + temp.Combine("none.rsp"));

        Assert.Equal(Program.ToolError, code);
        Assert.StartsWith("qclr-run : error: response file ", error);
    }

    [Fact]
    public async Task CheckReferences_MissingReference_IsAToolErrorNotAPass()
    {
        var (code, _, error) = await RunTool("@" + Rsp(Rt(), temp.Combine("missing.dll")));

        Assert.Equal(Program.ToolError, code);
        Assert.StartsWith("qclr-run : error : ", error);
        Assert.Contains("missing.dll", error);
    }

    [Fact]
    public async Task CheckReferences_NeedsNoTarget()
    {
        // no targets file, no QCLR_TARGET: the check runs anyway
        EnvironmentScope.Set("QCLR_TARGETS_FILE", temp.Combine("no-targets.json"));

        var (code, _, _) = await RunTool("check-references", Rt());

        Assert.Equal(0, code);
    }

    [Fact]
    public async Task Help_DescribesCheckReferences()
    {
        var (code, output, _) = await RunTool("--help");

        Assert.Equal(0, code);
        Assert.Contains("qclr-run check-references [@rsp] FILE[|LABEL]...", output);
        Assert.Contains("QCLR1065", output);
    }
}
