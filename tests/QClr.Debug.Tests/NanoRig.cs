namespace QClr.Debug.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;

/// <summary>
/// The nanoCLR symbol fixture (Fixtures/nanoclr: a build of tests/nfdebug/DebugTarget.cs) as the fake device loads it:
/// mscorlib is assembly 1 and nfdebug assembly 2. Lines are found by the source's markers and text, rows by name.
/// </summary>
public static class NfFixture
{
    public const string Assembly = "nfdebug";

    public const int CorAsm = 1, NfAsm = 2;

    public const string TargetType = "QClr.Tests.NfDebug.DebugTarget";

    public const string PairType = "QClr.Tests.NfDebug.DebugTarget/Pair";

    public const string OpType = "QClr.Tests.NfDebug.DebugTarget/Op";

    // the document path the fixture PDB's sequence points carry (Fixtures/nanoclr/README.md)
    public const string Source = @"C:\Projects\qflat\tests\nfdebug\DebugTarget.cs";

    public static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "nanoclr");

    public static readonly string[] SourceLines = File.ReadAllLines(Path.Combine(Folder, "DebugTarget.cs.txt"));

    public static readonly NanoSymbols Symbols = NanoSymbols.Load([Folder]);

    // The 1-based line ending with "// QCLR-DEBUG: name"
    public static int Marker(string name) => Single(l => l.TrimEnd().EndsWith("// QCLR-DEBUG: " + name, StringComparison.Ordinal), name);

    // The 1-based line containing text
    public static int LineOf(string text) => Single(l => l.Contains(text, StringComparison.Ordinal), text);

    public static int Row(string name, string type = TargetType) =>
        Enumerable.Range(0, 256).Single(r => Symbols.Method(Assembly, r) is { } m && m.Name == name && m.TypeName == type);

    public static MethodSymbols Method(string name, string type = TargetType) => Symbols.Method(Assembly, Row(name, type))!;

    /// <summary>A method's index on the device.</summary>
    public static uint Md(string name, string type = TargetType) => Wire.Index(NfAsm, Row(name, type));

    /// <summary>A type's index on the device.</summary>
    public static uint Td(string type) => Wire.Index(NfAsm, Symbols.FindType(type)!.Row);

    public static BreakpointLocation At(int line) =>
        Symbols.Breakpoint(Source, line) ?? throw new InvalidOperationException($"no breakpoint for line {line}");

    /// <summary>The frame at the start of a line's statement.</summary>
    public static WireFrame FrameAt(int line) => new(Wire.Index(NfAsm, At(line).MethodRow), At(line).NanoIL);

    /// <summary>Main's frame inside its call of Compute (a caller's IP is inside its call's statement).</summary>
    public static WireFrame MainCallingCompute => FrameAt(LineOf("s_result = Compute(total);")) with { IP = FrameAt(LineOf("s_result = Compute(total);")).IP + 1 };

    /// <summary>The device's slot of a named local of a method.</summary>
    public static uint Slot(string method, string local) => (uint)Method(method).Locals.Single(l => l.Value == local).Key;

    /// <summary>A copy of the fixture's files under other names (and the pdbx's FileName), for a second assembly.</summary>
    public static void CopyAs(string folder, string name, bool withImage = true, bool withPdb = true)
    {
        if (withImage) File.Copy(Path.Combine(Folder, "nfdebug.dll"), Path.Combine(folder, name + ".dll"));
        if (withPdb) File.Copy(Path.Combine(Folder, "nfdebug.pdb"), Path.Combine(folder, name + ".pdb"));
        File.WriteAllText(Path.Combine(folder, name + ".pdbx"),
                          File.ReadAllText(Path.Combine(Folder, "nfdebug.pdbx")).Replace("\"nfdebug.dll\"", $"\"{name}.dll\""));
    }

    /// <summary>
    /// A pdbx-only mscorlib (no image: no static-ness or base types) with System.Exception (_message, an auto-property's
    /// backing field) at type row 1 and System.MulticastDelegate (the fixture's Op's base type) at row 2.
    /// </summary>
    public static void WriteCorlibPdbx(string folder) =>
        File.WriteAllText(Path.Combine(folder, "mscorlib.pdbx"), """
            {"Assembly":{"FileName":"mscorlib.dll","Classes":[
              {"Token":{"CLR":"02000010","NanoCLR":"04000001"},"Name":"System.Exception","Methods":[],"Fields":[
                {"Name":"_message","Token":{"CLR":"04000020","NanoCLR":"05000011"}},
                {"Name":"<Data>k__BackingField","Token":{"CLR":"04000021","NanoCLR":"05000012"}}]},
              {"Token":{"CLR":"02000011","NanoCLR":"04000002"},"Name":"System.MulticastDelegate","Methods":[],"Fields":[
                {"Name":"_invocationList","Token":{"CLR":"04000022","NanoCLR":"05000013"}},
                {"Name":"<Target>k__BackingField","Token":{"CLR":"04000023","NanoCLR":"05000014"}}]}]}}
            """);

    private static int Single(Func<string, bool> match, string what)
    {
        var lines = SourceLines.Select((l, i) => (Text: l, Line: i + 1)).Where(x => match(x.Text)).ToList();
        Assert.True(lines.Count == 1, $"DebugTarget.cs.txt has {lines.Count} lines for '{what}'");
        return lines[0].Line;
    }
}

/// <summary>A folder under the system temp folder, deleted on dispose.</summary>
public sealed class TempFolder : IDisposable
{
    public TempFolder() => Directory.CreateDirectory(Path);

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "qclr-nano-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// A <see cref="NanoDebugger"/> over a <see cref="FakeNanoDevice"/> with the nfdebug fixture's symbols: the device lists
/// mscorlib and nfdebug and has one thread (pid 5) unless told otherwise. <see cref="Timeline"/> holds the device's
/// commands and the debugger's events in the order they happened; <see cref="Events"/> the events alone, to wait on.
/// </summary>
public sealed class NanoRig : IDisposable
{
    /// <param name="programOutput">The backend relays the program's text as Message lines (an attach's).</param>
    public NanoRig(IReadOnlyList<string>? folders = null, byte[]? token = null, bool programOutput = false)
    {
        Device = new FakeNanoDevice(Record);
        Device.Assemblies.AddRange([(Wire.Index(NfFixture.CorAsm, 0), "mscorlib"), (Wire.Index(NfFixture.NfAsm, 0), "nfdebug")]);
        Device.Threads = [MainPid];
        Token = token ?? Encoding.ASCII.GetBytes("0123456789abcdef");
        Connector = () => Device.Client;
        Debugger = new NanoDebugger(Log.Enqueue, Token, folders ?? [NfFixture.Folder], (_, _) => Connector(), programOutput);
        Debugger.Ready += () =>
        {
            Record("Ready");
            Events.Add("Ready");
            OnReady?.Invoke();
        };
        Debugger.Stopped += (thread, reason) => Event($"Stopped {thread} {reason}");
        Debugger.ThreadChanged += (thread, started) => Event($"Thread {thread} {(started ? "started" : "exited")}");
        Debugger.Message += text => Event("Message " + text);
        Debugger.Exited += () => Event("Exited");
        Debugger.BreakpointsChanged += (path, lines, results) =>
        {
            Changed.Enqueue((path, lines, results));
            Event($"BreakpointsChanged {path}");
        };
    }

    public const uint MainPid = 5;

    public FakeNanoDevice Device { get; }

    public NanoDebugger Debugger { get; }

    public byte[] Token { get; }

    /// <summary>What the debugger's connect function returns (a test may hand out other devices' clients).</summary>
    public Func<WireClient> Connector { get; set; }

    /// <summary>Run inside the Ready handler (it holds the program while it runs).</summary>
    public Action? OnReady { get; set; }

    public BlockingCollection<string> Events { get; } = [];

    /// <summary>BreakpointsChanged's arguments: the path, the lines object it is for, and the results.</summary>
    public ConcurrentQueue<(string Path, IReadOnlyList<(int Line, string? Condition)> Lines, IReadOnlyList<DebugBreakpoint> Results)> Changed { get; } = new();

    public ConcurrentQueue<string> Log { get; } = new();

    public IReadOnlyList<string> Timeline
    {
        get { lock (timeline) return [.. timeline]; }
    }

    /// <summary>Connects (a held program first runs to its assemblies' load) and returns once the program runs.</summary>
    public async Task Connect(bool justMyCode = true, TimeSpan? retryFor = null) =>
        await Task.Run(() => Debugger.Connect(IPAddress.Loopback, 5555, retryFor ?? TimeSpan.FromSeconds(5), justMyCode), TestContext.Current.CancellationToken)
                  .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

    /// <summary>Connect's failure.</summary>
    public async Task<Exception> ConnectFails(bool justMyCode = true, TimeSpan? retryFor = null)
    {
        var e = await Xunit.Record.ExceptionAsync(() => Connect(justMyCode, retryFor));
        Assert.NotNull(e);
        return e;
    }

    /// <summary>The next event, which must come.</summary>
    public string Next() =>
        Events.TryTake(out var e, Waits.Long) ? e : throw new Xunit.Sdk.XunitException("no more debugger events; log: " + string.Join(" | ", Log));

    /// <summary>Events up to and including the first that starts with <paramref name="prefix"/>.</summary>
    public List<string> Until(string prefix)
    {
        var seen = new List<string>();
        while (true)
        {
            var e = Next();
            seen.Add(e);
            if (e.StartsWith(prefix, StringComparison.Ordinal)) return seen;
        }
    }

    /// <summary>Asserts that no event comes for a while.</summary>
    public void AssertQuiet()
    {
        if (Events.TryTake(out var e, Waits.Quiet)) Assert.Fail("unexpected event: " + e);
    }

    /// <summary>The DAP thread id of a pid (Threads() names them "Thread {pid}").</summary>
    public int ThreadId(uint pid) => Debugger.Threads().Single(t => t.Name == $"Thread {pid}").Id;

    /// <summary>
    /// The program stops at a hard breakpoint on <paramref name="pid"/> with its <paramref name="stack"/> (outermost
    /// first); returns the stopped event's thread id.
    /// </summary>
    public int StopAt(uint pid, params WireFrame[] stack) => StopOn(pid, Hard(pid, stack), "breakpoint", stack);

    /// <summary>The program stops at <paramref name="hit"/> with the thread's <paramref name="stack"/>; waits for the stop.</summary>
    public int StopOn(uint pid, BreakpointDef hit, string reason, params WireFrame[] stack)
    {
        Device.Stacks[pid] = stack;
        Device.Hit(hit);
        var stopped = Until("Stopped ")[^1];
        Assert.EndsWith(" " + reason, stopped);
        return int.Parse(stopped.Split(' ')[1]);
    }

    public static BreakpointDef Hard(uint pid, WireFrame[] stack) =>
        new(1, BreakpointDef.FlagHard, (int)pid, (uint)(stack.Length - 1), 0, 0, stack[^1].Md, stack[^1].IP, 0, 0);

    public static BreakpointDef Thrown(uint pid, uint handlerDepth) =>
        new(0x7F00, BreakpointDef.FlagExceptionThrown, (int)pid, 0, 0, 0, 0, 0, 0, handlerDepth);

    public void Dispose()
    {
        Debugger.Dispose();
        Device.Dispose();
    }

    private void Event(string e)
    {
        Record(e);
        Events.Add(e);
    }

    private void Record(string entry)
    {
        lock (timeline) timeline.Add(entry);
    }

    private readonly List<string> timeline = [];
}
