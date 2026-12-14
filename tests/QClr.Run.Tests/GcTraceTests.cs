namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;
using Row = NetTraceBuilder.Row;

/// <summary>
/// <see cref="GcTrace"/> (task 0027 phase 1): pauses from MonoProfilerGCEvent (ID 38), their summary, the JSON file, and
/// the environment that makes Mono write the trace. Ticks are microseconds here (1 MHz), from a sync timestamp of 1000.
/// </summary>
public sealed class GcTraceTests
{
    // GC phases (MONO_GC_EVENT_*)
    private const byte Start = 0, End = 5, PreStop = 6, PostStop = 7, PreStart = 8, PostStart = 9, PreStopLocked = 10, PostStartUnlocked = 11;

    private static Row Gc(uint sequence, long ticks, byte phase, int generation = 1, long thread = 77) =>
        new(1, sequence, thread, ticks, NetTraceBuilder.GcPayload(phase, generation));

    // Mono's order for one collection: 6 and 10 as they happen, then the buffered 7, 0, 5, 8 fired at 9, then 11
    private static IEnumerable<(long Offset, byte Phase)> Collection(bool start = true, bool end = true) =>
        new (long, byte)[] { (0, PreStop), (5, PreStopLocked), (900, PostStop), (900, Start), (900, End), (900, PreStart), (900, PostStart), (1_000, PostStartUnlocked) }
            .Where(p => (start || p.Item2 != Start) && (end || p.Item2 != End));

    private static NetTrace Trace(params Row[] rows) =>
        NetTrace.Read(new NetTraceBuilder().Trace(syncTicks: 1_000, frequency: 1_000_000)
                                           .MetadataBlock(true, NetTraceBuilder.GcMeta(), new NetTraceBuilder.Meta(2, "Microsoft-Windows-DotNETRuntime", 38, "Other38", []))
                                           .EventBlock(true, rows).ToArray());

    private static Row[] Rows(params (long At, byte Phase)[] events) =>
        events.Select((e, i) => Gc((uint)i + 1, e.At, e.Phase)).ToArray();

    // MonoEnvironment

    [Fact]
    public void MonoEnvironment_IsFileModeWithTheProfilerKeywordOnlyAndNoStacksOrRundown() =>
        Assert.Equal(
        [
            new("DOTNET_EnableEventPipe", "1"),
            new("DOTNET_EventPipeOutputPath", "/dev/shmem/qclr-gc-1.nettrace"),
            new("DOTNET_EventPipeOutputStreaming", "1"),
            new("DOTNET_EventPipeConfig", "Microsoft-DotNETRuntimeMonoProfiler:0x1:5"),
            new("DOTNET_EventPipeRundown", "0"),
            new("DOTNET_EventPipeEnableStackwalk", "0"),
            new KeyValuePair<string, string>("MONO_DIAGNOSTICS", "--diagnostic-mono-profiler=enable"),
        ], GcTrace.MonoEnvironment("/dev/shmem/qclr-gc-1.nettrace"));

    [Fact]
    public void MonoEnvironment_HasNoDiagnosticPort() =>
        Assert.DoesNotContain(GcTrace.MonoEnvironment("/x"), e => e.Value.Contains("--diagnostic-ports") || e.Key.Contains("DiagnosticPorts"));

    // Conflict

    [Theory]
    [InlineData("MONO_DIAGNOSTICS")]
    [InlineData("DOTNET_EnableEventPipe")]
    [InlineData("COMPlus_EnableEventPipe")]
    [InlineData("DOTNET_EventPipeConfig")]
    [InlineData("DOTNET_EventPipeOutputPath")]
    [InlineData("DOTNET_EventPipeRundown")]
    [InlineData("DOTNET_EventPipeEnableStackwalk")]
    [InlineData("DOTNET_EventPipeOutputStreaming")]
    [InlineData("COMPlus_EventPipeConfig")]
    [InlineData("DOTNET_EnableDiagnostics")]
    [InlineData("COMPlus_EnableDiagnostics")]
    public void Conflict_VariableTheTraceNeeds_IsNamed(string name) =>
        Assert.Equal(name, GcTrace.Conflict([new("MSG", "x"), new(name, "0"), new("MONO_PATH", "/y")]));

    [Fact]
    public void Conflict_EveryVariableTheTraceSets_IsAConflict()
    {
        // each variable --gc-trace sets would override the user's own; COMPlus_ is the same setting's other prefix
        foreach (var (name, _) in GcTrace.MonoEnvironment("/x"))
        {
            Assert.Equal(name, GcTrace.Conflict([new(name, "0")]));
            if (name.StartsWith("DOTNET_", StringComparison.Ordinal))
                Assert.Equal("COMPlus_" + name["DOTNET_".Length..], GcTrace.Conflict([new("COMPlus_" + name["DOTNET_".Length..], "0")]));
        }
    }

    [Theory]
    [InlineData("MONO_PATH")]
    [InlineData("MONO_ENV_OPTIONS")]
    [InlineData("DOTNET_gcServer")]
    [InlineData("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT")]
    [InlineData("EventPipeConfig")]
    public void Conflict_OtherVariables_AreNone(string name) =>
        Assert.Null(GcTrace.Conflict([new(name, "1")]));

    [Fact]
    public void Conflict_NoVariables_IsNone() => Assert.Null(GcTrace.Conflict([]));

    [Fact]
    public void Conflict_Several_IsTheFirst() =>
        Assert.Equal("DOTNET_EventPipeConfig", GcTrace.Conflict([new("A", "1"), new("DOTNET_EventPipeConfig", "x"), new("MONO_DIAGNOSTICS", "y")]));

    // Analyze

    [Fact]
    public void Analyze_OneCollection_IsOnePauseFrom6To11()
    {
        var result = GcTrace.Analyze(Trace(Rows([.. Collection().Select(p => (2_000 + p.Offset, p.Phase))])));

        var pause = Assert.Single(result.Pauses);
        Assert.Equal(new GcTrace.Pause(1.0, 1.0, 1, true, true), pause);
        Assert.Equal(0, result.Unfinished);
    }

    [Fact]
    public void Analyze_StartAndEnd_SetTheirOwnFlags()
    {
        var rows = Rows([.. Collection(start: true, end: false).Select(p => (2_000 + p.Offset, p.Phase)),
                         .. Collection(start: false, end: true).Select(p => (5_000 + p.Offset, p.Phase)),
                         .. Collection(start: false, end: false).Select(p => (8_000 + p.Offset, p.Phase))]);

        var result = GcTrace.Analyze(Trace(rows));

        Assert.Equal([(true, false), (false, true), (false, false)], result.Pauses.Select(p => (p.CollectionStart, p.CollectionEnd)));
    }

    [Fact]
    public void Analyze_PauseTimes_AreMillisecondsRoundedTo4Places()
    {
        // 6 at 1000 + 1234.56789 µs is not representable in whole ticks; use a 3 MHz clock instead
        var data = new NetTraceBuilder().Trace(syncTicks: 0, frequency: 3_000_000).MetadataBlock(true, NetTraceBuilder.GcMeta())
            .EventBlock(true, [Gc(1, 1, PreStop), Gc(2, 3_001, PostStartUnlocked)]).ToArray();

        var pause = Assert.Single(GcTrace.Analyze(NetTrace.Read(data)).Pauses);

        // start 1/3 µs = 0.000333.. ms → 0.0003; length 1000 µs = 1 ms
        Assert.Equal(0.0003, pause.StartMs);
        Assert.Equal(1.0, pause.PauseMs);
    }

    [Fact]
    public void Analyze_Generation_IsThePreStopEventsUnlessStartGivesOne()
    {
        var rows = new[]
        {
            Gc(1, 2_000, PreStop, generation: 0), Gc(2, 2_500, PostStartUnlocked, generation: 9),
            Gc(3, 3_000, PreStop, generation: 0), Gc(4, 3_400, Start, generation: 1), Gc(5, 3_500, PostStartUnlocked, generation: 9),
        };

        var result = GcTrace.Analyze(Trace(rows));

        Assert.Equal([0, 1], result.Pauses.Select(p => p.Generation));
    }

    [Fact]
    public void Analyze_EventsUnsortedAcrossThreads_AreTakenInTimeOrder()
    {
        // thread 78's block holds the 11 that ends thread 77's pause, written first; a file-order pairing finds no pause
        var data = new NetTraceBuilder().Trace(syncTicks: 1_000).MetadataBlock(true, NetTraceBuilder.GcMeta())
            .EventBlock(true, [Gc(1, 3_000, PostStartUnlocked, thread: 78), Gc(2, 9_000, PostStartUnlocked, thread: 78)])
            .EventBlock(true, [Gc(1, 2_000, PreStop, thread: 77), Gc(2, 8_000, PreStop, thread: 77)])
            .ToArray();

        var result = GcTrace.Analyze(NetTrace.Read(data));

        Assert.Equal([(1.0, 1.0), (7.0, 1.0)], result.Pauses.Select(p => (p.StartMs, p.PauseMs)));
        Assert.Equal(0, result.Unfinished);
    }

    [Fact]
    public void Analyze_PreStopWithoutPostStart_IsUnfinished()
    {
        var result = GcTrace.Analyze(Trace(Rows((2_000, PreStop), (2_500, PreStopLocked))));

        Assert.Empty(result.Pauses);
        Assert.Equal(1, result.Unfinished);
    }

    [Fact]
    public void Analyze_TwoPreStopsInARow_CountTheFirstAsUnfinishedAndPairTheSecond()
    {
        var result = GcTrace.Analyze(Trace(Rows((2_000, PreStop), (3_000, PreStop), (3_500, PostStartUnlocked))));

        Assert.Equal((2.0, 0.5), (Assert.Single(result.Pauses).StartMs, result.Pauses[0].PauseMs));
        Assert.Equal(1, result.Unfinished);
    }

    [Fact]
    public void Analyze_PostStartWithoutPreStop_IsIgnored()
    {
        // a trace that began inside a pause
        var result = GcTrace.Analyze(Trace(Rows((2_000, Start), (2_100, PostStartUnlocked), (3_000, PreStop), (3_200, PostStartUnlocked))));

        var pause = Assert.Single(result.Pauses);
        Assert.Equal((2.0, 0.2, false), (pause.StartMs, pause.PauseMs, pause.CollectionStart));
        Assert.Equal(0, result.Unfinished);
    }

    [Fact]
    public void Analyze_OtherPhasesAlone_MakeNoPause() =>
        Assert.Empty(GcTrace.Analyze(Trace(Rows((2_000, PreStopLocked), (2_100, PostStop), (2_200, PreStart), (2_300, PostStart)))).Pauses);

    [Fact]
    public void Analyze_EventsOfOtherProvidersOrIds_AreIgnored()
    {
        // metadata 2 is event 38 of another provider
        var rows = new[] { new Row(2, 1, 77, 2_000, NetTraceBuilder.GcPayload(PreStop)), new Row(2, 2, 77, 2_500, NetTraceBuilder.GcPayload(PostStartUnlocked)) };

        Assert.Empty(GcTrace.Analyze(Trace(rows)).Pauses);
    }

    [Fact]
    public void Analyze_ShortPayloads_AreIgnored()
    {
        var rows = new[] { new Row(1, 1, 77, 2_000, [PreStop, 1, 0, 0]), Gc(2, 2_100, PreStop), new Row(1, 3, 77, 2_200, [PostStartUnlocked]), Gc(4, 2_300, PostStartUnlocked) };

        var pause = Assert.Single(GcTrace.Analyze(Trace(rows)).Pauses);

        Assert.Equal((1.1, 0.2), (pause.StartMs, pause.PauseMs));
    }

    [Fact]
    public void Analyze_NoEvents_IsEmpty()
    {
        var result = GcTrace.Analyze(Trace());

        Assert.Empty(result.Pauses);
        Assert.Equal(0, result.Unfinished);
    }

    // Summarize: the sorted value at floor(n·p/100)

    [Fact]
    public void Summarize_NoPauses_IsAllZero() =>
        Assert.Equal(new GcTrace.Summary(0, 0, 0, 0, 0, 0, 0), GcTrace.Summarize([]));

    [Fact]
    public void Summarize_OnePause_IsThatPauseEverywhere() =>
        Assert.Equal(new GcTrace.Summary(1, 2.5, 2.5, 2.5, 2.5, 2.5, 2.5), GcTrace.Summarize([Pause(2.5)]));

    [Fact]
    public void Summarize_OneToHundred_TakesTheValueAtFloorNpOver100()
    {
        // unsorted input: 1..100 ms reversed; index 50 → 51, 90 → 91, 99 → 100
        var s = GcTrace.Summarize([.. Enumerable.Range(1, 100).Reverse().Select(i => Pause(i))]);

        Assert.Equal(new GcTrace.Summary(100, 5050, 50.5, 51, 91, 100, 100), s);
    }

    [Fact]
    public void Summarize_TenPauses_P99IsTheLast()
    {
        // floor(10·99/100) = 9: the largest
        var s = GcTrace.Summarize([.. Enumerable.Range(1, 10).Select(i => Pause(i))]);

        Assert.Equal((6.0, 10.0, 10.0), (s.P50Ms, s.P90Ms, s.P99Ms));
    }

    [Fact]
    public void Summarize_TotalAndMean_AreRounded()
    {
        var s = GcTrace.Summarize([Pause(0.11111), Pause(0.22222), Pause(0.33334)]);

        Assert.Equal((0.667, 0.2222), (s.TotalMs, s.MeanMs));
    }

    private static GcTrace.Pause Pause(double ms) => new(0, ms, 1, true, true);

    // The real trace: TfliteBench --alloc 1, 150 frames, on the Pi (Fixtures/README.md). The figures below were
    // checked with an independent decoder written from the format description, not taken from GcTrace's output.

    [Fact]
    public void Analyze_RealFileModeTrace_Has26PausesTotalling37Point282Ms()
    {
        var trace = NetTrace.Read(NetTraceTests.FileModeFixture());

        var result = GcTrace.Analyze(trace);
        var s = GcTrace.Summarize(result.Pauses);

        Assert.Equal(26, result.Pauses.Count);
        Assert.Equal(0, result.Unfinished);
        Assert.Equal(37.282, s.TotalMs);
        Assert.Equal(2.3157, s.MaxMs);
        Assert.Equal(1.4746, s.P50Ms);
        Assert.Equal(2.3067, s.P90Ms);
        Assert.Equal(2.3157, s.P99Ms);
        Assert.Equal(0.5744, result.Pauses.Min(p => p.PauseMs));
        Assert.All(result.Pauses, p => Assert.Equal(1, p.Generation));
        Assert.Equal(result.Pauses.OrderBy(p => p.StartMs), result.Pauses);
    }

    [Fact]
    public void Analyze_RealFileModeTrace_FirstPausesAreAsRecorded()
    {
        var result = GcTrace.Analyze(NetTrace.Read(NetTraceTests.FileModeFixture()));

        Assert.Equal([new(1240.4909, 1.2373, 1, true, true), new(1349.1366, 1.4746, 1, false, true),
                      new(2555.1454, 0.5937, 1, true, true), new GcTrace.Pause(2557.3642, 2.3157, 1, false, true)],
                     result.Pauses.Take(4));
    }

    // ToDocument and Write

    [Fact]
    public void ToDocument_CarriesTheTraceAndTheSummary()
    {
        var trace = Trace(Rows([.. Collection().Select(p => (2_000 + p.Offset, p.Phase)), (9_000, PreStop)]));
        var result = GcTrace.Analyze(trace);

        var d = GcTrace.ToDocument(trace, result, "App", "pi");

        Assert.Equal(("qclr-gc-trace", 1, "mono", "App", "pi", 4242), (d.Format, d.Version, d.Runtime, d.App, d.Target, d.ProcessId));
        Assert.Equal(trace.SyncTimeUtc, d.StartedUtc);
        Assert.Equal(8.0, d.DurationMs); // the block's last timestamp, 9000, from 1000
        Assert.Same(result.Pauses, d.Pauses);
        Assert.Equal(GcTrace.Summarize(result.Pauses), d.Summary);
        Assert.Equal((0L, false, 1), (d.LostEvents, d.Truncated, d.UnfinishedPauses));
    }

    [Fact]
    public void ToDocument_LostAndTruncated_AreCarried()
    {
        var data = new NetTraceBuilder().Trace().MetadataBlock(true, NetTraceBuilder.GcMeta())
            .EventBlock(true, [Gc(1, 2_000, PreStop), Gc(5, 2_100, PostStartUnlocked)]).ToArray(endTag: false);
        var trace = NetTrace.Read(data);

        var d = GcTrace.ToDocument(trace, GcTrace.Analyze(trace), "App", "");

        Assert.Equal((3L, true), (d.LostEvents, d.Truncated));
    }

    [Fact]
    public void Write_IsCamelCaseJsonWithEveryField()
    {
        using var temp = new TempFolder();
        var path = temp.Combine("new", "folder", "trace.json");
        var trace = Trace(Rows([.. Collection().Select(p => (2_000 + p.Offset, p.Phase))]));

        GcTrace.Write(path, GcTrace.ToDocument(trace, GcTrace.Analyze(trace), "App", "pi"));

        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var root = json.RootElement;
        Assert.Equal(["format", "version", "runtime", "app", "target", "processId", "startedUtc", "durationMs", "pauses", "summary",
                      "lostEvents", "truncated", "unfinishedPauses"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("qclr-gc-trace", root.GetProperty("format").GetString());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("2026-12-14T15:13:16.223Z", root.GetProperty("startedUtc").GetString());
        var pause = Assert.Single(root.GetProperty("pauses").EnumerateArray().ToList());
        Assert.Equal(["startMs", "pauseMs", "generation", "collectionStart", "collectionEnd"], pause.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1.0, pause.GetProperty("pauseMs").GetDouble());
        Assert.True(pause.GetProperty("collectionStart").GetBoolean());
        Assert.Equal(["count", "totalMs", "meanMs", "p50Ms", "p90Ms", "p99Ms", "maxMs"], root.GetProperty("summary").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Write_Twice_ReplacesTheFile()
    {
        using var temp = new TempFolder();
        var path = temp.Combine("trace.json");
        var empty = Trace();
        var one = Trace(Rows((2_000, PreStop), (2_500, PostStartUnlocked)));

        GcTrace.Write(path, GcTrace.ToDocument(one, GcTrace.Analyze(one), "App", ""));
        GcTrace.Write(path, GcTrace.ToDocument(empty, GcTrace.Analyze(empty), "App", ""));

        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(0, json.RootElement.GetProperty("pauses").GetArrayLength());
    }
}
