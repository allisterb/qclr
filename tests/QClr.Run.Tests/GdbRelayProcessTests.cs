namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;
using GdbProgram = QClr.Gdb.Program;

/// <summary>
/// qclr-gdb's command line errors, in process. Console output is captured, so this shares the non-parallel collection
/// with the other console tests.
/// </summary>
[Collection(EnvironmentCollection.Name)]
public sealed class GdbProgramTests : IDisposable
{
    private readonly TempFolder temp = new();

    public void Dispose() => temp.Dispose();

    private static async Task<(int Code, string Out, string Error)> RunTool(params string[] args)
    {
        var (oldOut, oldError) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try { return (await GdbProgram.Main(args), output.ToString(), error.ToString()); }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }

    [Fact]
    public async Task Main_NoArguments_Exits125WithCanonicalError()
    {
        var (code, output, error) = await RunTool();

        Assert.Equal(125, code);
        Assert.Equal("", output);
        Assert.StartsWith("qclr-gdb : error : ", error);
        Assert.Contains("--gdb", error);
    }

    [Fact]
    public async Task Main_GdbWithoutValue_Exits125()
    {
        var (code, _, error) = await RunTool("--interpreter=mi", "--gdb");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-gdb : error : ", error);
    }

    [Theory]
    [InlineData("--gdb")]
    [InlineData("--qnx-host")]
    [InlineData("--qnx-target")]
    public async Task Main_OptionAsLastArgument_Exits125NeedsAValue(string option)
    {
        var gdb = temp.File("gdb.exe", "not run");

        var (code, output, error) = await RunTool("--gdb", gdb, "--interpreter=mi", option);

        Assert.Equal(125, code);
        Assert.Equal("", output);
        Assert.Equal($"qclr-gdb : error : {option} needs a value", error.TrimEnd('\r', '\n'));
    }

    [Theory]
    [InlineData("gdb.txt", "set confirm off")]
    [InlineData("ntox86_64-gdb.exe", "MZ but not really")]
    public async Task Main_GdbNotExecutable_Exits125CantStart(string name, string content)
    {
        var gdb = temp.File(name, content);

        var (code, _, error) = await RunTool("--gdb", gdb, "--qnx-host", temp.Path, "--interpreter=mi");

        Assert.Equal(125, code);
        Assert.StartsWith($"qclr-gdb : error : can't start GDB '{gdb}'", error);
    }

    [Fact]
    public async Task Main_GdbPathAbsent_Exits125NamingThePath()
    {
        var missing = temp.Combine("ntox86_64-gdb.exe");

        var (code, _, error) = await RunTool("--gdb", missing, "--interpreter=mi");

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-gdb : error : ", error);
        Assert.Contains(missing, error);
    }

    [Fact]
    public async Task Main_GdbPathIsAFolder_Exits125()
    {
        var (code, _, error) = await RunTool("--gdb", temp.Path);

        Assert.Equal(125, code);
        Assert.StartsWith("qclr-gdb : error : ", error);
    }
}

/// <summary>
/// qclr-gdb as MIEngine runs it: its own process, all three streams redirected and no window, with fake-gdb (tests/
/// QClr.Gdb.FakeGdb) as its GDB. fake-gdb logs its arguments, environment, input and console Ctrl+Breaks to a file.
/// </summary>
public sealed class GdbRelayProcessTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static readonly string RelayExe = Path.Combine(AppContext.BaseDirectory, "qclr-gdb.exe");

    private static readonly string FakeGdbExe = Path.Combine(AppContext.BaseDirectory, "fake-gdb.exe");

    private readonly TempFolder temp = new();

    private readonly string log;

    public GdbRelayProcessTests() => log = temp.Combine("fake-gdb.log");

    public void Dispose() => temp.Dispose();

    // fake-gdb may be appending while this reads
    private string[] LogLines()
    {
        if (!File.Exists(log)) return [];
        using var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Encoding.UTF8);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private async Task WaitForLog(string line)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!LogLines().Contains(line))
        {
            Assert.True(DateTime.UtcNow < deadline, $"fake-gdb never logged '{line}'; log:\n{string.Join("\n", LogLines())}");
            await Task.Delay(20);
        }
    }

    /// <summary>A running qclr-gdb, its stdout lines on a channel and its stderr collected.</summary>
    private sealed class Relay : IDisposable
    {
        public Relay(IEnumerable<string> args, IReadOnlyDictionary<string, string?> environment, Encoding encoding)
        {
            var start = new ProcessStartInfo(RelayExe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                // qclr-gdb passes bytes through, so the test picks how to encode them
                StandardInputEncoding = encoding,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding,
            };
            foreach (var a in args) start.ArgumentList.Add(a);
            foreach (var (name, value) in environment) start.Environment[name] = value;
            Process = Process.Start(start)!;
            Process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is { } line) lock (errors) errors.Add(line);
            };
            Process.BeginErrorReadLine();
            reader = Task.Run(async () =>
            {
                while (await ReadLfLine(Process.StandardOutput) is { } line) await lines.Writer.WriteAsync(line);
                lines.Writer.Complete();
            });
        }

        public Process Process { get; }

        public string Errors
        {
            get { lock (errors) return string.Join("\n", errors); }
        }

        public List<string> Seen { get; } = [];

        public async Task Send(string line)
        {
            await Process.StandardInput.WriteAsync(line + "\n");
            await Process.StandardInput.FlushAsync();
        }

        /// <summary>Reads output up to and including the first line matching <paramref name="match"/>.</summary>
        public async Task<string> ReadUntil(Func<string, bool> match)
        {
            using var cancel = new CancellationTokenSource(Wait);
            try
            {
                while (true)
                {
                    var line = await lines.Reader.ReadAsync(cancel.Token);
                    Seen.Add(line);
                    if (match(line)) return line;
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ChannelClosedException)
            {
                Assert.Fail($"qclr-gdb output ended or timed out; seen:\n{string.Join("\n", Seen)}\nstderr:\n{Errors}");
                throw;
            }
        }

        public Task<string> ReadLine(string expected) => ReadUntil(l => l == expected);

        // Up to LF, without it; a CR is kept, so whatever qclr-gdb wrote is seen. Null at the end.
        private static async Task<string?> ReadLfLine(TextReader reader)
        {
            var line = new StringBuilder();
            var buffer = new char[1];
            while (await reader.ReadAsync(buffer, 0, 1) == 1)
            {
                if (buffer[0] == '\n') return line.ToString();
                line.Append(buffer[0]);
            }
            return line.Length > 0 ? line.ToString() : null;
        }

        public async Task<int> Exit()
        {
            Assert.True(await Task.Run(() => Process.WaitForExit(Wait)), "qclr-gdb didn't exit");
            Process.WaitForExit();
            await reader;
            return Process.ExitCode;
        }

        public void Dispose()
        {
            if (!Process.HasExited) Process.Kill(entireProcessTree: true);
            Process.Dispose();
        }

        private readonly Channel<string> lines = Channel.CreateUnbounded<string>();

        private readonly List<string> errors = [];

        private readonly Task reader;
    }

    // QNX_HOST is required (from the option or the relay's environment); by default the relay's environment has one
    private Relay Start(IEnumerable<string> relayArgs, IReadOnlyDictionary<string, string?>? environment = null, Encoding? encoding = null) =>
        new(relayArgs, environment ?? new Dictionary<string, string?> { ["QNX_HOST"] = "C:/qnx800/host/win64/x86_64", ["QNX_TARGET"] = null },
            encoding ?? new UTF8Encoding(false));

    private static readonly Dictionary<string, string?> NoQnxEnvironment = new() { ["QNX_HOST"] = null, ["QNX_TARGET"] = null };

    // The fake GDB's process, by the pid it logged, if it's still that process
    private Process? FakeProcess()
    {
        var pid = LogLines().FirstOrDefault(l => l.StartsWith("pid:", StringComparison.Ordinal));
        if (pid is null) return null;
        try
        {
            var p = Process.GetProcessById(int.Parse(pid[4..]));
            if (p.ProcessName == "fake-gdb") return p;
            p.Dispose();
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        return null;
    }

    private string[] Fake(params string[] gdbArgs) => ["--gdb", FakeGdbExe, "--log", log, .. gdbArgs];

    private void KillFake()
    {
        using var p = FakeProcess();
        try { p?.Kill(); }
        catch (InvalidOperationException) { }
    }

    [Fact]
    public void Output_ContainsBothExecutables()
    {
        Assert.True(File.Exists(RelayExe), RelayExe);
        Assert.True(File.Exists(FakeGdbExe), FakeGdbExe);
    }

    [Fact]
    public async Task Start_PassesOtherArgumentsToGdbInOrder()
    {
        using var relay = Start(["--qnx-host", temp.Combine("host"), "--gdb", FakeGdbExe, "--log", log, "--interpreter=mi",
            "--qnx-target", temp.Combine("target"), "-nx", "with space", "é\"q\"", ""]);
        await relay.Send("1-gdb-exit-marker");
        await relay.ReadLine("1^done");
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        var args = LogLines().Where(l => l.StartsWith("arg:", StringComparison.Ordinal)).Select(l => l[4..]);
        Assert.Equal(["--log", log, "--interpreter=mi", "-nx", "with space", "é\"q\"", ""], args);
    }

    [Fact]
    public async Task Start_SetsQnxHostAndTargetForGdb()
    {
        var (host, target) = (temp.Combine("qnx 800", "host", "win64", "x86_64"), temp.Combine("qnx 800", "target", "qnx"));
        using var relay = Start(["--gdb", FakeGdbExe, "--qnx-host", host, "--qnx-target", target, "--log", log], NoQnxEnvironment);
        await WaitForLog("ready");
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Contains("env:QNX_HOST=" + host, LogLines());
        Assert.Contains("env:QNX_TARGET=" + target, LogLines());
    }

    [Fact]
    public async Task Start_OptionsOverrideTheRelaysOwnEnvironment()
    {
        using var relay = Start(Fake("--qnx-host", "C:/new/host", "--qnx-target", "C:/new/target"),
            new Dictionary<string, string?> { ["QNX_HOST"] = "C:/old/host", ["QNX_TARGET"] = "C:/old/target" });
        await WaitForLog("ready");
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Contains("env:QNX_HOST=C:/new/host", LogLines());
        Assert.Contains("env:QNX_TARGET=C:/new/target", LogLines());
    }

    [Fact]
    public async Task Start_WithoutOptions_LeavesQnxVariablesAsInherited()
    {
        using var relay = Start(Fake(), new Dictionary<string, string?> { ["QNX_HOST"] = "C:/inherited", ["QNX_TARGET"] = null });
        await WaitForLog("ready");
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Contains("env:QNX_HOST=C:/inherited", LogLines());
        Assert.Contains("env:QNX_TARGET=<unset>", LogLines());
        Assert.DoesNotContain(LogLines(), l => l.StartsWith("arg:--qnx", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Relay_PassesCommandsAndOutputUnchanged()
    {
        using var relay = Start(Fake("--interpreter=mi"));

        await relay.Send("12-gdb-version");
        Assert.Equal("12^done", await relay.ReadUntil(_ => true));
        await relay.Send("echo ~\"GNU gdb (GDB) 12.1\\n\"");
        Assert.Equal("~\"GNU gdb (GDB) 12.1\\n\"", await relay.ReadUntil(_ => true));
        await relay.Send("echo @\"é ü 中文\"");
        Assert.Equal("@\"é ü 中文\"", await relay.ReadUntil(_ => true));
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Contains("in:12-gdb-version", LogLines());
    }

    [Fact]
    public async Task Relay_DropsGdbsRepeatedThreadGroupStarted()
    {
        using var relay = Start(Fake());

        await relay.Send("groups");
        await relay.Send("echo marker");
        await relay.ReadLine("marker");
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Equal(["=thread-group-started,id=\"i1\",pid=\"42\"", "marker"], relay.Seen);
    }

    [Fact]
    public async Task Relay_CopiesGdbsStandardError()
    {
        using var relay = Start(Fake());

        await relay.Send("stderr warning: something odd");
        await relay.Send("echo marker");
        await relay.ReadLine("marker");
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Contains("warning: something odd", relay.Errors);
        Assert.DoesNotContain("warning: something odd", relay.Seen);
    }

    [Fact]
    public async Task Interrupt_WhileRunning_AnswersAndBreaksGdbAndReportsSigint()
    {
        using var relay = Start(Fake("--interpreter=mi"));
        await relay.Send("run");
        await relay.ReadLine("*running,thread-id=\"all\"");

        await relay.Send("5-exec-interrupt");

        Assert.Equal("5^done", await relay.ReadUntil(_ => true));
        Assert.Equal("*stopped,reason=\"signal-received\",signal-name=\"SIGINT\",signal-meaning=\"Interrupt\",thread-id=\"1\"",
            await relay.ReadUntil(_ => true));
        await relay.Send("echo marker");
        await relay.ReadLine("marker");
        relay.Process.StandardInput.Close();
        Assert.Equal(0, await relay.Exit());
        Assert.Contains("break", LogLines());
        Assert.DoesNotContain("ctrl-c", LogLines());
        Assert.DoesNotContain("in:5-exec-interrupt", LogLines());
    }

    [Fact]
    public async Task Interrupt_WhileStopped_GoesToGdb()
    {
        using var relay = Start(Fake());
        await relay.Send("run");
        await relay.ReadLine("*running,thread-id=\"all\"");
        await relay.Send("5-exec-interrupt");
        await relay.ReadUntil(l => l.StartsWith("*stopped", StringComparison.Ordinal));

        await relay.Send("6-exec-interrupt");

        Assert.Equal("6^done", await relay.ReadUntil(_ => true));
        relay.Process.StandardInput.Close();
        Assert.Equal(0, await relay.Exit());
        Assert.Contains("in:6-exec-interrupt", LogLines());
        Assert.Equal(1, LogLines().Count(l => l == "break"));
    }

    [Fact]
    public async Task Interrupt_Twice_SecondStopAlsoReportedAsSigint()
    {
        using var relay = Start(Fake());
        foreach (var token in new[] { "7", "8" })
        {
            await relay.Send("run");
            await relay.ReadLine("*running,thread-id=\"all\"");
            await relay.Send(token + "-exec-interrupt");
            Assert.Equal(token + "^done", await relay.ReadUntil(_ => true));
            Assert.Contains("signal-name=\"SIGINT\"", await relay.ReadUntil(_ => true));
        }
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Equal(2, LogLines().Count(l => l == "break"));
    }

    [Fact]
    public async Task Exit_ReturnsGdbsExitCode()
    {
        using var relay = Start(Fake());

        await relay.Send("exit 7");

        Assert.Equal(7, await relay.Exit());
    }

    [Fact]
    public async Task StdinClosed_ClosesGdbsInput()
    {
        using var relay = Start(Fake());
        await WaitForLog("ready");

        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Contains("eof", LogLines());
    }

    [Fact]
    public async Task StdinClosed_GdbStillAliveAfter5Seconds_IsKilled()
    {
        using var relay = Start(Fake("--ignore-eof"));
        await WaitForLog("ready");
        var clock = Stopwatch.StartNew();

        relay.Process.StandardInput.Close();
        await WaitForLog("eof");
        await relay.Exit();

        try
        {
            Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(15));
            var pid = int.Parse(LogLines().Single(l => l.StartsWith("pid:", StringComparison.Ordinal))[4..]);
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid).Dispose());
        }
        finally
        {
            KillFake();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task QnxHostMissing_IsRefusedBeforeStartingGdb(string? inherited)
    {
        using var relay = Start(Fake("--qnx-target", "C:/qnx800/target/qnx", "--interpreter=mi"),
            new Dictionary<string, string?> { ["QNX_HOST"] = inherited, ["QNX_TARGET"] = null });

        Assert.Equal(125, await relay.Exit());
        Assert.StartsWith("qclr-gdb : error : GDB needs QNX_HOST", relay.Errors);
        Assert.False(File.Exists(log), "GDB was started");
    }

    [Fact]
    public async Task QnxHostOptionEmpty_IsRefusedBeforeStartingGdb()
    {
        using var relay = Start(Fake("--qnx-host", ""), NoQnxEnvironment);

        Assert.Equal(125, await relay.Exit());
        Assert.StartsWith("qclr-gdb : error : GDB needs QNX_HOST", relay.Errors);
        Assert.False(File.Exists(log), "GDB was started");
    }

    [Fact]
    public async Task Relay_PassesMiEnginesEmptyLinesToGdb()
    {
        using var relay = Start(Fake("--interpreter=mi"));

        await relay.Send("5-gdb-version");
        await relay.Send("");
        await relay.Send("6-list-features");
        await relay.Send("");
        await relay.Send("echo marker");
        await relay.ReadLine("marker");
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Equal(["5^done", "^done", "6^done", "^done", "marker"], relay.Seen);
        Assert.Equal(["in:5-gdb-version", "in:", "in:6-list-features", "in:", "in:echo marker"],
            LogLines().Where(l => l.StartsWith("in:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Relay_SplitsOnLfOnly_DropsOneCrBeforeLf()
    {
        using var relay = Start(Fake());

        // a lone CR stays in the line, both ways
        await relay.Send("echo a\rb");
        Assert.Equal("a\rb", await relay.ReadUntil(_ => true));
        // MIEngine's CRLF: GDB gets the command without the CR
        await relay.Send("7-gdb-version\r");
        Assert.Equal("7^done", await relay.ReadUntil(_ => true));
        // one CR dropped going in, the other dropped from GDB's "crlf\r\n" coming out
        await relay.Send("echo crlf\r\r");
        Assert.Equal("crlf", await relay.ReadUntil(_ => true));
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Equal(["in:echo a\rb", "in:7-gdb-version", "in:echo crlf\r"], LogLines().Where(l => l.StartsWith("in:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Relay_PassesRawBytesUnchanged()
    {
        // Latin-1 here maps each char to one byte, so these are the bytes 0xE9, 0xFF and 0x80
        const string bytes = "\u00e9\u00ff\u0080";
        using var relay = Start(Fake(), encoding: Encoding.Latin1);

        await relay.Send("echo " + bytes);
        Assert.Equal(bytes, await relay.ReadUntil(_ => true));
        await relay.Send("stderr " + bytes);
        await relay.Send("echo marker");
        await relay.ReadLine("marker");
        relay.Process.StandardInput.Close();

        Assert.Equal(0, await relay.Exit());
        Assert.Contains("in:echo " + bytes, LogLines());
        Assert.Contains(bytes, relay.Errors);
    }

    [Fact]
    public async Task RelayKilled_GdbEndsWithIt()
    {
        using var relay = Start(Fake("--ignore-eof"));
        await WaitForLog("ready");
        using var gdb = FakeProcess();
        Assert.NotNull(gdb);
        try
        {
            relay.Process.Kill(entireProcessTree: false);
            relay.Process.WaitForExit();

            Assert.True(await Task.Run(() => gdb.WaitForExit(TimeSpan.FromSeconds(10))), "GDB outlived the relay");
        }
        finally
        {
            KillFake();
        }
    }

    [Fact]
    public async Task MissingGdb_AsAProcess_Exits125WithCanonicalError()
    {
        using var relay = Start(["--interpreter=mi", "-nx"]);

        Assert.Equal(125, await relay.Exit());
        Assert.StartsWith("qclr-gdb : error : ", relay.Errors);
    }
}
