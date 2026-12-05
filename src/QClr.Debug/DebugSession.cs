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
    }
    #endregion

    #region Properties
    /// <summary>Completes when the session has ended (after <c>disconnect</c>, or when the program ended and was reported).</summary>
    public Task Finished => finished.Task;
    #endregion

    #region Methods
    /// <summary>Reads and handles requests until the client closes the input or the session ends.</summary>
    public void Run()
    {
        while (!finished.Task.IsCompleted && dap.Read() is { } message)
            if ((string?)message["type"] == "request") Handle(message);
        End();
    }

    /// <summary>Handles one request; a failure is an error response with the exception's message.</summary>
    public void Handle(JsonObject request)
    {
        var command = (string?)request["command"] ?? "";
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
                    var lines = (args["breakpoints"] as JsonArray ?? []).Select(n => ((int)n!["line"]!, (string?)n["condition"])).ToList();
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
                    debugger.BreakOnAllExceptions((args["filters"] as JsonArray ?? []).Any(f => (string?)f == "all"));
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
                    var context = (string?)args["context"];
                    var noSideEffects = context == "hover" || (args["noSideEffects"] is JsonValue ns && ns.TryGetValue<bool>(out var n) && n);
                    var result = debugger.Evaluate((string?)args["expression"] ?? "", Int(args, "frameId", 0), noSideEffects, Timeout(args));
                    Respond(request, Value(result, "result"));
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
                    // answered first: clients kill an adapter that takes long (Meadow.Debugging's lesson)
                    Respond(request);
                    var terminate = args["terminateDebuggee"] is JsonValue t && t.TryGetValue<bool>(out var tb) ? tb : !attached;
                    Task.Run(() => Shutdown(terminate || command == "terminate"));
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

    private void Launch(JsonObject request, JsonObject args)
    {
        var config = LaunchConfig.Parse(args);
        pending = request;
        expected = config.AssemblyName;
        Progress("start", $"Starting {config.AssemblyName} on QNX");
        var c = child = startChild(config.DotnetArguments(), Path.GetDirectoryName(config.Project)!);
        c.Output += (category, line) => Output(category, line + "\n");
        c.Ready += port => Task.Run(() =>
        {
            try { debugger.Connect(IPAddress.Loopback, port, ConnectRetry); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                FailLaunch($"couldn't attach to the program through 127.0.0.1:{port} ({e.Message}); if the target refuses SSH " +
                           "port forwarding, allow AllowTcpForwarding in its sshd configuration");
            }
        });
        c.Exited.ContinueWith(t => OnChildExit(t.Result));
        c.Begin();
    }

    private void Attach(JsonObject request, JsonObject args)
    {
        var host = (string?)args["address"] ?? "127.0.0.1";
        var address = IPAddress.TryParse(host, out var ip) ? ip : Dns.GetHostAddresses(host).First();
        pending = request;
        attached = true;
        Task.Run(() =>
        {
            try { debugger.Connect(address, Int(args, "port"), ConnectRetry); }
            catch (Exception e) when (e is not OutOfMemoryException) { FailLaunch($"couldn't attach to {host}:{Int(args, "port")} ({e.Message})"); }
        });
    }

    // The program connected and is suspended: answer the launch, then hold it until the client is configured
    private void OnReady()
    {
        if (!attached && debugger.EntryAssemblyName is { } entry && !entry.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            // another program holds the agent's port on the target (task 0013, "A remote port collision")
            FailLaunch($"the debugger reached {entry}, not {expected}: another program on the target is using the debugger port. " +
                       "Stop it, or set \"assemblyName\" if the app's assembly name differs from its project's");
            debugger.Detach();
            return;
        }
        if (Interlocked.Exchange(ref pending, null) is { } request) Respond(request);
        Progress("end", null);
        WaitHandle.WaitAny([configured.WaitHandle, ending.WaitHandle], ConfigurationWait);
    }

    // The program's connection ended: report its exit code (qclr-run's, which may still be releasing the target's lock)
    private async Task OnProgramGone()
    {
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
        if (pending is not null) FailLaunch(child?.LastError ?? $"dotnet run ended with exit code {code} before the program started");
        else if (!debuggerGone) Exit(code);
    }

    private void FailLaunch(string message)
    {
        if (Interlocked.Exchange(ref pending, null) is { } request) Fail(request, message);
        else Output("stderr", message + "\n");
        Progress("end", null);
        child?.Kill();
        Exit(null);
    }

    // exited (with a code when known) and terminated, once
    private void Exit(int? code)
    {
        debuggerGone = true;
        if (Interlocked.Exchange(ref exitSent, 1) != 0) return;
        if (code is { } c) Event("exited", new JsonObject { ["exitCode"] = c });
        Event("terminated");
    }

    // Stops (or detaches from) the program, in the background after the response: through qclr-run's stdin, so it stops
    // the program its own way and reports its status; disposing the debugger first would send VirtualMachine.Exit
    private async Task Shutdown(bool terminate)
    {
        ending.Set();
        try
        {
            if (child is { } c)
            {
                if (!c.IsReady) c.Kill();  // nothing on the target yet: dotnet and MSBuild don't read stdin
                else if (terminate) c.Stop();
                else debugger.Detach();
                if (await Task.WhenAny(c.Exited, Task.Delay(ShutdownWait)) != c.Exited)
                {
                    debugger.Detach();
                    c.Kill();
                }
            }
            // an attach: detach and leave the program running, or (terminateDebuggee) let End's Dispose end it, the only
            // way without qclr-run (VirtualMachine.Exit)
            else if (!terminate) debugger.Detach();
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Output("stderr", $"stopping: {e.Message}\n"); }
        finally { End(); }
    }

    private void End()
    {
        if (!finished.TrySetResult()) return;
        try { debugger.Dispose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        child?.Dispose();
    }

    private void Respond(JsonObject request, JsonObject? body = null) =>
        dap.Write(new JsonObject
        {
            ["type"] = "response", ["request_seq"] = (int?)request["seq"] ?? 0, ["success"] = true,
            ["command"] = (string?)request["command"], ["body"] = body ?? []
        });

    private void Fail(JsonObject request, string message) =>
        dap.Write(new JsonObject
        {
            ["type"] = "response", ["request_seq"] = (int?)request["seq"] ?? 0, ["success"] = false,
            ["command"] = (string?)request["command"], ["message"] = message,
            ["body"] = new JsonObject { ["error"] = new JsonObject { ["id"] = 1, ["format"] = message.Replace("{", "{{").Replace("}", "}}") } }
        });

    private void Event(string name, JsonObject? body = null) =>
        dap.Write(new JsonObject { ["type"] = "event", ["event"] = name, ["body"] = body ?? [] });

    private void Output(string category, string text) => Event("output", new JsonObject { ["category"] = category, ["output"] = text });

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

    // VS sends a timeout (ms) with variables and evaluate requests; others get a few seconds
    private static TimeSpan Timeout(JsonObject args) => TimeSpan.FromMilliseconds(Math.Clamp(Int(args, "timeout", 5000), 100, 60_000));
    #endregion

    #region Fields
    /// <summary>How long a connected program is held for the client's configurationDone.</summary>
    public static readonly TimeSpan ConfigurationWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ConnectRetry = TimeSpan.FromSeconds(30), ExitCodeWait = TimeSpan.FromSeconds(10),
                                     ShutdownWait = TimeSpan.FromSeconds(15);

    private const string ProgressId = "qclr-launch";

    private readonly DapStream dap;

    private readonly IDebugger debugger;

    private readonly Func<IReadOnlyList<string>, string, ChildRun> startChild;

    private readonly ManualResetEventSlim configured = new();

    private readonly ManualResetEventSlim ending = new();

    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The launch or attach request, until it is answered
    private JsonObject? pending;

    private ChildRun? child;

    private string? expected;

    private bool attached;

    private bool progress;

    private int progressOpen;

    private int exitSent;

    private volatile bool debuggerGone;
    #endregion
}
