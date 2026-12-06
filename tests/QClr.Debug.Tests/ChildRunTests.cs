namespace QClr.Debug.Tests;

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

/// <summary>A real child for <see cref="ChildRun"/>: <c>cmd.exe</c> running one line of script (Windows only).</summary>
public static class Cmd
{
    public const string ReadyLine = "[qclr-run] debugger: 127.0.0.1:5555";

    /// <summary>Prints the ready line to stderr, waits for stdin to close (the stop channel), then exits 42.</summary>
    public const string ReadyThenWait = "1>&2 echo " + ReadyLine + "& set /p x=& exit 42";

    public static ChildRun Start(string script, string? folder = null)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("the child tests run cmd.exe");
        return ChildRun.Start("cmd.exe", ["/d", "/c", script], folder ?? Path.GetTempPath());
    }
}

/// <summary><see cref="ChildRun"/>: the ready line, the output relay, the last error line and stopping (task 0013, "The child").</summary>
public sealed class ChildRunTests
{
    [Theory]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555", 5555)]
    [InlineData("[qclr-run] debugger: 127.0.0.1:1", 1)]
    [InlineData("[qclr-run] debugger: 127.0.0.1:65535", 65535)]
    [InlineData("[qclr-run] debugger: 127.0.0.1:49152", 49152)]
    [InlineData("[qclr-run] debugger: 127.0.0.1:05555", 5555)]
    public void ReadyPort_QclrRunsReadyLine_IsItsPort(string line, int port) =>
        Assert.Equal(port, ChildRun.ReadyPort(line));

    [Theory]
    [InlineData("")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:0")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:65536")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:99999999999")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:-5555")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555 ")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555\r")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555x")]
    [InlineData(" [qclr-run] debugger: 127.0.0.1:5555")]
    [InlineData("App: [qclr-run] debugger: 127.0.0.1:5555")]
    [InlineData("[qclr-run] debugger: localhost:5555")]
    [InlineData("[qclr-run] debugger: 192.168.8.202:5555")]
    [InlineData("[qclr-run] debugger: 127.0.0.10:5555")]
    [InlineData("[qclr-run] debugger: 127x0x0x1:5555")]
    [InlineData("[qclr-run] debugger:127.0.0.1:5555")]
    [InlineData("[QCLR-RUN] DEBUGGER: 127.0.0.1:5555")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:\u0665\u0665\u0665\u0665")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555\n[qclr-run] debugger: 127.0.0.1:5556")]
    public void ReadyPort_OtherLines_AreNull(string line) =>
        Assert.Null(ChildRun.ReadyPort(line));

    // --- the runtime word and the symbols lines (task 0014)

    [Theory]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555", 5555, DebugTarget.Mono)]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555 nanoclr", 5555, DebugTarget.NanoClr)]
    [InlineData("[qclr-run] debugger: 127.0.0.1:1 nanoclr", 1, DebugTarget.NanoClr)]
    public void ReadyLine_IsThePortAndTheRuntime(string line, int port, string runtime) =>
        Assert.Equal((port, runtime), ChildRun.ReadyLine(line));

    [Fact]
    public void ReadyPort_NanoClrReadyLine_IsItsPort() =>
        Assert.Equal(5555, ChildRun.ReadyPort("[qclr-run] debugger: 127.0.0.1:5555 nanoclr"));

    [Theory]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555 nanoclr ")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555  nanoclr")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555 NANOCLR")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555 mono")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555nanoclr")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:5555 nanoclr nanoclr")]
    [InlineData("[qclr-run] debugger: 127.0.0.1:0 nanoclr")]
    [InlineData("[qclr-run] debugger: 127.0.0.1: nanoclr")]
    public void ReadyLine_OtherRuntimeWords_AreNotTheReadyLine(string line)
    {
        Assert.Null(ChildRun.ReadyLine(line));
        Assert.Null(ChildRun.ReadyPort(line));
    }

    [Theory]
    [InlineData(@"[qclr-run] symbols: C:\app\bin\Debug\netnano1.0", @"C:\app\bin\Debug\netnano1.0")]
    [InlineData(@"[qclr-run] symbols: D:\with spaces\x", @"D:\with spaces\x")]
    [InlineData("[qclr-run] symbols: /home/u/app", "/home/u/app")]
    [InlineData("[qclr-run] symbols:  x", " x")]
    public void SymbolsFolder_IsTheRestOfTheLine(string line, string folder) => Assert.Equal(folder, ChildRun.SymbolsFolder(line));

    [Theory]
    [InlineData("[qclr-run] symbols: ")]
    [InlineData("[qclr-run] symbols:")]
    [InlineData("[qclr-run] symbols:C:\\x")]
    [InlineData(" [qclr-run] symbols: C:\\x")]
    [InlineData("[QCLR-RUN] symbols: C:\\x")]
    [InlineData("App: [qclr-run] symbols: C:\\x")]
    [InlineData("")]
    public void SymbolsFolder_OtherLines_AreNull(string line) => Assert.Null(ChildRun.SymbolsFolder(line));

    [Fact]
    public async Task Begin_NanoClrReadyLine_SetsTheRuntimeAndTheSymbolsLinesOnStderrBeforeIt()
    {
        using var child = Cmd.Start(@"1>&2 echo [qclr-run] symbols: C:\a& echo [qclr-run] symbols: C:\stdout& " +
                                    @"1>&2 echo [qclr-run] symbols: D:\b c& 1>&2 echo [qclr-run] debugger: 127.0.0.1:6000 nanoclr& " +
                                    @"1>&2 echo [qclr-run] symbols: E:\late& exit 0");
        var atReady = new TaskCompletionSource<(int Port, string Runtime, string[] Folders)>(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Ready += port => atReady.TrySetResult((port, child.Runtime, [.. child.SymbolFolders]));
        var lines = new ConcurrentQueue<string>();
        child.Output += (_, text) => lines.Enqueue(text);

        Assert.Equal(DebugTarget.Mono, child.Runtime);
        child.Begin();
        var ready = await atReady.Task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
        await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.Equal((6000, DebugTarget.NanoClr), (ready.Port, ready.Runtime));
        Assert.Equal([@"C:\a", @"D:\b c"], ready.Folders);
        Assert.Equal([@"C:\a", @"D:\b c"], child.SymbolFolders);
        // still relayed as output
        Assert.Contains(@"[qclr-run] symbols: C:\a", lines);
        Assert.Contains(@"[qclr-run] symbols: E:\late", lines);
    }

    [Fact]
    public async Task Begin_MonoReadyLine_KeepsTheMonoRuntime()
    {
        using var child = Cmd.Start("1>&2 echo " + Cmd.ReadyLine + "& 1>&2 echo [qclr-run] debugger: 127.0.0.1:6000 nanoclr& exit 0");

        child.Begin();
        await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.True(child.IsReady);
        Assert.Equal(DebugTarget.Mono, child.Runtime);
        Assert.Empty(child.SymbolFolders);
    }

    [Fact]
    public async Task Begin_RelaysStdoutAndStderrLinesWithTheirCategories_ThenTheExitCode()
    {
        using var child = Cmd.Start("echo one& echo two& 1>&2 echo three& exit 7");
        var lines = new ConcurrentQueue<(string Category, string Text)>();
        child.Output += (category, text) => lines.Enqueue((category, text));

        child.Begin();
        var code = await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.Equal(7, code);
        Assert.Equal(["one", "two"], lines.Where(l => l.Category == "stdout").Select(l => l.Text));
        Assert.Equal(["three"], lines.Where(l => l.Category == "stderr").Select(l => l.Text));
        Assert.False(child.IsReady);
        Assert.Null(child.LastError);
    }

    [Fact]
    public async Task Begin_ReadyLineOnStderr_IsRelayedThenRaisesReadyOnce()
    {
        using var child = Cmd.Start("1>&2 echo " + Cmd.ReadyLine + "& 1>&2 echo [qclr-run] debugger: 127.0.0.1:6666& exit 0");
        var seen = new ConcurrentQueue<string>();
        child.Ready += port => seen.Enqueue($"ready {port}");
        child.Output += (category, text) => seen.Enqueue($"{category} {text}");

        child.Begin();
        await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.True(child.IsReady);
        // relayed first, so the line's output comes before whatever the attach reports
        Assert.Equal(["stderr " + Cmd.ReadyLine, "ready 5555", "stderr [qclr-run] debugger: 127.0.0.1:6666"], seen);
    }

    [Fact]
    public async Task Begin_OutputHandlerThatThrows_DoesNotStopTheRelayOrTheReadyLine()
    {
        // a handler failing (the DAP pipe gone) mustn't stop the draining, or the child would block on a full pipe
        using var child = Cmd.Start("echo one& echo two& 1>&2 echo " + Cmd.ReadyLine + "& 1>&2 echo four& exit 5");
        var lines = new ConcurrentQueue<string>();
        var ready = 0;
        child.Output += (category, text) =>
        {
            lines.Enqueue($"{category} {text}");
            throw new IOException("the pipe is broken");
        };
        child.Ready += _ => Interlocked.Increment(ref ready);

        child.Begin();
        var code = await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.Equal(5, code);
        Assert.Equal(["stdout one", "stdout two"], lines.Where(l => l.StartsWith("stdout")));
        Assert.Equal(["stderr " + Cmd.ReadyLine, "stderr four"], lines.Where(l => l.StartsWith("stderr")));
        Assert.Equal(1, ready);
    }

    [Fact]
    public async Task Begin_ReadyLineOnStdout_IsOnlyOutput()
    {
        // the program's own stdout can't fake the ready line
        using var child = Cmd.Start("echo " + Cmd.ReadyLine + "& exit 0");
        var ready = 0;
        child.Ready += _ => ready++;

        child.Begin();
        await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.Equal(0, ready);
        Assert.False(child.IsReady);
    }

    [Fact]
    public async Task LastError_IsTheLastErrorLookingLineTrimmed()
    {
        using var child = Cmd.Start(
            "echo Build started& echo   C:\\src\\App.csproj : error NETSDK1004: Assets file not found& " +
            "echo no errors: 0& echo terror: not one& echo 0 Error(s)& echo warning CS0168: unused& exit 1");

        child.Begin();
        await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.Equal("C:\\src\\App.csproj : error NETSDK1004: Assets file not found", child.LastError);
    }

    [Theory]
    [InlineData("error QCLR1040: no QNX target")]
    [InlineData("[qclr-run] error QCLR1040: no QNX target")]
    [InlineData("C:\\src\\Program.cs(3,5): error CS1002: ; expected")]
    [InlineData("qclr-run:error: lost")]
    [InlineData("ERROR : upper case")]
    public async Task LastError_ErrorFormsOnStderr_AreRecognized(string line)
    {
        using var child = Cmd.Start($"1>&2 echo {line}& exit 1");

        child.Begin();
        await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        Assert.Equal(line, child.LastError);
    }

    [Fact]
    public async Task Stop_ClosesStdin_SoAChildWaitingOnItExits()
    {
        using var child = Cmd.Start(Cmd.ReadyThenWait);
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Ready += port => ready.TrySetResult(port);
        child.Begin();
        await ready.Task.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);
        Assert.False(child.Exited.IsCompleted);

        child.Stop();
        child.Stop();

        Assert.Equal(42, await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Kill_EndsAChildThatWouldWaitForever()
    {
        using var child = Cmd.Start("set /p x=& exit 42");
        child.Begin();

        child.Kill();
        child.Kill();

        Assert.NotEqual(42, await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Kill_AfterExit_DoesNothing()
    {
        using var child = Cmd.Start("exit 3");
        child.Begin();
        await child.Exited.WaitAsync(Waits.Long, TestContext.Current.CancellationToken);

        child.Kill();
        child.Stop();

        Assert.Equal(3, await child.Exited);
    }

    [Fact]
    public void Start_MissingExecutable_Throws()
    {
        var missing = Path.Combine(Path.GetTempPath(), "qclr-no-such-" + Guid.NewGuid().ToString("N") + ".exe");

        Assert.ThrowsAny<Exception>(() => ChildRun.Start(missing, [], Path.GetTempPath()));
    }
}
