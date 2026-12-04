namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Renci.SshNet.Common;

/// <summary>
/// Uploads runtimes and apps under a target root, and cleans them (task 0011, "Remote layout" and "Uploads"). Every
/// method expects the caller to hold the <see cref="TargetLock"/>.
/// </summary>
public sealed class Deployer
{
    #region Constructors
    public Deployer(TargetSession session, string physicalRoot, Action<string> log)
    {
        this.session = session;
        this.root = physicalRoot;
        this.log = log;
    }
    #endregion

    #region Properties
    public string RuntimesFolder => RemoteShell.Join(root, "runtimes");

    public string AppsFolder => RemoteShell.Join(root, "apps");

    public string DeployedFile => RemoteShell.Join(root, "deployed");

    /// <summary>Bytes uploaded so far by this deployer.</summary>
    public long UploadedBytes { get; private set; }
    #endregion

    #region Methods
    /// <summary>
    /// Makes sure the runtime <paramref name="files"/> are on the target as <c>runtimes/&lt;kind&gt;-&lt;arch&gt;-&lt;hash&gt;</c>, and
    /// returns that folder. A new one is uploaded into a <c>.part</c> folder and renamed into place, after deleting
    /// other runtimes of the same kind and architecture that nothing refers to.
    /// </summary>
    /// <param name="forFolder">The folder that will use the runtime: its own <c>deployed</c> line is about to be replaced,
    /// so it doesn't keep its old runtime from being pruned.</param>
    /// <param name="cancel">Checked between files: Ctrl+C stops a large (Mono) runtime upload; its .part folder goes at
    /// the next run.</param>
    public string EnsureRuntime(string kind, string arch, IReadOnlyList<DeployFile> files, string? forFolder = null, CancellationToken cancel = default)
    {
        try { return UploadRuntime(kind, arch, files, forFolder, cancel); }
        catch (Exception e) when (e is SshException or IOException or ToolException) { throw UploadFailed(e); }
    }

    /// <summary>
    /// Uploads <paramref name="files"/> to <c>apps/&lt;folderName&gt;</c>: only those whose manifest entry differs, each to a
    /// unique <c>.part</c> renamed over the old file; then deletes files no longer in the set and writes the manifest.
    /// </summary>
    public string UploadApp(string folderName, IReadOnlyList<DeployFile> files)
    {
        try { return UploadAppFiles(folderName, files); }
        catch (Exception e) when (e is SshException or IOException or ToolException) { throw UploadFailed(e); }
    }

    /// <summary>The run recorded in <paramref name="app"/>'s <c>run.pid</c>, if it names that folder and a runtime under this root.</summary>
    public AppRun? ReadRun(string app) => AppRun.Read(session, app, RuntimesFolder);

    private string UploadRuntime(string kind, string arch, IReadOnlyList<DeployFile> files, string? forFolder, CancellationToken cancel)
    {
        var name = $"{RemoteShell.Name(kind, "runtime")}-{RemoteShell.Name(arch, "architecture")}-{Manifest.RuntimeHash(files)}";
        var folder = RemoteShell.Join(RuntimesFolder, name);
        var q = RemoteShell.Quote(RuntimesFolder);
        session.Checked($"mkdir -p {q} {RemoteShell.Quote(AppsFolder)} && for d in {q}/.*.part; do [ -e \"$d\" ] && rm -rf \"$d\"; done; true", "preparing the runtimes folder");
        // pruned on every run, not only before an upload: a folder moving back to a runtime that is already there
        // otherwise leaves its previous one behind with nothing referring to it
        Prune(keep: name, prefix: $"{kind}-{arch}-", replacing: forFolder);
        if (session.Run($"[ -d {RemoteShell.Quote(folder)} ]").Status == 0)
        {
            log($"runtime {name} is already on {session.Target.Name}");
            return folder;
        }
        var part = RemoteShell.Join(RuntimesFolder, $".{name}.{Guid.NewGuid():N}.part");
        MakeFolders(part, files);
        foreach (var f in files)
        {
            cancel.ThrowIfCancellationRequested();
            using (var stream = File.OpenRead(f.Local)) session.Sftp.UploadFile(stream, RemoteShell.Join(part, f.Relative), canOverride: false);
            UploadedBytes += f.Size;
        }
        // one chmod for the whole folder, not an SFTP round trip per file
        session.Checked($"chmod -R 700 {RemoteShell.Quote(part)}", "setting the runtime's modes");
        if (session.Run($"[ -e {RemoteShell.Quote(folder)} ]").Status == 0) session.Run($"rm -rf {RemoteShell.Quote(part)}");
        else session.Sftp.RenameFile(part, folder, isPosix: true);
        session.Run("sync");
        log($"uploaded runtime {name} ({files.Sum(f => f.Size) / 1024} KiB)");
        return folder;
    }

    /// <summary>Uploads <paramref name="files"/> to an absolute folder (a <c>QClrDeployDir</c>) as <see cref="UploadApp"/> does.</summary>
    public string UploadTo(string folder, IReadOnlyList<DeployFile> files)
    {
        try { return UploadFiles(RemoteShell.AbsolutePath(folder, "deploy folder"), files); }
        catch (Exception e) when (e is SshException or IOException or ToolException) { throw UploadFailed(e); }
    }

    /// <summary>The folder <see cref="UploadApp"/> uses for <paramref name="folderName"/>.</summary>
    public string AppFolder(string folderName) => RemoteShell.Join(AppsFolder, RemoteShell.Name(folderName, "app folder"));

    /// <summary>Records in <c>deployed</c> that <paramref name="folder"/> uses <paramref name="runtimeName"/>, replacing its old line.</summary>
    public void RecordDeployed(string runtimeName, string folder)
    {
        var lines = Deployed().Where(d => d.Folder != folder).Append((Runtime: runtimeName, Folder: folder)).Select(d => $"{d.Runtime} {d.Folder}\n");
        session.WriteText(DeployedFile, string.Concat(lines));
        session.Run("sync");
    }

    private string UploadAppFiles(string folderName, IReadOnlyList<DeployFile> files) =>
        UploadFiles(RemoteShell.Join(AppsFolder, RemoteShell.Name(folderName, "app folder")), files);

    private string UploadFiles(string app, IReadOnlyList<DeployFile> files)
    {
        var q = RemoteShell.Quote(app);
        session.Checked($"mkdir -p {q} && for f in {q}/.*.part; do [ -e \"$f\" ] && rm -f \"$f\"; done; true", "preparing the app folder");
        var manifestPath = RemoteShell.Join(app, ManifestName);
        var (upload, delete) = Manifest.Diff(files, session.ReadText(manifestPath));
        MakeFolders(app, upload);
        foreach (var f in upload)
        {
            using var stream = File.OpenRead(f.Local);
            session.WriteFile(RemoteShell.Join(app, f.Relative), stream, 600);
            UploadedBytes += f.Size;
        }
        if (delete.Count > 0) session.Checked($"cd {q} && rm -f {RemoteShell.QuoteAll(delete)}", "deleting old files");
        session.WriteText(manifestPath, Manifest.Format(files));
        session.Run("sync");
        log($"{app}: {upload.Count} of {files.Count} files uploaded, {delete.Count} deleted");
        return app;
    }

    /// <summary>Deletes app folders with no live run, and their <c>deployed</c> lines. Returns the deleted names.</summary>
    public IReadOnlyList<string> CleanApps()
    {
        var live = LiveRuns().Select(r => r.App).ToHashSet(StringComparer.Ordinal);
        var apps = List(AppsFolder);
        var deleted = apps.Where(a => !live.Contains(RemoteShell.Join(AppsFolder, a))).ToList();
        foreach (var a in deleted) session.Checked($"rm -rf {RemoteShell.Quote(RemoteShell.Join(AppsFolder, a))}", $"deleting app {a}");
        var paths = deleted.Select(a => RemoteShell.Join(AppsFolder, a)).ToHashSet(StringComparer.Ordinal);
        var lines = Deployed().Where(d => !paths.Contains(d.Folder)).Select(d => $"{d.Runtime} {d.Folder}\n");
        session.WriteText(DeployedFile, string.Concat(lines));
        session.Run("sync");
        return deleted;
    }

    /// <summary>Deletes runtimes that no deployed app and no live run refers to. Returns the deleted names.</summary>
    public IReadOnlyList<string> CleanRuntimes() => Prune(keep: null, prefix: "", replacing: null);

    /// <summary>The live runs recorded in <c>apps/*/run.pid</c> whose process is still the one recorded.</summary>
    public IReadOnlyList<AppRun> LiveRuns() =>
        List(AppsFolder).Select(a => ReadRun(RemoteShell.Join(AppsFolder, a)))
                        .OfType<AppRun>().Where(r => r.IsLive(session)).ToList();

    /// <summary>The <c>deployed</c> file: one <c>runtime-name folder</c> line per deployed folder.</summary>
    public IReadOnlyList<(string Runtime, string Folder)> Deployed() =>
        (session.ReadText(DeployedFile) ?? "").Split('\n')
            .Select(l => l.Trim().Split(' ', 2)).Where(p => p.Length == 2)
            .Select(p => (p[0], p[1])).ToList();

    private IReadOnlyList<string> Prune(string? keep, string prefix, string? replacing)
    {
        var referenced = Deployed().Where(d => d.Folder != replacing).Select(d => d.Runtime)
            .Concat(LiveRuns().Select(r => RuntimeOf(r.Exe)).OfType<string>())
            .ToHashSet(StringComparer.Ordinal);
        var deleted = List(RuntimesFolder)
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n != keep && !referenced.Contains(n)).ToList();
        foreach (var n in deleted)
        {
            session.Checked($"rm -rf {RemoteShell.Quote(RemoteShell.Join(RuntimesFolder, n))}", $"deleting runtime {n}");
            log($"deleted unused runtime {n}");
        }
        if (deleted.Count > 0) session.Run("sync");
        return deleted;
    }

    // A failed upload says how full the target is (the QEMU guest's /tmp is 61 MB)
    private ToolException UploadFailed(Exception e)
    {
        string df;
        try { df = session.Run($"df -k {RemoteShell.Quote(root)}").Output.Trim(); }
        catch (Exception) { df = "(df failed too)"; }
        // runtimes are pruned before uploading to free space, so a deployed app's run.sh may now name a deleted one
        return new ToolException($"uploading to {session.Target.Name} failed: {e.Message}; once there is room, run or deploy again " +
                                 $"(a deployed app's run.sh may name a runtime pruned to make space)\n{df}", inner: e);
    }

    private string? RuntimeOf(string exe) =>
        exe.StartsWith(RuntimesFolder + "/", StringComparison.Ordinal) ? exe[(RuntimesFolder.Length + 1)..].Split('/')[0] : null;

    // The names in a folder (no dot-names), or none if it doesn't exist
    private IReadOnlyList<string> List(string folder) =>
        session.Run($"ls {RemoteShell.Quote(folder)} 2>/dev/null").Output
               .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Where(RemoteShell.IsName).ToList();

    private void MakeFolders(string under, IEnumerable<DeployFile> files)
    {
        var folders = files.Select(f => f.Relative).Where(r => r.Contains('/'))
                           .Select(r => RemoteShell.Join(under, r[..r.LastIndexOf('/')])).Distinct().Prepend(under);
        session.Checked($"mkdir -p {RemoteShell.QuoteAll(folders)}", "creating folders");
    }
    #endregion

    #region Fields
    public const string ManifestName = ".qclr-manifest";

    private readonly TargetSession session;

    private readonly string root;

    private readonly Action<string> log;
    #endregion
}

/// <summary>
/// A run recorded in an app folder's <c>run.pid</c>: the PID, the program's path (the runner or mono-sgen) and the
/// app folder. It is live only while that PID runs that program with an argument inside the app folder, so a
/// recycled PID is never mistaken for it (task 0011, "Leftover runs").
/// </summary>
public sealed record AppRun(string Pid, string Exe, string App)
{
    #region Methods
    public static string PathIn(string app) => RemoteShell.Join(app, "run.pid");

    /// <summary>
    /// Reads <paramref name="app"/>'s <c>run.pid</c>. It is ignored unless it names <paramref name="app"/> itself and a
    /// program under <paramref name="runtimesFolder"/>, so a malformed file can't match an unrelated process.
    /// </summary>
    public static AppRun? Read(TargetSession session, string app, string runtimesFolder)
    {
        var lines = (session.ReadText(PathIn(app)) ?? "").Split('\n', StringSplitOptions.TrimEntries);
        return lines.Length >= 3 && lines[0].Length > 0 && lines[0].All(char.IsAsciiDigit) && lines[2] == app
               && lines[1].StartsWith(runtimesFolder + "/", StringComparison.Ordinal) && RemoteShell.IsAbsolutePath(lines[1])
            ? new(lines[0], lines[1], lines[2]) : null;
    }

    public void Write(TargetSession session) => session.WriteText(PathIn(App), $"{Pid}\n{Exe}\n{App}\n");

    /// <summary>Deletes <c>run.pid</c> if it still records this run.</summary>
    public void Forget(TargetSession session)
    {
        var p = RemoteShell.Quote(PathIn(App));
        session.Run($"[ \"$(head -1 {p} 2>/dev/null)\" = {RemoteShell.Quote(Pid)} ] && rm -f {p}");
    }

    public bool IsLive(TargetSession session) => session.Process(Pid) is { } p && Matches(p.Exe, p.Args);

    /// <summary>Whether a process with this executable and arguments is this run.</summary>
    public bool Matches(string exe, IReadOnlyList<string> args) =>
        exe == Exe && args.Skip(1).Any(a => a.StartsWith(App + "/", StringComparison.Ordinal));

    /// <summary>
    /// Stops this run if it is live: SIGTERM, up to <paramref name="graceSeconds"/> to exit, then SIGKILL. Returns
    /// whether it is gone.
    /// </summary>
    public bool Stop(TargetSession session, double graceSeconds = 3)
    {
        if (!IsLive(session)) return true;
        session.Run($"kill -TERM {RemoteShell.Quote(Pid)}");
        if (WaitGone(session, graceSeconds)) return true;
        return Kill(session);
    }

    /// <summary>SIGKILL, if this run is still live; returns whether it is gone within 2 s.</summary>
    public bool Kill(TargetSession session)
    {
        if (!IsLive(session)) return true;
        session.Run($"kill -KILL {RemoteShell.Quote(Pid)}");
        return WaitGone(session, 2);
    }

    private bool WaitGone(TargetSession session, double seconds)
    {
        for (var waited = 0.0; waited < seconds; waited += 0.2)
        {
            if (!session.Alive(Pid)) return true;
            System.Threading.Thread.Sleep(200);
        }
        return !session.Alive(Pid);
    }
    #endregion
}
