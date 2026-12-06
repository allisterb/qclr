namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

/// <summary>
/// The native contracts a posix nanoCLR build implements, from the <c>native_assemblies.json</c> its CMake build writes
/// (schemaVersion 1: <c>nativeAssemblies</c>, each with <c>name</c>, <c>contractHash</c> and <c>variant</c>). A debugger
/// build must implement the same ones as the build the app runs on otherwise (task 0014). Stricter than the SDK's check
/// of the app's .pe files on purpose (the whole set and the variant, the nanoCLR version ignored): the two are builds of
/// one source tree.
/// </summary>
public static class NativeContracts
{
    #region Methods
    /// <summary>The contracts in <paramref name="json"/>, sorted by name: <c>name contractHash variant</c>, one per entry.</summary>
    public static IReadOnlyList<string> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("nativeAssemblies").EnumerateArray()
                  .Select(a => $"{Text(a, "name")} {Text(a, "contractHash").ToLowerInvariant()} {Text(a, "variant")}")
                  .Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Fails with QCLR1053 unless the build folders <paramref name="debugBuild"/> and <paramref name="build"/> hold
    /// <c>native_assemblies.json</c> files with the same contracts.
    /// </summary>
    public static void CheckSame(string build, string debugBuild)
    {
        var (run, debug) = (Read(build), Read(debugBuild));
        if (run.SequenceEqual(debug)) return;
        var differ = run.Except(debug).Concat(debug.Except(run)).Select(c => c.Split(' ')[0]).Distinct(StringComparer.Ordinal);
        throw new ToolException($"the debugger build {debugBuild} implements other native contracts than {build} ({string.Join(", ", differ)}), " +
                                "the build the app runs on without the debugger: build both from the same nf-interpreter revision (QClrDebugInterpreterBuild)", "QCLR1053");
    }

    private static IReadOnlyList<string> Read(string build)
    {
        var file = Path.Combine(build, FileName);
        try { return Parse(File.ReadAllText(file)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ToolException($"can't check the debugger build's native contracts: {file}: {e.Message}", "QCLR1053");
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    #endregion

    #region Fields
    public const string FileName = "native_assemblies.json";
    #endregion
}
