namespace QClr.Run.Tests;

using System;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// The native contracts of a posix nanoCLR build (task 0014, "The interpreter must be a debugger build of the same
/// runtime"). The JSON follows the shape the fork's CMake build writes (build/posix-qnx-*/native_assemblies.json).
/// </summary>
public sealed class NativeContractsTests : IDisposable
{
    private readonly TempFolder temp = new();

    public void Dispose() => temp.Dispose();

    private static string Entry(string name, string hash, string? variant = null) =>
        $"{{ \"contractHash\" : \"{hash}\", \"name\" : \"{name}\"{(variant is null ? "" : $", \"variant\" : \"{variant}\"")} }}";

    private static string Json(params string[] entries) =>
        $"{{ \"nanoCLRVersion\" : \"2.0.1.0\", \"nativeAssemblies\" : [ {string.Join(", ", entries)} ], \"schemaVersion\" : 1 }}";

    private static readonly string[] runEntries =
    [
        Entry("mscorlib", "0x272B0DC7", "reflection"),
        Entry("System.Math", "0x8E82D5C4"),
        Entry("QClr.Qnx", "0x155FDD52"),
        Entry("nanoFramework.Runtime.Events", "0x774AB407"),
    ];

    private string Build(string name, string? json)
    {
        Directory.CreateDirectory(temp.Combine(name));
        if (json is not null) temp.File(Path.Combine(name, NativeContracts.FileName), json);
        return temp.Combine(name);
    }

    [Fact]
    public void FileName_IsTheCMakeBuildsFile() => Assert.Equal("native_assemblies.json", NativeContracts.FileName);

    [Fact]
    public void Parse_SortsByNameOrdinally_WithTheHashLowercasedAndTheVariant()
    {
        var contracts = NativeContracts.Parse(Json(runEntries));

        Assert.Equal(["QClr.Qnx 0x155fdd52 ", "System.Math 0x8e82d5c4 ", "mscorlib 0x272b0dc7 reflection", "nanoFramework.Runtime.Events 0x774ab407 "], contracts);
    }

    [Fact]
    public void Parse_HashCase_DoesNotMatter() =>
        Assert.Equal(NativeContracts.Parse(Json(Entry("A", "0xABCDEF01"))), NativeContracts.Parse(Json(Entry("A", "0xabcdef01"))));

    [Fact]
    public void Parse_VariantCase_IsKept() =>
        Assert.Equal(["A 0x1 Reflection"], NativeContracts.Parse(Json(Entry("A", "0x1", "Reflection"))));

    [Fact]
    public void Parse_MissingOrNonStringFields_AreEmpty() =>
        Assert.Equal([" 0x1 ", "A  ", "B 0x2 "], NativeContracts.Parse(Json("{ \"contractHash\": \"0x1\" }", "{ \"name\": \"A\" }",
                                                                                  "{ \"name\": \"B\", \"contractHash\": \"0x2\", \"variant\": 3 }")));

    [Fact]
    public void Parse_EmptyList_IsEmpty() => Assert.Empty(NativeContracts.Parse(Json()));

    [Fact]
    public void Parse_EntryOrderInTheFile_DoesNotMatter() =>
        Assert.Equal(NativeContracts.Parse(Json(runEntries)), NativeContracts.Parse(Json([.. Enumerable.Reverse(runEntries)])));

    [Fact]
    public void CheckSame_SameContractsInAnotherOrderAndHashCase_Passes()
    {
        var run = Build("run", Json(runEntries));
        var debug = Build("debug", Json([.. Enumerable.Reverse(runEntries).Select(e => e.Replace("0x8E82D5C4", "0x8e82d5c4"))]));

        NativeContracts.CheckSame(run, debug);
    }

    [Fact]
    public void CheckSame_IdenticalFiles_Passes()
    {
        NativeContracts.CheckSame(Build("run", Json(runEntries)), Build("debug", Json(runEntries)));
    }

    [Fact]
    public void CheckSame_DifferentHash_IsQclr1053NamingTheAssemblyAndBothBuilds()
    {
        var run = Build("run", Json(runEntries));
        var debug = Build("debug", Json([.. runEntries.Select(e => e.Replace("0x155FDD52", "0x155FDD53"))]));

        var e = Assert.Throws<ToolException>(() => NativeContracts.CheckSame(run, debug));

        Assert.Equal("QCLR1053", e.Code);
        Assert.Equal($"the debugger build {debug} implements other native contracts than {run} (QClr.Qnx), the build the app runs on without the " +
                     "debugger: build both from the same nf-interpreter revision (QClrDebugInterpreterBuild)", e.Message);
    }

    [Fact]
    public void CheckSame_DifferentVariant_IsQclr1053()
    {
        var run = Build("run", Json(runEntries));
        var debug = Build("debug", Json([.. runEntries.Select(e => e.Replace("reflection", "noreflection"))]));

        Assert.Contains("(mscorlib)", Assert.Throws<ToolException>(() => NativeContracts.CheckSame(run, debug)).Message);
    }

    [Fact]
    public void CheckSame_AssemblyOnlyInTheDebugBuild_IsQclr1053NamingIt()
    {
        var run = Build("run", Json(runEntries));
        var debug = Build("debug", Json([.. runEntries, Entry("System.Device.Gpio", "0x23330048")]));

        var e = Assert.Throws<ToolException>(() => NativeContracts.CheckSame(run, debug));

        Assert.Equal("QCLR1053", e.Code);
        Assert.Contains("(System.Device.Gpio)", e.Message);
    }

    [Fact]
    public void CheckSame_AssemblyOnlyInTheRunBuild_IsQclr1053NamingIt()
    {
        var run = Build("run", Json(runEntries));
        var debug = Build("debug", Json(runEntries[..^1]));

        Assert.Contains("(nanoFramework.Runtime.Events)", Assert.Throws<ToolException>(() => NativeContracts.CheckSame(run, debug)).Message);
    }

    [Fact]
    public void CheckSame_SeveralDifferences_NamesEachAssemblyOnce()
    {
        var run = Build("run", Json(runEntries));
        var debug = Build("debug", Json(Entry("mscorlib", "0x1", "reflection"), Entry("System.Math", "0x8E82D5C4"), Entry("QClr.Qnx", "0x2"),
                                        Entry("nanoFramework.Runtime.Events", "0x774AB407")));

        var e = Assert.Throws<ToolException>(() => NativeContracts.CheckSame(run, debug));

        var named = e.Message[(e.Message.IndexOf('(') + 1)..e.Message.IndexOf(')')].Split(", ");
        Assert.Equal(["QClr.Qnx", "mscorlib"], named.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CheckSame_MissingFile_IsQclr1053NamingIt(bool debugMissing)
    {
        var run = Build("run", debugMissing ? Json(runEntries) : null);
        var debug = Build("debug", debugMissing ? null : Json(runEntries));
        var missing = Path.Combine(debugMissing ? debug : run, NativeContracts.FileName);

        var e = Assert.Throws<ToolException>(() => NativeContracts.CheckSame(run, debug));

        Assert.Equal("QCLR1053", e.Code);
        Assert.StartsWith($"can't check the debugger build's native contracts: {missing}: ", e.Message);
    }

    [Fact]
    public void CheckSame_BothFilesMissing_IsQclr1053() =>
        Assert.Equal("QCLR1053", Assert.Throws<ToolException>(() => NativeContracts.CheckSame(Build("run", null), Build("debug", null))).Code);

    [Fact]
    public void CheckSame_MissingFolder_IsQclr1053() =>
        Assert.Equal("QCLR1053", Assert.Throws<ToolException>(() => NativeContracts.CheckSame(Build("run", Json(runEntries)), temp.Combine("gone"))).Code);

    [Theory]
    [InlineData("")]
    [InlineData("{ \"nativeAssemblies\": [")]
    [InlineData("not json")]
    [InlineData("{ \"schemaVersion\": 1 }")]
    [InlineData("[ ]")]
    [InlineData("{ \"nativeAssemblies\": { } }")]
    [InlineData("{ \"nativeAssemblies\": [ \"mscorlib\" ] }")]
    [InlineData("{ \"nativeAssemblies\": null }")]
    public void CheckSame_MalformedFile_IsQclr1053NamingIt(string json)
    {
        var run = Build("run", Json(runEntries));
        var debug = Build("debug", json);

        var e = Assert.Throws<ToolException>(() => NativeContracts.CheckSame(run, debug));

        Assert.Equal("QCLR1053", e.Code);
        Assert.StartsWith($"can't check the debugger build's native contracts: {Path.Combine(debug, NativeContracts.FileName)}: ", e.Message);
    }

    [Fact]
    public void CheckSame_MalformedRunBuildFile_IsQclr1053Too() =>
        Assert.Equal("QCLR1053", Assert.Throws<ToolException>(() => NativeContracts.CheckSame(Build("run", "{"), Build("debug", Json(runEntries)))).Code);

    [Fact]
    public void CheckSame_BothEmptyLists_Passes() => NativeContracts.CheckSame(Build("run", Json()), Build("debug", Json()));
}
