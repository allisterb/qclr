namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

/// <summary>
/// The GC pauses in a Mono NetTrace file, and the JSON file qclr-run writes for them (<c>--gc-trace</c>, task 0027
/// phase 1). Mono reports collections only through <c>Microsoft-DotNETRuntimeMonoProfiler</c>'s MonoProfilerGCEvent
/// (ID 38): a phase byte (<c>MONO_GC_EVENT_*</c>) and a 32-bit generation. A pause runs from PRE_STOP_WORLD (6) to
/// POST_START_WORLD_UNLOCKED (11), both fired as they happen; it includes the GC lock wait and the provider's own work,
/// so it slightly overstates the stop. START (0) and END (5) are buffered and fired after the restart, so they only
/// say whether a collection began or ended within the pause.
/// </summary>
public static class GcTrace
{
    #region Methods
    /// <summary>
    /// The environment variables that make Mono write a GC trace to <paramref name="remotePath"/> on the target: EventPipe
    /// in file mode, streaming (so a killed program leaves what it wrote), MonoProfiler GC events only, no stack walks
    /// and no rundown, and the profiler provider enabled.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> MonoEnvironment(string remotePath) =>
    [
        new("DOTNET_EnableEventPipe", "1"),
        new("DOTNET_EventPipeOutputPath", remotePath),
        new("DOTNET_EventPipeOutputStreaming", "1"),
        new("DOTNET_EventPipeConfig", $"{Provider}:0x1:5"),
        new("DOTNET_EventPipeRundown", "0"),
        new("DOTNET_EventPipeEnableStackwalk", "0"),
        new("MONO_DIAGNOSTICS", "--diagnostic-mono-profiler=enable"),
    ];

    /// <summary>The user's own variable that <c>--gc-trace</c> would override or that would switch it off, or null.</summary>
    public static string? Conflict(IEnumerable<KeyValuePair<string, string>> environment) =>
        environment.Select(e => e.Key).FirstOrDefault(k => owned.Contains(k) ||
            k.StartsWith("DOTNET_EventPipe", StringComparison.Ordinal) || k.StartsWith("COMPlus_EventPipe", StringComparison.Ordinal) ||
            k is "DOTNET_EnableDiagnostics" or "COMPlus_EnableDiagnostics");

    /// <summary>The events <see cref="Analyze"/> uses: <see cref="NetTrace.Read"/>'s filter, so a large trace keeps only these.</summary>
    public static bool Keep(NetTrace.Metadata m) => m.Provider == Provider && m.EventId == GcEventId;

    /// <summary>The pauses in a trace, in time order.</summary>
    public static Result Analyze(NetTrace trace)
    {
        var gc = trace.Events.Where(e => Keep(e.Metadata) && e.Payload.Length >= 5)
                             .OrderBy(e => e.Ticks).ToList();
        var pauses = new List<Pause>();
        double? stopAt = null;
        var (generation, began, ended, unfinished) = (0, false, false, 0);
        foreach (var e in gc)
        {
            var phase = e.Payload[0];
            var g = BitConverter.ToInt32(e.Payload, 1);
            var t = trace.Microseconds(e.Ticks);
            switch (phase)
            {
                case PreStopWorld:
                    if (stopAt is not null) unfinished++;
                    (stopAt, generation, began, ended) = (t, g, false, false);
                    break;
                case Start when stopAt is not null:
                    (began, generation) = (true, g);
                    break;
                case End when stopAt is not null:
                    ended = true;
                    break;
                case PostStartWorldUnlocked when stopAt is { } s:
                    pauses.Add(new Pause(Math.Round(s / 1000, 4), Math.Round((t - s) / 1000, 4), generation, began, ended));
                    stopAt = null;
                    break;
            }
        }
        if (stopAt is not null) unfinished++;
        return new Result(pauses, unfinished);
    }

    /// <summary>The JSON document for a trace's pauses.</summary>
    public static Document ToDocument(NetTrace trace, Result result, string app, string target) =>
        new("qclr-gc-trace", 1, "mono", app, target, trace.ProcessId, trace.SyncTimeUtc,
            Math.Round(trace.Microseconds(trace.LastTicks) / 1000, 3), result.Pauses, Summarize(result.Pauses),
            trace.LostEvents, trace.Truncated, result.Unfinished);

    /// <summary>Count, total, mean and percentiles of the pause lengths (the sorted value at floor(n·p/100), as the benchmarks use).</summary>
    public static Summary Summarize(IReadOnlyList<Pause> pauses)
    {
        if (pauses.Count == 0) return new Summary(0, 0, 0, 0, 0, 0, 0);
        var ms = pauses.Select(p => p.PauseMs).OrderBy(x => x).ToList();
        double At(double p) => ms[Math.Min(ms.Count - 1, (int)(ms.Count * p / 100))];
        return new Summary(ms.Count, Math.Round(ms.Sum(), 3), Math.Round(ms.Average(), 4), At(50), At(90), At(99), ms[^1]);
    }

    /// <summary>Writes the document as indented JSON, creating the folder if needed.</summary>
    public static void Write(string path, Document document)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(document, jsonOptions));
    }
    #endregion

    #region Fields
    public const string Provider = "Microsoft-DotNETRuntimeMonoProfiler";

    public const int GcEventId = 38;

    /// <summary>The start of the line on stderr that names the trace qclr-run wrote, followed by its path.</summary>
    public const string Prefix = "[qclr-run] gc trace: ";

    private const byte Start = 0;

    private const byte End = 5;

    private const byte PreStopWorld = 6;

    private const byte PostStartWorldUnlocked = 11;

    // besides the DOTNET_EventPipe*/COMPlus_EventPipe* family: the switches that start or stop EventPipe and the provider
    private static readonly HashSet<string> owned =
        ["MONO_DIAGNOSTICS", "DOTNET_EnableEventPipe", "COMPlus_EnableEventPipe"];

    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
    #endregion

    #region Child types
    /// <summary>One stop-the-world pause: when it started (ms from the trace's start), how long, and what it collected.</summary>
    public sealed record Pause(double StartMs, double PauseMs, int Generation, bool CollectionStart, bool CollectionEnd);

    public sealed record Result(IReadOnlyList<Pause> Pauses, int Unfinished);

    public sealed record Summary(int Count, double TotalMs, double MeanMs, double P50Ms, double P90Ms, double P99Ms, double MaxMs);

    /// <summary>The <c>qclr-gc-trace</c> JSON file, version 1.</summary>
    public sealed record Document(string Format, int Version, string Runtime, string App, string Target, int ProcessId,
                                  DateTime StartedUtc, double DurationMs, IReadOnlyList<Pause> Pauses, Summary Summary,
                                  long LostEvents, bool Truncated, int UnfinishedPauses);
    #endregion
}
