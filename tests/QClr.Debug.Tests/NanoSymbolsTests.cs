namespace QClr.Debug.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using QClr.Debug.NanoClr;
using Xunit;

/// <summary>
/// <see cref="NanoSymbols"/> (task 0014, "Symbols") against Fixtures/nanoclr: one build of tests/nfdebug/DebugTarget.cs
/// (its pdbx, portable PDB and dll; the source as DebugTarget.cs.txt). Lines are found by the source's
/// <c>// QCLR-DEBUG: name</c> markers and text, not hard-coded; method rows by name.
/// </summary>
public sealed class NanoSymbolsTests
{
    private const string Assembly = "nfdebug";

    private const string TargetType = "QClr.Tests.NfDebug.DebugTarget";

    private const string PairType = "QClr.Tests.NfDebug.DebugTarget/Pair";

    // where Roslyn puts DebugTarget's lambdas
    private const string LambdaType = "QClr.Tests.NfDebug.DebugTarget/<>c";

    private const string OpType = "QClr.Tests.NfDebug.DebugTarget/Op";

    private const string NamedType = "QClr.Tests.NfDebug.DebugTarget/INamed";

    // the document path the fixture PDB's sequence points carry (Fixtures/nanoclr/README.md)
    private const string Source = @"C:\Projects\qflat\tests\nfdebug\DebugTarget.cs";

    private static readonly string FixtureFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "nanoclr");

    private static readonly string[] SourceLines = File.ReadAllLines(Path.Combine(FixtureFolder, "DebugTarget.cs.txt"));

    private static readonly NanoSymbols Symbols = NanoSymbols.Load([FixtureFolder]);

    // The 1-based line ending with "// QCLR-DEBUG: name"
    private static int Marker(string name) =>
        Single(l => l.TrimEnd().EndsWith("// QCLR-DEBUG: " + name, StringComparison.Ordinal), name);

    // The 1-based line containing text
    private static int LineOf(string text) => Single(l => l.Contains(text, StringComparison.Ordinal), text);

    private static int Single(Func<string, bool> match, string what)
    {
        var lines = SourceLines.Select((l, i) => (Text: l, Line: i + 1)).Where(x => match(x.Text)).ToList();
        Assert.True(lines.Count == 1, $"DebugTarget.cs.txt has {lines.Count} lines for '{what}'");
        return lines[0].Line;
    }

    // A method's row by its name (and its type's), scanning the rows
    private static int Row(NanoSymbols symbols, string name, string type = TargetType) =>
        Enumerable.Range(0, 256).Single(r => symbols.Method(Assembly, r) is { } m && m.Name == name && m.TypeName == type);

    private static int Row(string name, string type = TargetType) => Row(Symbols, name, type);

    private static MethodSymbols MethodNamed(string name, string type = TargetType) => Symbols.Method(Assembly, Row(name, type))!;

    // The fixture's dll, pdb and pdbx in a temp folder
    private static TempFolder CopyFixture()
    {
        var folder = new TempFolder();
        foreach (var file in new[] { "nfdebug.pdbx", "nfdebug.pdb", "nfdebug.dll" })
            File.Copy(Path.Combine(FixtureFolder, file), Path.Combine(folder.Path, file));
        return folder;
    }

    private static BreakpointLocation At(int line) =>
        Symbols.Breakpoint(Source, line) ?? throw new InvalidOperationException($"no breakpoint for line {line}");

    // --- Load

    [Fact]
    public void Load_FixtureFolder_HasItsAssembly() => Assert.Equal([Assembly], Symbols.Assemblies);

    [Fact]
    public void Load_MissingFolder_IsSkipped()
    {
        var symbols = NanoSymbols.Load([Path.Combine(FixtureFolder, "no-such-folder"), FixtureFolder]);

        Assert.Equal([Assembly], symbols.Assemblies);
    }

    [Fact]
    public void Load_NoFolders_IsEmpty() => Assert.Empty(NanoSymbols.Load([]).Assemblies);

    [Fact]
    public void Load_Fixture_WarnsNothing()
    {
        // an interface's nil base type once threw here
        var warnings = new List<string>();

        NanoSymbols.Load([FixtureFolder], warnings.Add);

        Assert.Empty(warnings);
    }

    [Fact]
    public void Load_PdbOfAnotherBuild_IsReportedAndGivesNamesWithoutLines()
    {
        using var folder = CopyFixture();
        var pdbPath = Path.Combine(folder.Path, "nfdebug.pdb");
        var pdb = File.ReadAllBytes(pdbPath);
        byte[] id;
        using (var provider = MetadataReaderProvider.FromPortablePdbImage([.. pdb]))
            id = [.. provider.GetMetadataReader().DebugMetadataHeader!.Id];
        Assert.Equal(20, id.Length);
        var at = pdb.AsSpan().IndexOf(id);
        Assert.True(at >= 0 && pdb.AsSpan(at + 1).IndexOf(id) < 0, "the PDB holds its id once");
        pdb[at] ^= 0xFF; // another build's GUID
        File.WriteAllBytes(pdbPath, pdb);
        var warnings = new List<string>();

        var symbols = NanoSymbols.Load([folder.Path], warnings.Add);

        var warning = Assert.Single(warnings);
        Assert.Contains("isn't", warning, StringComparison.Ordinal);
        Assert.Contains("PDB", warning, StringComparison.Ordinal);
        var compute = symbols.Method(Assembly, Row(symbols, "Compute"))!;
        Assert.Equal(["total"], compute.Parameters);
        Assert.True(compute.IsStatic);
        Assert.Empty(compute.Points);
        Assert.Empty(compute.Locals);
        Assert.Null(symbols.Breakpoint(Source, Marker("break")));
        Assert.Equal("System.Object", symbols.FindType(PairType)!.BaseType);
    }

    [Fact]
    public void Load_PdbOfAnotherBuildsStamp_IsReported()
    {
        // the id's last four bytes are the stamp the dll's CodeView entry carries
        using var folder = CopyFixture();
        var pdbPath = Path.Combine(folder.Path, "nfdebug.pdb");
        var pdb = File.ReadAllBytes(pdbPath);
        byte[] id;
        using (var provider = MetadataReaderProvider.FromPortablePdbImage([.. pdb]))
            id = [.. provider.GetMetadataReader().DebugMetadataHeader!.Id];
        pdb[pdb.AsSpan().IndexOf(id) + 19] ^= 0xFF;
        File.WriteAllBytes(pdbPath, pdb);
        var warnings = new List<string>();

        var symbols = NanoSymbols.Load([folder.Path], warnings.Add);

        Assert.Contains("isn't", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Empty(symbols.Method(Assembly, Row(symbols, "Compute"))!.Points);
    }

    [Fact]
    public void Load_PdbxOnly_HasNamesButNoPoints()
    {
        using var folder = new TempFolder();
        File.Copy(Path.Combine(FixtureFolder, "nfdebug.pdbx"), Path.Combine(folder.Path, "nfdebug.pdbx"));

        var symbols = NanoSymbols.Load([folder.Path]);

        var compute = symbols.Method(Assembly, Row(symbols, "Compute"));
        Assert.NotNull(compute);
        Assert.Empty(compute.Points);
        Assert.Empty(compute.Locals);
        Assert.Null(symbols.Breakpoint(Source, Marker("break")));
        Assert.Null(symbols.LineRange(Assembly, compute.Row, 0));
        Assert.Equal(["A", "B"], symbols.FindType(PairType)!.Fields.Select(f => f.Name));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"NotAnAssembly":{}}""")]
    [InlineData("""{"Assembly":{"Classes":[]}}""")]
    public void Load_UnreadablePdbx_IsReportedAndSkipped(string content)
    {
        using var folder = new TempFolder();
        foreach (var file in new[] { "nfdebug.pdbx", "nfdebug.pdb", "nfdebug.dll" })
            File.Copy(Path.Combine(FixtureFolder, file), Path.Combine(folder.Path, file));
        File.WriteAllText(Path.Combine(folder.Path, "broken.pdbx"), content);
        var warnings = new List<string>();

        var symbols = NanoSymbols.Load([folder.Path], warnings.Add);

        Assert.Contains("broken.pdbx", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal([Assembly], symbols.Assemblies);
        Assert.NotNull(symbols.Breakpoint(Source, Marker("break")));
    }

    [Fact]
    public void Load_SameAssemblyInTwoFolders_TheFirstFolderWins()
    {
        using var other = new TempFolder();
        foreach (var file in new[] { "nfdebug.pdb", "nfdebug.dll" })
            File.Copy(Path.Combine(FixtureFolder, file), Path.Combine(other.Path, file));
        File.WriteAllText(Path.Combine(other.Path, "nfdebug.pdbx"),
                          File.ReadAllText(Path.Combine(FixtureFolder, "nfdebug.pdbx")).Replace(PairType + "\"", PairType + "Other\""));

        var otherFirst = NanoSymbols.Load([other.Path, FixtureFolder]);
        var fixtureFirst = NanoSymbols.Load([FixtureFolder, other.Path]);

        Assert.NotNull(otherFirst.FindType(PairType + "Other"));
        Assert.Null(otherFirst.FindType(PairType));
        Assert.NotNull(fixtureFirst.FindType(PairType));
        Assert.Null(fixtureFirst.FindType(PairType + "Other"));
    }

    // --- EntryAssembly, HasLines and the image's name

    [Fact]
    public void EntryAssembly_Fixture_IsItsAssembly() => Assert.Equal(Assembly, Symbols.EntryAssembly);

    [Fact]
    public void EntryAssembly_NoAssemblies_IsNull() => Assert.Null(NanoSymbols.Load([]).EntryAssembly);

    [Fact]
    public void EntryAssembly_TwoWithEntryPoints_IsNull()
    {
        using var other = new TempFolder();
        File.Copy(Path.Combine(FixtureFolder, "nfdebug.dll"), Path.Combine(other.Path, "nfdebug2.dll"));
        File.WriteAllText(Path.Combine(other.Path, "nfdebug2.pdbx"),
                          File.ReadAllText(Path.Combine(FixtureFolder, "nfdebug.pdbx")).Replace("\"nfdebug.dll\"", "\"nfdebug2.dll\""));

        var symbols = NanoSymbols.Load([FixtureFolder, other.Path]);

        Assert.Equal(2, symbols.Assemblies.Count());
        Assert.Null(symbols.EntryAssembly);
    }

    [Fact]
    public void EntryAssembly_OtherAssemblyWithoutItsImage_IsTheOneWithAnEntryPoint()
    {
        // a library (or mscorlib) known only from its pdbx has no entry point
        using var other = new TempFolder();
        File.WriteAllText(Path.Combine(other.Path, "lib.pdbx"),
                          File.ReadAllText(Path.Combine(FixtureFolder, "nfdebug.pdbx")).Replace("\"nfdebug.dll\"", "\"lib.dll\""));

        Assert.Equal(Assembly, NanoSymbols.Load([FixtureFolder, other.Path]).EntryAssembly);
    }

    [Fact]
    public void EntryAssembly_PdbxOnly_IsNull()
    {
        using var folder = new TempFolder();
        File.Copy(Path.Combine(FixtureFolder, "nfdebug.pdbx"), Path.Combine(folder.Path, "nfdebug.pdbx"));

        Assert.Null(NanoSymbols.Load([folder.Path]).EntryAssembly);
    }

    [Fact]
    public void HasLines_AssemblyWithItsPdb_IsTrue() => Assert.True(Symbols.HasLines(Assembly));

    [Theory]
    [InlineData("nope")]
    [InlineData("")]
    public void HasLines_UnknownAssembly_IsFalse(string assembly) => Assert.False(Symbols.HasLines(assembly));

    [Fact]
    public void HasLines_PdbxOnlyOrPdbOfAnotherBuild_IsFalse()
    {
        using var pdbxOnly = new TempFolder();
        File.Copy(Path.Combine(FixtureFolder, "nfdebug.pdbx"), Path.Combine(pdbxOnly.Path, "nfdebug.pdbx"));
        using var otherBuild = CopyFixture();
        var pdbPath = Path.Combine(otherBuild.Path, "nfdebug.pdb");
        var pdb = File.ReadAllBytes(pdbPath);
        byte[] id;
        using (var provider = MetadataReaderProvider.FromPortablePdbImage([.. pdb]))
            id = [.. provider.GetMetadataReader().DebugMetadataHeader!.Id];
        pdb[pdb.AsSpan().IndexOf(id)] ^= 0xFF;
        File.WriteAllBytes(pdbPath, pdb);

        Assert.False(NanoSymbols.Load([pdbxOnly.Path]).HasLines(Assembly));
        Assert.False(NanoSymbols.Load([otherBuild.Path]).HasLines(Assembly));
    }

    [Fact]
    public void HasLines_AssemblyNameIsCaseInsensitive() => Assert.True(Symbols.HasLines("NFDEBUG"));

    [Fact]
    public void Load_ImageNamedExe_IsReadAsTheDll()
    {
        // the SDK names a netnano1.0 app's assembly .exe
        using var folder = new TempFolder();
        File.Copy(Path.Combine(FixtureFolder, "nfdebug.pdbx"), Path.Combine(folder.Path, "nfdebug.pdbx"));
        File.Copy(Path.Combine(FixtureFolder, "nfdebug.pdb"), Path.Combine(folder.Path, "nfdebug.pdb"));
        File.Copy(Path.Combine(FixtureFolder, "nfdebug.dll"), Path.Combine(folder.Path, "nfdebug.exe"));
        var warnings = new List<string>();

        var symbols = NanoSymbols.Load([folder.Path], warnings.Add);

        Assert.Empty(warnings);
        Assert.Equal(Assembly, symbols.EntryAssembly);
        Assert.True(symbols.HasLines(Assembly));
        Assert.Equal(At(Marker("break")), symbols.Breakpoint(Source, Marker("break")));
        Assert.Equal(["total"], symbols.Method(Assembly, Row(symbols, "Compute"))!.Parameters);
    }

    [Fact]
    public void Load_DllAndExe_TheDllIsRead()
    {
        using var folder = CopyFixture();
        File.WriteAllText(Path.Combine(folder.Path, "nfdebug.exe"), "not an image");
        var warnings = new List<string>();

        var symbols = NanoSymbols.Load([folder.Path], warnings.Add);

        Assert.Empty(warnings);
        Assert.True(symbols.HasLines(Assembly));
    }

    // --- Breakpoint

    [Theory]
    [InlineData("break", "Compute")]
    [InlineData("next", "Compute")]
    [InlineData("thread", "Work")]
    [InlineData("inline", "SumOf")]
    [InlineData("jmc", "Steps")]
    [InlineData("after-jmc", "Steps")]
    public void Breakpoint_MarkerLine_IsThatLinesFirstPointInItsMethod(string marker, string method)
    {
        var line = Marker(marker);

        var b = At(line);

        Assert.Equal((Assembly, Row(method), line), (b.Assembly, b.MethodRow, b.Line));
        Assert.Equal(MethodNamed(method).Points.Where(p => p.Line == line).Min(p => p.NanoIL), b.NanoIL);
    }

    [Theory]
    [InlineData("// QCLR-DEBUG markers go on", "Debug.WriteLine(\"[DBGT] answer \"")]
    [InlineData("// 161 UTF-8 bytes", "string accents =")]
    [InlineData("// the preview's limits", "string fits =")]
    public void Breakpoint_CommentLineBetweenStatements_MovesToTheNextStatementInTheMethod(string comment, string next)
    {
        var expected = LineOf(next);

        var b = At(LineOf(comment));

        Assert.Equal((Row("Compute"), expected), (b.MethodRow, b.Line));
        Assert.Equal(At(expected), b);
    }

    [Theory]
    [InlineData("\" accents \" + accents.Length")]
    [InlineData("\" pair \" + pair.A);")]
    public void Breakpoint_LaterLineOfAMultiLineStatement_BindsToThatStatement(string continuation)
    {
        // Visual Studio binds a line inside a statement to the statement, not to the next one
        var b = At(LineOf(continuation));

        Assert.Equal(At(Marker("next")), b);
        Assert.Equal(Marker("next"), b.Line);
    }

    [Fact]
    public void Breakpoint_BlankLineBetweenStatements_MovesToTheNextStatement()
    {
        var pair = LineOf("var pair = new Pair(3, 4);");
        Assert.Equal("", SourceLines[pair - 2].Trim()); // the line before it is blank

        Assert.Equal(At(pair), At(pair - 1));
    }

    [Theory]
    [InlineData("// Target program for tools/nf_debug_test.py")]
    [InlineData("const int Ticks = 24;")]
    [InlineData("// two instance fields")]
    [InlineData("// small, instance, no handlers")]
    [InlineData("// The stepping scenario")]
    [InlineData("// A one-line lambda and a lambda with a block")]
    [InlineData("delegate int Op(int x);")]
    [InlineData("string Name();")]
    public void Breakpoint_LineOutsideAnyMethod_IsNull(string text) => Assert.Null(Symbols.Breakpoint(Source, LineOf(text)));

    [Fact]
    public void Breakpoint_PastTheEndOfTheFile_IsNull() => Assert.Null(Symbols.Breakpoint(Source, SourceLines.Length + 10));

    [Theory]
    [InlineData(@"c:\projects\QFLAT\tests\nfdebug\debugtarget.CS")]
    [InlineData("C:/Projects/qflat/tests/nfdebug/DebugTarget.cs")]
    [InlineData(@"C:\Projects/qflat\tests/nfdebug\DebugTarget.cs")]
    public void Breakpoint_PathInOtherCaseOrSeparators_Matches(string path) =>
        Assert.Equal(At(Marker("break")), Symbols.Breakpoint(path, Marker("break")));

    [Theory]
    [InlineData("/home/someone/src/nfdebug/DebugTarget.cs")]
    [InlineData(@"D:\elsewhere\debugtarget.cs")]
    [InlineData("DebugTarget.cs")]
    public void Breakpoint_OtherFolderWithAUniqueFileName_Matches(string path) =>
        Assert.Equal(At(Marker("thread")), Symbols.Breakpoint(path, Marker("thread")));

    [Fact]
    public void Breakpoint_OtherFileName_IsNull() => Assert.Null(Symbols.Breakpoint(@"C:\Projects\qflat\tests\nfdebug\Other.cs", Marker("break")));

    [Fact]
    public void Breakpoint_FileNameOfTwoDocuments_MatchesOnlyWholePaths()
    {
        // a second assembly whose PDB names C:\Projects\qflaX\tests\nfdebug\DebugTarget.cs
        using var other = new TempFolder();
        File.Copy(Path.Combine(FixtureFolder, "nfdebug.dll"), Path.Combine(other.Path, "nfdebug2.dll"));
        var pdb = File.ReadAllBytes(Path.Combine(FixtureFolder, "nfdebug.pdb"));
        var at = pdb.AsSpan().IndexOf("qflat"u8);
        Assert.True(at >= 0 && pdb.AsSpan(at + 1).IndexOf("qflat"u8) < 0, "the fixture PDB names 'qflat' once");
        pdb[at + 4] = (byte)'X';
        File.WriteAllBytes(Path.Combine(other.Path, "nfdebug2.pdb"), pdb);
        File.WriteAllText(Path.Combine(other.Path, "nfdebug2.pdbx"),
                          File.ReadAllText(Path.Combine(FixtureFolder, "nfdebug.pdbx")).Replace("\"nfdebug.dll\"", "\"nfdebug2.dll\""));
        var symbols = NanoSymbols.Load([FixtureFolder, other.Path]);
        var line = Marker("break");
        Assert.Equal(["nfdebug", "nfdebug2"], symbols.Assemblies.Order());

        Assert.Null(symbols.Breakpoint("/home/someone/src/DebugTarget.cs", line));
        Assert.Equal("nfdebug", symbols.Breakpoint(Source, line)?.Assembly);
        Assert.Equal("nfdebug2", symbols.Breakpoint(@"c:/projects/qflaX/tests/nfdebug/DebugTarget.cs", line)?.Assembly);
    }

    [Fact]
    public void Breakpoint_LineInANestedTypesMethod_IsInThatMethod()
    {
        var line = LineOf("return A + B;");

        var b = At(line);

        Assert.Equal((Row("Sum", PairType), line), (b.MethodRow, b.Line));
        Assert.Equal(PairType, Symbols.Method(Assembly, b.MethodRow)!.TypeName);
    }

    [Fact]
    public void Breakpoint_LineInANestedTypesConstructor_IsInTheConstructor()
    {
        var line = LineOf("B = b;");

        Assert.Equal((Row(".ctor", PairType), line), (At(line).MethodRow, At(line).Line));
    }

    [Theory]
    [InlineData("\" accents \" + accents.Length")]
    [InlineData("\" pair \" + pair.A);")]
    public void Breakpoint_LaterLineOfAMultiLineStatement_IsThatStatement(string text)
    {
        // the "next" statement runs from its marker line over the two lines after it
        var b = At(LineOf(text));

        Assert.Equal(At(Marker("next")), b);
        Assert.Equal(Marker("next"), b.Line);
    }

    [Fact]
    public void Breakpoint_OneLineLambdaLine_IsTheOuterStatement()
    {
        var line = LineOf("Op twice = x => x * 2;");

        var b = At(line);

        Assert.Equal((Row("Lambdas"), line), (b.MethodRow, b.Line));
        Assert.Equal(TargetType, Symbols.Method(Assembly, b.MethodRow)!.TypeName);
        Assert.Equal(MethodNamed("Lambdas").Points.Where(p => p.Line == line).Min(p => p.NanoIL), b.NanoIL);
    }

    [Fact]
    public void Breakpoint_LineInsideABlockLambda_IsTheLambdasStatement()
    {
        var line = LineOf("return x * 3;");

        var b = At(line);

        var lambda = Symbols.Method(Assembly, b.MethodRow)!;
        Assert.Equal((LambdaType, line), (lambda.TypeName, b.Line));
        Assert.StartsWith("<Lambdas>", lambda.Name, StringComparison.Ordinal);
    }

    [Fact]
    public void Breakpoint_CommentInsideABlockLambda_IsTheLambdasNextStatement()
    {
        // the outer declaration's statement covers the comment's line, but the lambda is the innermost method there
        var comment = LineOf("// a comment inside a block lambda");

        Assert.Equal(At(LineOf("return x * 3;")), At(comment));
    }

    [Fact]
    public void Breakpoint_LineStartingABlockLambda_IsTheOuterStatement()
    {
        var line = LineOf("Op thrice = x =>");

        Assert.Equal((Row("Lambdas"), line), (At(line).MethodRow, At(line).Line));
    }

    [Fact]
    public void Breakpoint_LineAfterTheLambdas_IsInTheirMethod()
    {
        var line = LineOf("return twice(1) + thrice(1);");

        Assert.Equal((Row("Lambdas"), line), (At(line).MethodRow, At(line).Line));
    }

    [Fact]
    public void Breakpoint_TheTwoLambdas_AreDifferentMethods()
    {
        var twice = Row(Symbols, "<Lambdas>b__10_0", LambdaType);
        var thrice = At(LineOf("return x * 3;")).MethodRow;

        Assert.NotEqual(twice, thrice);
        Assert.Contains(Symbols.Method(Assembly, twice)!.Points, p => p.Line == LineOf("Op twice = x => x * 2;"));
    }

    // --- Location and LineRange

    [Theory]
    [InlineData("break")]
    [InlineData("next")]
    [InlineData("thread")]
    public void Location_BreakpointsOwnOffset_IsItsLine(string marker)
    {
        var b = At(Marker(marker));

        var p = Symbols.Location(Assembly, b.MethodRow, b.NanoIL);

        Assert.NotNull(p);
        Assert.Equal((Marker(marker), false), (p.Line, p.IsHidden));
        Assert.True(NanoSymbols.SamePath(Source, p.Path!));
    }

    [Fact]
    public void Location_OffsetInsideALine_IsThatLine()
    {
        var b = At(Marker("break"));
        var (start, end) = Symbols.LineRange(Assembly, b.MethodRow, b.NanoIL)!.Value;
        Assert.True(end - start > 1, "the break line spans several IL bytes");

        Assert.Equal(Marker("break"), Symbols.Location(Assembly, b.MethodRow, start + 1)!.Line);
        Assert.Equal(Marker("break"), Symbols.Location(Assembly, b.MethodRow, end - 1)!.Line);
        Assert.NotEqual(Marker("break"), Symbols.Location(Assembly, b.MethodRow, end)!.Line);
    }

    [Fact]
    public void Location_UnknownMethod_IsNull()
    {
        Assert.Null(Symbols.Location(Assembly, 999, 0));
        Assert.Null(Symbols.Location("nope", Row("Compute"), 0));
    }

    [Fact]
    public void LineRange_AtABreakpoint_RunsToTheNextPoint()
    {
        var b = At(Marker("break"));
        var next = MethodNamed("Compute").Points.First(p => p.NanoIL > b.NanoIL).NanoIL;

        Assert.Equal((b.NanoIL, next), Symbols.LineRange(Assembly, b.MethodRow, b.NanoIL));
    }

    [Fact]
    public void LineRange_InsideALine_IsTheSameRange()
    {
        var b = At(Marker("break"));
        var range = Symbols.LineRange(Assembly, b.MethodRow, b.NanoIL)!.Value;

        Assert.Equal(range, Symbols.LineRange(Assembly, b.MethodRow, range.Start + 1));
        Assert.Equal(range, Symbols.LineRange(Assembly, b.MethodRow, range.End - 1));
    }

    [Theory]
    [InlineData("Compute")]
    [InlineData("Work")]
    [InlineData("SumOf")]
    public void LineRange_LastPoint_RunsToTheMethodsEnd(string method)
    {
        var m = MethodNamed(method);
        var last = m.Points[^1].NanoIL;

        Assert.Equal((last, uint.MaxValue), Symbols.LineRange(Assembly, m.Row, last));
        Assert.Equal((last, uint.MaxValue), Symbols.LineRange(Assembly, m.Row, last + 1000));
    }

    [Fact]
    public void LineRange_UnknownMethod_IsNull() => Assert.Null(Symbols.LineRange(Assembly, 999, 0));

    [Fact]
    public void Points_AreInNanoIlOrder() =>
        Assert.All(new[] { "Main", "Compute", "Steps", "SumOf", "Work" }.Select(n => MethodNamed(n).Points),
                   points => Assert.Equal(points.Select(p => p.NanoIL).Order(), points.Select(p => p.NanoIL)));

    // --- Method

    [Fact]
    public void Method_Compute_IsStaticWithItsParameterAndLocals()
    {
        var m = MethodNamed("Compute");

        Assert.Equal((Assembly, "Compute", TargetType, true), (m.Assembly, m.Name, m.TypeName, m.IsStatic));
        Assert.Equal(["total"], m.Parameters);
        Assert.All(new[] { "squares", "i", "pair", "banner", "accents", "fits", "over", "answer" }, n => Assert.Contains(n, m.Locals.Values));
    }

    [Fact]
    public void Method_Locals_AreKeyedBySlot()
    {
        var m = MethodNamed("Compute");

        // Roslyn numbers a Debug build's locals in declaration order: squares first
        Assert.Equal("squares", m.Locals[m.Locals.Keys.Min()]);
        Assert.True(m.Locals.Single(l => l.Value == "pair").Key < m.Locals.Single(l => l.Value == "answer").Key);
    }

    [Fact]
    public void Method_Main_HasItsLocals()
    {
        var m = MethodNamed("Main");

        Assert.True(m.IsStatic);
        Assert.Empty(m.Parameters);
        Assert.All(new[] { "total", "worker" }, n => Assert.Contains(n, m.Locals.Values));
    }

    [Fact]
    public void Method_InstanceMethods_ExcludeThis()
    {
        var sum = MethodNamed("Sum", PairType);
        var ctor = MethodNamed(".ctor", PairType);
        var equals = MethodNamed("Equals", PairType);

        Assert.False(sum.IsStatic);
        Assert.Empty(sum.Parameters);
        Assert.False(ctor.IsStatic);
        Assert.Equal(["a", "b"], ctor.Parameters);
        Assert.False(equals.IsStatic);
        Assert.Equal(["other"], equals.Parameters);
    }

    [Fact]
    public void Method_SumOf_IsStaticWithItsParameter()
    {
        var m = MethodNamed("SumOf");

        Assert.True(m.IsStatic);
        Assert.Equal(["p"], m.Parameters);
        Assert.Contains("s", m.Locals.Values);
    }

    [Fact]
    public void Method_DelegateMethods_HaveTheirParametersByPosition()
    {
        Assert.Equal(["x"], MethodNamed("Invoke", OpType).Parameters);
        Assert.Equal(3, MethodNamed("BeginInvoke", OpType).Parameters.Count); // x, then the callback and the state
        Assert.Equal("x", MethodNamed("BeginInvoke", OpType).Parameters[0]);
        Assert.Empty(MethodNamed("Invoke", OpType).Points);
    }

    [Fact]
    public void Method_Lambda_IsAnInstanceMethodOfTheClosureClass()
    {
        var lambda = MethodNamed("<Lambdas>b__10_1", LambdaType);

        Assert.False(lambda.IsStatic);
        Assert.Equal(["x"], lambda.Parameters);
    }

    [Fact]
    public void Method_ParameterWithoutAName_IsArgAtItsPosition()
    {
        // Pair's .ctor(a, b) with a's Param row moved to sequence 0 (the return value's): a keeps its place as arg0
        using var folder = CopyFixture();
        var dll = Path.Combine(folder.Path, "nfdebug.dll");
        var image = File.ReadAllBytes(dll);
        using (var pe = new PEReader(new MemoryStream(image)))
        {
            var md = pe.GetMetadataReader();
            var ctor = md.TypeDefinitions.Select(md.GetTypeDefinition).Single(t => md.GetString(t.Name) == "Pair")
                         .GetMethods().Single(m => md.GetString(md.GetMethodDefinition(m).Name) == ".ctor");
            var a = md.GetMethodDefinition(ctor).GetParameters().Single(p => md.GetString(md.GetParameter(p).Name) == "a");
            var at = pe.PEHeaders.MetadataStartOffset + md.GetTableMetadataOffset(TableIndex.Param) +
                     (MetadataTokens.GetRowNumber(a) - 1) * md.GetTableRowSize(TableIndex.Param) + 2; // Flags, then Sequence
            Assert.Equal(1, BitConverter.ToUInt16(image, at));
            image[at] = 0;
        }
        File.WriteAllBytes(dll, image);
        var warnings = new List<string>();

        var symbols = NanoSymbols.Load([folder.Path], warnings.Add);

        Assert.Empty(warnings);
        Assert.Equal(["arg0", "b"], symbols.Method(Assembly, Row(symbols, ".ctor", PairType))!.Parameters);
        Assert.Equal(["p"], symbols.Method(Assembly, Row(symbols, "SumOf"))!.Parameters);
    }

    [Fact]
    public void Method_UnknownRowOrAssembly_IsNull()
    {
        Assert.Null(Symbols.Method(Assembly, 999));
        Assert.Null(Symbols.Method("nope", Row("Compute")));
    }

    [Fact]
    public void Method_AssemblyName_IsCaseInsensitive() => Assert.NotNull(Symbols.Method("NFDEBUG", Row("Compute")));

    // --- Type and FindType

    [Fact]
    public void Type_Pair_HasInstanceFieldsAAndBAndObjectAsBase()
    {
        var t = Symbols.FindType(PairType)!;

        var pair = Symbols.Type(Assembly, t.Row);

        Assert.NotNull(pair);
        Assert.Equal((Assembly, PairType, false, "System.Object"), (pair.Assembly, pair.FullName, pair.IsEnum, pair.BaseType));
        Assert.Equal([new FieldSymbols("A", 0, false), new FieldSymbols("B", 1, false)], pair.Fields);
    }

    [Fact]
    public void Type_DebugTarget_HasStaticFields()
    {
        var t = Symbols.FindType(TargetType)!;

        Assert.Equal("System.Object", t.BaseType);
        Assert.Equal(["s_ticks", "s_result"], t.Fields.Select(f => f.Name));
        Assert.All(t.Fields, f => Assert.True(f.IsStatic));
    }

    [Fact]
    public void Type_Interface_HasNoBaseType()
    {
        var named = Symbols.FindType(NamedType);

        Assert.NotNull(named);
        Assert.Null(named.BaseType);
        Assert.Empty(named.Fields);
    }

    [Fact]
    public void Type_Delegate_HasMulticastDelegateAsBase() =>
        Assert.Equal("System.MulticastDelegate", Symbols.FindType(OpType)!.BaseType);

    [Fact]
    public void Type_LambdaClosureClass_HasItsStaticCacheFields()
    {
        var closures = Symbols.FindType(LambdaType)!;

        Assert.Equal("System.Object", closures.BaseType);
        Assert.Contains(closures.Fields, f => f.Name == "<>9" && f.IsStatic);
    }

    [Fact]
    public void Type_UnknownRowOrAssembly_IsNull()
    {
        Assert.Null(Symbols.Type(Assembly, 999));
        Assert.Null(Symbols.Type("nope", 0));
    }

    [Fact]
    public void FindType_NestedType_IsFoundByItsSlashName()
    {
        var t = Symbols.FindType(PairType);

        Assert.NotNull(t);
        Assert.Equal(PairType, t.FullName);
        Assert.Equal(t, Symbols.Type(Assembly, t.Row));
    }

    [Theory]
    [InlineData("QClr.Tests.NfDebug.DebugTarget+Pair")]
    [InlineData("Pair")]
    [InlineData("qclr.tests.nfdebug.debugtarget/pair")]
    [InlineData("")]
    public void FindType_OtherName_IsNull(string name) => Assert.Null(Symbols.FindType(name));

    // --- NanoOffset and SamePath

    private static readonly (uint Clr, uint Nano)[] IlMap = [(6, 4), (15, 11), (22, 16)];

    [Theory]
    [InlineData(0u, 0u)] // before the first entry: unchanged
    [InlineData(5u, 5u)]
    [InlineData(6u, 4u)] // an entry
    [InlineData(10u, 8u)] // between entries: the last at or below, plus the difference
    [InlineData(15u, 11u)]
    [InlineData(21u, 17u)]
    [InlineData(22u, 16u)] // the last entry
    [InlineData(30u, 24u)] // past it
    public void NanoOffset_MapsThroughTheLastEntryAtOrBelow(uint clr, uint nano) => Assert.Equal(nano, NanoSymbols.NanoOffset(IlMap, clr));

    [Fact]
    public void NanoOffset_EmptyMap_IsUnchanged() => Assert.Equal(42u, NanoSymbols.NanoOffset([], 42));

    [Theory]
    [InlineData(@"C:\a\B.cs", "c:/a/b.cs", true)]
    [InlineData(@"C:\a\b.cs", @"C:\a\b.cs", true)]
    [InlineData("/src/App.cs", @"\src\app.CS", true)]
    [InlineData(@"C:\a\b.cs", @"C:\a\c.cs", false)]
    [InlineData(@"C:\a\b.cs", @"D:\a\b.cs", false)]
    [InlineData("a/b.cs", "b.cs", false)]
    public void SamePath_IgnoresCaseAndSeparatorsOnly(string a, string b, bool same)
    {
        Assert.Equal(same, NanoSymbols.SamePath(a, b));
        Assert.Equal(same, NanoSymbols.SamePath(b, a));
    }

    private sealed class TempFolder : IDisposable
    {
        public TempFolder() => Directory.CreateDirectory(Path);

        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "qclr-nanosymbols-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
