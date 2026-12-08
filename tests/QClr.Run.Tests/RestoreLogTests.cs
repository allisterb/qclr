namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// <see cref="RestoreLog"/>: NuGet's restore errors and warnings from <c>project.assets.json</c> as MSBuild lines, which
/// QClr.Sdk's <c>_QClrReportRestoreLog</c> logs for a Tier 0 build (task 0017).
/// </summary>
public sealed class RestoreLogTests
{
    private const string Project = @"C:\src\App\App.csproj";

    // NuGet's real NU1202 text for an ordinary package in a netrt10 project (tests/tier0/Sample/App/obj/project.assets.json,
    // restored 2026-12-08), CRLF and all
    public const string Nu1202Message =
        "Package Microsoft.Extensions.Logging.Abstractions 8.0.3 is not compatible with netrt10 (netrt10,Version=v0.0). " +
        "Package Microsoft.Extensions.Logging.Abstractions 8.0.3 supports:\r\n" +
        "  - net462 (.NETFramework,Version=v4.6.2)\r\n" +
        "  - net6.0 (.NETCoreApp,Version=v6.0)\r\n" +
        "  - net7.0 (.NETCoreApp,Version=v7.0)\r\n" +
        "  - net8.0 (.NETCoreApp,Version=v8.0)\r\n" +
        "  - netstandard2.0 (.NETStandard,Version=v2.0)";

    public const string Nu1202OneLine =
        "Package Microsoft.Extensions.Logging.Abstractions 8.0.3 is not compatible with netrt10 (netrt10,Version=v0.0). " +
        "Package Microsoft.Extensions.Logging.Abstractions 8.0.3 supports: net462 (.NETFramework,Version=v4.6.2), " +
        "net6.0 (.NETCoreApp,Version=v6.0), net7.0 (.NETCoreApp,Version=v7.0), net8.0 (.NETCoreApp,Version=v8.0), " +
        "netstandard2.0 (.NETStandard,Version=v2.0)";

    /// <summary>An assets file's JSON whose <c>logs</c> holds <paramref name="entries"/> (JSON objects).</summary>
    public static string Assets(params string[] entries) =>
        $$"""{ "version": 3, "targets": { "netrt10,Version=v0.0": {} }, "logs": [ {{string.Join(", ", entries)}} ] }""";

    /// <summary>A log entry as NuGet writes one; null leaves a field out.</summary>
    public static string Entry(string? level, string? code, string? message, string? filePath = null, int? line = null,
                               int? column = null, string[]? graphs = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["level"] = level, ["code"] = code, ["message"] = message, ["filePath"] = filePath,
            ["startLineNumber"] = line, ["startColumnNumber"] = column, ["targetGraphs"] = graphs
        };
        return JsonSerializer.Serialize(fields.Where(f => f.Value is not null).ToDictionary());
    }

    public const string Graph = "netrt10,Version=v0.0";

    [Fact]
    public void Lines_NoLogsSection_IsEmpty() =>
        Assert.Empty(RestoreLog.Lines("""{ "version": 3, "targets": {}, "libraries": {} }""", Project));

    [Fact]
    public void Lines_EmptyLogs_IsEmpty() =>
        Assert.Empty(RestoreLog.Lines(Assets(), Project));

    [Fact]
    public void Lines_LogsNotAnArray_IsEmpty() =>
        Assert.Empty(RestoreLog.Lines("""{ "logs": { "code": "NU1202", "level": "Error" } }""", Project));

    [Fact]
    public void Lines_Error_IsOneCanonicalErrorLine()
    {
        var line = Assert.Single(RestoreLog.Lines(Assets(Entry("Error", "NU1101", "Unable to find package Nope.")), Project));

        Assert.True(line.IsError);
        Assert.Equal($"{Project} : error NU1101: Unable to find package Nope.", line.Line);
    }

    [Fact]
    public void Lines_Warning_IsOneCanonicalWarningLine()
    {
        var line = Assert.Single(RestoreLog.Lines(Assets(Entry("Warning", "NU1603", "Approximate best match used.")), Project));

        Assert.False(line.IsError);
        Assert.Equal($"{Project} : warning NU1603: Approximate best match used.", line.Line);
    }

    [Theory]
    [InlineData("Information")]
    [InlineData("Minimal")]
    [InlineData("Verbose")]
    [InlineData("Debug")]
    [InlineData("")]
    public void Lines_OtherLevels_AreSkipped(string level) =>
        Assert.Empty(RestoreLog.Lines(Assets(Entry(level, "NU1000", "something")), Project));

    [Theory]
    [InlineData("error")]
    [InlineData("WARNING")]
    public void Lines_LevelIsMatchedExactly_AsNuGetWritesIt(string level) =>
        Assert.Empty(RestoreLog.Lines(Assets(Entry(level, "NU1000", "x")), Project));

    [Fact]
    public void Lines_MixedLevels_KeepOrderAndSkipInformation()
    {
        var lines = RestoreLog.Lines(Assets(Entry("Warning", "NU1603", "first"), Entry("Information", "NU1000", "skipped"),
                                            Entry("Error", "NU1202", "second")), Project);

        Assert.Equal([(false, $"{Project} : warning NU1603: first"), (true, $"{Project} : error NU1202: second")], lines);
    }

    [Fact]
    public void Lines_NoFilePath_UsesTheGivenProject() =>
        Assert.StartsWith($"{Project} : error NU1202: ", RestoreLog.Lines(Assets(Entry("Error", "NU1202", "m")), Project).Single().Line);

    [Fact]
    public void Lines_FilePath_IsTheOrigin()
    {
        const string props = @"C:\src\Directory.Packages.props";

        var line = RestoreLog.Lines(Assets(Entry("Warning", "NU1507", "Several sources.", props)), Project).Single();

        Assert.Equal($"{props} : warning NU1507: Several sources.", line.Line);
    }

    [Fact]
    public void Lines_EmptyFilePath_UsesTheGivenProject() =>
        Assert.StartsWith($"{Project} : ", RestoreLog.Lines(Assets(Entry("Error", "NU1202", "m", "")), Project).Single().Line);

    [Fact]
    public void Lines_ProjectPath_IsNotRead()
    {
        // NuGet's projectPath is always the restoring project: the origin is filePath, else PROJECT
        var json = Assets("""{ "level": "Error", "code": "NU1201", "message": "m", "projectPath": "C:\\other\\Other.csproj" }""");

        Assert.Equal($"{Project} : error NU1201: m", RestoreLog.Lines(json, Project).Single().Line);
    }

    [Fact]
    public void Lines_LineAndColumn_FollowTheFile() =>
        Assert.Equal($"{Project}(3,5) : error NU1105: m", RestoreLog.Lines(Assets(Entry("Error", "NU1105", "m", line: 3, column: 5)), Project).Single().Line);

    [Fact]
    public void Lines_LineAndColumn_FollowTheFilePath() =>
        Assert.Equal(@"C:\p\D.props(12,7) : warning NU1504: m",
                     RestoreLog.Lines(Assets(Entry("Warning", "NU1504", "m", @"C:\p\D.props", 12, 7)), Project).Single().Line);

    [Fact]
    public void Lines_LineWithoutColumn_IsLineAlone() =>
        Assert.Equal($"{Project}(3) : error NU1105: m", RestoreLog.Lines(Assets(Entry("Error", "NU1105", "m", line: 3)), Project).Single().Line);

    [Theory]
    [InlineData(0, 5)]
    [InlineData(-1, 5)]
    [InlineData(null, 5)]
    public void Lines_NoPositiveLine_HasNoPosition(int? line, int? column) =>
        Assert.Equal($"{Project} : error NU1105: m", RestoreLog.Lines(Assets(Entry("Error", "NU1105", "m", line: line, column: column)), Project).Single().Line);

    [Fact]
    public void Lines_NonNumericPosition_IsIgnored() =>
        Assert.Equal($"{Project} : error NU1105: m",
                     RestoreLog.Lines(Assets("""{ "level": "Error", "code": "NU1105", "message": "m", "startLineNumber": "3", "startColumnNumber": 2.5 }"""), Project).Single().Line);

    [Fact]
    public void Lines_NoTargetGraphGiven_KeepsEveryEntry() =>
        Assert.Equal(2, RestoreLog.Lines(Assets(Entry("Error", "NU1202", "a", graphs: ["net10.0"]), Entry("Error", "NU1202", "b", graphs: [Graph])), Project).Count);

    [Fact]
    public void Lines_TargetGraph_KeepsEntriesForItOrForNone()
    {
        var json = Assets(Entry("Error", "NU1202", "ours", graphs: [Graph]),
                          Entry("Error", "NU1202", "other", graphs: ["net10.0"]),
                          Entry("Warning", "NU1603", "no graphs"),
                          Entry("Warning", "NU1603", "empty graphs", graphs: []),
                          Entry("Error", "NU1202", "both", graphs: ["net10.0", Graph]));

        var messages = RestoreLog.Lines(json, Project, Graph).Select(l => l.Line[(l.Line.LastIndexOf(": ") + 2)..]);

        Assert.Equal(["ours", "no graphs", "empty graphs", "both"], messages);
    }

    [Fact]
    public void Lines_TargetGraph_MatchesExactly() =>
        Assert.Empty(RestoreLog.Lines(Assets(Entry("Error", "NU1202", "m", graphs: ["NETRT10,Version=v0.0"])), Project, Graph));

    [Fact]
    public void Lines_TargetGraphsNotAnArray_KeepsTheEntry() =>
        Assert.Single(RestoreLog.Lines(Assets("""{ "level": "Error", "code": "NU1202", "message": "m", "targetGraphs": "net10.0" }"""), Project, Graph));

    [Fact]
    public void Lines_RealNu1202Message_IsJoinedIntoOneLine()
    {
        var line = RestoreLog.Lines(Assets(Entry("Error", "NU1202", Nu1202Message, graphs: [Graph])), Project, Graph).Single();

        Assert.True(line.IsError);
        Assert.Equal($"{Project} : error NU1202: {Nu1202OneLine}", line.Line);
        Assert.DoesNotContain('\r', line.Line);
        Assert.DoesNotContain('\n', line.Line);
    }

    [Fact]
    public void Lines_LfOnlyMultiLineMessage_IsJoinedTheSameWay() =>
        Assert.Equal($"{Project} : error NU1202: {Nu1202OneLine}",
                     RestoreLog.Lines(Assets(Entry("Error", "NU1202", Nu1202Message.Replace("\r\n", "\n"))), Project).Single().Line);

    [Fact]
    public void Lines_MessageWithBlankLinesAndPadding_DropsThem() =>
        Assert.Equal($"{Project} : warning NU1000: head: a, b",
                     RestoreLog.Lines(Assets(Entry("Warning", "NU1000", "  head:  \r\n\r\n   - a\r\n\r\n - b  \r\n")), Project).Single().Line);

    [Fact]
    public void Lines_PlainContinuationLines_AreJoinedWithASpace() =>
        Assert.Equal($"{Project} : error NU1100: Unable to resolve X. Check the sources.",
                     RestoreLog.Lines(Assets(Entry("Error", "NU1100", "Unable to resolve X.\r\nCheck the sources.")), Project).Single().Line);

    [Fact]
    public void Lines_BulletAfterAPlainLine_StartsWithASpace() =>
        Assert.Equal($"{Project} : error NU1000: head more: a, b then c",
                     RestoreLog.Lines(Assets(Entry("Error", "NU1000", "head\nmore:\n- a\n- b\nthen\n- c")), Project).Single().Line);

    [Fact]
    public void Lines_DashWithoutASpace_IsNotABullet() =>
        Assert.Equal($"{Project} : error NU1000: head -x -y",
                     RestoreLog.Lines(Assets(Entry("Error", "NU1000", "head\n-x\n-y")), Project).Single().Line);

    [Fact]
    public void Lines_SampleProjectAssetsFile_GivesTheExactNu1202Line()
    {
        // the sample's own restore output, when it has been restored with an ordinary PackageReference
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var assets = Path.Combine(root, "tests", "tier0", "Sample", "App", "obj", "project.assets.json");
        if (!File.Exists(assets) || !File.ReadAllText(assets).Contains(Nu1202Message.Split('\r')[0].Replace("\\", "\\\\")))
            Assert.Skip("the Tier 0 sample hasn't been restored with Microsoft.Extensions.Logging.Abstractions 8.0.3");

        var lines = RestoreLog.Lines(File.ReadAllText(assets), Project, Graph);

        Assert.Contains((true, $"{Project} : error NU1202: {Nu1202OneLine}"), lines);
    }

    [Fact]
    public void Lines_MissingCode_LeavesTheCodeOut() =>
        Assert.Equal($"{Project} : error : no code", RestoreLog.Lines(Assets(Entry("Error", null, "no code")), Project).Single().Line);

    [Fact]
    public void Lines_MissingMessage_IsStillOneLine() =>
        Assert.Equal($"{Project} : error NU1202: ", RestoreLog.Lines(Assets(Entry("Error", "NU1202", null)), Project).Single().Line);

    [Fact]
    public void Lines_MissingLevel_IsSkipped() =>
        Assert.Empty(RestoreLog.Lines(Assets(Entry(null, "NU1202", "m")), Project));

    [Fact]
    public void Lines_NonStringFields_ReadAsEmpty()
    {
        // a numeric code and an object filePath don't throw: the code is left out, the given project used
        var json = Assets("""{ "level": "Error", "code": 1202, "message": "m", "filePath": { "x": 1 } }""");

        Assert.Equal($"{Project} : error : m", RestoreLog.Lines(json, Project).Single().Line);
    }

    [Fact]
    public void Lines_NonStringLevel_IsSkipped() =>
        Assert.Empty(RestoreLog.Lines(Assets("""{ "level": 4, "code": "NU1202", "message": "m" }"""), Project));

    [Fact]
    public void Lines_NonStringMessage_IsEmpty() =>
        Assert.Equal($"{Project} : warning NU1603: ", RestoreLog.Lines(Assets("""{ "level": "Warning", "code": "NU1603", "message": ["a"] }"""), Project).Single().Line);

    [Fact]
    public void Lines_NullFields_ReadAsEmpty() =>
        Assert.Equal($"{Project} : error : ", RestoreLog.Lines(Assets("""{ "level": "Error", "code": null, "message": null, "filePath": null }"""), Project).Single().Line);

    [Fact]
    public void Lines_NonObjectEntries_AreSkipped() =>
        Assert.Equal([(true, $"{Project} : error NU1202: m")],
                     RestoreLog.Lines(Assets("\"Error\"", "42", "null", "[]", Entry("Error", "NU1202", "m")), Project));

    [Fact]
    public void Lines_ExtraFields_AreIgnored() =>
        Assert.Equal($"{Project} : error NU1202: m",
                     RestoreLog.Lines(Assets("""{ "code": "NU1202", "level": "Error", "warningLevel": 1, "message": "m", "libraryId": "X", "targetGraphs": ["netrt10,Version=v0.0"] }"""), Project, Graph).Single().Line);

    [Fact]
    public void Lines_MalformedJson_Throws() =>
        Assert.ThrowsAny<JsonException>(() => RestoreLog.Lines("{ \"logs\": [", Project));
}

/// <summary><see cref="RestoreLog.Print"/> and <c>qclr-run restore-log</c> through <see cref="Program.Main"/>, as QClr.Sdk runs it.</summary>
[Collection(EnvironmentCollection.Name)]
public sealed class RestoreLogCommandTests : IDisposable
{
    private readonly EnvironmentScope environment = new();

    private readonly TempFolder temp = new();

    private const string Project = @"C:\src\App\App.csproj";

    public void Dispose()
    {
        temp.Dispose();
        environment.Dispose();
    }

    private static async Task<(int Code, string Out, string Error)> Capture(Func<Task<int>> act)
    {
        var (oldOut, oldError) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try { return (await act(), output.ToString(), error.ToString()); }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }

    private static Task<(int Code, string Out, string Error)> RunTool(params string[] args) => Capture(() => Program.Main(args));

    private static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private string AssetsFile(params string[] entries) => temp.File(Path.Combine("obj", "project.assets.json"), RestoreLogTests.Assets(entries));

    [Fact]
    public async Task Print_MissingFile_Exits0Silently()
    {
        var (code, output, error) = await Capture(() => Task.FromResult(RestoreLog.Print(temp.Combine("obj", "project.assets.json"), Project)));

        Assert.Equal(0, code);
        Assert.Equal("", output);
        Assert.Equal("", error);
    }

    [Fact]
    public async Task Print_Error_Exits1WithTheLineOnStderr()
    {
        var assets = AssetsFile(RestoreLogTests.Entry("Error", "NU1202", RestoreLogTests.Nu1202Message));

        var (code, output, error) = await Capture(() => Task.FromResult(RestoreLog.Print(assets, Project)));

        Assert.Equal(1, code);
        Assert.Equal("", output);
        Assert.Equal([$"{Project} : error NU1202: {RestoreLogTests.Nu1202OneLine}"], Lines(error));
    }

    [Fact]
    public async Task Print_WarningsOnly_Exits0WithTheLines()
    {
        var assets = AssetsFile(RestoreLogTests.Entry("Warning", "NU1603", "a"), RestoreLogTests.Entry("Warning", "NU1701", "b"));

        var (code, _, error) = await Capture(() => Task.FromResult(RestoreLog.Print(assets, Project)));

        Assert.Equal(0, code);
        Assert.Equal([$"{Project} : warning NU1603: a", $"{Project} : warning NU1701: b"], Lines(error));
    }

    [Fact]
    public async Task Print_NoLogs_Exits0Silently()
    {
        var assets = temp.File("project.assets.json", """{ "version": 3, "targets": {} }""");

        var (code, _, error) = await Capture(() => Task.FromResult(RestoreLog.Print(assets, Project)));

        Assert.Equal(0, code);
        Assert.Equal("", error);
    }

    [Fact]
    public async Task RestoreLog_Error_Exits1WithCanonicalLinesOnStderr()
    {
        var assets = AssetsFile(RestoreLogTests.Entry("Warning", "NU1603", "near match"),
                                RestoreLogTests.Entry("Error", "NU1202", RestoreLogTests.Nu1202Message));

        var (code, output, error) = await RunTool("restore-log", assets, Project);

        Assert.Equal(1, code);
        Assert.Equal("", output);
        Assert.Equal([$"{Project} : warning NU1603: near match", $"{Project} : error NU1202: {RestoreLogTests.Nu1202OneLine}"], Lines(error));
    }

    [Fact]
    public async Task RestoreLog_WarningsOnly_Exits0()
    {
        var (code, _, error) = await RunTool("restore-log", AssetsFile(RestoreLogTests.Entry("Warning", "NU1603", "near match")), Project);

        Assert.Equal(0, code);
        Assert.Equal([$"{Project} : warning NU1603: near match"], Lines(error));
    }

    [Fact]
    public async Task RestoreLog_InformationOnly_Exits0Silently()
    {
        var (code, output, error) = await RunTool("restore-log", AssetsFile(RestoreLogTests.Entry("Information", "NU1000", "fyi")), Project);

        Assert.Equal(0, code);
        Assert.Equal("", output);
        Assert.Equal("", error);
    }

    [Fact]
    public async Task RestoreLog_MissingFile_Exits0Silently()
    {
        var (code, output, error) = await RunTool("restore-log", temp.Combine("none", "project.assets.json"), Project);

        Assert.Equal(0, code);
        Assert.Equal("", output);
        Assert.Equal("", error);
    }

    [Fact]
    public async Task RestoreLog_EntryFilePathAndPosition_AttributeTheLine()
    {
        const string props = @"C:\src\Directory.Packages.props";

        var (code, _, error) = await RunTool("restore-log", AssetsFile(RestoreLogTests.Entry("Error", "NU1010", "No version.", props, 4, 9)), Project);

        Assert.Equal(1, code);
        Assert.Equal([$"{props}(4,9) : error NU1010: No version."], Lines(error));
    }

    [Fact]
    public async Task RestoreLog_TargetGraph_LeavesOutOtherGraphsErrors()
    {
        // a multi-targeted project's net10.0 error doesn't fail its netrt10 leg
        var assets = AssetsFile(RestoreLogTests.Entry("Error", "NU1202", "net only", graphs: ["net10.0"]),
                                RestoreLogTests.Entry("Warning", "NU1603", "everyone"));

        var (code, _, error) = await RunTool("restore-log", assets, Project, RestoreLogTests.Graph);

        Assert.Equal(0, code);
        Assert.Equal([$"{Project} : warning NU1603: everyone"], Lines(error));
    }

    [Fact]
    public async Task RestoreLog_TargetGraph_KeepsItsOwnErrors()
    {
        var assets = AssetsFile(RestoreLogTests.Entry("Error", "NU1202", RestoreLogTests.Nu1202Message, graphs: [RestoreLogTests.Graph]));

        var (code, _, error) = await RunTool("restore-log", assets, Project, RestoreLogTests.Graph);

        Assert.Equal(1, code);
        Assert.Equal([$"{Project} : error NU1202: {RestoreLogTests.Nu1202OneLine}"], Lines(error));
    }

    [Fact]
    public async Task RestoreLog_WithoutTargetGraph_ReportsEveryGraphsErrors()
    {
        var assets = AssetsFile(RestoreLogTests.Entry("Error", "NU1202", "net only", graphs: ["net10.0"]));

        var (code, _, error) = await RunTool("restore-log", assets, Project);

        Assert.Equal(1, code);
        Assert.Equal([$"{Project} : error NU1202: net only"], Lines(error));
    }

    [Fact]
    public async Task RestoreLog_NeedsNoTarget()
    {
        EnvironmentScope.Set("QCLR_TARGETS_FILE", temp.Combine("no-targets.json"));

        var (code, _, _) = await RunTool("restore-log", AssetsFile(RestoreLogTests.Entry("Warning", "NU1603", "w")), Project);

        Assert.Equal(0, code);
    }

    [Fact]
    public async Task Print_MalformedAssetsFile_WarnsQclr1047AndExits0()
    {
        // NuGet and the SDK report an unreadable assets file themselves: a warning naming it, not a failed build
        var assets = temp.File("project.assets.json", "{ \"logs\": [");

        var (code, output, error) = await Capture(() => Task.FromResult(RestoreLog.Print(assets, Project)));

        Assert.Equal(0, code);
        Assert.Equal("", output);
        var line = Assert.Single(Lines(error));
        Assert.StartsWith($"{Project} : warning QCLR1047: {assets} isn't valid JSON (", line);
        Assert.EndsWith("); restore again", line);
    }

    [Fact]
    public async Task RestoreLog_MalformedAssetsFile_WarnsQclr1047AndExits0()
    {
        var assets = temp.File("project.assets.json", "not json at all");

        var (code, _, error) = await RunTool("restore-log", assets, Project, RestoreLogTests.Graph);

        Assert.Equal(0, code);
        Assert.StartsWith($"{Project} : warning QCLR1047: {assets} isn't valid JSON", Assert.Single(Lines(error)));
    }

    [Theory]
    [InlineData]
    [InlineData("only-assets.json")]
    [InlineData("a.json", "b.csproj", "netrt10,Version=v0.0", "extra")]
    public async Task RestoreLog_WrongArgumentCount_IsQclr1043(params string[] rest)
    {
        var (code, output, error) = await RunTool(["restore-log", .. rest]);

        Assert.Equal(Program.ToolError, code);
        Assert.Equal("", output);
        Assert.Equal(["qclr-run : error QCLR1043: restore-log ASSETS_FILE PROJECT [TARGET_GRAPH]"], Lines(error));
    }

    [Fact]
    public async Task RestoreLog_FromAResponseFile_Works()
    {
        var assets = AssetsFile(RestoreLogTests.Entry("Error", "NU1202", "m"));
        var rsp = temp.File("restore-log.rsp", string.Join("\r\n", "restore-log", assets, Project, RestoreLogTests.Graph, ""));

        var (code, _, error) = await RunTool("@" + rsp);

        Assert.Equal(1, code);
        Assert.Equal([$"{Project} : error NU1202: m"], Lines(error));
    }

    [Fact]
    public async Task Help_DescribesRestoreLog()
    {
        var (code, output, _) = await RunTool("--help");

        Assert.Equal(0, code);
        Assert.Contains("qclr-run restore-log ASSETS_FILE PROJECT [TARGET_GRAPH]", output);
        Assert.Contains("project.assets.json", output);
    }
}
