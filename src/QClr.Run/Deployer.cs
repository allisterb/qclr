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
        RefuseSymlinkedFolders(AppFolder(folderName), files);
        try { return UploadAppFiles(folderName, files); }
        catch (Exception e) when (e is SshException or IOException or ToolException) { throw UploadFailed(e); }
    }

    /// <summary>
    /// The run recorded in <paramref name="app"/>'s <c>run.pid</c>, if it names that folder and a runtime under this root,
    /// or the folder's own Tier 0 executable.
    /// </summary>
    public AppRun? ReadRun(string app) => AppRun.Read(session, app, RuntimesFolder);

    private string UploadRuntime(string kind, string arch, IReadOnlyList<DeployFile> files, string? forFolder, CancellationToken cancel)
    {
        var name = $"{RemoteShell.Name(kind, "runtime")}-{RemoteShell.Name(arch, "architecture")}-{Manifest.RuntimeHash(files)}";
        var folder = RemoteShell.Join(RuntimesFolder, name);
        var q = RemoteShell.Quote(RuntimesFolder);
        session.Checked($"mkdir -p {q} {RemoteShell.Quote(AppsFolder)} && {ClearParts(q, folders: true)}", "preparing the runtimes folder");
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
        RefuseSymlinkedFolders(RemoteShell.AbsolutePath(folder, "deploy folder"), files);
        try { return UploadFiles(folder, files); }
        catch (Exception e) when (e is SshException or IOException or ToolException) { throw UploadFailed(e); }
    }

    /// <summary>The folder <see cref="UploadApp"/> uses for <paramref name="folderName"/>.</summary>
    public string AppFolder(string folderName) => RemoteShell.Join(AppsFolder, RemoteShell.Name(folderName, "app folder"));

    /// <summary>Records in <c>deployed</c> that <paramref name="folder"/> uses <paramref name="runtimeName"/>, replacing its old line.</summary>
    public void RecordDeployed(string runtimeName, string folder)
    {
        session.WriteText(DeployedFile, FormatDeployed(Deployed(), runtimeName, folder));
        session.Run("sync");
    }

    private string UploadAppFiles(string folderName, IReadOnlyList<DeployFile> files) =>
        UploadFiles(RemoteShell.Join(AppsFolder, RemoteShell.Name(folderName, "app folder")), files);

    private string UploadFiles(string app, IReadOnlyList<DeployFile> files)
    {
        var q = RemoteShell.Quote(app);
        session.Checked($"mkdir -p {q} && {ClearParts(q, folders: false)}", "preparing the app folder");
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
        // also the lines of deploy folders that no longer exist (a QClrDeployDir someone deleted)
        var lines = LiveDeployed().Where(d => !paths.Contains(d.Folder)).Select(d => $"{d.Runtime} {d.Folder}\n");
        session.WriteText(DeployedFile, string.Concat(lines));
        session.Run("sync");
        return deleted;
    }

    /// <summary>Deletes runtimes that no deployed app and no live run refers to. Returns the deleted names.</summary>
    public IReadOnlyList<string> CleanRuntimes() => Prune(keep: null, prefix: "", replacing: null);

    /// <summary>
    /// The live runs recorded in the <c>run.pid</c> of <c>apps/*</c> and of the deployed folders (which run.sh writes)
    /// whose process is still the one recorded.
    /// </summary>
    public IReadOnlyList<AppRun> LiveRuns()
    {
        var apps = List(AppsFolder).Select(a => RemoteShell.Join(AppsFolder, a)).ToList();
        var deployed = Deployed().Select(d => d.Folder).Where(RemoteShell.IsAbsolutePath).Except(apps, StringComparer.Ordinal).ToList();
        return apps.Select(ReadRun).Concat(DeployedRuns(deployed)).OfType<AppRun>().Where(r => r.IsLive(session)).ToList();
    }

    /// <summary>
    /// Shell text that prints, for each folder that is a real directory the user owns, a <c>&lt;marker&gt; folder</c> line
    /// and the first 4 KiB of its <c>run.pid</c> if that is a regular file. A deployed folder lies outside the checked
    /// root and may have been replaced since its deploy, so its run.pid is never read through a symlink, a FIFO or a
    /// device. The caller passes a fresh random <paramref name="marker"/>, so a file's content can't fake a header.
    /// </summary>
    public static string ReadRunsCommand(IEnumerable<string> folders, string marker = "@@") =>
        $"for d in {RemoteShell.QuoteAll(folders)}; do [ -d \"$d\" ] && [ ! -L \"$d\" ] && [ -O \"$d\" ] && " +
        $"[ -f \"$d/run.pid\" ] && [ ! -L \"$d/run.pid\" ] && {{ echo {RemoteShell.Quote(marker)}\" $d\"; head -c 4096 \"$d/run.pid\"; echo; }}; done; true";

    /// <summary>Parses <see cref="ReadRunsCommand"/>'s output (made with the same <paramref name="marker"/>) into the runs it names.</summary>
    public static IReadOnlyList<AppRun> ParseRuns(string output, string runtimesFolder, string marker = "@@")
    {
        var runs = new List<AppRun>();
        string? folder = null;
        var text = new System.Text.StringBuilder();
        void Flush()
        {
            if (folder is not null && AppRun.Parse(text.ToString(), folder, runtimesFolder) is { } run) runs.Add(run);
            text.Clear();
        }
        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith(marker + " ", StringComparison.Ordinal)) { Flush(); folder = line[(marker.Length + 1)..].TrimEnd('\r'); }
            else text.Append(line).Append('\n');
        }
        Flush();
        return runs;
    }

    private IEnumerable<AppRun> DeployedRuns(IReadOnlyList<string> folders)
    {
        if (folders.Count == 0) return [];
        var marker = "@@" + Guid.NewGuid().ToString("N");
        return ParseRuns(session.Checked(ReadRunsCommand(folders, marker), "reading the deployed runs"), RuntimesFolder, marker);
    }

    /// <summary>The <c>deployed</c> file: one <c>runtime-name folder</c> line per deployed folder.</summary>
    public IReadOnlyList<(string Runtime, string Folder)> Deployed() => ParseDeployed(session.ReadText(DeployedFile));

    /// <summary>Parses a <c>deployed</c> file: one <c>runtime-name folder</c> line per folder; other lines are ignored.</summary>
    public static IReadOnlyList<(string Runtime, string Folder)> ParseDeployed(string? text) =>
        (text ?? "").Split('\n')
            .Select(l => l.Trim().Split(' ', 2)).Where(p => p.Length == 2 && p[0].Length > 0 && p[1].Length > 0)
            .Select(p => (p[0], p[1])).ToList();

    /// <summary>Rewrites <paramref name="deployed"/> with <paramref name="folder"/>'s line replaced (or added).</summary>
    public static string FormatDeployed(IEnumerable<(string Runtime, string Folder)> deployed, string runtimeName, string folder) =>
        string.Concat(deployed.Where(d => d.Folder != folder).Append((Runtime: runtimeName, Folder: folder)).Select(d => $"{d.Runtime} {d.Folder}\n"));

    /// <summary>
    /// The runtime folders to delete: those named <paramref name="prefix"/>…, other than <paramref name="keep"/>, that no
    /// live run uses and no <c>deployed</c> line names, counting only lines whose folder still exists and not the line
    /// of <paramref name="replacing"/>, the folder about to get a new runtime.
    /// </summary>
    public static IReadOnlyList<string> PruneCandidates(IEnumerable<string> runtimes, IEnumerable<(string Runtime, string Folder)> deployed,
                                                         IReadOnlySet<string> existingFolders, IEnumerable<string> liveRuntimes,
                                                         string? keep, string prefix, string? replacing)
    {
        var referenced = deployed.Where(d => existingFolders.Contains(d.Folder) && d.Folder != replacing).Select(d => d.Runtime)
                                 .Concat(liveRuntimes).ToHashSet(StringComparer.Ordinal);
        return runtimes.Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n != keep && !referenced.Contains(n)).ToList();
    }

    private IReadOnlyList<string> Prune(string? keep, string prefix, string? replacing)
    {
        var all = Deployed();
        var deleted = PruneCandidates(List(RuntimesFolder), all, ExistingFolders(all), LiveRuns().Select(r => RuntimeOf(r.Exe)).OfType<string>(),
                                      keep, prefix, replacing);
        foreach (var n in deleted)
        {
            session.Checked($"rm -rf {RemoteShell.Quote(RemoteShell.Join(RuntimesFolder, n))}", $"deleting runtime {n}");
            log($"deleted unused runtime {n}");
        }
        if (deleted.Count > 0) session.Run("sync");
        return deleted;
    }

    // The deployed lines whose folder still exists: a deleted QClrDeployDir no longer keeps its runtime
    private IReadOnlyList<(string Runtime, string Folder)> LiveDeployed()
    {
        var all = Deployed();
        var existing = ExistingFolders(all);
        return all.Where(d => existing.Contains(d.Folder)).ToList();
    }

    // Which of the deployed folders exist on the target. Checked: a failed command must not read as "every folder is
    // gone", which would prune deployed apps' runtimes.
    private IReadOnlySet<string> ExistingFolders(IEnumerable<(string Runtime, string Folder)> deployed)
    {
        var folders = deployed.Select(d => d.Folder).Where(RemoteShell.IsAbsolutePath).Distinct().ToList();
        return folders.Count == 0 ? new HashSet<string>()
            : session.Checked($"for d in {RemoteShell.QuoteAll(folders)}; do [ -d \"$d\" ] && echo \"$d\"; done; true", "checking the deployed folders")
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Shell text that deletes the leftover <c>.part</c> files (and, with <paramref name="folders"/>, the runtime
    /// <c>.part</c> folders) in <paramref name="quotedFolder"/>, truncating every file first. Only the tool's own names
    /// match, <c>.&lt;name&gt;.&lt;32 hex&gt;.part</c>, so a user's own <c>.x.part</c> in a QClrDeployDir is left alone.
    /// The SFTP connection of a killed tool sometimes outlives it (measured on the QEMU guest, 2026-12-04, in about half
    /// the runs), and its sftp-server keeps the file open; deleting an open file doesn't free its blocks, truncating it
    /// does. A symlink is removed, never followed; a file that can't be truncated is still deleted.
    /// </summary>
    public static string ClearParts(string quotedFolder, bool folders) =>
        "qclr_trunc() { for qclr_t in \"$1\"/* \"$1\"/.[!.]* \"$1\"/..?*; do [ -L \"$qclr_t\" ] && continue; " +
        "if [ -d \"$qclr_t\" ]; then (qclr_trunc \"$qclr_t\"); elif [ -f \"$qclr_t\" ]; then { true > \"$qclr_t\"; } 2>/dev/null; fi; done; }; " +
        // in an app folder, a .part sits beside its file, in subfolders too (de/, data/): every real subfolder is visited
        "qclr_clear() { " +
        $"for qclr_p in \"$1\"/.*.{string.Concat(Enumerable.Repeat("[0-9a-f]", 32))}.part; do " +
        "if [ -L \"$qclr_p\" ]; then rm -f \"$qclr_p\"; continue; fi; " +
        (folders ? "if [ -d \"$qclr_p\" ]; then qclr_trunc \"$qclr_p\"; elif [ -f \"$qclr_p\" ]; then { true > \"$qclr_p\"; } 2>/dev/null; else continue; fi; "
                 : "[ -f \"$qclr_p\" ] || continue; { true > \"$qclr_p\"; } 2>/dev/null; ") +
        "rm -rf \"$qclr_p\"; done; " +
        (folders ? "" : "for qclr_s in \"$1\"/* \"$1\"/.[!.]* \"$1\"/..?*; do [ -d \"$qclr_s\" ] && [ ! -L \"$qclr_s\" ] && (qclr_clear \"$qclr_s\"); done; ") +
        "}; " +
        $"qclr_clear {quotedFolder}; true";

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

    /// <summary>
    /// The subfolders, at every level, of <paramref name="relatives"/> (relative file paths), e.g. <c>a/b/c.txt</c> gives
    /// <c>a</c> and <c>a/b</c>.
    /// </summary>
    public static IEnumerable<string> Subfolders(IEnumerable<string> relatives) =>
        relatives.Where(r => r.Contains('/')).SelectMany(r =>
        {
            var parts = r.Split('/')[..^1];
            return Enumerable.Range(1, parts.Length).Select(n => string.Join('/', parts.Take(n)));
        }).Distinct(StringComparer.Ordinal);

    /// <summary>Shell text printing each of <paramref name="folders"/> that is a symlink, one per line.</summary>
    public static string SymlinkedFoldersCommand(IEnumerable<string> folders) =>
        $"for d in {RemoteShell.QuoteAll(folders)}; do [ -L \"$d\" ] && echo \"$d\"; done; true";

    // Refuses a subfolder of the deploy set (or of the files the manifest would delete) that is a symlink: uploads,
    // mkdir -p and rm -f would all go through it, out of the deploy folder (task 0012 review: a QClrDeployDir whose
    // native/ points at hand-staged libraries). Outside the upload's try, so the error isn't read as a full disk.
    private void RefuseSymlinkedFolders(string app, IReadOnlyList<DeployFile> files)
    {
        var manifest = Manifest.Parse(session.ReadText(RemoteShell.Join(app, ManifestName)) ?? "").Keys;
        var folders = Subfolders(files.Select(f => f.Relative).Concat(manifest)).Select(s => RemoteShell.Join(app, s)).ToList();
        if (folders.Count == 0) return;
        var linked = session.Checked(SymlinkedFoldersCommand(folders), "checking the app's folders").Trim();
        if (linked.Length > 0)
            throw new ToolException($"{linked.Split('\n')[0]} on {session.Target.Name} is a symlink; qclr-run won't write or delete through it: remove it, and deploy again");
    }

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
/// A run recorded in an app folder's <c>run.pid</c>: the PID, the program's path (the runner, mono-sgen, or a Tier 0
/// app's own executable in the app folder) and the app folder. It is live only while that PID runs that program, with
/// an argument inside the app folder for a runtime's program, so a recycled PID is never mistaken for it (task 0011,
/// "Leftover runs"). <paramref name="Boot"/> is <see cref="TargetSession.BootId"/>, recorded for a user without
/// /proc access, whose runs are live only in the boot that started them.
/// </summary>
public sealed record AppRun(string Pid, string Exe, string App, string Boot = "")
{
    #region Methods
    public static string PathIn(string app) => RemoteShell.Join(app, "run.pid");

    /// <summary>
    /// Reads <paramref name="app"/>'s <c>run.pid</c>. It is ignored unless it names <paramref name="app"/> itself and a
    /// program under <paramref name="runtimesFolder"/> or directly in <paramref name="app"/>, so a malformed file can't
    /// match an unrelated process.
    /// </summary>
    public static AppRun? Read(TargetSession session, string app, string runtimesFolder) =>
        Parse(session.ReadText(PathIn(app)), app, runtimesFolder);

    /// <summary>
    /// A <c>run.pid</c>'s text as a run of <paramref name="app"/>, or null unless it names that folder and a program
    /// under <paramref name="runtimesFolder"/>, or a Tier 0 executable directly in <paramref name="app"/> (task 0017).
    /// </summary>
    public static AppRun? Parse(string? text, string app, string runtimesFolder)
    {
        var lines = (text ?? "").Split('\n', StringSplitOptions.TrimEntries);
        return lines.Length >= 3 && lines[0].Length > 0 && lines[0].All(char.IsAsciiDigit) && lines[2] == app
               && (lines[1].StartsWith(runtimesFolder + "/", StringComparison.Ordinal) || IsOwnExecutable(lines[1], app))
               && RemoteShell.IsAbsolutePath(lines[1])
            ? new(lines[0], lines[1], lines[2], lines.Length > 3 && lines[3].StartsWith(BootPrefix, StringComparison.Ordinal) ? lines[3][BootPrefix.Length..] : "")
            : null;
    }

    public void Write(TargetSession session) => session.WriteText(PathIn(App), Format());

    /// <summary>The <c>run.pid</c> text <see cref="Parse"/> reads back.</summary>
    public string Format() => $"{Pid}\n{Exe}\n{App}\n{(Boot.Length > 0 ? $"{BootPrefix}{Boot}\n" : "")}";

    /// <summary>Deletes <c>run.pid</c> if it still records this run.</summary>
    public void Forget(TargetSession session)
    {
        var p = RemoteShell.Quote(PathIn(App));
        session.Run($"[ \"$(head -1 {p} 2>/dev/null)\" = {RemoteShell.Quote(Pid)} ] && rm -f {p}");
    }

    /// <summary>Whether this run is live: its PID runs its program, or, for a user without /proc access
    /// (<see cref="TargetSession.CanReadProcesses"/>), the PID exists in the boot that started it.</summary>
    public bool IsLive(TargetSession session) =>
        session.CanReadProcesses ? session.Process(Pid) is { } p && Matches(p.Exe, p.Args)
        : Boot.Length > 0 && Boot == session.BootId && session.Alive(Pid);

    /// <summary>
    /// Whether a process with this executable and arguments is this run: a runtime's program with an argument in the app
    /// folder, or the app folder's own Tier 0 executable, whose path alone names the app.
    /// </summary>
    public bool Matches(string exe, IReadOnlyList<string> args) =>
        exe == Exe && (IsOwnExecutable(Exe, App) || args.Skip(1).Any(a => a.StartsWith(App + "/", StringComparison.Ordinal)));

    // A file directly in the app folder: a Tier 0 program's executable
    private static bool IsOwnExecutable(string exe, string app) =>
        exe.StartsWith(app + "/", StringComparison.Ordinal) && exe.IndexOf('/', app.Length + 1) < 0 && exe.Length > app.Length + 1;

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

    #region Fields
    // run.pid's optional fourth line: "boot=" and Boot
    private const string BootPrefix = "boot=";
    #endregion
}
