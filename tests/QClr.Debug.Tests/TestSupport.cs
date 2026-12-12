namespace QClr.Debug.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

/// <summary>Waits used by the tests: <see cref="Long"/> only elapses when a test is failing.</summary>
public static class Waits
{
    public static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

    /// <summary>How long a test watches for a message or a return that must not come.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(200);
}

/// <summary>DAP frames as bytes, built independently of <see cref="DapStream"/>.</summary>
public static class Frames
{
    public static byte[] Of(string json, string newline = "\r\n") =>
        Encoding.UTF8.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(json)}{newline}{newline}{json}");

    public static byte[] Raw(string text) => Encoding.UTF8.GetBytes(text);

    public static MemoryStream Stream(params byte[][] parts) => new([.. parts.SelectMany(p => p)]);
}

/// <summary>A folder under the system temp folder with an <c>App.csproj</c>, deleted on dispose.</summary>
public sealed class TempProject : IDisposable
{
    public TempProject(string fileName = "App.csproj")
    {
        Directory.CreateDirectory(Folder);
        Project = Path.Combine(Folder, fileName);
        File.WriteAllText(Project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
    }

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "qclr-debug-tests-" + Guid.NewGuid().ToString("N"));

    public string Project { get; }

    public void Dispose()
    {
        try { Directory.Delete(Folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// The output side of a <see cref="DapStream"/>: <see cref="DapStream.Write"/> writes one frame and flushes under its
/// lock, so each flush is decoded here (by a second <see cref="DapStream"/>) as exactly one message.
/// </summary>
public sealed class FrameSink(Action<JsonObject>? onFrame = null) : Stream
{
    public JsonObject? TryTake(TimeSpan wait) =>
        frames.TryTake(out var m, wait) ? m : null;

    public override void Write(byte[] buffer, int offset, int count) => pending.Write(buffer, offset, count);

    public override void Write(ReadOnlySpan<byte> buffer) => pending.Write(buffer);

    public override void Flush()
    {
        var reader = new DapStream(new MemoryStream(pending.ToArray()), Null);
        pending.SetLength(0);
        var message = reader.Read() ?? throw new InvalidDataException("a flush without a frame");
        if (reader.Read() is not null) throw new InvalidDataException("two frames in one flush");
        onFrame?.Invoke(message);
        frames.Add(message);
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private readonly MemoryStream pending = new();

    private readonly BlockingCollection<JsonObject> frames = [];
}

/// <summary>
/// A scripted <see cref="IDebugger"/>: results are set by the test, calls are recorded (into a timeline shared with the
/// harness's DAP output), and events are raised on demand.
/// </summary>
public sealed class FakeDebugger(Action<string> record) : IDebugger
{
    public event Action? Ready;

    public event Action<int, string>? Stopped;

    public event Action<int, bool>? ThreadChanged;

    public event Action<string>? Message;

    public event Action? Exited;

    public event Action? AssemblyLoaded;

    public event Action<string, IReadOnlyList<(int Line, string? Condition)>, IReadOnlyList<DebugBreakpoint>>? BreakpointsChanged;

    /// <summary>What <see cref="Connect"/> does after recording the call (throw to fail it).</summary>
    public Action<IPAddress, int, TimeSpan>? OnConnect { get; set; }

    public string? EntryAssemblyName
    {
        get => Volatile.Read(ref entryAssemblyName);
        set => Volatile.Write(ref entryAssemblyName, value);
    }

    /// <summary>Run inside <see cref="Detach"/>, <see cref="Terminate"/> and <see cref="Dispose"/> after recording (to block or observe them).</summary>
    public Action? OnDetach { get; set; }

    public Action? OnTerminate { get; set; }

    public Action? OnDispose { get; set; }

    /// <summary>Thrown by <see cref="Evaluate"/> when set.</summary>
    public Exception? EvaluateFailure { get; set; }

    public IReadOnlyList<DebugBreakpoint> Breakpoints { get; set; } = [];

    public IReadOnlyList<DebugThread> ThreadList { get; set; } = [];

    public IReadOnlyList<DebugFrame> Frames { get; set; } = [];

    public int TotalFrames { get; set; }

    public IReadOnlyList<(string Name, int Reference)> ScopeList { get; set; } = [];

    public IReadOnlyList<DebugValue> VariableList { get; set; } = [];

    public DebugValue EvaluateResult { get; set; } = new("x", "1", "int", 0, "x");

    public DebugException? Exception { get; set; }

    /// <summary>Thrown by <see cref="Threads"/> when set.</summary>
    public Exception? ThreadsFailure { get; set; }

    public (IPAddress Address, int Port, TimeSpan RetryFor)? Connected { get; private set; }

    public int Disposals => disposals;

    /// <summary>The last <see cref="Connect"/>'s justMyCode.</summary>
    public bool? JustMyCode { get; private set; }

    public void Connect(IPAddress address, int port, TimeSpan retryFor, bool justMyCode)
    {
        record($"Connect({address}, {port}, {retryFor.TotalSeconds})");
        Connected = (address, port, retryFor);
        JustMyCode = justMyCode;
        connects.Release();
        OnConnect?.Invoke(address, port, retryFor);
    }

    /// <summary>Waits for <see cref="Connect"/> to be called.</summary>
    public void WaitForConnect() => Assert.True(connects.Wait(Waits.Long), "Connect wasn't called");

    public IReadOnlyList<DebugBreakpoint> SetBreakpoints(string path, IReadOnlyList<(int Line, string? Condition)> lines)
    {
        record($"SetBreakpoints({path}: {string.Join(", ", lines.Select(l => $"{l.Line}/{l.Condition ?? "-"}"))})");
        lock (linesByPath) linesByPath[path] = lines;
        return Breakpoints;
    }

    public void BreakOnAllExceptions(bool on) => record($"BreakOnAllExceptions({on})");

    public IReadOnlyList<DebugThread> Threads()
    {
        record("Threads()");
        return ThreadsFailure is { } e ? throw e : ThreadList;
    }

    public IReadOnlyList<DebugFrame> StackTrace(int threadId, int start, int levels, out int total)
    {
        record($"StackTrace({threadId}, {start}, {levels})");
        total = TotalFrames;
        return Frames;
    }

    public IReadOnlyList<(string Name, int Reference)> Scopes(int frameId)
    {
        record($"Scopes({frameId})");
        return ScopeList;
    }

    public IReadOnlyList<DebugValue> Variables(int reference, TimeSpan timeout)
    {
        record($"Variables({reference}, {timeout.TotalMilliseconds})");
        return VariableList;
    }

    public DebugValue Evaluate(string expression, int frameId, bool noSideEffects, TimeSpan timeout)
    {
        record($"Evaluate({expression}, {frameId}, {noSideEffects}, {timeout.TotalMilliseconds})");
        return EvaluateFailure is { } e ? throw e : EvaluateResult;
    }

    public DebugException? ExceptionInfo(int threadId)
    {
        record($"ExceptionInfo({threadId})");
        return Exception;
    }

    public void Continue() => record("Continue()");

    public void Next(int threadId) => record($"Next({threadId})");

    public void StepIn(int threadId) => record($"StepIn({threadId})");

    public void StepOut(int threadId) => record($"StepOut({threadId})");

    public void Pause() => record("Pause()");

    public void Detach()
    {
        record("Detach()");
        OnDetach?.Invoke();
    }

    public void Terminate()
    {
        record("Terminate()");
        OnTerminate?.Invoke();
    }

    public void Dispose()
    {
        Interlocked.Increment(ref disposals);
        record("Dispose()");
        OnDispose?.Invoke();
    }

    /// <summary>Raises Ready on its own thread, as the backend does; the task ends when the handler returns.</summary>
    public Task RaiseReady() => Task.Factory.StartNew(() => Ready?.Invoke(), TaskCreationOptions.LongRunning);

    /// <summary>Raises Ready on its own thread; the task's result is <paramref name="after"/>, read as the handler returns.</summary>
    public Task<T> RaiseReady<T>(Func<T> after) => Task.Factory.StartNew(() =>
    {
        Ready?.Invoke();
        return after();
    }, TaskCreationOptions.LongRunning);

    public void RaiseAssemblyLoaded() => AssemblyLoaded?.Invoke();

    public void RaiseStopped(int thread, string reason) => Stopped?.Invoke(thread, reason);

    public void RaiseThreadChanged(int thread, bool started) => ThreadChanged?.Invoke(thread, started);

    public void RaiseMessage(string text) => Message?.Invoke(text);

    public void RaiseExited() => Exited?.Invoke();

    /// <summary>Raises BreakpointsChanged for the lines last given for <paramref name="path"/> (none: an empty list), or for <paramref name="lines"/>.</summary>
    public void RaiseBreakpointsChanged(string path, IReadOnlyList<DebugBreakpoint> results, IReadOnlyList<(int Line, string? Condition)>? lines = null)
    {
        if (lines is null) lock (linesByPath) lines = linesByPath.GetValueOrDefault(path, []);
        BreakpointsChanged?.Invoke(path, lines, results);
    }

    /// <summary>The lines object last given to <see cref="SetBreakpoints"/> for <paramref name="path"/>, or null.</summary>
    public IReadOnlyList<(int Line, string? Condition)>? LinesFor(string path)
    {
        lock (linesByPath) return linesByPath.GetValueOrDefault(path);
    }

    private readonly Dictionary<string, IReadOnlyList<(int Line, string? Condition)>> linesByPath = new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim connects = new(0);

    private string? entryAssemblyName;

    private int disposals;
}

/// <summary>
/// A <see cref="DebugSession"/> over a <see cref="FakeDebugger"/> and a <see cref="FrameSink"/>: requests go in through
/// <see cref="DebugSession.Handle"/>, and what the session writes is read back in order. <see cref="Timeline"/> holds the
/// debugger's calls and the DAP messages, in the order they happened.
/// </summary>
public sealed class SessionHarness : IDisposable
{
    /// <param name="deferred">
    /// The session creates its debugger once the runtime is known (task 0014's constructor): the factory records
    /// <c>Create(runtime)</c> and the <see cref="DebugTarget"/>, and hands out <see cref="Debugger"/> (or throws
    /// <see cref="CreateFailure"/>).
    /// </param>
    public SessionHarness(Func<IReadOnlyList<string>, string, ChildRun>? startChild = null, bool deferred = false)
    {
        Debugger = new FakeDebugger(Record);
        Sink = new FrameSink(m =>
        {
            Record(m["type"]?.ToString() switch
            {
                "response" => $"response {m["command"]} {((bool)m["success"]! ? "ok" : "failed")}",
                "event" => $"event {m["event"]}",
                var t => $"{t}"
            });
            OnMessage?.Invoke(m);
        });
        var dap = new DapStream(Stream.Null, Sink);
        Session = deferred
            ? new DebugSession(dap, target =>
            {
                Record($"Create({target.Runtime})");
                Targets.Enqueue(target);
                return CreateFailure is { } e ? throw e : Debugger;
            }, startChild)
            : new DebugSession(dap, Debugger, startChild);
    }

    /// <summary>
    /// Run on the writing thread as each message is written, before a reader sees it (inside the session's write lock: it
    /// must not wait for another message).
    /// </summary>
    public Action<JsonObject>? OnMessage { get; set; }

    /// <summary>The targets the deferred session's factory was given.</summary>
    public ConcurrentQueue<DebugTarget> Targets { get; } = new();

    /// <summary>Thrown by the deferred session's factory when set.</summary>
    public Exception? CreateFailure { get; set; }

    public FakeDebugger Debugger { get; }

    public FrameSink Sink { get; }

    public DebugSession Session { get; }

    /// <summary>The debugger's calls and the session's messages so far.</summary>
    public IReadOnlyList<string> Timeline
    {
        get { lock (timeline) return [.. timeline]; }
    }

    /// <summary>The debugger's calls so far, without the DAP messages.</summary>
    public IReadOnlyList<string> Calls => [.. Timeline.Where(t => !t.StartsWith("response ") && !t.StartsWith("event "))];

    public int CountOf(string call) => Calls.Count(c => c == call);

    public JsonObject Request(string command, string? arguments = null) =>
        new()
        {
            ["seq"] = ++seq, ["type"] = "request", ["command"] = command,
            ["arguments"] = arguments is null ? null : JsonNode.Parse(arguments)
        };

    /// <summary>Handles a request and returns it (for its seq).</summary>
    public JsonObject Send(string command, string? arguments = null)
    {
        var request = Request(command, arguments);
        Session.Handle(request);
        return request;
    }

    /// <summary>Handles a request and returns the next message, which must be its response.</summary>
    public JsonObject Call(string command, string? arguments = null)
    {
        var request = Send(command, arguments);
        var response = Next();
        AssertResponse(response, request);
        return response;
    }

    /// <summary>
    /// Handles a request whose response may come after other messages (a <c>disconnect</c> is answered after the shutdown):
    /// the messages up to and including its response, which is last.
    /// </summary>
    public List<JsonObject> Exchange(string command, string? arguments = null)
    {
        var request = Send(command, arguments);
        var seen = Until(m => IsResponse(m, command) && (int?)m["request_seq"] == (int)request["seq"]!);
        AssertResponse(seen[^1], request);
        return seen;
    }

    public JsonObject Next() =>
        Sink.TryTake(Waits.Long) ?? throw new Xunit.Sdk.XunitException("the session wrote nothing more");

    /// <summary>Messages up to and including the first that matches.</summary>
    public List<JsonObject> Until(Func<JsonObject, bool> match)
    {
        var seen = new List<JsonObject>();
        while (true)
        {
            var m = Next();
            seen.Add(m);
            if (match(m)) return seen;
        }
    }

    public void AssertQuiet()
    {
        if (Sink.TryTake(Waits.Quiet) is { } m) Assert.Fail($"unexpected message: {m.ToJsonString()}");
    }

    public static void WaitUntil(Func<bool> condition, string failure) =>
        Assert.True(SpinWait.SpinUntil(condition, Waits.Long), failure);

    public static bool IsEvent(JsonObject m, string name) => (string?)m["type"] == "event" && (string?)m["event"] == name;

    public static bool IsResponse(JsonObject m, string command) => (string?)m["type"] == "response" && (string?)m["command"] == command;

    public static void AssertResponse(JsonObject response, JsonObject request, bool success = true)
    {
        Assert.Equal("response", (string?)response["type"]);
        Assert.Equal((int)request["seq"]!, (int)response["request_seq"]!);
        Assert.Equal((string?)request["command"], (string?)response["command"]);
        Assert.Equal(success, (bool)response["success"]!);
    }

    public static void AssertEvent(JsonObject message, string name)
    {
        Assert.Equal("event", (string?)message["type"]);
        Assert.Equal(name, (string?)message["event"]);
    }

    public void Dispose()
    {
        // ends a configurationDone hold a failing test left behind
        if (!Session.Finished.IsCompleted) Session.Handle(Request("disconnect", """{"terminateDebuggee":true}"""));
    }

    private void Record(string entry)
    {
        lock (timeline) timeline.Add(entry);
    }

    private readonly List<string> timeline = [];

    private int seq;
}
