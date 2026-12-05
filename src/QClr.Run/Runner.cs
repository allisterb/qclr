namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

/// <summary>
/// What to run: the app's files, the runtime's files, and how (task 0011, "Running"). <see cref="Natives"/> are the
/// Mono app's native libraries for the target's architecture (task 0012); their files are also in <see cref="AppFiles"/>.
/// <see cref="Debug"/> starts a Mono program under the soft-debugger agent (task 0013).
/// </summary>
public sealed record RunRequest(string Runtime, string AppName, string Arch, IReadOnlyList<DeployFile> AppFiles,
                                IReadOnlyList<DeployFile> RuntimeFiles, IReadOnlyList<KeyValuePair<string, string>> Environment,
                                IReadOnlyList<string> ProgramArguments, bool Verbose, IReadOnlyList<NativeLibrary>? Natives = null,
                                DebugOptions? Debug = null);

/// <summary>
/// Deploys an app, runs it on the target, streams its output and stops it on Ctrl+C (or <see cref="RequestStop"/>).
/// A stop before the program starts cancels the run (the lock is released); after, it sends SIGTERM, then SIGKILL by
/// PID; a second one kills at once. One instance runs one program.
/// </summary>
public sealed class Runner
{
    #region Constructors
    public Runner(TargetSession session, Action<string> log)
    {
        this.session = session;
        this.log = log;
    }
    #endregion

    #region Methods
    /// <summary>The run's command line: into the app folder, the PID line, then <see cref="Exec"/>.</summary>
    public static string Command(RunRequest request, string app, string runtime, int? agentPort = null) =>
        $"cd {RemoteShell.Quote(app)} && echo QCLRPID=$$ && {Exec(request, app, runtime, agentPort)}";

    /// <summary>
    /// Execs the program on its runtime: <see cref="NanoClrExec"/> or <see cref="MonoExec"/>, the latter under the
    /// debugger agent on <paramref name="agentPort"/> when the request has <see cref="RunRequest.Debug"/>.
    /// </summary>
    public static string Exec(RunRequest request, string app, string runtime, int? agentPort = null) =>
        request.Runtime == "mono" ? MonoExec(app, runtime, request.AppName, request.Environment, request.ProgramArguments, request.Natives is { Count: > 0 },
                                             request.Debug is { } d && agentPort is { } p ? d.AgentOptions(p) : null)
                                  : NanoClrExec(app, runtime, request.AppFiles, request.Environment);

    /// <summary>The program a runtime folder starts, relative to it.</summary>
    public static string ProgramOf(string runtime) => runtime == "mono" ? MonoRunner : NanoClrRunner;

    /// <summary>
    /// Execs mono-sgen by absolute path on <c>&lt;app&gt;/&lt;name&gt;.dll</c>. The app folder comes first in MONO_PATH, so its
    /// assemblies win over the runtime's; the runtime's lib/ holds CoreLib, the class libraries and the native shims.
    /// Globalization and time zones are invariant, as in mono_qnx_run.py and nf_qnx_ipc_test.py (no ICU or tzdata on
    /// QNX). The user's variables come last, so they can override these; a user MONO_PATH or LD_LIBRARY_PATH is joined
    /// in (<see cref="WithSearchPaths"/>): app, user, runtime. With <paramref name="natives"/>, the app's
    /// <c>native/</c> folder comes first in LD_LIBRARY_PATH: QNX's loader doesn't expand <c>$ORIGIN</c> or search a
    /// library's own folder, so the libraries find each other only through it (task 0012, step 0). <paramref name="runtimeOptions"/>
    /// go to mono-sgen before the assembly (the debugger agent's, task 0013).
    /// </summary>
    public static string MonoExec(string app, string runtime, string appName, IEnumerable<KeyValuePair<string, string>> environment,
                                  IEnumerable<string> arguments, bool natives = false, IEnumerable<string>? runtimeOptions = null)
    {
        var lib = RemoteShell.Join(runtime, "lib");
        var defaults = new KeyValuePair<string, string>[]
        {
            new("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "1"), new("DOTNET_SYSTEM_TIMEZONE_INVARIANT", "1")
        };
        var paths = WithSearchPaths(environment, ("MONO_PATH", lib, app),
                                    ("LD_LIBRARY_PATH", lib, natives ? RemoteShell.Join(app, NativeLibraries.Folder) : null)).ToList();
        var env = paths.Take(2).Concat(defaults.Where(d => !environment.Any(e => e.Key == d.Key))).Concat(paths.Skip(2))
                       .Select(e => $"{e.Key}={RemoteShell.Quote(e.Value)}");
        return $"exec env {string.Join(' ', env)} {RemoteShell.Quote(RemoteShell.Join(runtime, MonoRunner))} " +
               string.Concat((runtimeOptions ?? []).Select(o => RemoteShell.Quote(o) + " ")) +
               $"{RemoteShell.Quote(RemoteShell.Join(app, appName + ".dll"))}{string.Concat(arguments.Select(a => " " + RemoteShell.Quote(a)))}";
    }

    /// <summary>Execs the runner by absolute path with every <c>.pe</c>, mscorlib first.</summary>
    public static string NanoClrExec(string app, string runtime, IEnumerable<DeployFile> appFiles, IEnumerable<KeyValuePair<string, string>> environment)
    {
        var pes = appFiles.Where(f => f.Relative.EndsWith(".pe", StringComparison.OrdinalIgnoreCase))
                          .OrderBy(f => f.Relative.Equals("mscorlib.pe", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                          .Select(f => RemoteShell.Join(app, f.Relative));
        var env = WithSearchPaths(environment, ("LD_LIBRARY_PATH", RemoteShell.Join(runtime, "lib"), null))
                  .Select(e => $"{e.Key}={RemoteShell.Quote(e.Value)}");
        return $"exec env {string.Join(' ', env)} {RemoteShell.Quote(RemoteShell.Join(runtime, NanoClrRunner))} {RemoteShell.QuoteAll(pes)}";
    }

    /// <summary>
    /// The runtime's search paths followed by the user's variables. A user value for one of the search paths is joined
    /// in, not substituted: the runtime folder's name holds its content hash, so a user couldn't name it to put it back.
    /// Each path is (name, runtime part, part that goes before the user's).
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> WithSearchPaths(IEnumerable<KeyValuePair<string, string>> environment,
                                                                           params (string Name, string Runtime, string? First)[] paths)
    {
        var user = environment.ToList();
        string Joined((string Name, string Runtime, string? First) p) =>
            string.Join(':', new[] { p.First }.Concat(user.Where(e => e.Key == p.Name).Select(e => e.Value)).Append(p.Runtime)
                                              .Where(v => !string.IsNullOrEmpty(v)));
        return paths.Select(p => new KeyValuePair<string, string>(p.Name, Joined(p)))
                    .Concat(user.Where(e => !paths.Any(p => p.Name == e.Key)));
    }

    /// <summary>
    /// The <c>run.sh</c> a deploy writes: it starts the app as <c>qclr-run run</c> does, for boot scripts, and records
    /// the run in <c>run.pid</c> as the tool does (exec keeps the PID), so pruning and <c>clean</c> keep its runtime and
    /// folder and a later <c>qclr-run run</c> of the app replaces it. A Mono program also gets run.sh's own arguments;
    /// the posix nanoCLR runner takes none.
    /// </summary>
    public static string StartScript(RunRequest request, string app, string runtime) =>
        $"#!/bin/sh\n# Starts {request.AppName} on {(request.Runtime == "mono" ? "Mono" : "nanoCLR")}. Written by qclr-run deploy; a redeploy rewrites it.\n" +
        $"cd {RemoteShell.Quote(app)} || exit 1\n" +
        $"{{ printf '%s\\n' \"$$\" {RemoteShell.Quote(RemoteShell.Join(runtime, ProgramOf(request.Runtime)))} {RemoteShell.Quote(app)} > .run.pid.$$ && mv -f .run.pid.$$ run.pid; }} 2>/dev/null || rm -f .run.pid.$$\n" +
        $"{Exec(request with { ProgramArguments = [] }, app, runtime)}{(request.Runtime == "mono" ? " \"$@\"" : "")}\n";

    /// <summary>
    /// Uploads the runtime and the app (to <c>apps/&lt;name&gt;-&lt;runtime&gt;</c>, or <paramref name="deployFolder"/>,
    /// checked like a root) and writes its <c>run.sh</c> and <c>deployed</c> line; doesn't run it. Returns the folder.
    /// </summary>
    public string Deploy(string physicalRoot, RunRequest request, string? deployFolder, CancellationToken cancel = default)
    {
        // the root's own folders hold apps, runtimes and bookkeeping that clean and pruning delete: checked on the path
        // as given before the folder is created, then physically
        bool Inside(string path, string root) => path == root || path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);
        ToolException InsideRoot() => new($"QClrDeployDir {deployFolder} is inside the target's QCLR root {session.Target.Root}; choose a folder outside it, or leave QClrDeployDir unset");
        if (deployFolder is not null && Inside(deployFolder, session.Target.Root)) throw InsideRoot();
        var folder = deployFolder is null ? null : session.EnsureSafeFolder(deployFolder, "QClrDeployDir");
        if (folder is not null && Inside(folder, physicalRoot)) throw InsideRoot();
        CheckNeeded(request);
        var deployer = new Deployer(session, physicalRoot, log);
        using (TargetLock.Acquire(session, physicalRoot, log, cancel: cancel))
        {
            var app = folder ?? deployer.AppFolder($"{request.AppName}-{request.Runtime}");
            var runtime = deployer.EnsureRuntime(request.Runtime, request.Arch, request.RuntimeFiles, forFolder: app, cancel: cancel);
            cancel.ThrowIfCancellationRequested();
            if (folder is null) deployer.UploadApp($"{request.AppName}-{request.Runtime}", request.AppFiles);
            else deployer.UploadTo(folder, request.AppFiles);
            cancel.ThrowIfCancellationRequested();
            WriteStartScript(deployer, request, app, runtime);
            log($"uploaded {deployer.UploadedBytes / 1024} KiB");
            return app;
        }
    }

    // Warns about NEEDED libraries found nowhere (task 0012), from one listing of the target's library folders
    private void CheckNeeded(RunRequest request)
    {
        if (request.Natives is not { Count: > 0 } natives) return;
        var listing = session.Run(NativeLibraries.ListCommand(NativeLibraries.SearchFolders(request.Environment, natives))).Output;
        foreach (var w in NativeLibraries.MissingNeeded(natives, NativeLibraries.Available(listing, request.RuntimeFiles))) log(w);
    }

    // run.sh and the deployed line, together: run.sh names the runtime folder the line keeps from being pruned
    private void WriteStartScript(Deployer deployer, RunRequest request, string app, string runtime)
    {
        session.WriteText(RemoteShell.Join(app, "run.sh"), StartScript(request, app, runtime), 700);
        deployer.RecordDeployed(runtime[(runtime.LastIndexOf('/') + 1)..], app);
    }

    /// <summary>The tool's exit code for a finished run (task 0011, "Exit codes").</summary>
    public static int ExitCode(bool stoppedByUser, int? status, string? signal) =>
        stoppedByUser ? 130
        : signal is { Length: > 0 } ? (Signals.Number(signal) is { } n ? 128 + n : 255)
        : status ?? 255;

    /// <summary>Uploads, starts and streams a run. The caller has validated the request (nanoCLR takes no program arguments: QCLR1043 in Program).</summary>
    public async Task<int> RunAsync(string physicalRoot, RunRequest request)
    {
        Console.CancelKeyPress += OnCancel;
        try
        {
            CheckNeeded(request);
            cancel.Token.ThrowIfCancellationRequested();
            // the forward before the uploads: a port that can't be listened on fails before anything is uploaded
            var agentPort = request.Debug is { } debug ? OpenForward(debug) : (int?)null;
            cancel.Token.ThrowIfCancellationRequested();
            var deployer = new Deployer(session, physicalRoot, log);
            using (TargetLock.Acquire(session, physicalRoot, log, cancel: cancel.Token))
            {
                var folder = deployer.AppFolder($"{request.AppName}-{request.Runtime}");
                var deployed = deployer.Deployed().Any(d => d.Folder == folder);
                var runtime = deployer.EnsureRuntime(request.Runtime, request.Arch, request.RuntimeFiles, forFolder: deployed ? folder : null, cancel: cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                var app = deployer.UploadApp($"{request.AppName}-{request.Runtime}", request.AppFiles);
                // a QClrDeploy'ed app in the same folder: its run.sh must start what was just uploaded
                if (deployed) WriteStartScript(deployer, request, app, runtime);
                log($"uploaded {deployer.UploadedBytes / 1024} KiB");
                cancel.Token.ThrowIfCancellationRequested();
                if (deployer.ReadRun(app) is { } previous && previous.IsLive(session))
                {
                    Console.Error.WriteLine($"[qclr-run] stopping the previous run of {request.AppName} on {session.Target.Name} (pid {previous.Pid})");
                    if (!previous.Stop(session)) throw new ToolException($"the previous run (pid {previous.Pid}) on {session.Target.Name} won't stop");
                }
                cancel.Token.ThrowIfCancellationRequested();
                // nanoCLR's own startup output is filtered; Mono prints none
                await StartAsync(Command(request, app, runtime, agentPort), RemoteShell.Join(runtime, ProgramOf(request.Runtime)), app,
                                 request.Runtime == "nanoclr" && !request.Verbose ? new StartupFilter() : null);
                // printed even without -v, and not after a stop: adapters wait for it (task 0013). Mono's agent starts
                // listening a moment later, so a client retries its handshake for a few seconds.
                bool stopping;
                lock (stoppers) stopping = presses > 0;
                if (agentPort is { } port && !stopping) Console.Error.WriteLine($"{ReadyPrefix}127.0.0.1:{port}");
            }
            return await StreamAsync(physicalRoot);
        }
        catch (OperationCanceledException) when (execution is null)
        {
            Console.Error.WriteLine("[qclr-run] stopped before the program started");
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
            CloseForward();
            command?.Dispose();
        }
    }

    // Forwards 127.0.0.1:P on this PC to the agent's 127.0.0.1:P on the target (P: --debug, or a free port for 0), on the
    // run's own SSH connection. A server that refuses forwarding can't be told apart here (SSH.NET closes the refused
    // connection without an event, measured in step 1), so it shows as the debugger failing to connect.
    // The remote port is a constructor argument and must equal the local one, so --debug 0 picks a free port first
    // (ForwardedPortLocal's BoundPort can't help); losing it in between is retried once with another.
    private int OpenForward(DebugOptions debug)
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = debug.Port == 0 ? DebugOptions.FreeLocalPort() : debug.Port;
            var f = forward = new ForwardedPortLocal("127.0.0.1", (uint)port, "127.0.0.1", (uint)port);
            f.Exception += (_, e) => log($"debugger forward: {e.Exception.Message}");
            session.Ssh.AddForwardedPort(f);
            try
            {
                f.Start();
                return port;
            }
            catch (Exception e) when (e is SocketException or SshException)
            {
                CloseForward();
                if (debug.Port == 0 && attempt == 1) continue;
                throw new ToolException($"--debug: can't listen on 127.0.0.1:{port} ({e.Message})" +
                                        (debug.Port == 0 ? "" : "; choose another port, or 0"), "QCLR1051");
            }
        }
    }

    private void CloseForward()
    {
        if (forward is null) return;
        try
        {
            forward.Stop();
            session.Ssh.RemoveForwardedPort(forward);
        }
        catch (Exception e) when (IsQuiet(e)) { }
        forward.Dispose();
        forward = null;
    }

    // Starts the command, starts copying its output as soon as its PID line arrives (before the bookkeeping, so the
    // first lines aren't held back), and records the PID in run.pid, under the caller's lock. If anything fails once
    // the program may be running, it is stopped before the error goes on.
    private async Task StartAsync(string commandText, string exe, string app, StartupFilter? filter)
    {
        var c = command = session.Ssh.CreateCommand(commandText);
        Task started;
        lock (stoppers) started = execution = c.ExecuteAsync();
        try
        {
            var stdout = new StreamReader(c.OutputStream);
            string? first;
            try { first = await stdout.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException) { throw new ToolException($"the program didn't start on {session.Target.Name} within 30 s"); }
            if (first is null)
            {
                // the shell failed before exec (cd, a missing runner): its message is on stderr
                try { await started; }
                catch (Exception e) when (e is OperationCanceledException or SshException) { }
                var error = await new StreamReader(c.ExtendedOutputStream).ReadToEndAsync();
                throw new ToolException($"the program didn't start on {session.Target.Name} (exit {c.ExitStatus?.ToString() ?? "-"}): {error.Trim()}");
            }
            if (!first.StartsWith("QCLRPID=")) throw new ToolException($"unexpected first line from {session.Target.Name}: {first}");
            run = new AppRun(first[8..].Trim(), exe, app);
            pumps = Pump(c, stdout, filter);
            run.Write(session);
            log($"started pid {run.Pid}");
            lock (stoppers)
            {
                running = true;
                if (presses > 0) stoppers.Add(Task.Run(Stop));
            }
        }
        catch
        {
            try { c.CancelAsync(forceKill: true, millisecondsTimeout: 1000); }
            catch (Exception e) when (IsQuiet(e)) { }
            try { run?.Kill(session); }
            catch (Exception e) when (IsQuiet(e)) { }
            // a pump already started ends with the channel; let it finish before the command is disposed
            try { pumps?.Wait(TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
            throw;
        }
    }

    // Copies the program's stdout (through the filter) and stderr to the console until the channel ends
    private static Task Pump(SshCommand c, StreamReader reader, StartupFilter? filter)
    {
        var outTask = Task.Run(async () =>
        {
            while (await reader.ReadLineAsync() is { } line)
                foreach (var l in filter?.Push(line) ?? [line.TrimEnd('\r')]) Console.Out.WriteLine(l);
            foreach (var l in filter?.End() ?? []) Console.Out.WriteLine(l);
        });
        var errTask = Task.Run(async () =>
        {
            using var stderr = new StreamReader(c.ExtendedOutputStream);
            while (await stderr.ReadLineAsync() is { } line) Console.Error.WriteLine(line.TrimEnd('\r'));
        });
        return Task.WhenAll(outTask, errTask);
    }

    private async Task<int> StreamAsync(string physicalRoot)
    {
        var (c, started) = (command!, execution!);
        try { await started; }
        catch (OperationCanceledException) { }
        catch (Exception e) when (IsConnectionLoss(e))
        {
            lock (stoppers) finished = true;
            Console.Error.WriteLine($"qclr-run : error : the connection to {session.Target.Name} was lost ({e.Message}); pid {run?.Pid ?? "?"} may still be running");
            return 255;
        }
        // from here a stop request is too late: it mustn't turn the program's own status into 130 (task 0013, where a
        // debug adapter closes qclr-run's stdin as the program ends)
        bool stoppedByUser;
        lock (stoppers)
        {
            finished = true;
            stoppedByUser = presses > 0;
        }
        await Quietly((pumps ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5)));
        Task[] stops;
        lock (stoppers) stops = [.. stoppers];
        await Quietly(Task.WhenAll(stops));

        bool gone;
        try { gone = run is null || !run.IsLive(session); }
        catch (Exception e) when (IsQuiet(e)) { gone = false; }
        if (stoppedByUser && !gone)
        {
            Console.Error.WriteLine($"qclr-run : error : pid {run!.Pid} on {session.Target.Name} didn't stop");
            return 255;
        }
        if (gone && run is not null) Forget(physicalRoot, run);
        var code = ExitCode(stoppedByUser, c.ExitStatus, c.ExitSignal);
        if (code == 255 && c.ExitStatus is null && !stoppedByUser)
            Console.Error.WriteLine($"qclr-run : error : pid {run?.Pid ?? "?"} on {session.Target.Name} ended with " +
                                    (c.ExitSignal is { Length: > 0 } s ? $"signal {s}, which has no number here" : "no exit status or signal"));
        log($"exit status {c.ExitStatus?.ToString() ?? "-"}, signal {c.ExitSignal ?? "-"}: exit code {code}");
        return code;
    }

    // Deletes run.pid under the lock, so it can't remove a newer run's file in between; skipped if the lock is busy
    private void Forget(string physicalRoot, AppRun finished)
    {
        try
        {
            using (TargetLock.Acquire(session, physicalRoot, log, wait: TimeSpan.FromSeconds(5))) finished.Forget(session);
        }
        catch (Exception e) when (e is ToolException || IsQuiet(e)) { }
    }

    private void OnCancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        RequestStop();
    }

    /// <summary>
    /// What Ctrl+C does, for other callers (<c>--stop-on-stdin</c>, task 0013): before the program starts, cancels the
    /// run; after, stops it (SIGTERM, then SIGKILL); a second request kills it at once. Once the program has ended it
    /// does nothing, so the program's own exit status stands.
    /// </summary>
    public void RequestStop()
    {
        lock (stoppers)
        {
            if (finished) return;
            presses++;
            cancel.Cancel();
            if (running) stoppers.Add(presses == 1 ? Task.Run(Stop) : Task.Run(() => run?.Kill(session)));
        }
    }

    // SIGTERM through the channel (CancelAsync waits up to 3 s for the server's answer, then completes the command
    // anyway, so it can't be repeated), then SIGKILL by PID over a new channel if the program is still there.
    private void Stop()
    {
        Console.Error.WriteLine("[qclr-run] stopping (Ctrl+C again to kill)");
        try
        {
            try { command!.CancelAsync(forceKill: false, millisecondsTimeout: 3000); }
            catch (InvalidOperationException) { }
            if (run is not null && run.IsLive(session)) run.Kill(session);
            execution!.ContinueWith(_ => { }).Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception e) when (IsQuiet(e)) { }
    }

    private bool IsConnectionLoss(Exception e) =>
        e is SshConnectionException or SocketException || (e is SshException && !session.Ssh.IsConnected);

    private static bool IsQuiet(Exception e) => e is SshException or SocketException or ObjectDisposedException or InvalidOperationException;

    private static async Task Quietly(Task task)
    {
        try { await task; }
        catch (Exception) { }
    }
    #endregion

    #region Fields
    public const string NanoClrRunner = "nanoFramework.nanoCLR.test";

    public const string MonoRunner = "mono-sgen";

    /// <summary>The start of the line on stderr that says the debugger can attach, followed by <c>127.0.0.1:PORT</c> (task 0013).</summary>
    public const string ReadyPrefix = "[qclr-run] debugger: ";

    private readonly TargetSession session;

    private readonly Action<string> log;

    private readonly CancellationTokenSource cancel = new();

    // Guards presses, running, finished and the stop tasks between stop requests (Ctrl+C, stdin) and the run
    private readonly List<Task> stoppers = [];

    private SshCommand? command;

    // --debug's port forward to the agent, open for the whole run
    private ForwardedPortLocal? forward;

    // Copying the program's output, started as soon as its PID line arrives
    private Task? pumps;

    private Task? execution;

    private AppRun? run;

    private int presses;

    private bool running;

    // The program has ended: stop requests are ignored (guarded by stoppers)
    private bool finished;
    #endregion
}
