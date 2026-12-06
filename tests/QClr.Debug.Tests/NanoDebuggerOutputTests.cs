namespace QClr.Debug.Tests;

using System;
using System.Text;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;

/// <summary>
/// <see cref="NanoDebugger"/>'s relay of the program's text (<c>Monitor_Message</c>) for an attach (task 0014): whole lines
/// as <see cref="IDebugger.Message"/>, however the device splits them into packets; nothing for a launch, where qclr-run
/// relays the program's output.
/// </summary>
public sealed class NanoDebuggerOutputTests
{
    // Connected and running, the start's events taken
    private static async Task<NanoRig> Running(bool programOutput)
    {
        var rig = new NanoRig(programOutput: programOutput);
        await rig.Connect();
        rig.Until("Thread ");
        return rig;
    }

    private static void Text(NanoRig rig, string text) => rig.Device.SendRequest(Wire.Message, Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task ProgramOutput_TextThenItsLineEndInAnotherPacket_IsOneMessage()
    {
        // the device sends Debug.WriteLine's text and its "\r\n" separately
        using var rig = await Running(programOutput: true);

        Text(rig, "[DBGT] main started");
        Text(rig, "\r\n");

        Assert.Equal("Message [DBGT] main started", rig.Next());
        rig.AssertQuiet();
    }

    [Fact]
    public async Task ProgramOutput_TwoLinesInOnePacket_AreTwoMessages()
    {
        using var rig = await Running(programOutput: true);

        Text(rig, "one\r\ntwo\n");

        Assert.Equal("Message one", rig.Next());
        Assert.Equal("Message two", rig.Next());
        rig.AssertQuiet();
    }

    [Fact]
    public async Task ProgramOutput_PartialLine_IsHeldBackUntilItEnds()
    {
        using var rig = await Running(programOutput: true);

        Text(rig, "tick");
        Text(rig, " 1");
        rig.AssertQuiet();
        Text(rig, "2\r\nnext");

        Assert.Equal("Message tick 12", rig.Next());
        rig.AssertQuiet();
        Text(rig, "\r\n");
        Assert.Equal("Message next", rig.Next());
    }

    [Fact]
    public async Task ProgramOutput_KeepsNonAsciiText()
    {
        using var rig = await Running(programOutput: true);

        Text(rig, "é ünïcode\r\n");

        Assert.Equal("Message é ünïcode", rig.Next());
    }

    [Fact]
    public async Task ProgramOutput_TextBeforeReady_IsTheRunnersAndOnlyLogged()
    {
        // a held program: the runner prints its own line as the debugger lets it run to its assemblies' load
        using var rig = new NanoRig(programOutput: true);
        rig.Device.Held = true;
        var once = 0;
        rig.Device.OnResume = () =>
        {
            if (System.Threading.Interlocked.Exchange(ref once, 1) != 0) return null;
            Text(rig, "Debugger found. Resuming boot sequence.\r\n");
            return [new BreakpointDef(0x7F02, BreakpointDef.FlagAssembliesLoaded, (int)NanoRig.MainPid, 0, 0, 0, 0, 0, 0, 0)];
        };

        await rig.Connect();

        Assert.Equal(["Ready", "Thread 1 started"], rig.Until("Thread "));
        rig.AssertQuiet();
        Assert.Contains(rig.Log, l => l.Contains("Debugger found. Resuming boot sequence.", StringComparison.Ordinal));
        // the program's own text after Ready is relayed
        Text(rig, "[DBGT] main started\r\n");
        Assert.Equal("Message [DBGT] main started", rig.Next());
    }

    [Fact]
    public async Task ProgramOutput_Default_RelaysNothingButLogsIt()
    {
        using var rig = await Running(programOutput: false);

        Text(rig, "[DBGT] main started\r\n");
        Text(rig, "two\nlines\n");

        rig.AssertQuiet();
        Assert.Contains(rig.Log, l => l.Contains("[DBGT] main started", StringComparison.Ordinal));
    }
}
