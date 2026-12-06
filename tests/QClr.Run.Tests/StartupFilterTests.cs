namespace QClr.Run.Tests;

using System.Collections.Generic;
using System.Linq;
using Xunit;

/// <summary>
/// Transcripts are built from the posix runner's own print statements (ext/nf-interpreter, targets/posix/nanoCLR:
/// main.cpp's banner and "Loaded:" lines, nanoCLR_native_posix.cpp's "Loading nanoCLR", CLRStartup.cpp's phases, and
/// src/CLR/Core/TypeSystem.cpp's assembly dump), with CLR_Debug::Printf's \r\n endings; the spike's README holds no
/// captured transcript.
/// </summary>
public sealed class StartupFilterTests
{
    // A non-BUILD_RTM runner with assembly-overhead tracing: everything up to "Ready." is startup output
    private static readonly string[] nonRtmStartup =
    [
        ".NET nanoFramework nanoCLR QNX x86_64 v1.0.0.0",
        "Copyright (c) .NET Foundation and Contributors",
        "",
        "Loaded: /data/var/tmp/qclr/apps/Ticker-nanoclr/mscorlib.pe",
        "Loaded: /data/var/tmp/qclr/apps/Ticker-nanoclr/Ticker.pe",
        "",
        "\r",
        "Loading nanoCLR v1.17.11.0\r",
        "...\r",
        "Created EE.\r",
        "Started Hardware.\r",
        "Loading Assemblies.\r",
        "   Assembly: mscorlib (1.17.11.0)   (21540 RAM - 103232 ROM - 54436 METADATA)\r",
        "\r",
        "   AssemblyRef     =      0 bytes (    0 elements)\r",
        "   TypeRef         =      0 bytes (    0 elements)\r",
        "   MethodDef       =  11232 bytes ( 1404 elements)\r",
        "   StaticFields    =    120 bytes (   10 elements)\r",
        "\r",
        "   Resources Files =      0 bytes (    0 elements)\r",
        "   Resources Data  =      0 bytes\r",
        "   ByteCode        =  45012 bytes\r",
        "\r",
        "\r",
        "   Assembly: Ticker (1.0.0.0)  ",
        "Loading Deployment Assemblies.\r",
        "Resolving.\r",
        "\r",
        "Total: (13692 RAM - 104544 ROM - 54990 METADATA)\r",
        "\r",
        "Ready.\r",
    ];

    // BUILD_RTM: no Ready., no assembly dump; the posix host still prints its banner and Loaded: lines
    private static readonly string[] rtmStartup =
    [
        ".NET nanoFramework nanoCLR QNX aarch64 v1.0.0.0",
        "Copyright (c) .NET Foundation and Contributors",
        "",
        "Loaded: /tmp/qclr/apps/Ticker-nanoclr/mscorlib.pe",
        "Loaded: /tmp/qclr/apps/Ticker-nanoclr/Ticker.pe",
        "",
        "\r",
        "Loading nanoCLR v1.17.11.0\r",
        "...\r",
    ];

    private static List<string> Run(StartupFilter filter, IEnumerable<string> lines) =>
        [.. lines.SelectMany(filter.Push).ToList(), .. filter.End()];

    private static List<string> Run(IEnumerable<string> lines) => Run(new StartupFilter(), lines);

    [Fact]
    public void NonRtmTranscript_DropsEverythingUpToReady_AndTheTrailingDoneExiting()
    {
        var output = Run([.. nonRtmStartup, "tick 1\r", "tick 2\r", "Done.\r", "Exiting.\r"]);

        Assert.Equal(["tick 1", "tick 2"], output);
    }

    [Fact]
    public void RtmTranscript_WithoutReady_DropsTheBannerAndLoadedLines()
    {
        var output = Run([.. rtmStartup, "tick 1", "tick 2"]);

        Assert.Equal(["tick 1", "tick 2"], output);
    }

    [Fact]
    public void FirstProgramLine_EndsTheFilter_SoLaterStartupLookalikesAreKept()
    {
        var output = Run([.. nonRtmStartup, "hello", "", "Ready.", "Loaded: x", "...", "   Assembly: x"]);

        Assert.Equal(["hello", "", "Ready.", "Loaded: x", "...", "   Assembly: x"], output);
    }

    [Fact]
    public void EarlyExit_BeforeAnyProgramLine_KeepsEverything()
    {
        var startup = nonRtmStartup[..12];

        var output = Run(startup);

        Assert.Equal(startup.Select(l => l.TrimEnd('\r')), output);
    }

    [Fact]
    public void SilentProgram_PrintsNothing()
    {
        // "Done." isn't startup output, so it ends the filter; then it and "Exiting." are the trailing pair
        Assert.Empty(Run([.. nonRtmStartup, "Done.\r", "Exiting.\r"]));
    }

    [Fact]
    public void RunnerErrorAfterStartup_IsShown()
    {
        Assert.Equal(["Error: 80000000", "Exiting."], Run([.. nonRtmStartup[..^3], "Error: 80000000\r", "Exiting.\r"]));
    }

    [Fact]
    public void NoOutputAtAll_PrintsNothing() => Assert.Empty(Run([]));

    [Fact]
    public void StartupLinesAreHeldBack_UntilTheFirstProgramLine()
    {
        var filter = new StartupFilter();

        Assert.All(nonRtmStartup, l => Assert.Empty(filter.Push(l)));
        Assert.Equal(["first"], filter.Push("first\r"));
    }

    [Fact]
    public void ProgramLines_AreReturnedAsTheyArrive()
    {
        var filter = new StartupFilter();
        foreach (var l in nonRtmStartup) filter.Push(l);

        Assert.Equal(["a"], filter.Push("a"));
        Assert.Equal(["b"], filter.Push("b"));
    }

    [Fact]
    public void DoneMidRun_IsKept()
    {
        var output = Run([.. nonRtmStartup, "working", "Done.", "still going", "Done.\r", "Exiting.\r"]);

        Assert.Equal(["working", "Done.", "still going"], output);
    }

    [Fact]
    public void DoneExitingMidRun_IsKept()
    {
        var output = Run([.. nonRtmStartup, "a", "Done.", "Exiting.", "b"]);

        Assert.Equal(["a", "Done.", "Exiting.", "b"], output);
    }

    [Fact]
    public void TrailingDoneAlone_IsKept()
    {
        Assert.Equal(["a", "Done."], Run([.. nonRtmStartup, "a", "Done."]));
    }

    [Fact]
    public void TrailingExitingWithoutDone_IsKept()
    {
        Assert.Equal(["a", "Exiting."], Run([.. nonRtmStartup, "a", "Exiting."]));
    }

    [Fact]
    public void TrailingExitingDone_InTheOtherOrder_IsKept()
    {
        Assert.Equal(["a", "Exiting.", "Done."], Run([.. nonRtmStartup, "a", "Exiting.", "Done."]));
    }

    [Fact]
    public void RepeatedDone_OnlyTheLastPairIsDropped()
    {
        Assert.Equal(["a", "Done."], Run([.. nonRtmStartup, "a", "Done.", "Done.", "Exiting."]));
    }

    [Fact]
    public void DoneIsHeldUntilTheNextLineOrTheEnd()
    {
        var filter = new StartupFilter();
        filter.Push("a");

        Assert.Empty(filter.Push("Done.\r"));
        Assert.Equal(["Done.", "b"], filter.Push("b"));
    }

    [Fact]
    public void DoneExiting_ArePrintedIfMoreOutputFollows()
    {
        var filter = new StartupFilter();
        filter.Push("a");
        filter.Push("Done.");

        Assert.Empty(filter.Push("Exiting."));
        Assert.Equal(["Done.", "Exiting.", "late"], filter.Push("late"));
        Assert.Empty(filter.End());
    }

    [Theory]
    [InlineData("x\r", "x")]
    [InlineData("x\r\r", "x")]
    [InlineData("\r", "")]
    [InlineData("a\rb", "a\rb")]
    public void TrailingCarriageReturns_AreTrimmed(string line, string expected)
    {
        var filter = new StartupFilter();
        filter.Push("first");

        Assert.Equal([expected], filter.Push(line));
    }

    [Fact]
    public void LeadingProgramLine_IsPrintedWithNoStartupOutput()
    {
        Assert.Equal(["hi", "there"], Run(["hi", "there"]));
    }

    // A debug run (task 0014): the transport's lines (WireProtocol_HAL_Interface.cpp, printf with \n) and Debugger.cpp's
    // discovery loop (CLR_Debug::Printf with \r\n) come before the program's first line

    private const string Listening = "Debugger listening on 127.0.0.1:40123 (token required)";

    private static readonly string[] debugLines =
    [
        Listening, "Debugger connected.", "Debugger disconnected.", "Debugger found. Resuming boot sequence.", "No debugger found...",
    ];

    // The banner and Loaded: lines, the listening line, then the startup dump with a client attaching before Ready.
    private static readonly string[] debugStartup =
    [
        .. nonRtmStartup[..6], Listening, .. nonRtmStartup[6..^1], "No debugger found...\r", "Debugger connected.",
        "Debugger found. Resuming boot sequence.\r", "Ready.\r",
    ];

    [Fact]
    public void DebugTranscript_HidesTheDebuggerLinesBeforeTheProgram()
    {
        var output = Run([.. debugStartup, "tick 1\r", "Done.\r", "Exiting.\r"]);

        Assert.Equal(["tick 1"], output);
    }

    [Fact]
    public void ListeningLine_DoesNotEndTheFilter_SoTheRestOfTheDumpIsHidden()
    {
        var output = Run([.. rtmStartup[..6], Listening, .. rtmStartup[6..], "tick"]);

        Assert.Equal(["tick"], output);
    }

    [Theory]
    [InlineData(Listening)]
    [InlineData("Debugger listening on /tmp/qclr/nanoclr.sock")]
    [InlineData("Debugger connected.")]
    [InlineData("Debugger connected.\r")]
    [InlineData("Debugger disconnected.")]
    [InlineData("Debugger found. Resuming boot sequence.\r")]
    [InlineData("No debugger found...\r")]
    public void DebuggerLine_BeforeTheProgram_IsHidden(string line)
    {
        var filter = new StartupFilter();

        Assert.Empty(filter.Push(line));
        Assert.Equal(["first"], filter.Push("first"));
    }

    [Fact]
    public void DebuggerLines_AfterTheFirstProgramLine_AreShown()
    {
        var output = Run([.. debugStartup, "hello", .. debugLines, "bye"]);

        Assert.Equal(["hello", .. debugLines, "bye"], output);
    }

    [Fact]
    public void DebuggerDisconnectedAtTheEnd_IsShownBeforeTheTrailingPairIsDropped()
    {
        var output = Run([.. debugStartup, "hello", "Debugger disconnected.", "Done.\r", "Exiting.\r"]);

        Assert.Equal(["hello", "Debugger disconnected."], output);
    }

    [Fact]
    public void DebugRunEndingBeforeTheProgram_ShowsEverything()
    {
        // e.g. --debug-attach-timeout ran out: the runner's own lines are all there is to see
        string[] lines = [.. nonRtmStartup[..6], Listening, "No debugger found...\r"];

        Assert.Equal(lines.Select(l => l.TrimEnd('\r')), Run(lines));
    }

    [Theory]
    [InlineData("Debugger connected")]
    [InlineData("Debugger connected. Hello")]
    [InlineData("Debugger found.")]
    [InlineData("No debugger found.")]
    [InlineData("Debugger listening")]
    [InlineData("debugger connected.")]
    [InlineData("Debugger reconnected.")]
    public void LinesThatOnlyResembleDebuggerLines_EndTheFilter(string line)
    {
        Assert.Equal([line, "next"], Run([.. debugStartup, line, "next"]));
    }

    [Theory]
    [InlineData("Ready")]
    [InlineData("Ready. go")]
    [InlineData("Loading things")]
    [InlineData("Total: 5")]
    [InlineData("count = 5 items")]
    [InlineData("Copyright2026")]
    public void LinesThatOnlyResembleStartupOutput_EndTheFilter(string line)
    {
        Assert.Equal([line, "next"], Run([.. nonRtmStartup, line, "next"]));
    }
}
