namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

/// <summary>
/// What to run: the app's files, the runtime's files, and how (task 0011, "Running"). <see cref="Natives"/> are the
/// Mono app's native libraries for the target's architecture (task 0012); their files are also in <see cref="AppFiles"/>.
/// <see cref="Debug"/> starts the program held for a debugger: Mono under its soft-debugger agent (task 0013), nanoCLR
/// under its wire-protocol debugger with a token (task 0014). <see cref="GcTrace"/> is the local JSON file a Mono run's
/// GC trace goes to (task 0027).
/// </summary>
public sealed record RunRequest(string Runtime, string AppName, string Arch, IReadOnlyList<DeployFile> AppFiles,
                                IReadOnlyList<DeployFile> RuntimeFiles, IReadOnlyList<KeyValuePair<string, string>> Environment,
                                IReadOnlyList<string> ProgramArguments, bool Verbose, IReadOnlyList<NativeLibrary>? Natives = null,
                                DebugOptions? Debug = null, string? GcTrace = null);

/// <summary>
/// Deploys an app, runs it on the target, streams its output and stops it on Ctrl+C (or <see cref="RequestStop"/>).
/// A stop before the program starts cancels the run (the lock is released); after, it sends SIGTERM, then SIGKILL by
/// PID; a second one kills at once. One instance runs one program.
/// </summary>
public sealed partial class Runner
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
    public static string Command(RunRequest request, string app, string runtime, int? agentPort = null, string? tokenPath = null) =>
        $"cd {RemoteShell.Quote(app)} && echo QCLRPID=$$ && {Exec(request, app, runtime, agentPort, tokenPath)}";

    /// <summary>
    /// Execs the program on its runtime: <see cref="NanoClrExec"/> or <see cref="MonoExec"/>, under the debugger on
    /// <paramref name="agentPort"/> when the request has <see cref="RunRequest.Debug"/>; nanoCLR's also needs the
    /// run's <paramref name="tokenPath"/> (<see cref="TokenPath"/>).
    /// </summary>
    public static string Exec(RunRequest request, string app, string runtime, int? agentPort = null, string? tokenPath = null)
    {
        var debug = request.Debug is { } d && agentPort is { } p ? (Options: d, Port: p) : ((DebugOptions Options, int Port)?)null;
        if (request.Runtime == "native") return NativeExec(app, request.AppName, request.Environment, request.ProgramArguments);
        return request.Runtime == "mono"
            ? MonoExec(app, runtime, request.AppName, request.Environment, request.ProgramArguments, request.Natives is { Count: > 0 },
                       debug is { } m ? m.Options.AgentOptions(m.Port) : null)
            : NanoClrExec(app, runtime, request.AppFiles, request.Environment,
                          debug is { } n && tokenPath is not null ? n.Options.NanoClrOptions(n.Port, tokenPath) : null);
    }

    /// <summary>
    /// Where a nanoCLR debug run's token goes in the app folder (task 0014): a folder only the user can open, under a
    /// name of the run's own (<paramref name="id"/>), so one run's cleanup never removes another's.
    /// </summary>
    public static string TokenPath(string app, string id) => RemoteShell.Join(app, DebugFolder, TokenPrefix + id);

    /// <summary>The program a runtime folder starts, relative to it.</summary>
    public static string ProgramOf(string runtime) => runtime switch
    {
        "mono" => MonoRunner,
        "nanoclr" => NanoClrRunner,
        _ => throw new ArgumentException($"{runtime} has no runtime folder program", nameof(runtime))
    };

    /// <summary>
    /// The absolute path of the process a run starts: the runtime's program, or a Tier 0 program's own executable in
    /// the app folder (task 0017), which has no runtime folder.
    /// </summary>
    public static string ExePath(RunRequest request, string app, string runtime) =>
        request.Runtime == "native" ? RemoteShell.Join(app, request.AppName) : RemoteShell.Join(runtime, ProgramOf(request.Runtime));

    /// <summary>
    /// Execs a Tier 0 program (task 0017) by absolute path, with the user's variables and its arguments. It needs no
    /// search paths: the executable is static apart from libc.
    /// </summary>
    public static string NativeExec(string app, string appName, IEnumerable<KeyValuePair<string, string>> environment, IEnumerable<string> arguments) =>
        $"exec env {string.Concat(environment.Select(e => $"{e.Key}={RemoteShell.Quote(e.Value)} "))}{RemoteShell.Quote(RemoteShell.Join(app, appName))}" +
        string.Concat(arguments.Select(a => " " + RemoteShell.Quote(a)));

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

    /// <summary>
    /// Execs the runner by absolute path with every <c>.pe</c>, mscorlib first; <paramref name="runnerOptions"/> (the
    /// debugger's, task 0014) go before them.
    /// </summary>
    public static string NanoClrExec(string app, string runtime, IEnumerable<DeployFile> appFiles, IEnumerable<KeyValuePair<string, string>> environment,
                                     IEnumerable<string>? runnerOptions = null)
    {
        var pes = appFiles.Where(f => f.Relative.EndsWith(".pe", StringComparison.OrdinalIgnoreCase))
                          .OrderBy(f => f.Relative.Equals("mscorlib.pe", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                          .Select(f => RemoteShell.Join(app, f.Relative));
        var env = WithSearchPaths(environment, ("LD_LIBRARY_PATH", RemoteShell.Join(runtime, "lib"), null))
                  .Select(e => $"{e.Key}={RemoteShell.Quote(e.Value)}");
        return $"exec env {string.Join(' ', env)} {RemoteShell.Quote(RemoteShell.Join(runtime, NanoClrRunner))} " +
               string.Concat((runnerOptions ?? []).Select(o => RemoteShell.Quote(o) + " ")) + RemoteShell.QuoteAll(pes);
    }

    /// <summary>
    /// The line that tells a debug adapter it can attach (task 0013): <c>[qclr-run] debugger: 127.0.0.1:PORT</c>, with
    /// <c> nanoclr</c> after it for the nanoCLR debugger (task 0014), so an adapter picks its backend.
    /// </summary>
    public static string ReadyLine(int port, string runtime) => $"{ReadyPrefix}127.0.0.1:{port}{(runtime == "nanoclr" ? " nanoclr" : "")}";

    /// <summary>
    /// <c>[qclr-run] symbols: DIR</c> for each local folder the deploy set's <c>.pe</c> files come from, in order of first
    /// appearance: where a nanoCLR debug adapter finds their <c>.pdbx</c> and <c>.pdb</c> (task 0014).
    /// </summary>
    public static IReadOnlyList<string> SymbolsLines(IEnumerable<DeployFile> appFiles) =>
        appFiles.Where(f => f.Relative.EndsWith(".pe", StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.GetDirectoryName(Path.GetFullPath(f.Local))!).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(d => SymbolsPrefix + d).ToList();

    /// <summary>
    /// For a runner line on stderr that rejects a debugger option (a build without NANO_POSIX_ENABLE_DEBUGGER, or one
    /// from before an option existed), the QCLR1053 message; null for any other line.
    /// </summary>
    public static string? RejectedDebugOption(string line) =>
        RejectedOption().Match(line) is { Success: true } m
            ? m.Groups[1].Value == "--debug-listen"
                ? "this nanoCLR build has no debugger (NANO_POSIX_ENABLE_DEBUGGER): set QClrDebugInterpreterBuild (or --debug-interpreter) to a debugger build, such as posix-qnx-{arch}-ipc-dbgon"
                : $"this nanoCLR debugger build predates {m.Groups[1].Value}: rebuild it (QClrDebugInterpreterBuild, or --debug-interpreter)"
            : null;

    /// <summary>Whether a runner line on stdout says its debugger listens on TCP (<c>Debugger listening on 127.0.0.1:…</c>).</summary>
    public static bool IsListeningLine(string line) => line.TrimEnd('\r').StartsWith("Debugger listening on 127.0.0.1:", StringComparison.Ordinal);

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
        $"#!/bin/sh\n# Starts {request.AppName} {request.Runtime switch { "mono" => "on Mono", "native" => "(Tier 0)", _ => "on nanoCLR" }}. Written by qclr-run deploy; a redeploy rewrites it.\n" +
        $"cd {RemoteShell.Quote(app)} || exit 1\n" +
        // the boot (TargetSession.BootId), for a user without /proc access; root ignores it
        $"b=$({TargetSession.BootScript})\n" +
        $"{{ printf '%s\\n' \"$$\" {RemoteShell.Quote(ExePath(request, app, runtime))} {RemoteShell.Quote(app)} \"boot=$b\" > .run.pid.$$ && mv -f .run.pid.$$ run.pid; }} 2>/dev/null || rm -f .run.pid.$$\n" +
        $"{Exec(request with { ProgramArguments = [] }, app, runtime)}{(request.Runtime == "nanoclr" ? "" : " \"$@\"")}\n";

    // A Tier 0 program has no runtime folder: its executable is the app's own file, made executable after an upload
    private string EnsureRuntimeOrNone(Deployer deployer, RunRequest request, string? forFolder, CancellationToken cancel) =>
        request.Runtime == "native" ? "" : deployer.EnsureRuntime(request.Runtime, request.Arch, request.RuntimeFiles, forFolder: forFolder, cancel: cancel);

    private void MakeExecutable(RunRequest request, string app)
    {
        if (request.Runtime == "native")
            session.Checked($"chmod 700 {RemoteShell.Quote(RemoteShell.Join(app, request.AppName))}", "making the Tier 0 program executable");
    }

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
            var runtime = EnsureRuntimeOrNone(deployer, request, app, cancel);
            cancel.ThrowIfCancellationRequested();
            if (folder is null) deployer.UploadApp($"{request.AppName}-{request.Runtime}", request.AppFiles);
            else deployer.UploadTo(folder, request.AppFiles);
            MakeExecutable(request, app);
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
        deployer.RecordDeployed(request.Runtime == "native" ? NativeRuntimeName : runtime[(runtime.LastIndexOf('/') + 1)..], app);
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
                var name = $"{request.AppName}-{request.Runtime}";
                var normal = deployer.AppFolder(name);
                // A QClrDeploy'ed app in the same folder: its run.sh must start what was just uploaded. A nanoCLR debug
                // run (task 0014) runs on a debugger build, perhaps of another build of the app: it uses a folder of its
                // own and leaves the deployed one (its files, its run.sh and the runtime that names) as it was.
                var deployedHere = deployer.Deployed().Any(d => d.Folder == normal);
                var separate = deployedHere && request.Runtime == "nanoclr" && request.Debug is not null;
                if (separate) name += DebugFolderSuffix;
                var deployed = deployedHere && !separate;
                var runtime = EnsureRuntimeOrNone(deployer, request, deployed ? normal : null, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                var app = deployer.UploadApp(name, request.AppFiles);
                MakeExecutable(request, app);
                if (deployed) WriteStartScript(deployer, request, app, runtime);
                log($"uploaded {deployer.UploadedBytes / 1024} KiB");
                cancel.Token.ThrowIfCancellationRequested();
                // the deployed app may be running (its boot run.sh): stopped as a previous run in the same folder would be;
                // and the other way round, a debug run of it still running from its own folder
                var other = separate ? normal
                    : request.Runtime == "nanoclr" ? deployer.AppFolder($"{request.AppName}-{request.Runtime}{DebugFolderSuffix}") : null;
                if (other is not null && deployer.ReadRun(other) is { } sibling && sibling.IsLive(session))
                {
                    var what = separate ? $"the deployed {request.AppName}" : $"the debug run of {request.AppName}";
                    Console.Error.WriteLine($"[qclr-run] stopping {what} on {session.Target.Name} (pid {sibling.Pid})");
                    if (!sibling.Stop(session)) throw new ToolException($"{what} (pid {sibling.Pid}) on {session.Target.Name} won't stop");
                }
                if (deployer.ReadRun(app) is { } previous && previous.IsLive(session))
                {
                    Console.Error.WriteLine($"[qclr-run] stopping the previous run of {request.AppName} on {session.Target.Name} (pid {previous.Pid})");
                    if (!previous.Stop(session)) throw new ToolException($"the previous run (pid {previous.Pid}) on {session.Target.Name} won't stop");
                }
                cancel.Token.ThrowIfCancellationRequested();
                // nanoCLR's debugger takes only a client with this token (task 0014): uploaded after the previous run is
                // stopped, under the lock, with older runs' tokens removed
                var tokenPath = request.Runtime == "nanoclr" && request.Debug?.TokenFile is { } tokenFile ? UploadToken(app, tokenFile) : null;
                // printed even without -v, and not after a stop: adapters wait for it (tasks 0013 and 0014)
                Action? ready = agentPort is { } port ? () =>
                {
                    // the runner has read the token by now: it needn't stay on the target
                    if (tokenPath is not null) tokenRemoval = Task.Run(RemoveToken);
                    lock (stoppers)
                    {
                        if (presses > 0 || readyPrinted) return;
                        readyPrinted = true;
                    }
                    if (request.Runtime == "nanoclr") foreach (var l in SymbolsLines(request.AppFiles)) Console.Error.WriteLine(l);
                    Console.Error.WriteLine(ReadyLine(port, request.Runtime));
                } : null;
                // --gc-trace (task 0027): this run's command only gets the variables (run.sh never traces); the file has
                // a name of the run's own in /dev/shmem, which /data's inode limit and other users' runs can't touch
                var started = request;
                if (request.GcTrace is not null)
                {
                    gcTraceRemote = $"/dev/shmem/qclr-gc-{Guid.NewGuid():N}.nettrace";
                    started = request with { Environment = [.. request.Environment, .. GcTrace.MonoEnvironment(gcTraceRemote)] };
                }
                // nanoCLR's own startup output is filtered; Mono prints none. nanoCLR's ready line waits for its
                // "Debugger listening" line, so it never comes for a runner that failed to start its debugger.
                await StartAsync(Command(started, app, runtime, agentPort, tokenPath), ExePath(request, app, runtime), app,
                                 request.Runtime == "nanoclr" && !request.Verbose ? new StartupFilter() : null,
                                 request.Runtime == "nanoclr" ? ready : null);
                // Mono's agent starts listening a moment later, so a client retries its handshake for a few seconds
                if (request.Runtime == "mono") ready?.Invoke();
            }
            var code = await StreamAsync(physicalRoot);
            if (request.GcTrace is { } gcTrace)
            {
                if (!connectionLost) CollectGcTrace(gcTrace, request.AppName);
                else if (gcTraceRemote is { } stranded)
                {
                    // nothing can reach the target now: say where the file is, since /dev/shmem keeps it until a reboot
                    Console.Error.WriteLine($"[qclr-run] warning: the GC trace stays on {session.Target.Name} at {stranded}; copy it with " +
                                            "scp and convert it with qclr-run gc-trace, or delete it");
                    gcTraceRemote = null;
                }
            }
            return rejectedDebugOption ? Program.ToolError : code;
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
            // the removal the ready line started, before the session goes; else this one
            try { tokenRemoval?.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
            RemoveToken();
            RemoveGcTrace();
        }
    }

    // Copies the run's GC trace back, deletes it on the target, and writes the JSON file with the line that names it.
    // A trace that is missing or unreadable is a warning: the program's own exit code stands.
    private void CollectGcTrace(string localPath, string appName)
    {
        var remote = gcTraceRemote!;
        // copied to a temporary file, then read once: one copy of the trace in memory, not a stream's buffer and its array
        var local = Path.Combine(Path.GetTempPath(), $"qclr-gc-{Guid.NewGuid():N}.nettrace");
        byte[] data;
        try
        {
            if (!session.Sftp.Exists(remote))
            {
                Console.Error.WriteLine("[qclr-run] warning: no GC trace was written (the runtime didn't start EventPipe, or the program ended before it did)");
                return;
            }
            var size = session.Sftp.GetAttributes(remote).Size;
            if (size > MaxGcTraceBytes)
            {
                Console.Error.WriteLine($"[qclr-run] warning: the GC trace is {size / (1024 * 1024)} MiB, over the {MaxGcTraceBytes / (1024 * 1024)} MiB limit; not copied");
                return;
            }
            using (var file = File.Create(local)) session.Sftp.DownloadFile(remote, file);
            // a writer that kept going after the size check (a child Mono that inherited the variables) is bounded here
            if (new FileInfo(local).Length is var copied && copied > MaxGcTraceBytes)
            {
                Console.Error.WriteLine($"[qclr-run] warning: the GC trace grew to {copied / (1024 * 1024)} MiB while it was copied; not read");
                return;
            }
            data = File.ReadAllBytes(local);
        }
        catch (Exception e) when (IsQuiet(e) || e is SftpPathNotFoundException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[qclr-run] warning: couldn't copy the GC trace back ({e.Message})");
            return;
        }
        finally
        {
            RemoveGcTrace();
            try { File.Delete(local); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            var trace = NetTrace.Read(data, GcTrace.Keep);
            var result = GcTrace.Analyze(trace);
            GcTrace.Write(localPath, GcTrace.ToDocument(trace, result, appName, session.Target.Name));
            Console.Error.WriteLine(Program.GcTraceLine(localPath, trace, result));
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[qclr-run] warning: couldn't read or write the GC trace ({e.Message})");
        }
    }

    // Deletes the run's trace file on the target, once
    private void RemoveGcTrace()
    {
        var remote = Interlocked.Exchange(ref gcTraceRemote, null);
        if (remote is null) return;
        try { session.Run($"rm -f {RemoteShell.Quote(remote)}"); }
        catch (Exception e) when (IsQuiet(e)) { }
    }

    // <app>/.qclr-debug (0700, created before the upload: SFTP's mkdir takes no mode) and the run's token in it (0400),
    // which the runner checks as it checks its Unix socket's folder: every folder on the way, apps/ and the app's own
    // included, writable by its owner only. Under the lock, after the previous run was stopped: tokens and .part files
    // that earlier runs left (a killed qclr-run) go first. Returns the token's path.
    private string UploadToken(string app, string tokenFile)
    {
        var path = TokenPath(app, Guid.NewGuid().ToString("N"));
        var folder = RemoteShell.Join(app, DebugFolder);
        var (q, apps) = (RemoteShell.Quote(folder), RemoteShell.Quote(app[..app.LastIndexOf('/')]));
        session.Checked($"if [ -L {q} ]; then echo '{folder} is a symlink; refusing to use it' >&2; exit 1; fi; " +
                        $"chmod go-w {apps} {RemoteShell.Quote(app)} && mkdir -p {q} && chmod 700 {q} && " +
                        $"rm -f {q}/{TokenPrefix}* {q}/.{TokenPrefix}*.part", "preparing the debugger token's folder");
        lock (stoppers) tokenUploaded = path;
        using var content = File.OpenRead(tokenFile);
        session.WriteFile(path, content, 400);
        return path;
    }

    // Removes this run's token, once (the runner reads it at start; the run's end is the backstop)
    private void RemoveToken()
    {
        string? token;
        lock (stoppers) (token, tokenUploaded) = (tokenUploaded, null);
        if (token is null) return;
        try { session.Run($"rm -f {RemoteShell.Quote(token)}"); }
        catch (Exception e) when (IsQuiet(e)) { }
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
    private async Task StartAsync(string commandText, string exe, string app, StartupFilter? filter, Action? onListening = null)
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
            run = new AppRun(first[8..].Trim(), exe, app, session.CanReadProcesses ? "" : session.BootId);
            pumps = Pump(c, stdout, filter, onListening);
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

    // Copies the program's stdout (through the filter) and stderr to the console until the channel ends. With
    // onListening (a nanoCLR debug run), the runner's "Debugger listening" line calls it, and until then a runner line
    // rejecting a debugger option (printed before anything runs) adds the QCLR1053 error line, so the run ends as the
    // tool's error; after it, the program's own lines are never taken for one.
    private Task Pump(SshCommand c, StreamReader reader, StartupFilter? filter, Action? onListening)
    {
        var listening = false;
        var outTask = Task.Run(async () =>
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                foreach (var l in filter?.Push(line) ?? [line.TrimEnd('\r')]) Console.Out.WriteLine(l);
                if (onListening is not null && !Volatile.Read(ref listening) && IsListeningLine(line))
                {
                    Volatile.Write(ref listening, true);
                    onListening();
                }
            }
            // what the filter held back is the runner's own startup output (or its Done./Exiting.): shown for a runner
            // that ended on its own before the program printed, not for a run the user stopped (task 0014: a debug
            // session stopped at a breakpoint before any output)
            bool stoppedByUser;
            lock (stoppers) stoppedByUser = presses > 0;
            foreach (var l in filter?.End() ?? []) if (!stoppedByUser) Console.Out.WriteLine(l);
        });
        var errTask = Task.Run(async () =>
        {
            using var stderr = new StreamReader(c.ExtendedOutputStream);
            while (await stderr.ReadLineAsync() is { } line)
            {
                Console.Error.WriteLine(line.TrimEnd('\r'));
                if (onListening is not null && !Volatile.Read(ref listening) && RejectedDebugOption(line) is { } message)
                {
                    rejectedDebugOption = true;
                    Console.Error.WriteLine(new ToolException(message, "QCLR1053").CanonicalLine);
                }
            }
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
            connectionLost = true;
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

    // main.cpp's message for an option it doesn't know
    [GeneratedRegex(@"^error: unexpected argument '(--debug-[a-z-]+)'")]
    private static partial Regex RejectedOption();
    #endregion

    #region Fields
    public const string NanoClrRunner = "nanoFramework.nanoCLR.test";

    public const string MonoRunner = "mono-sgen";

    /// <summary>
    /// The runtime name a Tier 0 app's <c>deployed</c> line carries: it has no runtime folder, and no runtime folder is
    /// named this (theirs are kind-arch-hash), so the line keeps none from pruning.
    /// </summary>
    public const string NativeRuntimeName = "native";

    /// <summary>The start of the line on stderr that says the debugger can attach, followed by <c>127.0.0.1:PORT</c> (task 0013).</summary>
    public const string ReadyPrefix = "[qclr-run] debugger: ";

    /// <summary>The start of a <see cref="SymbolsLines"/> line, followed by a local folder (task 0014).</summary>
    public const string SymbolsPrefix = "[qclr-run] symbols: ";

    /// <summary>The app folder's folder for a nanoCLR debug run's token (task 0014); app files may not use it.</summary>
    public const string DebugFolder = ".qclr-debug";

    /// <summary>Added to a QClrDeploy'ed app's folder name for a nanoCLR debug run (task 0014), which leaves the deployed one alone.</summary>
    public const string DebugFolderSuffix = "-debug";

    /// <summary>The start of a run's token file name in <see cref="DebugFolder"/>, followed by the run's own id.</summary>
    public const string TokenPrefix = "token-";

    private readonly TargetSession session;

    private readonly Action<string> log;

    private readonly CancellationTokenSource cancel = new();

    // Guards presses, running, finished and the stop tasks between stop requests (Ctrl+C, stdin) and the run
    private readonly List<Task> stoppers = [];

    private SshCommand? command;

    // --debug's port forward to the agent, open for the whole run
    private ForwardedPortLocal? forward;

    // --gc-trace's file on the target, until it is copied back and deleted
    private string? gcTraceRemote;

    // StreamAsync lost the SSH connection: the target can't be reached to collect anything
    private bool connectionLost;

    /// <summary>The largest GC trace qclr-run reads: a Mono one holds a few bytes per pause, so anything near this is not one.</summary>
    public const long MaxGcTraceBytes = 256L * 1024 * 1024;

    // Copying the program's output, started as soon as its PID line arrives
    private Task? pumps;

    private Task? execution;

    private AppRun? run;

    private int presses;

    private bool running;

    // The program has ended: stop requests are ignored (guarded by stoppers)
    private bool finished;

    // The ready line has been printed (guarded by stoppers)
    private bool readyPrinted;

    // The runner refused a debugger option (QCLR1053): the run's exit code is the tool's error
    private volatile bool rejectedDebugOption;

    // The token uploaded for this run until it is removed (guarded by stoppers)
    private string? tokenUploaded;

    // The token's removal the ready line started
    private volatile Task? tokenRemoval;
    #endregion
}
