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

/// <summary>What to run: the app's files, the runtime's files, and how (task 0011, "Running").</summary>
public sealed record RunRequest(string Runtime, string AppName, string Arch, IReadOnlyList<DeployFile> AppFiles,
                                IReadOnlyList<DeployFile> RuntimeFiles, IReadOnlyList<KeyValuePair<string, string>> Environment,
                                IReadOnlyList<string> ProgramArguments, bool Verbose);

/// <summary>
/// Deploys an app, runs it on the target, streams its output and stops it on Ctrl+C. Ctrl+C before the program starts
/// cancels the run (the lock is released); after, it sends SIGTERM, then SIGKILL by PID; a second Ctrl+C kills at once.
/// One instance runs one program.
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
    /// <summary>The nanoCLR command line: the PID line, then <see cref="NanoClrExec"/>.</summary>
    public static string NanoClrCommand(string app, string runtime, IEnumerable<DeployFile> appFiles, IEnumerable<KeyValuePair<string, string>> environment) =>
        $"cd {RemoteShell.Quote(app)} && echo QCLRPID=$$ && {NanoClrExec(app, runtime, appFiles, environment)}";

    /// <summary>Execs the runner by absolute path with every <c>.pe</c>, mscorlib first.</summary>
    public static string NanoClrExec(string app, string runtime, IEnumerable<DeployFile> appFiles, IEnumerable<KeyValuePair<string, string>> environment)
    {
        var pes = appFiles.Where(f => f.Relative.EndsWith(".pe", StringComparison.OrdinalIgnoreCase))
                          .OrderBy(f => f.Relative.Equals("mscorlib.pe", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                          .Select(f => RemoteShell.Join(app, f.Relative));
        var env = environment.Prepend(new("LD_LIBRARY_PATH", RemoteShell.Join(runtime, "lib")))
                             .Select(e => $"{e.Key}={RemoteShell.Quote(e.Value)}");
        return $"exec env {string.Join(' ', env)} {RemoteShell.Quote(RemoteShell.Join(runtime, NanoClrRunner))} {RemoteShell.QuoteAll(pes)}";
    }

    /// <summary>The <c>run.sh</c> a deploy writes: it starts the app as <c>qclr-run run</c> does, for boot scripts.</summary>
    public static string StartScript(string appName, string app, string runtime, IEnumerable<DeployFile> appFiles, IEnumerable<KeyValuePair<string, string>> environment) =>
        $"#!/bin/sh\n# Starts {appName} on nanoCLR. Written by qclr-run deploy; a redeploy rewrites it.\n" +
        $"cd {RemoteShell.Quote(app)} || exit 1\n{NanoClrExec(app, runtime, appFiles, environment)}\n";

    /// <summary>
    /// Uploads the runtime and the app (to <c>apps/&lt;name&gt;-nanoclr</c>, or <paramref name="deployFolder"/>, checked
    /// like a root) and writes its <c>run.sh</c> and <c>deployed</c> line; doesn't run it. Returns the folder.
    /// </summary>
    public string Deploy(string physicalRoot, RunRequest request, string? deployFolder, CancellationToken cancel = default)
    {
        if (request.Runtime != "nanoclr") throw new ToolException("Mono deploys come with task 0011 step 3");
        // the root's own folders hold apps, runtimes and bookkeeping that clean and pruning delete: checked on the path
        // as given before the folder is created, then physically
        bool Inside(string path, string root) => path == root || path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);
        ToolException InsideRoot() => new($"QClrDeployDir {deployFolder} is inside the target's QCLR root {session.Target.Root}; choose a folder outside it, or leave QClrDeployDir unset");
        if (deployFolder is not null && Inside(deployFolder, session.Target.Root)) throw InsideRoot();
        var folder = deployFolder is null ? null : session.EnsureSafeFolder(deployFolder);
        if (folder is not null && Inside(folder, physicalRoot)) throw InsideRoot();
        var deployer = new Deployer(session, physicalRoot, log);
        using (TargetLock.Acquire(session, physicalRoot, log, cancel: cancel))
        {
            var app = folder ?? deployer.AppFolder($"{request.AppName}-nanoclr");
            var runtime = deployer.EnsureRuntime("nanoclr", request.Arch, request.RuntimeFiles, forFolder: app);
            cancel.ThrowIfCancellationRequested();
            if (folder is null) deployer.UploadApp($"{request.AppName}-nanoclr", request.AppFiles);
            else deployer.UploadTo(folder, request.AppFiles);
            cancel.ThrowIfCancellationRequested();
            WriteStartScript(deployer, request, app, runtime);
            log($"uploaded {deployer.UploadedBytes / 1024} KiB");
            return app;
        }
    }

    // run.sh and the deployed line, together: run.sh names the runtime folder the line keeps from being pruned
    private void WriteStartScript(Deployer deployer, RunRequest request, string app, string runtime)
    {
        session.WriteText(RemoteShell.Join(app, "run.sh"), StartScript(request.AppName, app, runtime, request.AppFiles, request.Environment), 700);
        deployer.RecordDeployed(runtime[(runtime.LastIndexOf('/') + 1)..], app);
    }

    /// <summary>The tool's exit code for a finished run (task 0011, "Exit codes").</summary>
    public static int ExitCode(bool stoppedByUser, int? status, string? signal) =>
        stoppedByUser ? 130
        : signal is { Length: > 0 } ? (Signals.Number(signal) is { } n ? 128 + n : 255)
        : status ?? 255;

    public async Task<int> RunAsync(string physicalRoot, RunRequest request)
    {
        if (request.Runtime != "nanoclr") throw new ToolException("Mono runs come with task 0011 step 3");
        if (request.ProgramArguments.Count > 0)
            throw new ToolException("the posix nanoCLR runner takes no program arguments", "QCLR1043");

        Console.CancelKeyPress += OnCancel;
        try
        {
            var deployer = new Deployer(session, physicalRoot, log);
            using (TargetLock.Acquire(session, physicalRoot, log, cancel: cancel.Token))
            {
                var folder = deployer.AppFolder($"{request.AppName}-nanoclr");
                var deployed = deployer.Deployed().Any(d => d.Folder == folder);
                var runtime = deployer.EnsureRuntime("nanoclr", request.Arch, request.RuntimeFiles, forFolder: deployed ? folder : null);
                cancel.Token.ThrowIfCancellationRequested();
                var app = deployer.UploadApp($"{request.AppName}-nanoclr", request.AppFiles);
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
                await StartAsync(NanoClrCommand(app, runtime, request.AppFiles, request.Environment), RemoteShell.Join(runtime, NanoClrRunner), app);
            }
            return await StreamAsync(physicalRoot, request.Verbose ? null : new StartupFilter());
        }
        catch (OperationCanceledException) when (execution is null)
        {
            Console.Error.WriteLine("[qclr-run] stopped before the program started");
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
            command?.Dispose();
        }
    }

    // Starts the command and records its PID in run.pid, under the caller's lock. If anything fails once the program
    // may be running, it is stopped before the error goes on.
    private async Task StartAsync(string commandText, string exe, string app)
    {
        var c = command = session.Ssh.CreateCommand(commandText);
        Task started;
        lock (stoppers) started = execution = c.ExecuteAsync();
        try
        {
            stdout = new StreamReader(c.OutputStream);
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
            throw;
        }
    }

    private async Task<int> StreamAsync(string physicalRoot, StartupFilter? filter)
    {
        var (c, reader, started) = (command!, stdout!, execution!);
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
        try { await started; }
        catch (OperationCanceledException) { }
        catch (Exception e) when (IsConnectionLoss(e))
        {
            Console.Error.WriteLine($"qclr-run : error : the connection to {session.Target.Name} was lost ({e.Message}); pid {run?.Pid ?? "?"} may still be running");
            return 255;
        }
        await Quietly(Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5)));
        Task[] stops;
        lock (stoppers) stops = [.. stoppers];
        await Quietly(Task.WhenAll(stops));

        bool gone;
        try { gone = run is null || !run.IsLive(session); }
        catch (Exception e) when (IsQuiet(e)) { gone = false; }
        if (presses > 0 && !gone)
        {
            Console.Error.WriteLine($"qclr-run : error : pid {run!.Pid} on {session.Target.Name} didn't stop");
            return 255;
        }
        if (gone && run is not null) Forget(physicalRoot, run);
        var code = ExitCode(presses > 0, c.ExitStatus, c.ExitSignal);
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
        lock (stoppers)
        {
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

    private readonly TargetSession session;

    private readonly Action<string> log;

    private readonly CancellationTokenSource cancel = new();

    // Guards presses, running and the stop tasks between the Ctrl+C handler and the run
    private readonly List<Task> stoppers = [];

    private SshCommand? command;

    private StreamReader? stdout;

    private Task? execution;

    private AppRun? run;

    private int presses;

    private bool running;
    #endregion
}
