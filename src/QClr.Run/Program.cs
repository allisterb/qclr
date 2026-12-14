namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

/// <summary>qclr-run: deploy, run and stop QCLR apps on QNX targets over SSH (task 0011).</summary>
public static class Program
{
    #region Methods
    public static async Task<int> Main(string[] args)
    {
        try
        {
            // the SDK passes everything but the program's arguments in a response file, command name included
            if (args is [var first, ..] && first.StartsWith('@'))
                args = [.. Arguments.ReadResponseFile(first[1..]), .. args[1..]];
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine(Usage);
                return args.Length == 0 ? ToolError : 0;
            }
            var rest = args[1..];
            return args[0] switch
            {
                "run" => await RunAsync(rest),
                "deploy" => Deploy(rest),
                "target" => Target(rest),
                "unlock" => Unlock(rest),
                "clean" => Clean(rest),
                "check-references" => CheckReferences(rest),
                "gdb-options" => GdbOptions(rest),
                "gdb-clean" => GdbClean(rest),
                "gc-trace" => ConvertGcTrace(rest),
                "restore-log" => rest switch
                {
                    [var assets, var project] => RestoreLog.Print(assets, project),
                    [var assets, var project, var graph] => RestoreLog.Print(assets, project, graph),
                    _ => throw new ToolException("restore-log ASSETS_FILE PROJECT [TARGET_GRAPH]", "QCLR1043")
                },
                var other => throw new ToolException($"unknown command '{other}' (qclr-run --help)")
            };
        }
        catch (ToolException e)
        {
            Console.Error.WriteLine(e.CanonicalLine);
            return ToolError;
        }
        catch (Exception e) when (e is SshException or IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            Console.Error.WriteLine($"qclr-run : error : {e.Message}");
            return ToolError;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"qclr-run : error : internal error, {e.GetType().Name}: {e.Message}");
            return ToolError;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        var (a, target, request) = Request(args, ["-v", "--stop-on-stdin"], [.. DebugOptionNames, "--gc-trace"]);
        if (request.Runtime == "nanoclr" && request.ProgramArguments.Count > 0)
            throw new ToolException("the posix nanoCLR runner takes no program arguments", "QCLR1043");
        request = request with { GcTrace = GcTraceOption(a.Option("--gc-trace"), request) };
        // a fixed port is checked before connecting, so a busy one fails at once
        if (request.Debug is { Port: > 0 } debug) DebugOptions.CheckLocalPort(debug.Port);
        var log = Logger(a.Flag("-v"));
        using var session = TargetSession.Connect(target, log);
        var runner = new Runner(session, log);
        // after Connect: the identity key's passphrase prompt reads the console too
        if (a.Flag("--stop-on-stdin") && Console.IsInputRedirected) WatchForStop(Console.In, runner.RequestStop);
        var root = session.EnsureSafeFolder(target.Root);
        return await runner.RunAsync(root, request);
    }

    /// <summary>
    /// <c>--gc-trace FILE</c> (task 0027): the local JSON file's full path, or null without the option. Mono only, and
    /// not with the user's own EventPipe or MONO_DIAGNOSTICS settings (QCLR1043).
    /// </summary>
    public static string? GcTraceOption(string? path, RunRequest request)
    {
        if (path is null) return null;
        if (path.Trim().Length == 0) throw new ToolException("--gc-trace needs a file name", "QCLR1043");
        if (request.Runtime != "mono")
            throw new ToolException(request.Runtime == "native"
                ? "--gc-trace is for Mono apps: a Tier 0 program has no garbage collector"
                : "--gc-trace is for Mono apps; nanoCLR's isn't supported yet", "QCLR1043");
        if (GcTrace.Conflict(request.Environment) is { } name)
            throw new ToolException($"--gc-trace sets the EventPipe and MONO_DIAGNOSTICS variables itself; remove --env {name}", "QCLR1043");
        return Path.GetFullPath(path);
    }

    // gc-trace IN.nettrace OUT.json: a NetTrace file (from --gc-trace's file mode or dotnet-trace) to the JSON qclr-run writes
    private static int ConvertGcTrace(string[] args)
    {
        if (args is not [var input, var output]) throw new ToolException("gc-trace IN.nettrace OUT.json", "QCLR1043");
        var size = new FileInfo(input).Length;
        if (size > Runner.MaxGcTraceBytes)
            throw new ToolException($"{input} is {size / (1024 * 1024)} MiB, over the {Runner.MaxGcTraceBytes / (1024 * 1024)} MiB a GC trace may be", "QCLR1043");
        NetTrace trace;
        try { trace = NetTrace.Read(File.ReadAllBytes(input), GcTrace.Keep); }
        catch (FormatException e) { throw new ToolException($"{input}: {e.Message}", "QCLR1043"); }
        var result = GcTrace.Analyze(trace);
        GcTrace.Write(output, GcTrace.ToDocument(trace, result, Path.GetFileNameWithoutExtension(input), ""));
        Console.WriteLine(GcTraceLine(Path.GetFullPath(output), trace, result));
        return 0;
    }

    /// <summary>The <see cref="GcTrace.Prefix"/> line: the JSON file's path, then a short summary after " (".</summary>
    public static string GcTraceLine(string path, NetTrace trace, GcTrace.Result result)
    {
        var s = GcTrace.Summarize(result.Pauses);
        var notes = (trace.Truncated ? ", trace cut short" : "") + (trace.LostEvents > 0 ? $", {trace.LostEvents} events lost" : "");
        return FormattableString.Invariant($"{GcTrace.Prefix}{path} ({s.Count} pauses, max {s.MaxMs:0.###} ms, total {s.TotalMs:0.###} ms{notes})");
    }

    /// <summary>
    /// <c>--stop-on-stdin</c> (task 0013), for a debug adapter, which shares no console with qclr-run: each "stop" line
    /// calls <paramref name="requestStop"/> (as Ctrl+C: the second kills), and so does the end of
    /// <paramref name="input"/> if no "stop" came before it. Reads on a background thread, which it returns.
    /// </summary>
    public static System.Threading.Thread WatchForStop(TextReader input, Action requestStop)
    {
        var thread = new System.Threading.Thread(() =>
        {
            var stops = 0;
            try
            {
                while (input.ReadLine() is { } line)
                    if (line.Trim() == "stop")
                    {
                        stops++;
                        requestStop();
                    }
            }
            // any failure to read is the end of input: an exception escaping this thread would end qclr-run uncleaned
            catch (Exception) { }
            if (stops == 0) requestStop();
        }) { IsBackground = true, Name = "stop-on-stdin" };
        thread.Start();
        return thread;
    }

    private static int Deploy(string[] args)
    {
        // parsed as run's options are (a response file included), for a coded error rather than "unknown option"
        var pre = Arguments.Parse(args, "-v", "--stop-on-stdin");
        if (DebugOptionNames.FirstOrDefault(o => pre.Option(o) is not null) is { } debugOption)
            throw new ToolException($"{debugOption} is for run, not deploy: run.sh never starts under the debugger", "QCLR1043");
        if (pre.Flag("--stop-on-stdin"))
            throw new ToolException("--stop-on-stdin is for run, not deploy: deploy doesn't start the program", "QCLR1043");
        if (pre.Option("--gc-trace") is not null)
            throw new ToolException("--gc-trace is for run, not deploy: run.sh never traces", "QCLR1043");
        var (a, target, request) = Request(args, ["-v"], "--deploy-dir");
        if (request.ProgramArguments.Count > 0) throw new ToolException("deploy takes no program arguments", "QCLR1043");
        var log = Logger(a.Flag("-v"));
        using var session = TargetSession.Connect(target, log);
        var root = session.EnsureSafeFolder(target.Root);
        // Ctrl+C stops between steps, so the lock is released
        using var cancel = new System.Threading.CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            var folder = new Runner(session, log).Deploy(root, request, a.Option("--deploy-dir"), cancel.Token);
            Console.WriteLine($"deployed {request.AppName} to {target.Name}:{folder}; start it there with {folder}/run.sh");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("[qclr-run] deploy stopped");
            return 130;
        }
        finally { Console.CancelKeyPress -= onCancel; }
    }

    // The options run and deploy share
    private static (Arguments Args, Target Target, RunRequest Request) Request(string[] args, string[] flags, params string[] extra)
    {
        var a = Arguments.Parse(args, flags).Only([.. extra, "--runtime", "--app-name", "--target", "--arch", "--interpreter", "--mono-runtime", "--env", "--targets-file", "--native-file", "--executable"]);
        var runtime = a.Required("--runtime");
        if (runtime is not ("nanoclr" or "mono" or "native")) throw new ToolException($"--runtime must be nanoclr, mono or native, not '{runtime}'");
        var target = TargetStore.Load(a.Option("--targets-file")).Resolve(a.Option("--target"));
        var arch = a.Option("--arch") is { Length: > 0 } given ? given : target.Arch;
        if (!QClr.Run.Target.Architectures.Contains(arch)) throw new ToolException($"--arch must be one of {string.Join(", ", QClr.Run.Target.Architectures)}");
        // native libraries are Mono's: nanoCLR has no P/Invoke (task 0012), and a Tier 0 program links its code in
        if (runtime != "mono" && a.All("--native-file").Count > 0)
            throw new ToolException($"--native-file is for Mono apps: {(runtime == "nanoclr" ? "the nanoCLR runner has no P/Invoke" : "a Tier 0 program is one static executable")}", "QCLR1043");
        if (runtime != "native" && a.All("--executable").Count > 0)
            throw new ToolException("--executable is for Tier 0 (--runtime native) programs", "QCLR1043");
        var debug = Debug(a, runtime);
        var specs = a.All("--native-file").Select(NativeFileSpec.Parse).ToList();
        var (natives, warnings) = NativeLibraries.Select(specs, arch);
        foreach (var w in warnings) Console.Error.WriteLine($"[qclr-run] {w}");
        var appName = RemoteShell.Name(a.Required("--app-name"), "--app-name");
        var executable = runtime == "native" ? [Executable(a.All("--executable"), arch, appName)] : Array.Empty<DeployFile>();
        var request = new RunRequest(runtime, appName, arch,
                                     DeploySet(a.Positional.Select(AppFile).Concat(natives.Select(n => n.File)).Concat(executable)),
                                     runtime switch
                                     {
                                         "nanoclr" => NanoClrRuntimeFiles(a, arch, debug is not null),
                                         "mono" => MonoRuntimeFiles(a.Option("--mono-runtime"), arch),
                                         _ => []
                                     },
                                     a.All("--env").Select(RemoteShell.EnvironmentVariable).ToList(), a.Program, a.Flag("-v"), natives, debug);
        if (request.AppFiles.Count == 0) throw new ToolException("no files to deploy");
        if (runtime == "mono" && !request.AppFiles.Any(f => f.Relative == request.AppName + ".dll"))
            throw new ToolException($"the deploy set has no {request.AppName}.dll at its top level, so Mono has nothing to start");
        // the app folder comes first in MONO_PATH, so an app's own CoreLib (a self-contained build) would replace Mono's
        if (runtime == "mono" && request.AppFiles.Any(f => f.Relative.Equals("System.Private.CoreLib.dll", StringComparison.OrdinalIgnoreCase)))
            throw new ToolException("the deploy set has its own System.Private.CoreLib.dll, which would replace Mono's: build framework-dependent (no SelfContained or RuntimeIdentifier)");
        return (a, target, request);
    }

    /// <summary>
    /// <c>--debug</c> and what goes with it (QCLR1043 for a bad combination): Mono needs nothing more (task 0013);
    /// nanoCLR needs <c>--debug-token-file</c> (task 0014) and may name a debugger build with <c>--debug-interpreter</c>.
    /// </summary>
    public static DebugOptions? Debug(Arguments a, string runtime)
    {
        var debug = DebugOptions.Parse(a.Option("--debug"), a.Option("--debug-timeout"));
        if (runtime == "native" && debug is not null)
            throw new ToolException("--debug is for nanoCLR and Mono apps: a Tier 0 program has no debugger", "QCLR1043");
        var (token, interpreter) = (a.Option("--debug-token-file"), a.Option("--debug-interpreter"));
        if (debug is null && (token ?? interpreter) is not null)
            throw new ToolException("--debug-token-file and --debug-interpreter need --debug", "QCLR1043");
        if (runtime == "mono" && (token ?? interpreter) is not null)
            throw new ToolException("--debug-token-file and --debug-interpreter are for nanoCLR apps: Mono's debugger agent takes neither", "QCLR1043");
        if (runtime != "nanoclr" || debug is null) return debug;
        return token is null
            ? throw new ToolException("--debug on nanoCLR needs --debug-token-file (QClrDebugTokenFile with dotnet run): its debugger takes only a client with that token", "QCLR1043")
            : debug.WithTokenFile(token);
    }

    /// <summary>
    /// The app's files, one per path: the same content listed twice is kept once (the first), different content at one
    /// path is refused, and so are the names the tool writes into the app folder itself.
    /// </summary>
    public static IReadOnlyList<DeployFile> DeploySet(IEnumerable<DeployFile> files)
    {
        string[] reserved = ["run.sh", "run.pid", Deployer.ManifestName, TargetSession.RootMarker];
        var set = files.GroupBy(f => f.Relative, StringComparer.Ordinal).Select(g =>
            g.Select(f => f.Sha256).Distinct().Count() == 1 ? g.First()
            : throw new ToolException($"the deploy set has different files at {g.Key}: {string.Join(", ", g.Select(f => f.Local))}")).ToList();
        return set.FirstOrDefault(f => reserved.Contains(f.Relative, StringComparer.OrdinalIgnoreCase) ||
                                       f.Relative.Equals(Runner.DebugFolder, StringComparison.OrdinalIgnoreCase) ||
                                       f.Relative.StartsWith(Runner.DebugFolder + "/", StringComparison.OrdinalIgnoreCase)) is { } clash
            ? throw new ToolException($"the deploy set has {clash.Relative} ({clash.Local}), a name qclr-run keeps for its own file in the app folder")
            : set;
    }

    // The runner from --interpreter, or with --debug from --debug-interpreter when given, whose native contracts must
    // then be --interpreter's, the build the app runs on without the debugger
    private static IReadOnlyList<DeployFile> NanoClrRuntimeFiles(Arguments a, string arch, bool debugging)
    {
        var files = InterpreterFiles(a.Option("--interpreter"), arch);
        if (!debugging || a.Option("--debug-interpreter") is not { } debugPattern) return files;
        var debugFiles = InterpreterFiles(debugPattern, arch, "QClrDebugInterpreterBuild");
        NativeContracts.CheckSame(a.Option("--interpreter")!.Replace("{arch}", arch), debugPattern.Replace("{arch}", arch));
        return debugFiles;
    }

    // A runtime-only Mono stage (mono_qnx_run.py --runtime-only): mono-sgen and lib/ with CoreLib, the class libraries
    // and the native shims; "{arch}" in the path is the target's
    private static IReadOnlyList<DeployFile> MonoRuntimeFiles(string? pattern, string arch)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            throw new ToolException("no Mono runtime: set QClrMonoRuntime (or --mono-runtime) to a folder from mono_qnx_run.py --runtime-only; {arch} in it becomes the target's", "QCLR1042");
        var dir = Path.GetFullPath(pattern.Replace("{arch}", arch));
        if (!File.Exists(Path.Combine(dir, Runner.MonoRunner)) || !File.Exists(Path.Combine(dir, "lib", "System.Private.CoreLib.dll")))
            throw new ToolException($"no Mono runtime at {dir} (QClrMonoRuntime '{pattern}'): it needs {Runner.MonoRunner} and lib/System.Private.CoreLib.dll (mono_qnx_run.py --runtime-only)", "QCLR1042");
        // only a runtime-only stage: an ordinary stage-<arch> has an app in it, which would change the runtime's hash
        // (its folder name on the target) with every app
        if (!File.Exists(Path.Combine(dir, MonoRuntimeMarker)))
            throw new ToolException($"{dir} isn't a runtime-only Mono stage (no {MonoRuntimeMarker}): make one with mono_qnx_run.py --runtime-only", "QCLR1042");
        return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                        .Where(f => Path.GetFileName(f) != MonoRuntimeMarker)
                        .Select(f => DeployFile.Of(f, Path.GetRelativePath(dir, f).Replace('\\', '/')))
                        .OrderBy(f => f.Relative, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// A Tier 0 program's executable for <paramref name="arch"/> (task 0017), from <c>--executable ARCH|FILE</c> specs (the
    /// SDK builds one per architecture): deployed at the app folder's top level as <paramref name="appName"/>.
    /// </summary>
    public static DeployFile Executable(IReadOnlyList<string> specs, string arch, string appName)
    {
        var parsed = specs.Select(s => s.IndexOf('|') is var bar and > 0
            ? (Arch: s[..bar], File: s[(bar + 1)..])
            : throw new ToolException($"--executable '{s}' must be ARCH|FILE", "QCLR1043")).ToList();
        foreach (var p in parsed.Where(p => !QClr.Run.Target.Architectures.Contains(p.Arch)))
            throw new ToolException($"--executable '{p.Arch}|{p.File}': the architecture must be one of {string.Join(", ", QClr.Run.Target.Architectures)}", "QCLR1043");
        return parsed.Where(p => p.Arch == arch).ToList() switch
        {
            [var one] => File.Exists(one.File) ? DeployFile.Of(one.File, appName) : throw new ToolException($"Tier 0 executable {one.File} doesn't exist: build the project", "QCLR1054"),
            [] => throw new ToolException($"no Tier 0 executable for {arch}, the target's architecture: build for it (QClrArch unset builds x86_64 and aarch64)", "QCLR1054"),
            _ => throw new ToolException($"more than one Tier 0 executable for {arch}", "QCLR1043")
        };
    }

    // "local" or "local|relative": a file of the deploy set, at its file name unless a relative path is given (MSBuild's
    // backslashes become slashes)
    private static DeployFile AppFile(string spec)
    {
        var bar = spec.IndexOf('|');
        var (local, relative) = bar < 0 ? (spec, Path.GetFileName(spec)) : (spec[..bar], spec[(bar + 1)..].Replace('\\', '/'));
        return File.Exists(local) ? DeployFile.Of(local, relative) : throw new ToolException($"deploy file {local} doesn't exist");
    }

    // The posix runner and its library from an interpreter build folder; "{arch}" in the path is the target's
    private static IReadOnlyList<DeployFile> InterpreterFiles(string? pattern, string arch, string setting = "QClrInterpreterBuild")
    {
        if (string.IsNullOrWhiteSpace(pattern))
            throw new ToolException("no nanoCLR interpreter: set QClrInterpreterBuild (or --interpreter) to a posix nanoCLR build folder; {arch} in it becomes the target's", "QCLR1042");
        var dir = pattern.Replace("{arch}", arch);
        var runner = Path.Combine(dir, "bin", Runner.NanoClrRunner);
        var library = Path.Combine(dir, "lib", "nanoFramework.nanoCLR.so");
        return File.Exists(runner) && File.Exists(library)
            ? [DeployFile.Of(runner, Runner.NanoClrRunner), DeployFile.Of(library, "lib/nanoFramework.nanoCLR.so")]
            : throw new ToolException($"no posix nanoCLR build at {dir} ({setting} '{pattern}'): it needs bin/{Runner.NanoClrRunner} and lib/nanoFramework.nanoCLR.so", "QCLR1042");
    }

    private static int Target(string[] args)
    {
        var a = Arguments.Parse(args, "--default", "-v");
        if (a.Positional.ElementAtOrDefault(0) != "add") a.Only("--targets-file");
        var store = TargetStore.Load(a.Option("--targets-file"));
        var name = a.Positional.ElementAtOrDefault(1);
        switch (a.Positional.ElementAtOrDefault(0))
        {
            case "add":
                return AddTarget(a.Only("--host", "--port", "--user", "--identity", "--known-hosts", "--arch", "--root", "--host-key", "--targets-file", "--qconn-port"),
                                 store, name ?? throw new ToolException("target add NAME --host HOST [--identity KEY] …"));
            case "list":
                foreach (var t in store.Targets)
                    Console.WriteLine($"{(t.IsDefault ? "*" : " ")} {t.Name,-16} {t.User}@{t.Host}:{t.Port}  {t.Arch,-8} {t.Root}  qconn {t.QconnPort}");
                if (store.Targets.Count == 0) Console.WriteLine($"no targets in {store.Path}");
                return 0;
            case "remove":
                if (!store.Remove(name ?? throw new ToolException("target remove NAME"))) throw new ToolException($"target '{name}' is not in {store.Path}", "QCLR1044");
                store.Save();
                return 0;
            case "default":
                store.SetDefault(name ?? throw new ToolException("target default NAME"));
                store.Save();
                return 0;
            case "resolve":
                Console.WriteLine(name is null ? store.Describe(store.Resolve(null).Name) : store.Describe(name));
                return 0;
            default:
                throw new ToolException("target add|list|remove|default|resolve");
        }
    }

    // Saves a target only after connecting to it with a host key that known_hosts trusts, or that --host-key names
    // (then added to known_hosts). The architecture comes from the target's uname -p unless --arch is given (QNX's
    // uname -m is the machine, e.g. x86pc; -p is the processor, x86_64 or aarch64le).
    private static int AddTarget(Arguments a, TargetStore store, string name)
    {
        var log = Logger(a.Flag("-v"));
        var user = a.Option("--user") ?? QClr.Run.Target.DefaultUser;
        var target = new Target(name, a.Required("--host"), int.TryParse(a.Option("--port") ?? "22", out var port) ? port : 0,
                                user, a.Option("--identity") ?? "", a.Option("--known-hosts"),
                                a.Option("--arch") ?? "x86_64", a.Option("--root") ?? TargetStore.RootForReplacement(store.Find(name), user),
                                a.Flag("--default") || store.Targets.Count == 0 || store.Find(name)?.IsDefault == true,
                                // a replaced target keeps its qconn port unless one is given
                                a.Option("--qconn-port") is { } qconn
                                    ? (int.TryParse(qconn, out var q) ? q : throw new ToolException($"--qconn-port '{qconn}' is not a port number", "QCLR1043"))
                                : (store.Find(name)?.QconnPort ?? QClr.Run.Target.DefaultQconnPort)).Validated();
        // before connecting: a refused target must not touch known_hosts
        store.CheckAccepts(target);
        var knownHosts = KnownHosts.Load(target.KnownHostsFile);
        foreach (var w in knownHosts.Warnings) log($"warning: {target.KnownHostsFile} {w}");
        var algorithms = knownHosts.AlgorithmsFor(target.Host, target.Port);
        byte[]? offered = null;
        var verdict = HostKeyVerdict.UnknownHost;
        var trusted = false;
        var pinned = a.Option("--host-key");
        using var ssh = new SshClient(TargetSession.ConnectionInfoFor(target, algorithms.Count > 0 ? algorithms : null, log));
        ssh.HostKeyReceived += (_, e) =>
        {
            offered = e.HostKey;
            verdict = knownHosts.Verify(target.Host, target.Port, e.HostKey);
            e.CanTrust = trusted = verdict == HostKeyVerdict.Trusted || (verdict == HostKeyVerdict.UnknownHost && pinned == KnownHosts.Fingerprint(e.HostKey));
        };
        try { ssh.Connect(); }
        catch (SshConnectionException) when (offered is not null && !trusted)
        {
            var fingerprint = $"{KnownHosts.KeyTypeOf(offered)} {KnownHosts.Fingerprint(offered)}";
            throw new ToolException(verdict switch
            {
                HostKeyVerdict.Revoked => $"{target.Host} offered {fingerprint}, which {target.KnownHostsFile} revokes",
                HostKeyVerdict.Mismatch => $"{target.Host} offered {fingerprint}, which differs from its key in {target.KnownHostsFile}; if the target was reinstalled, remove its old line there first",
                _ when pinned is not null => $"{target.Host} offered {fingerprint}, not {pinned}",
                _ => $"{target.Host} offered {fingerprint}, which {target.KnownHostsFile} doesn't list. Check it on the target's console " +
                     "(ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub, or the key file your image uses), then rerun with --host-key " + KnownHosts.Fingerprint(offered)
            });
        }
        catch (Exception e) when (e is SshException or System.Net.Sockets.SocketException)
        {
            throw new ToolException($"cannot connect to {target.User}@{target.Host}:{target.Port}: {e.Message}{TargetSession.LoginHint(target, e)}");
        }
        Console.WriteLine($"host key {KnownHosts.KeyTypeOf(offered!)} {KnownHosts.Fingerprint(offered!)}");
        if (pinned is not null && verdict == HostKeyVerdict.Trusted && pinned != KnownHosts.Fingerprint(offered!))
            log($"warning: --host-key {pinned} ignored: {target.KnownHostsFile} already trusts the key {target.Host} offered");
        if (verdict == HostKeyVerdict.UnknownHost && offered is not null)
        {
            var file = target.KnownHostsFile;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            var separator = File.Exists(file) && new FileInfo(file).Length > 0 && !File.ReadAllText(file).EndsWith('\n') ? "\n" : "";
            File.AppendAllText(file, separator + KnownHosts.Line(target.Host, target.Port, offered) + "\n");
            Console.WriteLine($"added {KnownHosts.Fingerprint(offered)} for {KnownHosts.HostName(target.Host, target.Port)} to {file}");
        }
        if (a.Option("--arch") is null)
        {
            using var c = ssh.RunCommand("uname -p");
            var processor = c.Result.Trim();
            target = target with { Arch = processor.StartsWith("aarch64") ? "aarch64" : processor.StartsWith("x86_64") ? "x86_64" : throw new ToolException($"unknown processor '{processor}' from uname -p; pass --arch") };
        }
        log($"connected: {ssh.ConnectionInfo.ServerVersion}");
        // reloaded: the file may have changed (VS shares it) while this connected, the default included
        store = TargetStore.Load(store.Path);
        target = target with { IsDefault = a.Flag("--default") || store.Targets.Count == 0 || store.Find(name)?.IsDefault == true };
        store.Put(target);
        store.Save();
        Console.WriteLine($"target {target.Name}: {target.User}@{target.Host}:{target.Port}, {target.Arch}, root {target.Root}, qconn port {target.QconnPort}{(target.IsDefault ? ", default" : "")} ({store.Path})");
        return 0;
    }

    private static int Unlock(string[] args)
    {
        var a = Arguments.Parse(args, "-v").Only("--targets-file");
        var target = TargetStore.Load(a.Option("--targets-file")).Resolve(a.Positional.ElementAtOrDefault(0) ?? throw new ToolException("unlock TARGET"));
        using var session = TargetSession.Connect(target, Logger(a.Flag("-v")));
        Console.WriteLine(TargetLock.Break(session, session.EnsureSafeFolder(target.Root)) is { } removed
            ? $"removed the lock on {target.Name}, {removed}" : $"{target.Name} is not locked");
        return 0;
    }

    private static int Clean(string[] args)
    {
        var a = Arguments.Parse(args, "--apps", "--runtimes", "--all", "-v").Only("--targets-file");
        var (apps, runtimes) = (a.Flag("--apps") || a.Flag("--all"), a.Flag("--runtimes") || a.Flag("--all"));
        if (!apps && !runtimes) throw new ToolException("clean TARGET --apps|--runtimes|--all");
        var target = TargetStore.Load(a.Option("--targets-file")).Resolve(a.Positional.ElementAtOrDefault(0) ?? throw new ToolException("clean TARGET --apps|--runtimes|--all"));
        var log = Logger(a.Flag("-v"));
        using var session = TargetSession.Connect(target, log);
        var root = session.EnsureSafeFolder(target.Root);
        using var _ = TargetLock.Acquire(session, root, log);
        var deployer = new Deployer(session, root, log);
        if (apps) foreach (var n in deployer.CleanApps()) Console.WriteLine($"deleted app {n}");
        if (runtimes) foreach (var n in deployer.CleanRuntimes()) Console.WriteLine($"deleted runtime {n}");
        return 0;
    }

    // QClr.Sdk's Tier 0 reference check (task 0017): QCLR1065 lines, exit 1 if any; needs no target
    private static int CheckReferences(string[] args)
    {
        var errors = Tier0References.Check(args.Where(a => a.Length > 0));
        foreach (var e in errors) Console.Error.WriteLine(new ToolException(e, "QCLR1065").CanonicalLine);
        return errors.Count == 0 ? 0 : 1;
    }

    // Tier 0 debugging in VS (task 0019): writes MIEngine's launch options for the target's architecture; doesn't connect
    private static int GdbOptions(string[] args)
    {
        var a = Arguments.Parse(args).Only("--runtime", "--executable", "--app-name", "--target", "--targets-file", "--arch", "--relay",
                                           "--qnx-host", "--qnx-target", "--source-root", "--source-map", "--arguments-file", "--out");
        if (a.Positional.Count > 0) throw new ToolException($"gdb-options takes no files ('{a.Positional[0]}'); program arguments go after --", "QCLR1043");
        // the SDK's response file says so; GDB debugs Tier 0 programs only
        if (a.Option("--runtime") is { } runtime && runtime != "native")
            throw new ToolException($"gdb-options is for Tier 0 (--runtime native) programs, not {runtime}", "QCLR1043");
        var target = TargetStore.Load(a.Option("--targets-file")).Resolve(a.Option("--target"));
        var arch = a.Option("--arch") is { Length: > 0 } given ? given : target.Arch;
        if (!QClr.Run.Target.Architectures.Contains(arch)) throw new ToolException($"--arch must be one of {string.Join(", ", QClr.Run.Target.Architectures)}", "QCLR1043");
        var appName = RemoteShell.Name(a.Required("--app-name"), "--app-name");
        var (relay, qnxHost, qnxTarget) = (Path.GetFullPath(a.Required("--relay")), Path.GetFullPath(a.Required("--qnx-host")), Path.GetFullPath(a.Required("--qnx-target")));
        if (!File.Exists(relay)) throw new ToolException($"no qclr-gdb at {relay}", "QCLR1069");
        if (!File.Exists(GdbLaunchOptions.GdbPath(qnxHost, arch)))
            throw new ToolException($"no GDB for {arch} at {GdbLaunchOptions.GdbPath(qnxHost, arch)}: --qnx-host must be the SDP's host\\win64\\x86_64 folder", "QCLR1069");
        var request = new GdbLaunchRequest(Path.GetFullPath(Executable(a.All("--executable"), arch, appName).Local), arch, appName, target.Host,
                                           target.QconnPort, relay, qnxHost, qnxTarget,
                                           [.. ArgumentsFile(a.Option("--arguments-file")), .. a.Program], Guid.NewGuid().ToString("N"),
                                           a.All("--source-root").Select(Path.GetFullPath).ToList(),
                                           a.All("--source-map").Select(m => SourceMap(m, arch)).ToList());
        var xml = GdbLaunchOptions.Build(request);
        var output = Path.GetFullPath(a.Required("--out"));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, xml);
        Console.WriteLine($"[qclr-run] gdb options: {output} (target {target.Name}, qconn {target.Host}:{target.QconnPort}, {arch})");
        Console.WriteLine($"[qclr-run] remote program: {GdbLaunchOptions.RemotePath(appName, request.SessionId)}");
        Console.WriteLine($"[qclr-run] in VS's Command Window: Debug.MIDebugLaunch /Executable:{CommandWindowPath(request.Executable)} /OptionsFile:{CommandWindowPath(output)}");
        return 0;
    }

    /// <summary>
    /// <c>--arguments-file</c>: one program argument per line (UTF-8, a BOM ignored; a CR ending a line dropped, the last
    /// one included; no line after a final LF), so an IDE passes arguments without a command line's quoting. None without
    /// a file, or for an empty one.
    /// </summary>
    public static IReadOnlyList<string> ArgumentsFile(string? path)
    {
        if (path is null) return [];
        if (!File.Exists(path)) throw new ToolException($"--arguments-file {path} doesn't exist", "QCLR1043");
        var text = File.ReadAllText(path, new System.Text.UTF8Encoding(false));
        if (text.Length == 0) return [];
        var lines = text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        return text.EndsWith('\n') ? lines[..^1] : lines;
    }

    // Removes a gdb-options upload from the target (task 0019): QNX's GDB can't delete remote files, so the IDE calls
    // this when its session ends. Only a path gdb-options makes is accepted.
    private static int GdbClean(string[] args)
    {
        var a = Arguments.Parse(args, "-v").Only("--target", "--targets-file");
        var remote = a.Positional is [var one] ? one : throw new ToolException("gdb-clean [--target NAME] REMOTE_PROGRAM", "QCLR1043");
        if (!GdbLaunchOptions.IsRemotePath(remote))
            throw new ToolException($"'{remote}' isn't a gdb-options upload ({GdbLaunchOptions.RemoteFolder}/qclr-debug-<32 hex>-<app>)", "QCLR1043");
        var target = TargetStore.Load(a.Option("--targets-file")).Resolve(a.Option("--target"));
        using var session = TargetSession.Connect(target, Logger(a.Flag("-v")));
        session.Checked($"rm -f {RemoteShell.Quote(remote)}", "removing the upload");
        Console.WriteLine($"[qclr-run] removed {target.Name}:{remote}");
        return 0;
    }

    // --source-map EDITOR|COMPILE: "{arch}" in either becomes the target's
    private static (string Editor, string CompileTime) SourceMap(string spec, string arch) =>
        spec.Replace("{arch}", arch).Split('|') is [var editor, var compileTime] && editor.Length > 0 && compileTime.Length > 0
            ? (Path.GetFullPath(editor), Path.GetFullPath(compileTime))
            : throw new ToolException($"--source-map '{spec}' must be EDITOR_FOLDER|COMPILE_TIME_FOLDER", "QCLR1043");

    private static string CommandWindowPath(string path) => path.Contains(' ') ? $"\"{path}\"" : path;

    // Warnings always reach stderr; the rest only with -v
    private static Action<string> Logger(bool verbose) =>
        s => { if (verbose || s.StartsWith("warning:")) Console.Error.WriteLine($"[qclr-run] {s}"); };
    #endregion

    #region Fields
    /// <summary>Exit code for the tool's own errors, as docker run uses (task 0011, "Exit codes").</summary>
    public const int ToolError = 125;

    /// <summary>The options that belong to <c>run --debug</c>, which <c>deploy</c> refuses.</summary>
    public static readonly string[] DebugOptionNames = ["--debug", "--debug-timeout", "--debug-token-file", "--debug-interpreter"];

    /// <summary>The file mono_qnx_run.py --runtime-only writes into a runtime-only stage.</summary>
    public const string MonoRuntimeMarker = ".qclr-mono-runtime";

    private const string Usage = """
        qclr-run: deploy, run and stop QCLR apps on QNX targets over SSH (task 0011).

          qclr-run run     [@rsp] --runtime nanoclr|mono|native --app-name NAME
                           (--interpreter DIR | --mono-runtime DIR | --executable ARCH|FILE... (native))
                           [--target NAME] [--arch ARCH] [--env NAME=VALUE]... [--native-file ARCH|FILE[|NAME]]... (Mono only)
                           [--debug PORT [--debug-timeout SECONDS]
                            [--debug-token-file FILE [--debug-interpreter DIR]] (nanoCLR)] [--stop-on-stdin]
                           [--gc-trace FILE.json (Mono)] [-v] FILE[|PATH]... [-- ARGS (Mono and native)]
          qclr-run deploy  [@rsp] (the run options but --debug*, --stop-on-stdin) [--deploy-dir /abs/folder]: uploads
                           and writes run.sh, doesn't run
          qclr-run target  add NAME --host HOST [--identity KEY] [--port 22] [--user qnxuser] [--known-hosts FILE]
                               [--arch x86_64|aarch64] [--root /tmp/qclr, /tmp/qclr-USER unless root] [--qconn-port 8000]
                               [--default] [--host-key SHA256:...]   (replacing NAME keeps its root, for the same user,
                               and qconn port unless given)
          qclr-run target  list | remove NAME | default NAME | resolve [NAME]
          qclr-run unlock  TARGET
          qclr-run clean   TARGET --apps|--runtimes|--all
          qclr-run check-references [@rsp] FILE[|LABEL]...: QClr.Sdk's Tier 0 check that every reference is built on
                           QClr.Rt (QCLR1065, exit 1)
          qclr-run restore-log ASSETS_FILE PROJECT [TARGET_GRAPH]: QClr.Sdk's Tier 0 report of NuGet's restore errors
                           and warnings (project.assets.json logs, those for TARGET_GRAPH) as MSBuild lines; exit 1 if any
                           is an error
          qclr-run gdb-options [@rsp] --executable ARCH|FILE... --app-name NAME --relay QCLR-GDB --qnx-host DIR
                           --qnx-target DIR --out FILE [--target NAME] [--arch ARCH] [--source-root DIR]...
                           [--source-map EDITOR_DIR|COMPILE_DIR]... ({arch} allowed) [--arguments-file FILE] [-- ARGS]:
                           VS's MIEngine launch options for debugging a Tier 0 Debug build on the target through its
                           qconn port and qclr-gdb (task 0019); connects to nothing. The program is uploaded to the
                           "remote program" path it prints; --arguments-file has one program argument per line, before
                           any after --.
          qclr-run gdb-clean [--target NAME] REMOTE_PROGRAM: deletes that upload from the target over SSH, after the
                           debugging session (GDB can't)
          qclr-run gc-trace IN.nettrace OUT.json: the GC pauses in a Mono NetTrace file (from run --gc-trace or
                           dotnet-trace with Microsoft-DotNETRuntimeMonoProfiler:0x1) as qclr-run's JSON

        The target is --target, else QCLR_TARGET, else the default in the targets file: --targets-file, else
        QCLR_TARGETS_FILE, else the nearest qclr.targets.json in the current folder or above it, else the per-user file.
        Every target command reads and changes that file. A qclr.targets.json can't name a known_hosts file (QCLR1055).
        --interpreter and --mono-runtime may contain {arch}.

        A target logs in with its identity file (an SSH private key). Without one it uses a password: QCLR_SSH_PASSWORD,
        (only for the target QCLR_SSH_PASSWORD_FOR names as user@host:port, if it is set), else, for qnxuser (the default
        user) or root, QNX's default password (the user name), with a warning. The host key is checked
        against known_hosts first either way.

        --runtime native runs a Tier 0 program (task 0017): a static QNX executable per architecture, given as
        --executable ARCH|FILE; the target architecture's goes into the app folder as NAME and runs with no runtime
        folder. Its exit status is the program's, fail-fast reason codes (64-76) included.

        --debug PORT starts the program held for a debugger (for --debug-timeout seconds, default 300) and forwards
        127.0.0.1:PORT (0: a free one) to it over SSH. Mono runs under its soft-debugger agent: the line
        "[qclr-run] debugger: 127.0.0.1:PORT" says the forward is open and the program is starting; the agent listens
        a moment later, so a debugger retries its handshake for a few seconds. Until something attaches, any program
        on this PC can reach the agent, which runs as the target user. nanoCLR runs under its wire-protocol debugger,
        which takes only a client that authenticates with the content of --debug-token-file (1 to 64 bytes, uploaded
        to <app>/.qclr-debug/token-<id> for the run): "[qclr-run] symbols: DIR" lines name the local folders of the .pe
        files (their .pdbx and .pdb), then "[qclr-run] debugger: 127.0.0.1:PORT nanoclr" says the runner listens.
        --debug-interpreter DIR is the posix nanoCLR build with the debugger (NANO_POSIX_ENABLE_DEBUGGER); its
        native_assemblies.json must match --interpreter's (QCLR1053). A nanoCLR debug run of a deployed app runs from
        apps/<name>-nanoclr-debug (kept until clean --apps) and leaves the deployed folder alone; each kind of run
        stops the other's live program first. --stop-on-stdin: a "stop" line, or the end of
        redirected stdin without one, stops the run as Ctrl+C does.

        --gc-trace FILE.json (Mono): the program runs with EventPipe writing Mono's GC events to a file in /dev/shmem
        on the target (no diagnostic port is opened); after the run qclr-run copies it back, deletes it there, and writes
        FILE.json with every stop-the-world pause and a summary, then prints "[qclr-run] gc trace: FILE.json (...)".
        A run that is killed keeps what was streamed before. Not with --env DOTNET_EventPipe*, DOTNET_EnableEventPipe,
        MONO_DIAGNOSTICS or DOTNET_EnableDiagnostics (or their COMPlus_ forms; QCLR1043). A child Mono the program
        starts inherits the variables and writes to the same file.

        Exit codes: the program's status; 128+n if it ended on QNX signal n; 130 if you stopped it (Ctrl+C);
        255 if the connection was lost; 125 for qclr-run's own errors. The posix nanoCLR runner exits 0, even after an unhandled
        exception; 1 if it can't start its debugger or no debugger attaches within --debug-attach-timeout.
        """;
    #endregion
}
