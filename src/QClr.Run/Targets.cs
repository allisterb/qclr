namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

/// <summary>
/// A QNX target reached over SSH (task 0011, "Targets"); <paramref name="QconnPort"/> is its qconn, which Tier 0
/// debugging in VS reaches with GDB (task 0019).
/// </summary>
public sealed record Target(string Name, string Host, int Port, string User, string Identity, string? KnownHosts, string Arch,
                            string Root, bool IsDefault, int QconnPort = Target.DefaultQconnPort)
{
    #region Properties
    public static IReadOnlyList<string> Architectures { get; } = ["x86_64", "aarch64"];

    /// <summary>The known_hosts file: the target's own, or <c>~/.ssh/known_hosts</c>.</summary>
    public string KnownHostsFile => TargetStore.ExpandHome(KnownHosts ?? "~/.ssh/known_hosts");

    public string IdentityFile => TargetStore.ExpandHome(Identity);

    /// <summary>No identity file: the target logs in with a password (<see cref="TargetSession.LoginFor(Target, string?)"/>).</summary>
    public bool UsesPassword => string.IsNullOrWhiteSpace(Identity);
    #endregion

    #region Methods
    /// <summary>Checks every field, throwing <see cref="ToolException"/> on the first bad one.</summary>
    public Target Validated()
    {
        RemoteShell.Name(Name, "target name");
        if (Uri.CheckHostName(Host) == UriHostNameType.Unknown) throw new ToolException($"target '{Name}': '{Host}' is not a host name or address");
        if (Port is < 1 or > 65535) throw new ToolException($"target '{Name}': port {Port} is not 1-65535");
        if (QconnPort is < 1 or > 65535) throw new ToolException($"target '{Name}': qconn port {QconnPort} is not 1-65535");
        RemoteShell.Name(User, $"target '{Name}': user");
        if (!Architectures.Contains(Arch)) throw new ToolException($"target '{Name}': architecture '{Arch}' is not one of {string.Join(", ", Architectures)}");
        RemoteShell.AbsolutePath(Root, $"target '{Name}': root");
        return this;
    }
    #endregion

    #region Fields
    public const int DefaultQconnPort = 8000;

    /// <summary>The user of QNX's quick start images, whose password is the same word: a target without one logs in as it.</summary>
    public const string DefaultUser = "qnxuser";

    public const string RootUser = "root";
    #endregion
}

/// <summary>
/// A targets file, shared with the QCLR extensions: <c>QCLR_TARGETS_FILE</c>, else the nearest
/// <c>qclr.targets.json</c> in the current folder or above it (a project's), else the per-user one:
/// <c>%APPDATA%\QClr\targets.json</c> on Windows, <c>~/.config/qclr/targets.json</c> elsewhere. A project's file can't
/// name a known_hosts file (QCLR1055): a cloned repository mustn't vouch for its own hosts' keys. Properties the tool
/// doesn't know (the extension's <c>debug</c> object) survive a rewrite. Writes go to a temp file and are renamed into
/// place.
/// </summary>
public sealed class TargetStore
{
    #region Constructors
    private TargetStore(string path, JsonObject document)
    {
        Path = path;
        this.document = document;
    }
    #endregion

    #region Properties
    public string Path { get; }

    /// <summary>A project's targets file (<see cref="ProjectFileName"/>, whatever folder it is in).</summary>
    public bool IsProjectFile => System.IO.Path.GetFileName(Path).Equals(ProjectFileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The targets file for the current folder: see <see cref="PathFor"/>.</summary>
    public static string DefaultPath => PathFor(Environment.CurrentDirectory);

    public static string UserPath =>
        OperatingSystem.IsWindows() ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QClr", "targets.json")
        : ExpandHome("~/.config/qclr/targets.json");

    public IReadOnlyList<Target> Targets => TargetNodes.Select(ToTarget).ToList();

    private JsonArray TargetNodes => document["targets"] as JsonArray ?? throw new ToolException($"{Path}: 'targets' is not an array");
    #endregion

    #region Methods
    /// <summary><c>QCLR_TARGETS_FILE</c>, else the nearest <see cref="ProjectFileName"/> in <paramref name="start"/>
    /// or a folder above it, else <see cref="UserPath"/>.</summary>
    public static string PathFor(string start) =>
        Environment.GetEnvironmentVariable("QCLR_TARGETS_FILE") is { Length: > 0 } overridden ? overridden
        : FindProjectFile(start) ?? UserPath;

    /// <summary>The nearest <see cref="ProjectFileName"/> in <paramref name="start"/> or above it, or null.</summary>
    public static string? FindProjectFile(string start)
    {
        for (var dir = new DirectoryInfo(System.IO.Path.GetFullPath(start)); dir is not null; dir = dir.Parent)
            if (System.IO.Path.Combine(dir.FullName, ProjectFileName) is var file && File.Exists(file)) return file;
        return null;
    }

    /// <summary>
    /// The targets file at <paramref name="path"/>, or an empty one if it doesn't exist. Comments (// and /* */) and
    /// trailing commas are allowed, as in the QCLR extension's template; <see cref="Save"/> writes plain JSON, so a
    /// rewrite drops them.
    /// </summary>
    public static TargetStore Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return new(path, new JsonObject { ["version"] = 1, ["targets"] = new JsonArray() });
        try
        {
            return JsonNode.Parse(File.ReadAllText(path), documentOptions: readOptions) is JsonObject o && o["targets"] is JsonArray ? new(path, o)
                 : throw new ToolException($"{path} has no 'targets' array");
        }
        catch (JsonException e) { throw new ToolException($"{path} is not valid JSON: {e.Message}"); }
    }

    public static string ExpandHome(string path) =>
        path == "~" || path.StartsWith("~/") || path.StartsWith("~\\")
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : "")
            : path;

    /// <summary>The target to use: <paramref name="name"/>, else <c>QCLR_TARGET</c>, else the default one.</summary>
    public Target Resolve(string? name)
    {
        name = name is { Length: > 0 } ? name : Environment.GetEnvironmentVariable("QCLR_TARGET") is { Length: > 0 } env ? env : null;
        if (name is null)
            return Targets.FirstOrDefault(t => t.IsDefault)?.Validated()
                ?? throw new ToolException($"no QNX target: add one with 'qclr-run target add', or pass -p:QClrTarget (targets file {Path})", "QCLR1040");
        return Find(name)?.Validated() ?? throw new ToolException($"target '{name}' is not in {Path}", "QCLR1044");
    }

    public Target? Find(string name) => Targets.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds or replaces a target, keeping properties of an existing entry that the tool doesn't know.</summary>
    public void Put(Target target)
    {
        CheckAccepts(target.Validated());
        var node = NodeOf(target.Name) ?? new JsonObject();
        node["name"] = target.Name;
        node["host"] = target.Host;
        node["port"] = target.Port;
        node["user"] = target.User;
        if (target.UsesPassword) node.Remove("identity");
        else node["identity"] = target.Identity;
        node["knownHosts"] = target.KnownHosts;
        node["arch"] = target.Arch;
        node["root"] = target.Root;
        node["qconnPort"] = target.QconnPort;
        if (NodeOf(target.Name) is null) TargetNodes.Add(node);
        if (target.IsDefault) SetDefault(target.Name);
        else node["default"] = false;
    }

    /// <summary>Throws QCLR1055 if this is a project's file and <paramref name="target"/> names a known_hosts file.</summary>
    public void CheckAccepts(Target target)
    {
        if (IsProjectFile && target.KnownHosts is not null) throw KnownHostsRefused(target.Name);
    }

    public bool Remove(string name) => NodeOf(name) is { } node && TargetNodes.Remove(node);

    public void SetDefault(string name)
    {
        if (NodeOf(name) is null) throw new ToolException($"target '{name}' is not in {Path}", "QCLR1044");
        foreach (var node in TargetNodes.OfType<JsonObject>())
            node["default"] = string.Equals((string?)node["name"], name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Writes the file atomically: a temp file beside it, then a rename, retried for a moment: on Windows a scanner or
    /// the indexer briefly holding the file refuses the replace ("access denied").
    /// </summary>
    public void Save()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        var temp = $"{Path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, Path, overwrite: true);
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < SaveAttempts)
                {
                    Thread.Sleep(SaveRetryMs * attempt);
                }
            }
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception) { }
            throw;
        }
    }

    /// <summary>One target as indented JSON, unknown properties included.</summary>
    public string Describe(string name) =>
        NodeOf(name)?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? throw new ToolException($"target '{name}' is not in {Path}", "QCLR1044");

    private JsonObject? NodeOf(string name) =>
        TargetNodes.OfType<JsonObject>().FirstOrDefault(n => string.Equals((string?)n["name"], name, StringComparison.OrdinalIgnoreCase));

    private Target ToTarget(JsonNode? node)
    {
        try
        {
            if (IsProjectFile && node is JsonObject k && k["knownHosts"] is not null) throw KnownHostsRefused((string?)k["name"] ?? "");
            if (node is not JsonObject o) throw new ToolException($"{Path}: a target is not an object");
            var user = (string?)o["user"] ?? Target.DefaultUser;
            return new((string?)o["name"] ?? "", (string?)o["host"] ?? "", (int?)o["port"] ?? 22, user,
                       (string?)o["identity"] ?? "", (string?)o["knownHosts"], (string?)o["arch"] ?? "x86_64",
                       (string?)o["root"] ?? DefaultRootFor(user), (bool?)o["default"] ?? false, (int?)o["qconnPort"] ?? Target.DefaultQconnPort);
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            throw new ToolException($"{Path}: a target has a property of the wrong type ({e.Message})");
        }
    }

    /// <summary>
    /// A target's root when none is given: <see cref="DefaultRoot"/> for root, <c>/tmp/qclr-&lt;user&gt;</c> for anyone
    /// else, as the tool's folder is private (0700) to the user who made it.
    /// </summary>
    public static string DefaultRootFor(string user) => user == Target.RootUser ? DefaultRoot : $"{DefaultRoot}-{user}";

    /// <summary>
    /// The root of a target added without one, replacing <paramref name="old"/> (null for a new target) as
    /// <paramref name="user"/>: the old root while the user is the same (as the qconn port), else
    /// <see cref="DefaultRootFor"/>. Another user's folder can't be entered (0700), and nor can root's shared
    /// <see cref="DefaultRoot"/>, which earlier versions gave every user.
    /// </summary>
    public static string RootForReplacement(Target? old, string user) =>
        old is not null && old.User == user && !(user != Target.RootUser && old.Root == DefaultRoot) ? old.Root : DefaultRootFor(user);

    private ToolException KnownHostsRefused(string name) =>
        new($"{Path}: target '{name}' names a known_hosts file, which a project's targets file can't: remove \"knownHosts\" (~/.ssh/known_hosts is used), or keep the target in {UserPath}", "QCLR1055");
    #endregion

    #region Fields
    /// <summary>root's default root (<see cref="DefaultRootFor"/>).</summary>
    public const string DefaultRoot = "/tmp/qclr";

    /// <summary>A project's targets file, found in the project's folder or above it.</summary>
    public const string ProjectFileName = "qclr.targets.json";

    // comments and trailing commas, as JSONC (the extension's template has both kinds of comment)
    private static readonly JsonDocumentOptions readOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // Save's renames: up to 5 tries, 50 ms more apart each time (half a second in all)
    private const int SaveAttempts = 5, SaveRetryMs = 50;

    private readonly JsonObject document;
    #endregion
}
