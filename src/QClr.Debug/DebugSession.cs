namespace QClr.Debug;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
/// <para>The backend (task 0014): a launch learns the runtime from qclr-run's ready line, so the debugger is created
/// then; breakpoints and the exception filter set before that are kept here, answered as verified on their own lines, and
/// given to it when it is created. The session owns the breakpoint ids the client sees.</para>
/// </summary>
public sealed partial class DebugSession
{
    #region Constructors
    /// <summary>A session with one debugger from the start (Mono only: a nanoCLR launch needs <see cref="DebugTarget"/>'s token).</summary>
    /// <param name="startChild">Starts <c>dotnet</c> with the given arguments in a folder (tests pass a fake).</param>
    public DebugSession(DapStream dap, IDebugger debugger, Func<IReadOnlyList<string>, string, ChildRun>? startChild = null)
        : this(dap, startChild) => Use(debugger);

    /// <summary>A session that creates its debugger once the runtime is known (qclr-run's ready line, or the attach's <c>runtime</c>).</summary>
    public DebugSession(DapStream dap, Func<DebugTarget, IDebugger> createDebugger, Func<IReadOnlyList<string>, string, ChildRun>? startChild = null)
        : this(dap, startChild) => this.createDebugger = createDebugger;

    private DebugSession(DapStream dap, Func<IReadOnlyList<string>, string, ChildRun>? startChild)
    {
        this.dap = dap;
        this.startChild = startChild ?? ((args, folder) => ChildRun.Start("dotnet", args, folder));
    }
    #endregion

    #region Properties
    /// <summary>
    /// Completes when the session has ended (after <c>disconnect</c> or <c>terminate</c>, or the client closing the input)
    /// and the program was stopped or detached and the debugger disposed.
    /// </summary>
    public Task Finished => finished.Task;

    private IDebugger Debugger => debugger ?? throw new InvalidOperationException("the program hasn't started yet");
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
                    // answered under the lock: a breakpoint event (Changed) must not name ids the client hasn't seen
                    lock (configGate)
                        Respond(request, new JsonObject
                        {
                            ["breakpoints"] = new JsonArray([.. SetBreakpoints(path, lines).Select(bp => (JsonNode)Breakpoint(bp))])
                        });
                    break;
                case "setExceptionBreakpoints":
                    var all = (args["filters"] as JsonArray ?? []).Any(f => f is JsonValue v && v.TryGetValue<string>(out var s) && s == "all");
                    lock (configGate)
                    {
                        allExceptions = all;
                        debugger?.BreakOnAllExceptions(all);
                    }
                    Respond(request);
                    break;
                case "threads":
                    Respond(request, new JsonObject
                    {
                        ["threads"] = new JsonArray([.. (debugger?.Threads() ?? []).Select(t => (JsonNode)new JsonObject { ["id"] = t.Id, ["name"] = t.Name })])
                    });
                    break;
                case "stackTrace":
                    var frames = Debugger.StackTrace(Int(args, "threadId"), Int(args, "startFrame", 0), Int(args, "levels", 0), out var total);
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
                        ["scopes"] = new JsonArray([.. Debugger.Scopes(Int(args, "frameId")).Select(s => (JsonNode)new JsonObject
                        {
                            ["name"] = s.Name, ["variablesReference"] = s.Reference, ["expensive"] = false
                        })])
                    });
                    break;
                case "variables":
                    Respond(request, new JsonObject
                    {
                        ["variables"] = new JsonArray([.. Debugger.Variables(Int(args, "variablesReference"), Timeout(args)).Select(v => (JsonNode)Value(v, "value"))])
                    });
                    break;
                case "evaluate":
                    Respond(request, Value(Evaluate(args), "result"));
                    break;
                case "exceptionInfo":
                    var info = Debugger.ExceptionInfo(Int(args, "threadId")) ?? throw new InvalidOperationException("the thread isn't stopped on an exception");
                    Respond(request, new JsonObject
                    {
                        ["exceptionId"] = info.Id, ["description"] = info.Description, ["breakMode"] = "always",
                        ["details"] = new JsonObject { ["message"] = info.Description, ["typeName"] = info.TypeName, ["stackTrace"] = info.StackTrace }
                    });
                    break;
                case "continue":
                    Debugger.Continue();
                    Respond(request, new JsonObject { ["allThreadsContinued"] = true });
                    break;
                case "next":
                    Debugger.Next(Int(args, "threadId"));
                    Respond(request);
                    break;
                case "stepIn":
                    Debugger.StepIn(Int(args, "threadId"));
                    Respond(request);
                    break;
                case "stepOut":
                    Debugger.StepOut(Int(args, "threadId"));
                    Respond(request);
                    break;
                case "pause":
                    Debugger.Pause();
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
        try { return Debugger.Evaluate(expression, Int(args, "frameId", 0), noSideEffects, Timeout(args)); }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(expression, e.Message, null, 0, null); }
    }

    private void Launch(JsonObject request, JsonObject args)
    {
        var config = LaunchConfig.Parse(args);
        pending = request;
        expected = config.AssemblyName;
        Progress("start", $"Starting {config.AssemblyName} on QNX");
        ChildRun c;
        byte[]? token = null;
        try
        {
            // nanoCLR's debugger token, on every launch that may need it: the runtime is known only from the ready line
            string? tokenFile = null;
            if (createDebugger is not null) (tokenFile, token) = CreateToken();
            c = child = startChild(config.DotnetArguments(tokenFile), Path.GetDirectoryName(config.Project)!);
        }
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
            if (debugger is null)
            {
                try { Use(createDebugger!(new DebugTarget(c.Runtime, token, c.SymbolFolders))); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    FailLaunch($"couldn't start the {c.Runtime} debugger: {e.Message}");
                    return;
                }
                finally
                {
                    // qclr-run has uploaded it, and the debugger holds its bytes
                    DeleteToken();
                }
            }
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
        var target = AttachTarget(args);
        if (debugger is null) Use(createDebugger!(target));
        // a nanoCLR runner doesn't answer Mono's handshake: the likely mistake when a Mono attach fails
        connectFailure = $"couldn't attach to {host}:{port}" +
                         (target.Runtime == DebugTarget.Mono ? " (for a nanoCLR app, set \"runtime\": \"nanoclr\" and \"tokenFile\")" : "");
        attached = true;
        pending = request;
        // a host name is looked up here, off the reader's thread
        Task.Run(() => Connect(() => IPAddress.TryParse(host, out var ip) ? ip : Dns.GetHostAddresses(host).First(), port, justMyCode));
    }

    /// <summary>
    /// An attach's backend: <c>runtime</c> "mono" (the default) or "nanoclr", which needs <c>tokenFile</c> (the runner's
    /// <c>--debug-token-file</c>, 1 to 64 bytes) and takes <c>symbols</c>, the folders of the app's <c>.pdbx</c> files.
    /// </summary>
    public static DebugTarget AttachTarget(JsonObject args)
    {
        var runtime = args["runtime"] switch
        {
            null => DebugTarget.Mono,
            JsonValue v when v.TryGetValue<string>(out var s) && s is DebugTarget.Mono or DebugTarget.NanoClr => s,
            _ => throw new ArgumentException("\"runtime\" must be \"mono\" or \"nanoclr\"")
        };
        var symbols = args["symbols"] switch
        {
            null => [],
            JsonArray a => a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s
                                         : throw new ArgumentException("\"symbols\" must be an array of folders")).ToList(),
            _ => throw new ArgumentException("\"symbols\" must be an array of folders")
        };
        // Mono's agent sends no program text (the soft debugger only debugs); nanoCLR's relays it
        if (runtime == DebugTarget.Mono) return new(runtime, null, symbols);
        var tokenFile = Text(args, "tokenFile") ?? throw new ArgumentException("attaching to nanoCLR needs \"tokenFile\": the runner's --debug-token-file");
        byte[] token;
        try { token = new FileInfo(tokenFile).Length <= MaxTokenBytes + 2 ? File.ReadAllBytes(tokenFile) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ArgumentException($"\"tokenFile\" {tokenFile}: {e.Message}");
        }
        // a trailing line end isn't part of the token (the runner's rule)
        var length = token.Length - (token is [.., (byte)'\r', (byte)'\n'] ? 2 : token is [.., (byte)'\n'] ? 1 : 0);
        return length is >= 1 and <= MaxTokenBytes ? new(runtime, token[..length], symbols, ProgramOutput: true)
             : throw new ArgumentException($"\"tokenFile\" {tokenFile}: the token must be 1 to {MaxTokenBytes} bytes");
    }

    // Takes the backend: its events, then what the client set before it existed
    private void Use(IDebugger d)
    {
        d.Ready += OnReady;
        d.Stopped += (thread, reason) =>
            Event("stopped", new JsonObject { ["reason"] = reason, ["threadId"] = thread, ["allThreadsStopped"] = true });
        d.ThreadChanged += (thread, started) =>
            Event("thread", new JsonObject { ["reason"] = started ? "started" : "exited", ["threadId"] = thread });
        d.Message += text => Output("console", text + "\n");
        d.Exited += () => Task.Run(OnProgramGone);
        d.AssemblyLoaded += OnAssemblyLoaded;
        d.BreakpointsChanged += (path, lines, results) =>
        {
            lock (configGate) Changed(path, lines, results);
        };
        lock (configGate)
        {
            debugger = d;
            foreach (var (path, file) in breakpointFiles.ToList()) Changed(path, file.Lines, d.SetBreakpoints(path, file.Lines));
            if (allExceptions is { } all) d.BreakOnAllExceptions(all);
        }
    }

    // The breakpoints answered with the session's ids; before the debugger exists, each as verified on its own line
    private IReadOnlyList<DebugBreakpoint> SetBreakpoints(string path, IReadOnlyList<(int Line, string? Condition)> lines)
    {
        lock (configGate)
        {
            var ids = lines.Select(_ => ++breakpointIds).ToList();
            var results = debugger?.SetBreakpoints(path, lines) ?? [.. lines.Select(l => new DebugBreakpoint(0, true, l.Line, null))];
            var answered = results.Zip(ids, (b, id) => b with { Id = id }).ToList();
            breakpointFiles[path] = (lines, ids, answered);
            return answered;
        }
    }

    // A file's breakpoints as the debugger now has them: a breakpoint event for each that differs from what the client was
    // told; results for lines the client has since replaced are stale
    private void Changed(string path, IReadOnlyList<(int Line, string? Condition)> lines, IReadOnlyList<DebugBreakpoint> results)
    {
        if (!breakpointFiles.TryGetValue(path, out var file) || !ReferenceEquals(file.Lines, lines)) return;
        for (var i = 0; i < Math.Min(results.Count, file.Answered.Count); i++)
        {
            var now = results[i] with { Id = file.Answered[i].Id };
            if (now == file.Answered[i]) continue;
            file.Answered[i] = now;
            Event("breakpoint", new JsonObject { ["reason"] = "changed", ["breakpoint"] = Breakpoint(now) });
        }
    }

    private static JsonObject Breakpoint(DebugBreakpoint bp) => new()
    {
        ["id"] = bp.Id, ["verified"] = bp.Verified, ["line"] = bp.Line, ["message"] = bp.Verified ? null : bp.Message ?? "not loaded yet"
    };

    // 32 random bytes as 64 hex characters (the runner's limit), in a folder and file only the user can open (the temp
    // folder's own ACL on Windows); deleted when the session ends
    private (string Path, byte[] Token) CreateToken()
    {
        SweepTokens();
        var folder = Path.Combine(Path.GetTempPath(), TokenFolderPrefix + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        tokenFolder = folder;
        var token = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        var path = Path.Combine(folder, TokenFileName);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var f = new FileStream(path, options)) f.Write(token);
        return (path, token);
    }

    // Connection failures normally arrive as the debugger's Exited (OnProgramGone); a throw here is the rest
    private void Connect(Func<IPAddress> address, int port, bool justMyCode)
    {
        try { Debugger.Connect(address(), port, ConnectRetry, justMyCode); }
        catch (Exception e) when (e is not OutOfMemoryException) { FailLaunch($"{connectFailure} ({e.Message})"); }
    }

    // The program connected and is suspended: answer the launch, then hold it until the client is configured
    private void OnReady()
    {
        if (!attached)
        {
            // another program holding the agent's port on the target (task 0013, "A remote port collision"); a program that
            // hasn't started has no entry assembly yet, and is checked when the runtime opens it (OnAssemblyLoaded)
            if (Debugger.EntryAssemblyName is not { } entry) Interlocked.Exchange(ref entryUnchecked, 1);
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
        if (Volatile.Read(ref entryUnchecked) == 0 || Debugger.EntryAssemblyName is not { } entry || Interlocked.Exchange(ref entryUnchecked, 0) == 0)
            return;
        // not on the debugger's event thread, which a detach waits for
        if (!entry.Equals(expected, StringComparison.OrdinalIgnoreCase)) Task.Run(() => WrongProgram(entry));
    }

    private void WrongProgram(string entry)
    {
        FailLaunch($"the debugger reached {entry}, not {expected}: another program on the target is using the debugger port. " +
                   "Stop it, or set \"assemblyName\" if the app's assembly name differs from its project's");
        Debugger.Detach();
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
        // stopped by the client before the ready line: dotnet run's own error (perhaps the token it no longer finds) isn't the reason
        if (Volatile.Read(ref pending) is not null)
            FailLaunch(ending.IsSet ? "the launch was stopped" : child?.LastError ?? $"dotnet run ended with exit code {code} before the program started");
        else if (!exitReported) Exit(code);
    }

    private void FailLaunch(string message)
    {
        // the progress ends before the failed response: VS Code drops the session on that response, and a progressEnd
        // after it would leave its "Starting ..." notification up
        Progress("end", null);
        if (Interlocked.Exchange(ref pending, null) is { } request) Fail(request, message);
        else Output("stderr", message + "\n");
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
            // a progress still open ends with the session, before terminated
            Progress("end", null);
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
        // the run is being stopped, so nothing will read it; and VS Code may kill the adapter before End
        DeleteToken();
        try
        {
            if (child is { } c)
            {
                await StopChild(c);
                // the exit (or the failed launch) is written before End lets the adapter exit
                if (c.Exited.IsCompleted && childReported is { } reported) await reported;
            }
            else if (attached && terminate) debugger?.Terminate();
            else if (attached) debugger?.Detach();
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
        try { debugger?.Dispose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        DeleteToken();
        child?.Dispose();
        closed.Set();
        finished.TrySetResult();
    }

    // Token folders an adapter killed mid-launch left behind (a day old: never a running session's, whose token goes at
    // its ready line): only folders named as CreateToken names them, holding nothing but the token
    private static void SweepTokens()
    {
        string[] folders;
        try { folders = Directory.GetDirectories(Path.GetTempPath(), TokenFolderPrefix + "*"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        foreach (var folder in folders.Where(f => TokenFolderName().IsMatch(Path.GetFileName(f))))
        {
            // one that can't go (a file in it held open) doesn't keep the others
            try
            {
                if (Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow - StaleToken &&
                    Directory.EnumerateFileSystemEntries(folder).All(e => Path.GetFileName(e) == TokenFileName))
                    Directory.Delete(folder, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [GeneratedRegex(@"^qclr-debug-[0-9a-f]{32}\z")]
    private static partial Regex TokenFolderName();

    private void DeleteToken()
    {
        if (Interlocked.Exchange(ref tokenFolder, null) is not { } folder) return;
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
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

    // progressStart/progressEnd only for clients that said they show them (VS warns about unknown messages); an end is sent
    // once, under exitGate (re-entrant from Exit) so that it never follows terminated
    private void Progress(string phase, string? title)
    {
        if (!progress) return;
        if (phase == "start")
        {
            progressOpen = 1;
            Event("progressStart", new JsonObject { ["progressId"] = ProgressId, ["title"] = title });
            return;
        }
        lock (exitGate)
            if (!exitSent && Interlocked.Exchange(ref progressOpen, 0) != 0) Event("progressEnd", new JsonObject { ["progressId"] = ProgressId });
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

    // The token's longest (the runner's limit, as qclr-run's DebugOptions.MaxTokenBytes)
    private const int MaxTokenBytes = 64;

    private const string TokenFolderPrefix = "qclr-debug-";

    private const string TokenFileName = "token";

    private static readonly TimeSpan StaleToken = TimeSpan.FromDays(1);

    // Set once (Use); null until a launch's ready line or an attach chooses the backend
    private volatile IDebugger? debugger;

    private readonly Func<DebugTarget, IDebugger>? createDebugger;

    // Guards the breakpoints and exception filter the client set, and their handover to the debugger
    private readonly object configGate = new();

    // Per file: the lines last set, the ids answered, and what the client was told
    private readonly Dictionary<string, (IReadOnlyList<(int Line, string? Condition)> Lines, List<int> Ids, List<DebugBreakpoint> Answered)> breakpointFiles =
        new(StringComparer.OrdinalIgnoreCase);

    private bool? allExceptions;

    private int breakpointIds;

    // The launch's token folder, deleted at the end
    private string? tokenFolder;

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
