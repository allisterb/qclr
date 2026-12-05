namespace QClr.Run;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

/// <summary>Result of checking a server's host key against known_hosts.</summary>
public enum HostKeyVerdict
{
    Trusted,
    Revoked,
    Mismatch,
    UnknownHost
}

/// <summary>One usable known_hosts line.</summary>
public sealed record KnownHostEntry(string Marker, string[] Hosts, string KeyType, byte[] KeyBlob);

/// <summary>
/// An OpenSSH known_hosts file: plain, comma-separated and hashed (<c>|1|salt|hmac</c>) host names, <c>[host]:port</c>,
/// <c>@revoked</c>, and OpenSSH's <c>*</c>, <c>?</c> and <c>!</c> patterns. <c>@cert-authority</c> lines are skipped with
/// a warning: the tool validates no host certificates.
/// </summary>
public sealed class KnownHosts
{
    #region Constructors
    public KnownHosts(IEnumerable<KnownHostEntry> entries, IEnumerable<string> warnings)
    {
        Entries = entries.ToArray();
        Warnings = warnings.ToArray();
    }
    #endregion

    #region Properties
    public IReadOnlyList<KnownHostEntry> Entries { get; }

    /// <summary>Lines skipped while parsing, with the reason.</summary>
    public IReadOnlyList<string> Warnings { get; }
    #endregion

    #region Methods
    public static KnownHosts Load(string path) => Parse(File.Exists(path) ? File.ReadAllLines(path) : []);

    public static KnownHosts Parse(IEnumerable<string> lines)
    {
        var entries = new List<KnownHostEntry>();
        var warnings = new List<string>();
        foreach (var (raw, number) in lines.Select((l, i) => (l.Trim(), i + 1)))
        {
            if (raw.Length == 0 || raw.StartsWith('#')) continue;
            var fields = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var marker = fields[0].StartsWith('@') ? fields[0] : "";
            var rest = marker.Length > 0 ? fields[1..] : fields;
            if (marker is not ("" or "@revoked"))
            {
                warnings.Add($"line {number}: {marker} is not supported; skipped");
                continue;
            }
            if (rest.Length < 3)
            {
                warnings.Add($"line {number}: too few fields; skipped");
                continue;
            }
            byte[] blob;
            try { blob = Convert.FromBase64String(rest[2]); }
            catch (FormatException)
            {
                warnings.Add($"line {number}: the key is not base64; skipped");
                continue;
            }
            var blobType = KeyTypeOf(blob);
            if (blobType != rest[1])
            {
                warnings.Add($"line {number}: key type '{rest[1]}' differs from the key's own '{blobType ?? "?"}'; skipped");
                continue;
            }
            entries.Add(new(marker, rest[0].Split(','), rest[1], blob));
        }
        return new(entries, warnings);
    }

    /// <summary>The key type named at the start of an SSH public key blob, or null if the blob is malformed.</summary>
    public static string? KeyTypeOf(byte[] blob)
    {
        if (blob.Length < 4) return null;
        var length = BinaryPrimitives.ReadUInt32BigEndian(blob);
        return length == 0 || length > blob.Length - 4 ? null : Encoding.ASCII.GetString(blob, 4, (int)length);
    }

    /// <summary>The name a known_hosts line uses for <paramref name="host"/>: <c>host</c> on port 22, else <c>[host]:port</c>.</summary>
    public static string HostName(string host, int port) => port == 22 ? host : $"[{host}]:{port}";

    /// <summary>OpenSSH's SHA256 fingerprint of a key blob: <c>SHA256:</c> and unpadded base64.</summary>
    public static string Fingerprint(byte[] blob) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');

    /// <summary>The known_hosts line for a key.</summary>
    public static string Line(string host, int port, byte[] blob) =>
        $"{HostName(host, port)} {KeyTypeOf(blob)} {Convert.ToBase64String(blob)}";

    /// <summary>The non-revoked keys recorded for a host.</summary>
    public IEnumerable<KnownHostEntry> KeysFor(string host, int port) =>
        Entries.Where(e => e.Marker == "" && Matches(e, HostName(host, port)));

    public HostKeyVerdict Verify(string host, int port, byte[] blob)
    {
        var name = HostName(host, port);
        var forHost = Entries.Where(e => Matches(e, name)).ToArray();
        return forHost.Any(e => e.Marker == "@revoked" && SameKey(e.KeyBlob, blob)) ? HostKeyVerdict.Revoked
             : forHost.Any(e => e.Marker == "" && SameKey(e.KeyBlob, blob)) ? HostKeyVerdict.Trusted
             : forHost.Any(e => e.Marker == "") ? HostKeyVerdict.Mismatch
             : HostKeyVerdict.UnknownHost;
    }

    /// <summary>
    /// The host key algorithms to offer for a host: those of the key types known_hosts records for it, as OpenSSH
    /// does, so a host recorded only with ECDSA verifies even if the server prefers ed25519. RSA keys allow the
    /// rsa-sha2 signature algorithms.
    /// </summary>
    public IReadOnlySet<string> AlgorithmsFor(string host, int port) =>
        KeysFor(host, port).SelectMany(e => e.KeyType == "ssh-rsa" ? ["rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"] : new[] { e.KeyType })
                           .ToHashSet(StringComparer.Ordinal);

    private static bool SameKey(byte[] a, byte[] b) => CryptographicOperations.FixedTimeEquals(a, b);

    // OpenSSH's rule: a negated pattern that matches excludes the line; otherwise any positive pattern must match
    private static bool Matches(KnownHostEntry entry, string name) =>
        !entry.Hosts.Any(h => h.StartsWith('!') && HostMatches(h[1..], name)) &&
        entry.Hosts.Any(h => !h.StartsWith('!') && HostMatches(h, name));

    private static bool HostMatches(string pattern, string name)
    {
        if (!pattern.StartsWith("|1|")) return Glob(pattern.ToLowerInvariant(), name.ToLowerInvariant());
        var parts = pattern.Split('|');
        if (parts.Length != 4) return false;
        try
        {
            // OpenSSH lowercases the host name before hashing it into known_hosts
            using var hmac = new HMACSHA1(Convert.FromBase64String(parts[2]));
            return CryptographicOperations.FixedTimeEquals(hmac.ComputeHash(Encoding.ASCII.GetBytes(name.ToLowerInvariant())), Convert.FromBase64String(parts[3]));
        }
        catch (FormatException) { return false; }
    }

    // '*' matches any run of characters and '?' one character, as in OpenSSH's match_pattern
    private static bool Glob(ReadOnlySpan<char> pattern, ReadOnlySpan<char> s) =>
        pattern.IsEmpty ? s.IsEmpty
        : pattern[0] == '*' ? Glob(pattern[1..], s) || (!s.IsEmpty && Glob(pattern, s[1..]))
        : !s.IsEmpty && (pattern[0] == '?' || pattern[0] == s[0]) && Glob(pattern[1..], s[1..]);
    #endregion
}
