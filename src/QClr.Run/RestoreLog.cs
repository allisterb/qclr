namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

/// <summary>
/// The errors and warnings NuGet's restore recorded in a project's <c>project.assets.json</c> (its <c>logs</c>), for
/// <c>qclr-run restore-log</c> (task 0017). The SDK replays them during a build from ResolvePackageAssets, which a Tier 0
/// (netrt1.0) build skips; Visual Studio restores apart from the build, so without this its build reported none (an
/// incompatible package, NU1202, built with only QCLR1066).
/// </summary>
public static class RestoreLog
{
    #region Methods
    /// <summary>
    /// MSBuild canonical lines (<c>file(line,col) : error NU1202: message</c>) for the Error and Warning entries of the
    /// assets file's JSON <paramref name="json"/>: each attributed to its <c>filePath</c> and position, else to
    /// <paramref name="project"/>; only entries for <paramref name="targetGraph"/> (or for none in particular) when it
    /// is given and not empty; a multi-line message becomes one line.
    /// </summary>
    public static IReadOnlyList<(bool IsError, string Line)> Lines(string json, string project, string? targetGraph = null)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("logs", out var logs) || logs.ValueKind != JsonValueKind.Array) return [];
        return logs.EnumerateArray()
                   .Where(e => e.ValueKind == JsonValueKind.Object && Text(e, "level") is "Error" or "Warning" && ForGraph(e, targetGraph))
                   .Select(e => (Text(e, "level") == "Error",
                                 $"{Origin(e, project)} : {Text(e, "level").ToLowerInvariant()} {Text(e, "code")}: {OneLine(Text(e, "message"))}"))
                   .ToList();
    }

    /// <summary>
    /// Prints <see cref="Lines"/> for the assets file at <paramref name="assetsFile"/> to stderr; 1 if any is an error,
    /// else 0 (also for a missing file, nothing restored yet, or an unreadable one, which NuGet and the SDK report).
    /// </summary>
    public static int Print(string assetsFile, string project, string? targetGraph = null)
    {
        if (!File.Exists(assetsFile)) return 0;
        IReadOnlyList<(bool IsError, string Line)> lines;
        try { lines = Lines(File.ReadAllText(assetsFile), project, targetGraph); }
        catch (JsonException e)
        {
            Console.Error.WriteLine($"{project} : warning QCLR1047: {assetsFile} isn't valid JSON ({e.Message}); restore again");
            return 0;
        }

        foreach (var (_, line) in lines) Console.Error.WriteLine(line);
        return lines.Any(l => l.IsError) ? 1 : 0;
    }

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    // The entry's file (NuGet writes filePath when it isn't the project's own) with its position, if any
    private static string Origin(JsonElement e, string project)
    {
        var file = Text(e, "filePath") is { Length: > 0 } f ? f : project;
        var (line, column) = (Number(e, "startLineNumber"), Number(e, "startColumnNumber"));
        return line > 0 ? $"{file}({line}{(column > 0 ? $",{column}" : "")})" : file;
    }

    // An entry for no graph in particular, or for this one (a multi-targeted project shares one assets file)
    private static bool ForGraph(JsonElement e, string? targetGraph) =>
        string.IsNullOrEmpty(targetGraph) || !e.TryGetProperty("targetGraphs", out var graphs) || graphs.ValueKind != JsonValueKind.Array ||
        graphs.GetArrayLength() == 0 || graphs.EnumerateArray().Any(g => g.ValueKind == JsonValueKind.String && g.GetString() == targetGraph);

    // "supports:\r\n  - net6.0 (...)\r\n  - net8.0 (...)" reads as "supports: net6.0 (...), net8.0 (...)"; other
    // continuation lines are joined with a space
    private static string OneLine(string message)
    {
        var lines = message.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return "";
        var text = lines[0];
        for (var i = 1; i < lines.Count; i++)
        {
            var bullet = lines[i].StartsWith("- ", StringComparison.Ordinal);
            var item = bullet ? lines[i][2..].Trim() : lines[i];
            text += bullet && lines[i - 1].StartsWith("- ", StringComparison.Ordinal) ? ", " + item : " " + item;
        }

        return text;
    }
    #endregion
}
