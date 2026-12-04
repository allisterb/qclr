namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

/// <summary>A file to deploy: its path relative to the deploy folder, its local path, size and SHA-256.</summary>
public sealed record DeployFile(string Relative, string Local, long Size, string Sha256)
{
    #region Methods
    public static DeployFile Of(string local, string relative)
    {
        RemoteShell.RelativePath(relative, "deploy path");
        using var stream = File.OpenRead(local);
        return new(relative, local, stream.Length, Convert.ToHexStringLower(SHA256.HashData(stream)));
    }
    #endregion
}

/// <summary>
/// The <c>.qclr-manifest</c> of a deploy folder: one <c>sha256 size path</c> line per file. A run compares it with the
/// local set to upload only what changed (task 0011, "Uploads").
/// </summary>
public static class Manifest
{
    #region Methods
    public static string Format(IEnumerable<DeployFile> files) =>
        string.Concat(files.OrderBy(f => f.Relative, StringComparer.Ordinal).Select(f => $"{f.Sha256} {f.Size} {f.Relative}\n"));

    /// <summary>Parses a manifest into path → (sha256, size); malformed lines are ignored, so their files upload again.</summary>
    public static IReadOnlyDictionary<string, (string Sha256, long Size)> Parse(string text) =>
        text.Split('\n')
            .Select(l => l.TrimEnd('\r').Split(' ', 3))
            .Where(p => p.Length == 3 && p[0].Length == 64 && long.TryParse(p[1], out _) && RemoteShell.IsRelativePath(p[2]))
            .GroupBy(p => p[2], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (g.Last()[0], long.Parse(g.Last()[1])), StringComparer.Ordinal);

    /// <summary>The files to upload (new or changed) and the paths to delete (no longer deployed).</summary>
    public static (IReadOnlyList<DeployFile> Upload, IReadOnlyList<string> Delete) Diff(IEnumerable<DeployFile> local, string? remoteManifest)
    {
        var remote = Parse(remoteManifest ?? "");
        var files = local.ToList();
        var upload = files.Where(f => !remote.TryGetValue(f.Relative, out var r) || r.Sha256 != f.Sha256 || r.Size != f.Size).ToList();
        var keep = files.Select(f => f.Relative).ToHashSet(StringComparer.Ordinal);
        return (upload, remote.Keys.Where(k => !keep.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList());
    }

    /// <summary>The first 12 hex digits of a SHA-256 over a runtime's file paths and contents: its folder's identity.</summary>
    public static string RuntimeHash(IEnumerable<DeployFile> files) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Format(files))))[..12];
    #endregion
}
