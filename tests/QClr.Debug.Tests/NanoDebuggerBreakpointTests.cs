namespace QClr.Debug.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;
using static NfFixture;

/// <summary>
/// <see cref="NanoDebugger.SetBreakpoints"/> once the program has loaded (task 0014, "The breakpoint list",
/// "Conditions"): binding through the symbols, moved lines, the refusals, the target's capacity, and the whole list
/// re-sent only when it changes.
/// </summary>
public sealed class NanoDebuggerBreakpointTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    private static readonly BreakpointDef ExceptionDef = BreakpointDef.Event(0x7F00, BreakpointDef.FlagExceptionThrown);

    private const int Capacity = WireClient.MaxBreakpoints - 2;

    private async Task Running()
    {
        await rig.Connect();
        rig.Until("Thread ");
    }

    private IReadOnlyList<DebugBreakpoint> Set(string path, params int[] lines) =>
        rig.Debugger.SetBreakpoints(path, [.. lines.Select(l => (l, (string?)null))]);

    // Lines that bind where they are, to distinct locations
    private static List<int> DistinctLines(int count)
    {
        var lines = Enumerable.Range(1, SourceLines.Length)
                              .Select(l => (Line: l, At: Symbols.Breakpoint(Source, l)))
                              .Where(x => x.At is { } at && at.Line == x.Line)
                              .DistinctBy(x => (x.At!.MethodRow, x.At.NanoIL))
                              .Select(x => x.Line).Take(count).ToList();
        Assert.True(lines.Count == count, $"the fixture has only {lines.Count} lines with their own breakpoint locations");
        return lines;
    }

    [Fact]
    public async Task SetBreakpoints_AfterReady_BindsAndInstallsTheHardBreakpointBeforeTheExceptionDefinition()
    {
        await Running();

        var result = Assert.Single(Set(Source, Marker("break")));

        Assert.Equal((true, Marker("break"), (string?)null), (result.Verified, result.Line, result.Message));
        Assert.Equal([BreakpointDef.Hard(1, Md("Compute"), At(Marker("break")).NanoIL), ExceptionDef], rig.Device.Installed);
    }

    [Fact]
    public async Task SetBreakpoints_LineWithoutAStatement_MovesToTheNextOne()
    {
        await Running();

        var result = Assert.Single(Set(Source, LineOf("// 161 UTF-8 bytes")));

        Assert.Equal((true, LineOf("string accents =")), (result.Verified, result.Line));
    }

    [Fact]
    public async Task SetBreakpoints_ByFileNameFromAnotherFolder_Binds()
    {
        await Running();

        Assert.True(Assert.Single(Set("/home/someone/src/DebugTarget.cs", Marker("thread"))).Verified);
        Assert.Equal(2, rig.Device.Installed.Length);
    }

    [Fact]
    public async Task SetBreakpoints_WithACondition_IsUnverifiedAndNotInstalled()
    {
        await Running();
        var lists = rig.Device.BreakpointLists.Count;

        var result = Assert.Single(rig.Debugger.SetBreakpoints(Source, [(Marker("break"), "i > 3")]));

        Assert.Equal((false, Marker("break"), "conditions aren't supported on nanoCLR"), (result.Verified, result.Line, result.Message));
        Assert.Equal(lists, rig.Device.BreakpointLists.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task SetBreakpoints_BlankCondition_IsNoCondition(string condition)
    {
        await Running();

        Assert.True(Assert.Single(rig.Debugger.SetBreakpoints(Source, [(Marker("break"), condition)])).Verified);
    }

    [Theory]
    [InlineData(@"C:\Projects\qflat\tests\nfdebug\Other.cs", 71)]
    [InlineData(Source, 1)]
    [InlineData(Source, 100000)]
    public async Task SetBreakpoints_NoCodeThere_IsUnverifiedSayingSo(string path, int line)
    {
        await Running();

        var result = Assert.Single(Set(path, line));

        Assert.Equal((false, line, "no code at this line in the app's symbols"), (result.Verified, result.Line, result.Message));
    }

    [Fact]
    public async Task SetBreakpoints_AssemblyNotOnTheDevice_IsUnverifiedNamingIt()
    {
        rig.Device.Assemblies.RemoveAll(a => a.Name == "nfdebug");
        await Running();

        var result = Assert.Single(Set(Source, Marker("break")));

        Assert.Equal((false, "nfdebug isn't loaded"), (result.Verified, result.Message));
    }

    [Fact]
    public async Task SetBreakpoints_TheSameListAgain_IsNotSentAgain()
    {
        await Running();
        Set(Source, Marker("break"), Marker("next"));
        var lists = rig.Device.BreakpointLists.Count;

        var again = Set(Source, Marker("break"), Marker("next"));

        Assert.All(again, b => Assert.True(b.Verified));
        Assert.Equal(lists, rig.Device.BreakpointLists.Count);
    }

    [Fact]
    public async Task SetBreakpoints_Cleared_RemovesTheFilesHardBreakpoints()
    {
        await Running();
        Set(Source, Marker("break"));

        Assert.Empty(Set(Source));

        Assert.Equal([ExceptionDef], rig.Device.Installed);
    }

    [Fact]
    public async Task SetBreakpoints_TwoLinesAtOneLocation_InstallOneHardBreakpoint()
    {
        // a comment line binds to the statement after it
        await Running();

        var results = Set(Source, LineOf("// QCLR-DEBUG markers go on"), Marker("next"));

        Assert.Equal([(true, Marker("next")), (true, Marker("next"))], results.Select(b => (b.Verified, b.Line)));
        Assert.Equal(2, rig.Device.Installed.Length);
    }

    [Fact]
    public async Task SetBreakpoints_TwoPathsForOneDocument_ShareTheLocation()
    {
        await Running();
        Set(Source, Marker("break"));

        Assert.True(Assert.Single(Set("DebugTarget.cs", Marker("break"))).Verified);

        Assert.Equal([BreakpointDef.Hard(1, Md("Compute"), At(Marker("break")).NanoIL), ExceptionDef], rig.Device.Installed);
    }

    [Fact]
    public async Task SetBreakpoints_KeepsOtherFilesBreakpoints()
    {
        await Running();
        Set("DebugTarget.cs", Marker("thread"));

        Set(Source, Marker("break"));

        Assert.Equal(3, rig.Device.Installed.Length);
        Assert.Contains(BreakpointDef.Hard(1, Md("Work"), At(Marker("thread")).NanoIL), rig.Device.Installed);
        Assert.Contains(BreakpointDef.Hard(2, Md("Compute"), At(Marker("break")).NanoIL), rig.Device.Installed);
    }

    [Fact]
    public async Task SetBreakpoints_PastTheTargetsCapacity_AreUnverifiedSayingSo()
    {
        await Running();
        var lines = DistinctLines(Capacity + 1);

        var results = Set(Source, [.. lines]);

        Assert.All(results.Take(Capacity), b => Assert.True(b.Verified));
        var over = results[^1];
        Assert.Equal((false, lines[^1], $"nanoCLR takes {Capacity} breakpoints at most"), (over.Verified, over.Line, over.Message));
        Assert.Equal(Capacity + 1, rig.Device.Installed.Length);
        Assert.True(rig.Device.Installed.Length <= WireClient.MaxBreakpoints);
    }

    [Fact]
    public async Task SetBreakpoints_CapacityCountsOtherFiles()
    {
        await Running();
        var lines = DistinctLines(Capacity + 1);
        Set("DebugTarget.cs", [.. lines.Take(Capacity)]);

        var result = Assert.Single(Set(Source, lines[^1]));

        Assert.False(result.Verified);
        // a location another file already has costs nothing
        Assert.True(Assert.Single(Set(Source, lines[0])).Verified);
    }

    [Fact]
    public async Task SetBreakpoints_FreeingRoom_RebindsAFileRefusedForCapacityAndReportsIt()
    {
        await Running();
        var lines = DistinctLines(Capacity + 1);
        Set("DebugTarget.cs", [.. lines.Take(Capacity)]);
        IReadOnlyList<(int Line, string? Condition)> refused = [(lines[^1], null)];
        Assert.False(Assert.Single(rig.Debugger.SetBreakpoints(Source, refused)).Verified);
        Assert.Empty(rig.Changed);

        Set("DebugTarget.cs", [.. lines.Take(Capacity - 1)]);

        Assert.Equal($"BreakpointsChanged {Source}", rig.Next());
        var (path, forLines, results) = Assert.Single(rig.Changed);
        Assert.Equal(Source, path);
        Assert.Same(refused, forLines);
        Assert.Equal((true, lines[^1]), (Assert.Single(results).Verified, results[0].Line));
        Assert.Equal(Capacity + 1, rig.Device.Installed.Length);
        Assert.Contains(BreakpointDef.Hard((ushort)Capacity, Wire.Index(NfAsm, At(lines[^1]).MethodRow), At(lines[^1]).NanoIL), rig.Device.Installed);
    }

    [Fact]
    public async Task SetBreakpoints_FreeingRoom_LeavesFilesThatWerentRefusedAlone()
    {
        await Running();
        var lines = DistinctLines(Capacity + 1);
        Set("/home/u/DebugTarget.cs", lines[^1]);
        Set("DebugTarget.cs", [.. lines.Take(Capacity - 1)]);

        Set("DebugTarget.cs", lines[0]);

        rig.AssertQuiet();
        Assert.Empty(rig.Changed);
    }

    [Fact]
    public async Task SetBreakpoints_EachCall_AnswersWithNewIds()
    {
        await Running();

        var first = Set(Source, Marker("break"));
        var second = Set(Source, Marker("break"));

        Assert.NotEqual(first[0].Id, second[0].Id);
    }
}
