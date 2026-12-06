namespace QClr.Debug;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// One DAP session (task 0013, "qclr-debug"). Requests are handled on the reader's thread, in order; the debugger's
/// events come from its own threads and are written through the same <see cref="DapStream"/>.
/// <para>The order that holds early breakpoints: <c>initialized</c> goes out right after <c>initialize</c>, so the client's
/// breakpoints are stored before the program connects; when it connects, <see cref="IDebugger.Ready"/> answers the
/// launch and then waits (up to <see cref="ConfigurationWait"/>) for <c>configurationDone</c> before the program runs.</para>
/// <para>A launched program always ends with the session: <c>dotnet run</c>'s stdin, qclr-run's stop channel, closes
/// when the adapter exits, so a <c>disconnect</c> without <c>terminateDebuggee</c> stops it too.</para>
/// </summary>
public sealed class DebugSession
{
    #region Constructors
    /// <param name="startChild">Starts <c>dotnet</c> with the given arguments in a folder (tests pass a fake).</param>
    public DebugSession(DapStream dap, IDebugger debugger, Func<IReadOnlyList<string>, string, ChildRun>? startChild = null)
    {
        this.dap = dap;
        this.debugger = debugger;
        this.startChild = startChild ?? ((args, folder) => ChildRun.Start("dotnet", args, folder));
        debugger.Ready += OnReady;
        debugger.Stopped += (thread, reason) =>
            Event("stopped", new JsonObject { ["reason"] = reason, ["threadId"] = thread, ["allThreadsStopped"] = true });
        debugger.ThreadChanged += (thread, started) =>
            Event("thread", new JsonObject { ["reason"] = started ? "started" : "exited", ["threadId"] = thread });
        debugger.Message += text => Output("console", text + "\n");
        debugger.Exited += () => Task.Run(OnProgramGone);
        debugger.AssemblyLoaded += OnAssemblyLoaded;
    }
    #endregion

    #region Properties
    /// <summary>
    /// Completes when the session has ended (after <c>disconnect</c> or <c>terminate</c>, or the client closing the input)
    /// and the program was stopped or detached and the debugger disposed.
    /// </summary>
    public Task Finished => finished.Task;
    #endregion

    #region Methods
    /// <summary>Reads and handles requests until the client closes the input or the session ends; then shuts down, also on a read failure.</summary>
    public void Run()
    {
        try
        {
            while (!finished.Task.IsCompleted && dap.Read() is { } message)
                if (Text(message, "type") == "request") Handle(message);
        }
        finally
        {
            // the client is gone: a launched program is stopped, an attached one left running
            Shutdown(!attached).Wait();
        }
    }

    /// <summary>Handles one request; a failure is an error response with the exception's message.</summary>
    public void Handle(JsonObject request)
    {
        var command = Text(request, "command") ?? "";
        var args = request["arguments"] as JsonObject ?? [];
        try
        {
            switch (command)
            {
                case "initialize":
                    progress = args["supportsProgressReporting"] is JsonValue p && p.TryGetValue<bool>(out var b) && b;
                    Respond(request, new JsonObject
                    {
                        ["supportsConfigurationDoneRequest"] = true, ["supportsEvaluateForHovers"] = true,
                        ["supportsConditionalBreakpoints"] = true, ["supportsExceptionInfoRequest"] = true,
                        ["supportsTerminateRequest"] = true,
                        ["exceptionBreakpointFilters"] = new JsonArray(new JsonObject
                        {
                            ["filter"] = "all", ["label"] = "All exceptions", ["default"] = false,
                            ["description"] = "Stop when any exception is thrown (unhandled ones always stop)"
                        })
                    });
                    Event("initialized");
                    break;
                case "launch":
                    Launch(request, args);
                    break;
                case "attach":
                    Attach(request, args);
                    break;
                case "configurationDone":
                    Respond(request);
                    configured.Set();
                    break;
                case "setBreakpoints":
                    var path = (string?)args["source"]?["path"] ?? throw new ArgumentException("setBreakpoints needs source.path");
                    var lines = (args["breakpoints"] as JsonArray ?? []).Select(n =>
                        n is JsonObject o ? (Int(o, "line"), Text(o, "condition")) : throw new ArgumentException("a breakpoint must be an object with \"line\"")).ToList();
                    Respond(request, new JsonObject
                    {
                        ["breakpoints"] = new JsonArray([.. debugger.SetBreakpoints(path, lines).Select(bp => (JsonNode)new JsonObject
                        {
                            ["id"] = bp.Id, ["verified"] = bp.Verified, ["line"] = bp.Line,
                            ["message"] = bp.Verified ? null : bp.Message ?? "not loaded yet"
                        })])
                    });
                    break;
                case "setExceptionBreakpoints":
                    debugger.BreakOnAllExceptions((args["filters"] as JsonArray ?? []).Any(f => f is JsonValue v && v.TryGetValue<string>(out var s) && s == "all"));
                    Respond(request);
                    break;
                case "threads":
                    Respond(request, new JsonObject
                    {
                        ["threads"] = new JsonArray([.. debugger.Threads().Select(t => (JsonNode)new JsonObject { ["id"] = t.Id, ["name"] = t.Name })])
                    });
                    break;
                case "stackTrace":
                    var frames = debugger.StackTrace(Int(args, "threadId"), Int(args, "startFrame", 0), Int(args, "levels", 0), out var total);
                    Respond(request, new JsonObject
                    {
                        ["stackFrames"] = new JsonArray([.. frames.Select(f => (JsonNode)new JsonObject
                        {
                            ["id"] = f.Id, ["name"] = f.Name, ["line"] = f.Line, ["column"] = f.Column,
                            ["source"] = f.Path is null ? null : new JsonObject { ["name"] = Path.GetFileName(f.Path), ["path"] = f.Path }
                        })]),
                        ["totalFrames"] = total
                    });
                    break;
                case "scopes":
                    Respond(request, new JsonObject
                    {
                        ["scopes"] = new JsonArray([.. debugger.Scopes(Int(args, "frameId")).Select(s => (JsonNode)new JsonObject
                        {
                            ["name"] = s.Name, ["variablesReference"] = s.Reference, ["expensive"] = false
                        })])
                    });
                    break;
                case "variables":
                    Respond(request, new JsonObject
                    {
                        ["variables"] = new JsonArray([.. debugger.Variables(Int(args, "variablesReference"), Timeout(args)).Select(v => (JsonNode)Value(v, "value"))])
                    });
                    break;
                case "evaluate":
                    Respond(request, Value(Evaluate(args), "result"));
                    break;
                case "exceptionInfo":
                    var info = debugger.ExceptionInfo(Int(args, "threadId")) ?? throw new InvalidOperationException("the thread isn't stopped on an exception");
                    Respond(request, new JsonObject
                    {
                        ["exceptionId"] = info.Id, ["description"] = info.Description, ["breakMode"] = "always",
                        ["details"] = new JsonObject { ["message"] = info.Description, ["typeName"] = info.TypeName, ["stackTrace"] = info.StackTrace }
                    });
                    break;
                case "continue":
                    debugger.Continue();
                    Respond(request, new JsonObject { ["allThreadsContinued"] = true });
                    break;
                case "next":
                    debugger.Next(Int(args, "threadId"));
                    Respond(request);
                    break;
                case "stepIn":
                    debugger.StepIn(Int(args, "threadId"));
                    Respond(request);
                    break;
                case "stepOut":
                    debugger.StepOut(Int(args, "threadId"));
                    Respond(request);
                    break;
                case "pause":
                    debugger.Pause();
                    Respond(request);
                    break;
                case "disconnect":
                case "terminate":
                    // Only an attach can leave its program running (see the class remarks). terminate is answered at once:
                    // the client waits for terminated. VS Code waits up to 2 s for disconnect's answer, then kills the
                    // adapter's process tree on Windows (dotnet run and qclr-run too, before qclr-run stops the program):
                    // it is answered once the shutdown is done, or after DisconnectWait.
                    var terminateDebuggee = args["terminateDebuggee"] is JsonValue t && t.TryGetValue<bool>(out var tb) && tb;
                    if (command == "terminate") Respond(request);
                    var stopping = Shutdown(!attached || terminateDebuggee || command == "terminate");
                    if (command == "disconnect")
                    {
                        Task.WhenAny(stopping, Task.Delay(DisconnectWait)).Wait();
                        Respond(request);
                    }
                    break;
                default:
                    // VS ends the session on most failed responses: requests this adapter doesn't advertise get an empty success
                    Respond(request);
                    break;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Fail(request, e.Message);
        }
    }

    // Evaluation failures (a stale frame, the program running) are shown as the result, not a failed response, which
    // would end a VS session; hovers and noSideEffects allow no method calls in the program
    private DebugValue Evaluate(JsonObject args)
    {
        var expression = Text(args, "expression") ?? "";
        var noSideEffects = Text(args, "context") == "hover" || (args["noSideEffects"] is JsonValue ns && ns.TryGetValue<bool>(out var n) && n);
        try { return debugger.Evaluate(expression, Int(args, "frameId", 0), noSideEffects, Timeout(args)); }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(expression, e.Message, null, 0, null); }
    }

    private void Launch(JsonObject request, JsonObject args)
    {
        var config = LaunchConfig.Parse(args);
        pending = request;
        expected = config.AssemblyName;
        Progress("start", $"Starting {config.AssemblyName} on QNX");
        ChildRun c;
        try { c = child = startChild(config.DotnetArguments(), Path.GetDirectoryName(config.Project)!); }
        catch
        {
            // answered by Handle's catch
            pending = null;
            Progress("end", null);
            throw;
        }
        c.Output += (category, line) => Output(category, line + "\n");
        c.Ready += port =>
        {
            connectFailure = $"couldn't attach to the program through 127.0.0.1:{port}; if the target refuses SSH port forwarding, " +
                             "allow AllowTcpForwarding in its sshd configuration";
            Task.Run(() => Connect(() => IPAddress.Loopback, port, config.JustMyCode));
        };
        childReported = c.Exited.ContinueWith(t => OnChildExit(t.Result));
        c.Begin();
    }

    private void Attach(JsonObject request, JsonObject args)
    {
        var host = Text(args, "address") ?? "127.0.0.1";
        var port = Int(args, "port");
        var justMyCode = LaunchConfig.Flag(args, "justMyCode", true);
        connectFailure = $"couldn't attach to {host}:{port}";
        attached = true;
        pending = request;
        // a host name is looked up here, off the reader's thread
        Task.Run(() => Connect(() => IPAddress.TryParse(host, out var ip) ? ip : Dns.GetHostAddresses(host).First(), port, justMyCode));
    }

    // Connection failures normally arrive as the debugger's Exited (OnProgramGone); a throw here is the rest
    private void Connect(Func<IPAddress> address, int port, bool justMyCode)
    {
        try { debugger.Connect(address(), port, ConnectRetry, justMyCode); }
        catch (Exception e) when (e is not OutOfMemoryException) { FailLaunch($"{connectFailure} ({e.Message})"); }
    }

    // The program connected and is suspended: answer the launch, then hold it until the client is configured
    private void OnReady()
    {
        if (!attached)
        {
            // another program holding the agent's port on the target (task 0013, "A remote port collision"); a program that
            // hasn't started has no entry assembly yet, and is checked when the runtime opens it (OnAssemblyLoaded)
            if (debugger.EntryAssemblyName is not { } entry) Interlocked.Exchange(ref entryUnchecked, 1);
            else if (!entry.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                WrongProgram(entry);
                // held: returning lets Mono.Debugging go on with the detached program and, with no breakpoints stored,
                // reconnect to it
                closed.Wait();
                return;
            }
        }
        if (Interlocked.Exchange(ref pending, null) is { } request) Respond(request);
        Progress("end", null);
        WaitHandle.WaitAny([configured.WaitHandle, ending.WaitHandle], ConfigurationWait);
        // stopped during the hold: the program stays suspended until it is ended, since returning would run it
        if (terminating) closed.Wait();
    }

    private void OnAssemblyLoaded()
    {
        if (Volatile.Read(ref entryUnchecked) == 0 || debugger.EntryAssemblyName is not { } entry || Interlocked.Exchange(ref entryUnchecked, 0) == 0)
            return;
        // not on the debugger's event thread, which a detach waits for
        if (!entry.Equals(expected, StringComparison.OrdinalIgnoreCase)) Task.Run(() => WrongProgram(entry));
    }

    private void WrongProgram(string entry)
    {
        FailLaunch($"the debugger reached {entry}, not {expected}: another program on the target is using the debugger port. " +
                   "Stop it, or set \"assemblyName\" if the app's assembly name differs from its project's");
        debugger.Detach();
    }

    // The program's connection ended: report its exit code (qclr-run's, which may still be releasing the target's lock);
    // before Ready, it is the connection that failed
    private async Task OnProgramGone()
    {
        if (Volatile.Read(ref pending) is not null)
        {
            FailLaunch(connectFailure ?? "the debugger couldn't connect to the program");
            return;
        }
        int? code = null;
        if (child is { } c)
        {
            var done = await Task.WhenAny(c.Exited, Task.Delay(ExitCodeWait));
            if (done == c.Exited) code = c.Exited.Result;
        }
        Exit(code);
    }

    private void OnChildExit(int code)
    {
        if (Volatile.Read(ref pending) is not null) FailLaunch(child?.LastError ?? $"dotnet run ended with exit code {code} before the program started");
        else if (!exitReported) Exit(code);
    }

    private void FailLaunch(string message)
    {
        if (Interlocked.Exchange(ref pending, null) is { } request) Fail(request, message);
        else Output("stderr", message + "\n");
        Progress("end", null);
        // reported before the child is stopped, whose own exit code isn't the program's
        Exit(null);
        if (child is { } c) _ = StopChild(c);
    }

    // exited (with a code when known) and terminated, once; a second caller returns only after they are written
    private void Exit(int? code)
    {
        exitReported = true;
        lock (exitGate)
        {
            if (exitSent) return;
            exitSent = true;
            if (code is { } c) Event("exited", new JsonObject { ["exitCode"] = c });
            Event("terminated");
        }
    }

    // Once per session (disconnect, terminate, or the input ending), in the background
    private Task Shutdown(bool terminate)
    {
        lock (shutdownGate) return shutdown ??= Task.Run(() => ShutdownCore(terminate));
    }

    // A launched program is stopped through qclr-run, so it stops the program its own way, reports its status and releases
    // the target's lock; disposing the debugger first would send VirtualMachine.Exit. An attach detaches or terminates.
    private async Task ShutdownCore(bool terminate)
    {
        terminating = terminate;
        ending.Set();
        try
        {
            if (child is { } c)
            {
                await StopChild(c);
                // the exit (or the failed launch) is written before End lets the adapter exit
                if (c.Exited.IsCompleted && childReported is { } reported) await reported;
            }
            else if (attached && terminate) debugger.Terminate();
            else if (attached) debugger.Detach();
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Output("stderr", $"stopping: {e.Message}\n"); }
        finally { End(); }
    }

    // Closes qclr-run's stdin (before its ready line too: it stops as soon as it starts); kills only if it doesn't end in time
    private static async Task StopChild(ChildRun c)
    {
        c.Stop();
        if (await Task.WhenAny(c.Exited, Task.Delay(ShutdownWait)) != c.Exited) c.Kill();
    }

    private void End()
    {
        if (Interlocked.Exchange(ref ended, 1) != 0) return;
        try { debugger.Dispose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        child?.Dispose();
        closed.Set();
        finished.TrySetResult();
    }

    private void Respond(JsonObject request, JsonObject? body = null) =>
        Send(new JsonObject
        {
            ["type"] = "response", ["request_seq"] = Seq(request), ["success"] = true, ["command"] = Text(request, "command"),
            ["body"] = body ?? []
        });

    private void Fail(JsonObject request, string message) =>
        Send(new JsonObject
        {
            ["type"] = "response", ["request_seq"] = Seq(request), ["success"] = false, ["command"] = Text(request, "command"),
            ["message"] = message,
            ["body"] = new JsonObject { ["error"] = new JsonObject { ["id"] = 1, ["format"] = message.Replace("{", "{{").Replace("}", "}}") } }
        });

    private void Event(string name, JsonObject? body = null) => Send(new JsonObject { ["type"] = "event", ["event"] = name, ["body"] = body ?? [] });

    private void Output(string category, string text) => Event("output", new JsonObject { ["category"] = category, ["output"] = text });

    // A client that has gone away can't be told anything; the debugger's and the child's threads carry on
    private void Send(JsonObject message)
    {
        try { dap.Write(message); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    // progressStart/progressEnd only for clients that said they show them (VS warns about unknown messages)
    private void Progress(string phase, string? title)
    {
        if (!progress || (phase == "end" && Interlocked.Exchange(ref progressOpen, 0) == 0)) return;
        if (phase == "start") progressOpen = 1;
        Event("progress" + (phase == "start" ? "Start" : "End"),
              phase == "start" ? new JsonObject { ["progressId"] = ProgressId, ["title"] = title } : new JsonObject { ["progressId"] = ProgressId });
    }

    private static JsonObject Value(DebugValue v, string valueName) => new()
    {
        ["name"] = v.Name, [valueName] = v.Value, ["type"] = v.Type, ["variablesReference"] = v.Reference, ["evaluateName"] = v.EvaluateName
    };

    private static int Int(JsonObject args, string name, int? fallback = null) =>
        args[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i
        : fallback ?? throw new ArgumentException($"the request needs \"{name}\"");

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int Seq(JsonObject request) => request["seq"] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    // VS sends a timeout (ms) with variables and evaluate requests; others get a few seconds
    private static TimeSpan Timeout(JsonObject args) => TimeSpan.FromMilliseconds(Math.Clamp(Int(args, "timeout", 5000), 100, 60_000));
    #endregion

    #region Fields
    /// <summary>How long a connected program is held for the client's configurationDone.</summary>
    public static readonly TimeSpan ConfigurationWait = TimeSpan.FromSeconds(10);

    /// <summary>How long a disconnect's answer waits for the shutdown (VS Code allows 2 s before it kills the adapter's tree).</summary>
    public static readonly TimeSpan DisconnectWait = TimeSpan.FromSeconds(1.5);

    private static readonly TimeSpan ConnectRetry = TimeSpan.FromSeconds(30), ExitCodeWait = TimeSpan.FromSeconds(10),
                                     ShutdownWait = TimeSpan.FromSeconds(15);

    private const string ProgressId = "qclr-launch";

    private readonly DapStream dap;

    private readonly IDebugger debugger;

    private readonly Func<IReadOnlyList<string>, string, ChildRun> startChild;

    private readonly ManualResetEventSlim configured = new();

    // Set when shutdown starts: releases the configurationDone hold
    private readonly ManualResetEventSlim ending = new();

    // Set when the session has ended (End): releases a hold kept for a stop
    private readonly ManualResetEventSlim closed = new();

    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly object shutdownGate = new();

    private Task? shutdown;

    // The launch or attach request, until it is answered
    private JsonObject? pending;

    private ChildRun? child;

    private string? expected;

    // What a failed connection is reported as (the launch's adds the AllowTcpForwarding hint)
    private string? connectFailure;

    private volatile bool attached;

    private volatile bool terminating;

    private volatile bool exitReported;

    private bool progress;

    private int progressOpen;

    private readonly object exitGate = new();

    private bool exitSent;

    private int ended;

    // The child's exit handling (OnChildExit), which shutdown waits for
    private Task? childReported;

    // 1 while a launched program's entry assembly is still to be checked
    private int entryUnchecked;
    #endregion
}
