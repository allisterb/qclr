namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

/// <summary>The output of one remote command.</summary>
public sealed record RemoteResult(int? Status, string Output, string Error);

/// <summary>
/// SSH connections to one target: an <see cref="SshClient"/> for commands and an <see cref="SftpClient"/> for files,
/// both checking the host key against known_hosts (task 0011, "SSH sessions").
/// </summary>
public sealed class TargetSession : IDisposable
{
    #region Constructors
    private TargetSession(Target target, SshClient ssh, SftpClient sftp, Action<string> log)
    {
        Target = target;
        Ssh = ssh;
        Sftp = sftp;
        this.log = log;
    }
    #endregion

    #region Properties
    public Target Target { get; }

    public SshClient Ssh { get; }

    public SftpClient Sftp { get; }

    /// <summary>The PID of the sshd-session process serving <see cref="Ssh"/>'s connection; it exits with the connection.</summary>
    public string SessionPid => _sessionPid ??= Checked("echo $PPID").Trim();

    public string Uid => _uid ??= Checked("id -u").Trim();
    #endregion

    #region Methods
    /// <summary>Connects to <paramref name="target"/>. Refuses a host that known_hosts doesn't list, or a key it doesn't trust.</summary>
    public static TargetSession Connect(Target target, Action<string> log)
    {
        var knownHosts = KnownHosts.Load(target.KnownHostsFile);
        foreach (var w in knownHosts.Warnings) log($"warning: {target.KnownHostsFile} {w}");
        var algorithms = knownHosts.AlgorithmsFor(target.Host, target.Port);
        if (algorithms.Count == 0)
            throw new ToolException($"{KnownHosts.HostName(target.Host, target.Port)} has no key in {target.KnownHostsFile}: add it with 'qclr-run target add {target.Name} --host-key SHA256:…'");
        var info = ConnectionInfoFor(target, algorithms);
        var ssh = new SshClient(info) { KeepAliveInterval = keepAlive };
        var sftp = new SftpClient(info) { KeepAliveInterval = keepAlive };
        string? refused = null;
        void Check(object? _, HostKeyEventArgs e)
        {
            var verdict = knownHosts.Verify(target.Host, target.Port, e.HostKey);
            e.CanTrust = verdict == HostKeyVerdict.Trusted;
            if (!e.CanTrust) refused = $"{target.Host} offered host key {KnownHosts.KeyTypeOf(e.HostKey)} {KnownHosts.Fingerprint(e.HostKey)}, which {target.KnownHostsFile} {verdict switch
            {
                HostKeyVerdict.Revoked => "REVOKES",
                _ => "DOES NOT MATCH (the key changed, or this is a different machine)"
            }}; refusing to connect";
        }
        ssh.HostKeyReceived += Check;
        sftp.HostKeyReceived += Check;
        try
        {
            ssh.Connect();
            sftp.Connect();
        }
        catch (Exception e) when (e is SshException or System.Net.Sockets.SocketException or TimeoutException)
        {
            ssh.Dispose();
            sftp.Dispose();
            throw new ToolException(refused ?? $"cannot connect to {target.User}@{target.Host}:{target.Port}: {e.Message}", inner: e);
        }
        log($"connected to {target.Name} ({info.ServerVersion}, {info.CurrentKeyExchangeAlgorithm}, {info.CurrentHostKeyAlgorithm})");
        return new(target, ssh, sftp, log);
    }

    /// <summary>Connection settings for <paramref name="target"/>, offering only <paramref name="hostKeyAlgorithms"/> (all if null).</summary>
    public static ConnectionInfo ConnectionInfoFor(Target target, IReadOnlySet<string>? hostKeyAlgorithms)
    {
        var info = new ConnectionInfo(target.Host, target.Port, target.User,
                                      new PrivateKeyAuthenticationMethod(target.User, LoadKey(target.IdentityFile)))
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        if (hostKeyAlgorithms is not null)
            foreach (var name in info.HostKeyAlgorithms.Keys.Where(k => !hostKeyAlgorithms.Contains(k)).ToList())
                info.HostKeyAlgorithms.Remove(name);
        return info;
    }

    /// <summary>Runs a command and returns its status and output.</summary>
    public RemoteResult Run(string command)
    {
        using var c = Ssh.CreateCommand(command);
        c.Execute();
        return new(c.ExitStatus, c.Result, c.Error);
    }

    /// <summary>Runs a command and returns its output, throwing if it exits nonzero.</summary>
    public string Checked(string command, string? what = null)
    {
        var r = Run(command);
        return r.Status == 0 ? r.Output
             : throw new ToolException($"{what ?? "a command"} failed on {Target.Name} (exit {r.Status?.ToString() ?? "-"}): {(r.Error + r.Output).Trim()}");
    }

    /// <summary>
    /// Creates <paramref name="root"/> (mode 0700) if it doesn't exist, checks it, and returns its physical path. It must
    /// not be a symlink, must be a directory the user owns that no one else can write, and every parent on the
    /// physical path must be owned by root or the user and not writable by others unless sticky (OpenSSH StrictModes).
    /// It must also be the tool's own: it holds a <c>.qclr-root</c> marker, written when the folder is new or empty, so
    /// <c>clean</c> never deletes from a folder like <c>/data</c> that someone pointed a target at. <paramref name="setting"/>
    /// names what chose the folder, for the messages.
    /// </summary>
    public string EnsureSafeFolder(string root, string setting = "--root")
    {
        RemoteShell.AbsolutePath(root, "remote folder");
        if (root == "/") throw new ToolException($"target '{Target.Name}': '/' can't be used; choose another {setting}");
        var q = RemoteShell.Quote(root);
        var r = Run($"""
            if [ ! -e {q} ] && [ ! -L {q} ]; then mkdir -m 700 {q} 2>/dev/null || [ -d {q} ] || exit 3; fi
            if [ -L {q} ]; then echo symlink; exit 4; fi
            if [ ! -d {q} ]; then echo notdir; exit 4; fi
            cd -P {q} || exit 3
            d=$(pwd -P)
            echo "physical $d"
            while :; do ls -ldn "$d" | head -1; [ "$d" = / ] && break; d=$(dirname "$d"); done
            """);
        if (r.Status == 4) throw new ToolException($"{root} on {Target.Name} is {(r.Output.Trim() == "symlink" ? "a symlink" : "not a folder")}; refusing to use it");
        if (r.Status != 0) throw new ToolException($"cannot create or enter {root} on {Target.Name}: {(r.Error + r.Output).Trim()}");
        var lines = r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var physical = lines[0]["physical ".Length..].Trim();
        if (FolderChecks.PhysicalPathProblem(physical, lines.Length - 1) is { } pathProblem)
            throw new ToolException($"{root} on {Target.Name}: {pathProblem}; choose another {setting} ({(r.Error + r.Output).Trim()})");
        var problem = FolderChecks.Problem(lines.Skip(1).ToList(), Uid);
        if (problem is not null) throw new ToolException($"{root} on {Target.Name} (physically {physical}) is unsafe: {problem}");
        var p = RemoteShell.Quote(physical);
        var marked = Run($"""
            [ -f {p}/{RootMarker} ] && exit 0
            entries=$(ls -A {p}) || exit 5
            [ -z "$entries" ] && : > {p}/{RootMarker} && exit 0
            exit 5
            """);
        return marked.Status == 0 ? physical
             : throw new ToolException($"{root} on {Target.Name} isn't empty and has no {RootMarker}, so it isn't the tool's folder; choose another {setting} (an empty or new folder)");
    }

    /// <summary>Whether the process exists.</summary>
    public bool Alive(string pid) => Run($"kill -0 {RemoteShell.Quote(pid)} 2>/dev/null").Status == 0;

    /// <summary>The executable and arguments of a live process, or null if it is gone.</summary>
    public (string Exe, IReadOnlyList<string> Args)? Process(string pid)
    {
        var p = RemoteShell.Quote(pid);
        var r = Run($"cat /proc/{p}/exefile && echo && tr '\\0' '\\n' < /proc/{p}/cmdline");
        if (r.Status != 0) return null;
        var lines = r.Output.Split('\n');
        return (lines[0].TrimEnd('\0'), lines.Skip(1).Where(l => l.Length > 0).ToList());
    }

    /// <summary>Writes a remote file atomically: a unique <c>.part</c> beside it, its mode, then a POSIX rename over it.</summary>
    public void WriteFile(string path, Stream content, short mode)
    {
        var dir = path[..path.LastIndexOf('/')];
        var part = RemoteShell.Join(dir, $".{path[(path.LastIndexOf('/') + 1)..]}.{Guid.NewGuid():N}.part");
        Sftp.UploadFile(content, part, canOverride: false);
        Sftp.ChangePermissions(part, mode);
        Sftp.RenameFile(part, path, isPosix: true);
    }

    public void WriteText(string path, string text, short mode = 600) => WriteFile(path, new MemoryStream(Encoding.UTF8.GetBytes(text)), mode);

    /// <summary>A remote file's text, or null if it doesn't exist.</summary>
    public string? ReadText(string path) => Sftp.Exists(path) ? Sftp.ReadAllText(path) : null;

    public void Dispose()
    {
        Sftp.Dispose();
        Ssh.Dispose();
    }

    private static PrivateKeyFile LoadKey(string path)
    {
        if (!File.Exists(path)) throw new ToolException($"identity file {path} doesn't exist");
        try { return new PrivateKeyFile(path); }
        catch (SshPassPhraseNullOrEmptyException)
        {
            if (Console.IsInputRedirected) throw new ToolException($"{path} needs a passphrase, and there is no console to ask for it (ssh-agent isn't supported)");
            Console.Error.Write($"Passphrase for {path}: ");
            var passphrase = new StringBuilder();
            for (var k = Console.ReadKey(intercept: true); k.Key != ConsoleKey.Enter; k = Console.ReadKey(intercept: true))
                if (k.Key == ConsoleKey.Backspace) { if (passphrase.Length > 0) passphrase.Length--; }
                else passphrase.Append(k.KeyChar);
            Console.Error.WriteLine();
            try { return new PrivateKeyFile(path, passphrase.ToString()); }
            catch (SshException e) { throw new ToolException($"cannot load {path}: {e.Message}"); }
        }
        catch (SshException e) { throw new ToolException($"cannot load {path}: {e.Message}"); }
    }
    #endregion

    #region Fields
    /// <summary>The marker file that makes a folder a QCLR root.</summary>
    public const string RootMarker = ".qclr-root";

    private static readonly TimeSpan keepAlive = TimeSpan.FromSeconds(15);

    private readonly Action<string> log;

    private string? _sessionPid;

    private string? _uid;
    #endregion
}

/// <summary>Checks on <c>ls -ldn</c> lines for a folder and its parents (task 0011, "Remote layout").</summary>
public static class FolderChecks
{
    #region Methods
    /// <summary>
    /// What is wrong with a folder's physical path (<c>pwd -P</c>) given how many <c>ls -ldn</c> lines came back for it
    /// and its parents, or null. The tool handles only <see cref="RemoteShell.NameCharacters"/> names (a symlinked
    /// parent could resolve to any name), and every folder from it up to <c>/</c> must have been listed.
    /// </summary>
    public static string? PhysicalPathProblem(string physical, int lsLineCount) =>
        !RemoteShell.IsAbsolutePath(physical) ? $"its physical path '{physical}' isn't an absolute path of {RemoteShell.NameCharacters} names"
        : lsLineCount != physical.Split('/', StringSplitOptions.RemoveEmptyEntries).Length + 1 ? $"not every parent of {physical} could be listed"
        : null;

    /// <summary>
    /// <paramref name="lsLines"/> is <c>ls -ldn</c> of the folder, then each parent up to <c>/</c>. Returns what is wrong,
    /// or null if the folder is safe for <paramref name="uid"/>.
    /// </summary>
    public static string? Problem(IReadOnlyList<string> lsLines, string uid)
    {
        if (lsLines.Count == 0) return "no ls output";
        for (var i = 0; i < lsLines.Count; i++)
        {
            // QNX: "drwxrwxrwt  11 0 0 4096 2026-12-04 16:54 /data/var/tmp" (GNU splits the date in two); the
            // physical path has no spaces, so its name is the last field
            var f = lsLines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 7 || f[0].Length < 10) return $"unexpected ls output '{lsLines[i]}'";
            var (mode, owner, name) = (f[0], f[2], f[^1]);
            var groupOrOtherWritable = mode[5] == 'w' || mode[8] == 'w';
            if (i == 0)
            {
                if (owner != uid) return $"it is owned by uid {owner}, not {uid}";
                if (groupOrOtherWritable) return $"it is writable by group or others ({mode})";
            }
            else
            {
                if (owner != "0" && owner != uid) return $"parent {name} is owned by uid {owner}";
                if (groupOrOtherWritable && mode[9] is not ('t' or 'T')) return $"parent {name} is writable by others and not sticky ({mode})";
            }
        }
        return null;
    }
    #endregion
}
