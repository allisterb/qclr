namespace QClr.Run.Tests;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

/// <summary>A fresh folder under the system temp folder, deleted on dispose.</summary>
public sealed class TempFolder : IDisposable
{
    public TempFolder() => Directory.CreateDirectory(Path);

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "qclr-run-tests-" + Guid.NewGuid().ToString("N"));

    public string File(string relative, string content)
    {
        var path = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Clears QCLR_TARGET, QCLR_TARGETS_FILE, QCLR_SSH_PASSWORD and QCLR_SSH_PASSWORD_FOR for a test and restores them afterwards. Environment variables are
/// process-wide, so every class using this belongs to <see cref="EnvironmentCollection"/>, which doesn't run in parallel.
/// </summary>
public sealed class EnvironmentScope : IDisposable
{
    public EnvironmentScope()
    {
        foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
    }

    public static void Set(string name, string? value) =>
        Environment.SetEnvironmentVariable(names.Contains(name) ? name : throw new ArgumentException($"{name} isn't isolated"), value);

    public void Dispose()
    {
        foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
    }

    private static readonly string[] names = ["QCLR_TARGET", "QCLR_TARGETS_FILE", "QCLR_SSH_PASSWORD", "QCLR_SSH_PASSWORD_FOR"];

    private readonly List<(string, string?)> saved = names.Select(n => (n, Environment.GetEnvironmentVariable(n))).ToList();
}

/// <summary>
/// Makes <paramref name="path"/> the current directory and restores the old one afterwards. The current directory is
/// process-wide, so only classes in <see cref="EnvironmentCollection"/> (which runs after the parallel ones, alone) use this.
/// </summary>
public sealed class CurrentDirectoryScope : IDisposable
{
    public CurrentDirectoryScope(string path) => Environment.CurrentDirectory = path;

    public void Dispose() => Environment.CurrentDirectory = saved;

    private readonly string saved = Environment.CurrentDirectory;
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EnvironmentCollection
{
    public const string Name = "Process environment and console";
}

/// <summary>SSH public key blobs and known_hosts hashed names, built independently of the code under test.</summary>
public static class SshKeys
{
    /// <summary>An ssh-ed25519 blob: string "ssh-ed25519", then string of 32 key bytes, all <paramref name="fill"/>.</summary>
    public static byte[] Ed25519(byte fill) => Blob("ssh-ed25519", Enumerable.Repeat(fill, 32).ToArray());

    /// <summary>An ecdsa-sha2-nistp256 blob: type, curve name, and a 65-byte uncompressed point.</summary>
    public static byte[] Ecdsa(byte fill) => Blob("ecdsa-sha2-nistp256", Encoding.ASCII.GetBytes("nistp256"), [0x04, .. Enumerable.Repeat(fill, 64)]);

    /// <summary>An ssh-rsa blob: type, exponent, modulus.</summary>
    public static byte[] Rsa(byte fill) => Blob("ssh-rsa", [0x01, 0x00, 0x01], [0x00, .. Enumerable.Repeat(fill, 256)]);

    public static byte[] Blob(string type, params byte[][] fields)
    {
        var stream = new MemoryStream();
        var length = new byte[4];
        foreach (var f in fields.Prepend(Encoding.ASCII.GetBytes(type)))
        {
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)f.Length);
            stream.Write(length);
            stream.Write(f);
        }
        return stream.ToArray();
    }

    public static string Base64(byte[] blob) => Convert.ToBase64String(blob);

    /// <summary>OpenSSH's hashed host name: <c>|1|base64(salt)|base64(HMAC-SHA1(salt, name))</c>.</summary>
    public static string Hashed(string name, byte saltFill = 0x5A)
    {
        var salt = Enumerable.Repeat(saltFill, 20).ToArray();
        return $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(HMACSHA1.HashData(salt, Encoding.ASCII.GetBytes(name)))}";
    }
}

/// <summary>Runs shell text with a local POSIX sh, if there is one; tests that need it skip otherwise.</summary>
public static class LocalShell
{
    public static string? Path { get; } = Find();

    public static string RequirePath() => Path ?? throw new InvalidOperationException("unreachable");

    /// <summary>Skips the calling test when no POSIX sh is available.</summary>
    public static void RequireShell()
    {
        if (Path is null) Assert.Skip("no POSIX sh on this machine");
    }

    /// <summary>Converts a local path to one the shell accepts (forward slashes; Git's sh reads C:/x).</summary>
    public static string ShellPath(string local) => local.Replace('\\', '/');

    /// <summary>Single-quotes a local path for the shell.</summary>
    public static string Quoted(string local) => RemoteShell.Quote(ShellPath(local));

    /// <summary>
    /// Makes <paramref name="link"/> a symlink to the folder <paramref name="target"/>: <c>ln -s</c>, or on Windows (where
    /// symlinks need a privilege) a junction, which Git's sh reports as a symlink. Skips the test unless sh sees a link.
    /// Delete the link (<c>Directory.Delete(link)</c>) before deleting either folder recursively.
    /// </summary>
    public static void FolderLink(string target, string link)
    {
        var made = Run($"ln -s {Quoted(target)} {Quoted(link)}", new Dictionary<string, string> { ["MSYS"] = "winsymlinks:nativestrict" });
        if (made.Code != 0 && OperatingSystem.IsWindows())
        {
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            })!;
            mklink.WaitForExit(10_000);
        }
        if (Run($"[ -L {Quoted(link)} ] && [ -d {Quoted(link)} ]").Code != 0) Assert.Skip("this machine can't make a folder link that sh sees as one");
    }

    /// <summary>Runs <paramref name="script"/> (fed on stdin) and returns its exit code, stdout and stderr.</summary>
    public static (int Code, string Output, string Error) Run(string script, IReadOnlyDictionary<string, string>? environment = null)
    {
        var info = new ProcessStartInfo(RequirePath())
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        foreach (var (k, v) in environment ?? new Dictionary<string, string>()) info.Environment[k] = v;
        using var p = Process.Start(info)!;
        p.StandardInput.Write(script.ReplaceLineEndings("\n"));
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(TimeSpan.FromSeconds(30))) { p.Kill(); throw new TimeoutException("sh didn't finish"); }
        return (p.ExitCode, output.Result, error.Result);
    }

    // Unix: /bin/sh. Windows: Git for Windows' sh, found from sh.exe or git.exe on PATH, or Git's usual install folders
    private static string? Find()
    {
        if (!OperatingSystem.IsWindows()) return new[] { "/bin/sh", "/usr/bin/sh" }.FirstOrDefault(System.IO.File.Exists);
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var gitRoots = path.Where(d => System.IO.File.Exists(System.IO.Path.Combine(d, "git.exe")))
                           .Select(d => System.IO.Path.GetFullPath(System.IO.Path.Combine(d, "..")))
                           .SelectMany(d => new[] { d, System.IO.Path.GetFullPath(System.IO.Path.Combine(d, "..")) })
                           .Concat([@"C:\Program Files\Git", @"C:\Git"]);
        return path.Select(d => System.IO.Path.Combine(d, "sh.exe"))
                   .Concat(gitRoots.SelectMany(r => new[] { System.IO.Path.Combine(r, "usr", "bin", "sh.exe"), System.IO.Path.Combine(r, "bin", "sh.exe") }))
                   .FirstOrDefault(System.IO.File.Exists);
    }
}
