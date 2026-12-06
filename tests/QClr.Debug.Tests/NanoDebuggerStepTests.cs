namespace QClr.Debug.Tests;

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;
using static NfFixture;

/// <summary>
/// <see cref="NanoDebugger"/>'s line steps against <see cref="FakeNanoDevice"/> (task 0014, "Stepping", "Just My Code"):
/// the device step each one arms (Visual Studio's flag sets, the frame's depth and the line's IL range), and what it does
/// where the device step lands: stop, step on, step out, or end with the thread.
/// </summary>
public sealed class NanoDebuggerStepTests : IDisposable
{
    private readonly NanoRig rig = new();

    public void Dispose() => rig.Dispose();

    private const uint Pid = NanoRig.MainPid;

    private const ushort Always = BreakpointDef.FlagStepOut | BreakpointDef.FlagExceptionCaught | BreakpointDef.FlagThreadTerminated;

    private static readonly WireFrame CorlibFrame = new(Wire.Index(CorAsm, 7), 12);

    private static WireFrame Break => FrameAt(Marker("break"));

    private static WireFrame NextLine => FrameAt(Marker("next"));

    // The "break" line's range in Compute
    private static (uint Start, uint End) BreakRange => Symbols.LineRange(Assembly, Row("Compute"), Break.IP)!.Value;

    // Inside the "next" line's statement, not at a sequence point
    private static WireFrame MidNextLine
    {
        get
        {
            var (start, end) = Symbols.LineRange(Assembly, Row("Compute"), NextLine.IP)!.Value;
            Assert.True(end - start > 1, "the next line spans several IL bytes");
            return NextLine with { IP = start + 1 };
        }
    }

    // Connected and stopped at the "break" line (Main calling Compute): the stopped thread's id
    private async Task<int> StoppedAtBreak(bool justMyCode = true)
    {
        await rig.Connect(justMyCode);
        rig.Until("Thread ");
        return rig.StopAt(Pid, MainCallingCompute, Break);
    }

    // The step definition the backend installs for its next device step (the latest list's, which must have one)
    private BreakpointDef ArmedStep(int lists)
    {
        var list = rig.Device.WaitForBreakpointList(lists);
        return Assert.Single(list, d => d.Id == 0x7F01);
    }

    // The device step lands at the top of stack on Pid
    private void Land(ushort flags, params WireFrame[] stack)
    {
        rig.Device.Stacks[Pid] = stack;
        rig.Device.Hit(new BreakpointDef(0x7F01, flags, (int)Pid, (uint)(stack.Length - 1), 0, 0, stack[^1].Md, stack[^1].IP, 0, 0));
    }

    private static ushort Flags(ushort kind, bool jmc) => (ushort)(kind | Always | (jmc ? BreakpointDef.FlagStepJmc : 0));

    // --- the step definitions

    [Fact]
    public async Task Next_ArmsAStepOverOfTheLinesRangeAtTheFramesDepth_AndResumes()
    {
        var thread = await StoppedAtBreak();
        var lists = rig.Device.BreakpointLists.Count;

        rig.Debugger.Next(thread);

        var step = ArmedStep(lists + 1);
        Assert.Equal(new BreakpointDef(0x7F01, Flags(BreakpointDef.FlagStepOver, jmc: true), (int)Pid, 1, BreakRange.Start, BreakRange.End,
                                       Break.Md, Break.IP, 0, 0), step);
        rig.Device.WaitForResumes(2);
        // the exception definition stays
        Assert.Contains(BreakpointDef.Event(0x7F00, BreakpointDef.FlagExceptionThrown), rig.Device.Installed);
    }

    [Fact]
    public async Task StepIn_ArmsStepInAndStepOver()
    {
        var thread = await StoppedAtBreak();
        var lists = rig.Device.BreakpointLists.Count;

        rig.Debugger.StepIn(thread);

        var step = ArmedStep(lists + 1);
        Assert.Equal(Flags(BreakpointDef.FlagStepIn | BreakpointDef.FlagStepOver, jmc: true), step.Flags);
        Assert.Equal((BreakRange.Start, BreakRange.End, 1u), (step.IPStart, step.IPEnd, step.Depth));
    }

    [Fact]
    public async Task StepOut_ArmsAStepOutWithoutARange()
    {
        var thread = await StoppedAtBreak();
        var lists = rig.Device.BreakpointLists.Count;

        rig.Debugger.StepOut(thread);

        var step = ArmedStep(lists + 1);
        Assert.Equal(Flags(0, jmc: true), step.Flags);
        Assert.Equal((0u, 0u, 1u, (int)Pid), (step.IPStart, step.IPEnd, step.Depth, step.Pid));
    }

    [Theory]
    [InlineData("next", BreakpointDef.FlagStepOver)]
    [InlineData("stepIn", BreakpointDef.FlagStepIn | BreakpointDef.FlagStepOver)]
    [InlineData("stepOut", 0)]
    public async Task Steps_WithoutJustMyCode_NeverAddStepJmc(string kind, ushort flags)
    {
        var thread = await StoppedAtBreak(justMyCode: false);
        var lists = rig.Device.BreakpointLists.Count;

        Action<int> step = kind switch { "next" => rig.Debugger.Next, "stepIn" => rig.Debugger.StepIn, _ => rig.Debugger.StepOut };
        step(thread);

        Assert.Equal(Flags(flags, jmc: false), ArmedStep(lists + 1).Flags);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Next_InAFrameWithoutLines_StepsOut(bool justMyCode)
    {
        // JMC: a step out always carries STEP_JMC
        await rig.Connect(justMyCode);
        rig.Until("Thread ");
        var thread = rig.StopAt(Pid, MainCallingCompute, Break with { IP = Break.IP + 1 }, CorlibFrame);
        var lists = rig.Device.BreakpointLists.Count;

        rig.Debugger.Next(thread);

        var step = ArmedStep(lists + 1);
        Assert.Equal(Flags(0, justMyCode), step.Flags);
        Assert.Equal((0u, 0u, 2u, CorlibFrame.Md), (step.IPStart, step.IPEnd, step.Depth, step.Md));
    }

    [Fact]
    public async Task Next_AssemblyTheDeviceDidntMarkAsTheUsers_HasNoStepJmc()
    {
        rig.Device.RefuseJmc = true;
        var thread = await StoppedAtBreak();
        var lists = rig.Device.BreakpointLists.Count;

        rig.Debugger.Next(thread);

        Assert.Equal(Flags(BreakpointDef.FlagStepOver, jmc: false), ArmedStep(lists + 1).Flags);
    }

    [Fact]
    public async Task StepOut_JustMyCodeWithNoUserCodeMarked_HasNoStepJmc()
    {
        // a JMC step out with no user code would never stop
        rig.Device.RefuseJmc = true;
        var thread = await StoppedAtBreak(justMyCode: true);
        var lists = rig.Device.BreakpointLists.Count;

        rig.Debugger.StepOut(thread);

        Assert.Equal(Flags(0, jmc: false), ArmedStep(lists + 1).Flags);
    }

    [Theory]
    [InlineData("next")]
    [InlineData("stepIn")]
    [InlineData("stepOut")]
    public async Task Steps_JustMyCodeWithoutTheAppsPdb_HaveNoStepJmc(string kind)
    {
        // no .pdb: no assembly has lines, so none is marked as the user's
        using var folder = new TempFolder();
        CopyAs(folder.Path, "nfdebug", withPdb: false);
        using var r = new NanoRig([folder.Path]);
        await r.Connect(justMyCode: true);
        r.Until("Thread ");
        var thread = r.StopAt(Pid, MainCallingCompute, Break);
        var lists = r.Device.BreakpointLists.Count;

        Action<int> step = kind switch { "next" => r.Debugger.Next, "stepIn" => r.Debugger.StepIn, _ => r.Debugger.StepOut };
        step(thread);

        Assert.Empty(r.Device.Jmc);
        var armed = Assert.Single(r.Device.WaitForBreakpointList(lists + 1), d => d.Id == 0x7F01);
        // without lines every step is a step out
        Assert.Equal(Flags(0, jmc: false), armed.Flags);
    }

    [Fact]
    public async Task Next_ThreadWithoutFrames_JustResumes()
    {
        var thread = await StoppedAtBreak();
        var lists = rig.Device.BreakpointLists.Count;
        rig.Device.Stacks.TryRemove(Pid, out _);

        rig.Debugger.Next(thread);

        rig.Device.WaitForResumes(2);
        Assert.Equal(lists, rig.Device.BreakpointLists.Count);
        Assert.DoesNotContain(rig.Device.Installed, d => d.Id == 0x7F01);
    }

    // --- where the device step lands

    [Fact]
    public async Task Next_LandingAtTheNextLinesStart_IsAStepStop()
    {
        var thread = await StoppedAtBreak();
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);

        Land(BreakpointDef.FlagStepOver, MainCallingCompute, NextLine);

        Assert.Equal($"Stopped {thread} step", rig.Next());
        Assert.Equal(Marker("next"), rig.Debugger.StackTrace(thread, 0, 1, out _).Single().Line);
    }

    [Fact]
    public async Task StepStop_ThenContinue_RemovesTheStepDefinition()
    {
        var thread = await StoppedAtBreak();
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);
        Land(BreakpointDef.FlagStepOver, MainCallingCompute, NextLine);
        rig.Until("Stopped ");
        var lists = rig.Device.BreakpointLists.Count;

        rig.Debugger.Continue();

        Assert.DoesNotContain(rig.Device.WaitForBreakpointList(lists + 1), d => d.Id == 0x7F01);
        rig.Device.WaitForResumes(3);
    }

    [Fact]
    public async Task Next_LandingMidLine_StepsOnWithThatLinesRange_ThenStopsAtAStatementsStart()
    {
        var thread = await StoppedAtBreak();
        var lists = rig.Device.BreakpointLists.Count;
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);

        Land(BreakpointDef.FlagStepOver, MainCallingCompute, MidNextLine);

        var again = ArmedStep(lists + 2);
        var range = Symbols.LineRange(Assembly, Row("Compute"), MidNextLine.IP)!.Value;
        Assert.Equal((Flags(BreakpointDef.FlagStepOver, jmc: true), range.Start, range.End, 1u, MidNextLine.IP),
                     (again.Flags, again.IPStart, again.IPEnd, again.Depth, again.IP));
        rig.Device.WaitForResumes(3);
        rig.AssertQuiet();

        Land(BreakpointDef.FlagStepOver, MainCallingCompute, FrameAt(LineOf("return answer;")));

        Assert.Equal($"Stopped {thread} step", rig.Next());
    }

    [Fact]
    public async Task Next_LandingOnTheSameLineInTheSameFrame_StepsAgain()
    {
        // a loop on one line comes back to its start
        var thread = await StoppedAtBreak();
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);

        Land(BreakpointDef.FlagStepOver, MainCallingCompute, Break);

        rig.Device.WaitForResumes(3);
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Next_LandingOnTheSameLineInAnotherFrame_Stops()
    {
        // recursion: the same method and line one frame deeper is a new place
        var thread = await StoppedAtBreak();
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);

        Land(BreakpointDef.FlagStepOver, MainCallingCompute, Break with { IP = Break.IP + 1 }, Break);

        Assert.Equal($"Stopped {thread} step", rig.Next());
    }

    [Fact]
    public async Task Next_LandingAtAHiddenPoint_StepsAgain()
    {
        var hidden = new[] { "Main", "Compute", "Steps", "SumOf", "Lambdas", "Work" }
            .SelectMany(n => Method(n).Points.Where(p => p.IsHidden && !Method(n).Points.Any(v => !v.IsHidden && v.NanoIL == p.NanoIL))
                                     .Select(p => new WireFrame(Md(n), p.NanoIL))).FirstOrDefault();
        if (hidden == default) Assert.Skip("the fixture has no hidden sequence point");
        var thread = await StoppedAtBreak();
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);

        Land(BreakpointDef.FlagStepOver, MainCallingCompute, hidden);

        rig.Device.WaitForResumes(3);
        rig.AssertQuiet();
    }

    // A copy of the fixture in folder whose pdbx ILMap maps a method's hidden sequence point and the visible point after
    // it to one nanoCLR offset (the fixture's own build has no such pair): (method row, that offset), or null if no method
    // has a hidden point followed by a visible one
    private static (int Row, uint NanoIL)? WriteSharedOffsetFixture(string folder)
    {
        foreach (var file in new[] { "nfdebug.dll", "nfdebug.pdb" })
            File.Copy(Path.Combine(Folder, file), Path.Combine(folder, file));
        var pdbx = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "nfdebug.pdbx")))!;
        using var provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(Path.Combine(Folder, "nfdebug.pdb")));
        var pdb = provider.GetMetadataReader();
        static int Hex(JsonNode? n) => int.Parse((string)n!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        foreach (var method in pdbx["Assembly"]!["Classes"]!.AsArray().SelectMany(c => c!["Methods"]!.AsArray()))
        {
            var clr = Hex(method!["Token"]!["CLR"]);
            var points = pdb.GetMethodDebugInformation(MetadataTokens.MethodDebugInformationHandle(clr & 0xFFFFFF)).GetSequencePoints().ToList();
            var pair = Enumerable.Range(0, Math.Max(0, points.Count - 1))
                                 .Where(i => points[i].IsHidden && !points[i + 1].IsHidden && points[i + 1].Offset > points[i].Offset)
                                 .Select(i => (Hidden: (uint)points[i].Offset, Visible: (uint)points[i + 1].Offset)).FirstOrDefault();
            if (pair == default) continue;
            var ilMap = method["ILMap"]!.AsArray();
            var shared = NanoSymbols.NanoOffset([.. ilMap.Select(e => ((uint)Hex(e!["Token"]!["CLR"]), (uint)Hex(e["Token"]!["NanoCLR"])))], pair.Hidden);
            ilMap.Add(new JsonObject { ["Token"] = new JsonObject { ["CLR"] = pair.Visible.ToString("X8"), ["NanoCLR"] = shared.ToString("X8") } });
            File.WriteAllText(Path.Combine(folder, "nfdebug.pdbx"), pdbx.ToJsonString());
            return (Hex(method["Token"]!["NanoCLR"]) & 0xFFFF, shared);
        }
        return null;
    }

    [Fact]
    public async Task Next_LandingWhereAHiddenAndAVisiblePointShareTheOffset_StopsAtTheVisibleStatement()
    {
        using var folder = new TempFolder();
        if (WriteSharedOffsetFixture(folder.Path) is not { } found) { Assert.Skip("no method has a hidden point before a visible one"); return; }
        var (row, shared) = found;
        var points = NanoSymbols.Load([folder.Path]).Method(Assembly, row)!.Points.Where(p => p.NanoIL == shared).ToList();
        Assert.True(points.Any(p => p.IsHidden) && points.Any(p => !p.IsHidden), "the pdbx edit gave the offset both points");
        Assert.True(points[0].IsHidden, "the hidden point comes first, as the old lookup took it");
        using var r = new NanoRig([folder.Path]);
        await r.Connect();
        r.Until("Thread ");
        var thread = r.StopAt(Pid, MainCallingCompute, Break);
        r.Debugger.Next(thread);
        r.Device.WaitForResumes(2);

        // one frame deeper than the step began: a new statement wherever its line is
        r.Device.Stacks[Pid] = [MainCallingCompute, Break with { IP = Break.IP + 1 }, new WireFrame(Wire.Index(NfAsm, row), shared)];
        r.Device.Hit(new BreakpointDef(0x7F01, BreakpointDef.FlagStepIn, (int)Pid, 2, 0, 0, Wire.Index(NfAsm, row), shared, 0, 0));

        Assert.Equal($"Stopped {thread} step", r.Next());
    }

    [Fact]
    public async Task StepIn_LandingAtACalleesStatement_IsAStepStop()
    {
        var thread = await StoppedAtBreak();
        rig.Debugger.StepIn(thread);
        rig.Device.WaitForResumes(2);

        Land(BreakpointDef.FlagStepIn, MainCallingCompute, Break with { IP = Break.IP + 1 }, FrameAt(LineOf("return A + B;")));

        Assert.Equal($"Stopped {thread} step", rig.Next());
        Assert.Equal("QClr.Tests.NfDebug.DebugTarget.Pair.Sum", rig.Debugger.StackTrace(thread, 0, 1, out _).Single().Name);
    }

    [Fact]
    public async Task StepIn_LandingInAFrameWithoutLines_StepsOutOfIt()
    {
        var thread = await StoppedAtBreak();
        var lists = rig.Device.BreakpointLists.Count;
        rig.Debugger.StepIn(thread);
        rig.Device.WaitForResumes(2);

        Land(BreakpointDef.FlagStepIn, MainCallingCompute, Break with { IP = Break.IP + 1 }, CorlibFrame);

        var outOf = ArmedStep(lists + 2);
        Assert.Equal((Flags(0, jmc: true), 2u, 0u, 0u, CorlibFrame.Md), (outOf.Flags, outOf.Depth, outOf.IPStart, outOf.IPEnd, outOf.Md));
        rig.Device.WaitForResumes(3);
        rig.AssertQuiet();
    }

    [Fact]
    public async Task StepOut_LandingMidLineInTheCaller_StopsThere()
    {
        var thread = await StoppedAtBreak();
        rig.Debugger.StepOut(thread);
        rig.Device.WaitForResumes(2);

        Land(BreakpointDef.FlagStepOut, MainCallingCompute);

        Assert.Equal($"Stopped {thread} step", rig.Next());
        Assert.Equal("QClr.Tests.NfDebug.DebugTarget.Main", rig.Debugger.StackTrace(thread, 0, 1, out _).Single().Name);
    }

    [Fact]
    public async Task StepOut_LandingInAFrameWithoutLines_StepsOutAgain()
    {
        var thread = await StoppedAtBreak();
        var lists = rig.Device.BreakpointLists.Count;
        rig.Debugger.StepOut(thread);
        rig.Device.WaitForResumes(2);

        Land(BreakpointDef.FlagStepOut, CorlibFrame);

        Assert.Equal((Flags(0, jmc: true), 0u, CorlibFrame.Md), (ArmedStep(lists + 2).Flags, ArmedStep(lists + 2).Depth, ArmedStep(lists + 2).Md));
        rig.Device.WaitForResumes(3);
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Step_ThreadTerminated_EndsTheStepReportsTheThreadsExitAndResumes()
    {
        var thread = await StoppedAtBreak();
        var lists = rig.Device.BreakpointLists.Count;
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);
        rig.Device.Threads = [];

        Land(BreakpointDef.FlagThreadTerminated, MainCallingCompute);

        Assert.Equal($"Thread {thread} exited", rig.Next());
        Assert.DoesNotContain(rig.Device.WaitForBreakpointList(lists + 2), d => d.Id == 0x7F01);
        rig.Device.WaitForResumes(3);
        rig.AssertQuiet();
    }

    [Fact]
    public async Task Step_HitForAnotherThread_IsResumedWithoutEndingTheStep()
    {
        var thread = await StoppedAtBreak();
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);
        rig.Device.Stacks[9] = [MainCallingCompute, NextLine];

        rig.Device.Hit(new BreakpointDef(0x7F01, BreakpointDef.FlagStepOver, 9, 1, 0, 0, NextLine.Md, NextLine.IP, 0, 0));
        rig.Device.WaitForResumes(3);
        rig.AssertQuiet();
        Land(BreakpointDef.FlagStepOver, MainCallingCompute, NextLine);

        Assert.Equal($"Stopped {thread} step", rig.Next());
    }

    [Fact]
    public async Task Step_BreakpointHitOnTheWay_StopsAsABreakpointAndEndsTheStep()
    {
        var thread = await StoppedAtBreak();
        rig.Debugger.Next(thread);
        rig.Device.WaitForResumes(2);

        rig.StopAt(Pid, MainCallingCompute, NextLine);
        var lists = rig.Device.BreakpointLists.Count;
        rig.Debugger.Continue();

        Assert.DoesNotContain(rig.Device.WaitForBreakpointList(lists + 1), d => d.Id == 0x7F01);
    }

    [Fact]
    public async Task Next_ThatNeverReachesAStatementsStart_StopsAfter200DeviceSteps()
    {
        // a long loop within one line: bounded, then reported where it is
        var thread = await StoppedAtBreak();
        var mid = MidNextLine;
        rig.Device.Stacks[Pid] = [MainCallingCompute, mid];
        var landing = new BreakpointDef(0x7F01, BreakpointDef.FlagStepOver, (int)Pid, 1, 0, 0, mid.Md, mid.IP, 0, 0);
        var resumes = rig.Device.Resumes;
        rig.Device.OnResume = () => [landing];

        rig.Debugger.Next(thread);

        Assert.Equal($"Stopped {thread} step", rig.Next());
        rig.Device.OnResume = null;
        Assert.Equal(200, rig.Device.Resumes - resumes);
    }
}
