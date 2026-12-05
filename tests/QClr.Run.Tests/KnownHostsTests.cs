namespace QClr.Run.Tests;

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Xunit;

public sealed class KnownHostsTests
{
    private static readonly byte[] key = SshKeys.Ed25519(0x11);

    private static readonly byte[] otherKey = SshKeys.Ed25519(0x22);

    private static readonly string keyText = SshKeys.Base64(key);

    private static readonly string otherKeyText = SshKeys.Base64(otherKey);

    private static KnownHosts Parse(params string[] lines) => KnownHosts.Parse(lines);

    [Fact]
    public void Parse_PlainHost_GivesOneEntry()
    {
        var hosts = Parse($"pi.local ssh-ed25519 {keyText}");

        var entry = Assert.Single(hosts.Entries);
        Assert.Equal("", entry.Marker);
        Assert.Equal(["pi.local"], entry.Hosts);
        Assert.Equal("ssh-ed25519", entry.KeyType);
        Assert.Equal(key, entry.KeyBlob);
        Assert.Empty(hosts.Warnings);
    }

    [Fact]
    public void Parse_TrailingCommentAndExtraWhitespace_AreAccepted()
    {
        var hosts = Parse($"  pi.local\tssh-ed25519   {keyText}  root@pi  ");

        Assert.Single(hosts.Entries);
        Assert.Empty(hosts.Warnings);
    }

    [Fact]
    public void Parse_BlankAndCommentLines_AreSkippedSilently()
    {
        var hosts = Parse("", "   ", "# a comment", $"pi ssh-ed25519 {keyText}");

        Assert.Single(hosts.Entries);
        Assert.Empty(hosts.Warnings);
    }

    [Theory]
    [InlineData("pi.local")]
    [InlineData("192.168.8.202")]
    [InlineData("pi")]
    public void Verify_CommaSeparatedHosts_EachMatch(string host)
    {
        var hosts = Parse($"pi.local,192.168.8.202,pi ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify(host, 22, key));
    }

    [Fact]
    public void Verify_PlainHost_IsCaseInsensitive()
    {
        var hosts = Parse($"Pi.Local ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify("PI.local", 22, key));
    }

    [Fact]
    public void Verify_HashedHost_MatchesByHmacSha1()
    {
        var hosts = Parse($"{SshKeys.Hashed("192.168.8.202")} ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify("192.168.8.202", 22, key));
        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("192.168.8.203", 22, key));
    }

    [Theory]
    [InlineData("Pi.Local")]
    [InlineData("PI.LOCAL")]
    [InlineData("pi.local")]
    public void Verify_HashedHost_LowercasesTheNameBeforeHashingLikeOpenSsh(string host)
    {
        // ssh lowercases the host name before it hashes it into known_hosts
        var hosts = Parse($"{SshKeys.Hashed("pi.local")} ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify(host, 22, key));
        Assert.Equal(["ssh-ed25519"], hosts.AlgorithmsFor(host, 22));
    }

    [Fact]
    public void Verify_HashedHostWithPort_LowercasesTheBracketedName()
    {
        var hosts = Parse($"{SshKeys.Hashed("[pi.local]:2222")} ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify("Pi.Local", 2222, key));
    }

    [Theory]
    [InlineData("pi.local", "Pi.Local")]
    [InlineData("Pi.Local", "pi.local")]
    [InlineData("PI.LOCAL", "Pi.Local")]
    public void Verify_PlainHost_StillMatchesCaseInsensitively(string recorded, string host) =>
        Assert.Equal(HostKeyVerdict.Trusted, Parse($"{recorded} ssh-ed25519 {keyText}").Verify(host, 22, key));

    [Fact]
    public void Verify_HashedHost_DifferentNameStillDoesNotMatch() =>
        Assert.Equal(HostKeyVerdict.UnknownHost, Parse($"{SshKeys.Hashed("pi.local")} ssh-ed25519 {keyText}").Verify("Pi.Lan", 22, key));

    [Fact]
    public void Verify_HashedHostWithPort_HashesTheBracketedName()
    {
        var hosts = Parse($"{SshKeys.Hashed("[qemu]:2222")} ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify("qemu", 2222, key));
        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("qemu", 22, key));
    }

    [Theory]
    [InlineData("|1|notbase64!|abc")]
    [InlineData("|1|onlythree")]
    [InlineData("|1|a|b|c")]
    public void Verify_MalformedHashedHost_NeverMatches(string pattern)
    {
        var hosts = Parse($"{pattern} ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("pi", 22, key));
    }

    [Fact]
    public void Verify_BracketedPortEntry_MatchesOnlyThatPort()
    {
        var hosts = Parse($"[qemu]:2222 ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify("qemu", 2222, key));
        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("qemu", 22, key));
        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("qemu", 2223, key));
    }

    [Fact]
    public void Verify_PlainEntry_DoesNotMatchAnotherPort()
    {
        var hosts = Parse($"qemu ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("qemu", 2222, key));
    }

    [Fact]
    public void Verify_BracketedPort22Entry_IsNotUsedForPort22()
    {
        // OpenSSH writes port 22 as the bare host, so a "[host]:22" line names a different string
        var hosts = Parse($"[qemu]:22 ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("qemu", 22, key));
    }

    [Theory]
    [InlineData("*.local", "pi.local", true)]
    [InlineData("*.local", "pi.lan", false)]
    [InlineData("*", "anything", true)]
    [InlineData("192.168.8.*", "192.168.8.202", true)]
    [InlineData("192.168.8.*", "192.168.9.202", false)]
    [InlineData("pi?", "pi4", true)]
    [InlineData("pi?", "pi", false)]
    [InlineData("pi?", "pi45", false)]
    [InlineData("*pi*", "my-pi-4", true)]
    [InlineData("[*]:2222", "[qemu]:2222", true)]
    public void Verify_WildcardPatterns_MatchLikeOpenSsh(string pattern, string host, bool trusted)
    {
        var hosts = Parse($"{pattern} ssh-ed25519 {keyText}");
        var (name, port) = host.StartsWith('[') ? (host[1..host.IndexOf(']')], int.Parse(host[(host.IndexOf(':') + 1)..])) : (host, 22);

        Assert.Equal(trusted ? HostKeyVerdict.Trusted : HostKeyVerdict.UnknownHost, hosts.Verify(name, port, key));
    }

    [Fact]
    public void Verify_NegatedPattern_ExcludesTheLineEvenWhenAnotherPatternMatches()
    {
        var hosts = Parse($"*.local,!evil.local ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify("pi.local", 22, key));
        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("evil.local", 22, key));
    }

    [Fact]
    public void Verify_OnlyNegatedPattern_MatchesNothing()
    {
        var hosts = Parse($"!evil.local ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("pi.local", 22, key));
    }

    [Fact]
    public void Verify_KeyRecordedForHost_IsTrusted() =>
        Assert.Equal(HostKeyVerdict.Trusted, Parse($"pi ssh-ed25519 {keyText}").Verify("pi", 22, key));

    [Fact]
    public void Verify_DifferentKeyForKnownHost_IsMismatch() =>
        Assert.Equal(HostKeyVerdict.Mismatch, Parse($"pi ssh-ed25519 {keyText}").Verify("pi", 22, otherKey));

    [Fact]
    public void Verify_HostNotListed_IsUnknownHost() =>
        Assert.Equal(HostKeyVerdict.UnknownHost, Parse($"pi ssh-ed25519 {keyText}").Verify("qemu", 22, key));

    [Fact]
    public void Verify_EmptyFile_IsUnknownHost() =>
        Assert.Equal(HostKeyVerdict.UnknownHost, Parse().Verify("pi", 22, key));

    [Fact]
    public void Verify_AnyOfSeveralKeysForHost_IsTrusted()
    {
        var hosts = Parse($"pi ssh-ed25519 {otherKeyText}", $"pi ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify("pi", 22, key));
    }

    [Fact]
    public void Verify_KeyOfSameTypeButOneByteDifferent_IsMismatch()
    {
        var changed = (byte[])key.Clone();
        changed[^1] ^= 1;

        Assert.Equal(HostKeyVerdict.Mismatch, Parse($"pi ssh-ed25519 {keyText}").Verify("pi", 22, changed));
    }

    [Fact]
    public void Verify_RevokedKey_IsRevokedEvenWhenAnotherLineTrustsIt()
    {
        var hosts = Parse($"pi ssh-ed25519 {keyText}", $"@revoked pi ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Revoked, hosts.Verify("pi", 22, key));
    }

    [Fact]
    public void Verify_RevokedByWildcard_IsRevoked()
    {
        var hosts = Parse($"pi ssh-ed25519 {keyText}", $"@revoked * ssh-ed25519 {keyText}");

        Assert.Equal(HostKeyVerdict.Revoked, hosts.Verify("pi", 22, key));
    }

    [Fact]
    public void Verify_RevokedLineForAnotherKey_DoesNotAffectTrustedKey()
    {
        var hosts = Parse($"pi ssh-ed25519 {keyText}", $"@revoked pi ssh-ed25519 {otherKeyText}");

        Assert.Equal(HostKeyVerdict.Trusted, hosts.Verify("pi", 22, key));
        Assert.Equal(HostKeyVerdict.Revoked, hosts.Verify("pi", 22, otherKey));
    }

    [Fact]
    public void Verify_HostWithOnlyARevokedLineForAnotherKey_IsUnknownHost()
    {
        var hosts = Parse($"@revoked pi ssh-ed25519 {otherKeyText}");

        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("pi", 22, key));
    }

    [Fact]
    public void Parse_CertAuthority_IsSkippedWithAWarning()
    {
        var hosts = Parse("# header", $"@cert-authority *.local ssh-ed25519 {keyText}");

        Assert.Empty(hosts.Entries);
        var warning = Assert.Single(hosts.Warnings);
        Assert.StartsWith("line 2: @cert-authority", warning);
        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("pi.local", 22, key));
    }

    [Fact]
    public void Parse_UnknownMarker_IsSkippedWithAWarning()
    {
        var hosts = Parse($"@trusted pi ssh-ed25519 {keyText}");

        Assert.Empty(hosts.Entries);
        Assert.Contains("@trusted", Assert.Single(hosts.Warnings));
    }

    [Fact]
    public void Parse_RevokedLine_KeepsItsMarker()
    {
        var entry = Assert.Single(Parse($"@revoked pi ssh-ed25519 {keyText}").Entries);

        Assert.Equal("@revoked", entry.Marker);
        Assert.Equal(["pi"], entry.Hosts);
    }

    [Theory]
    [InlineData("pi ssh-ed25519")]
    [InlineData("pi")]
    [InlineData("@revoked")]
    [InlineData("@revoked pi ssh-ed25519")]
    public void Parse_TooFewFields_WarnsAndSkips(string line)
    {
        var hosts = Parse(line);

        Assert.Empty(hosts.Entries);
        Assert.Contains("too few fields", Assert.Single(hosts.Warnings));
    }

    [Fact]
    public void Parse_KeyNotBase64_WarnsAndSkips()
    {
        var hosts = Parse("pi ssh-ed25519 not*base64!");

        Assert.Empty(hosts.Entries);
        Assert.Equal("line 1: the key is not base64; skipped", Assert.Single(hosts.Warnings));
    }

    [Fact]
    public void Parse_KeyTypeDifferentFromBlob_WarnsAndSkips()
    {
        var hosts = Parse($"pi ssh-rsa {keyText}");

        Assert.Empty(hosts.Entries);
        Assert.Equal("line 1: key type 'ssh-rsa' differs from the key's own 'ssh-ed25519'; skipped", Assert.Single(hosts.Warnings));
        Assert.Equal(HostKeyVerdict.UnknownHost, hosts.Verify("pi", 22, key));
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0 })]
    [InlineData(new byte[] { 0, 0, 0, 0 })]
    [InlineData(new byte[] { 0, 0, 0, 20, (byte)'s', (byte)'s', (byte)'h' })]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, (byte)'x' })]
    public void Parse_MalformedBlob_WarnsWithUnknownType(byte[] blob)
    {
        var hosts = Parse($"pi ssh-ed25519 {Convert.ToBase64String(blob)}");

        Assert.Empty(hosts.Entries);
        Assert.Contains("the key's own '?'", Assert.Single(hosts.Warnings));
    }

    [Fact]
    public void Parse_WarningsCarryLineNumbers_AndGoodLinesStillLoad()
    {
        var hosts = Parse($"pi ssh-ed25519 {keyText}", "broken", $"qemu ssh-rsa {keyText}", $"@cert-authority * ssh-ed25519 {keyText}");

        Assert.Single(hosts.Entries);
        Assert.Equal(["line 2", "line 3", "line 4"], hosts.Warnings.Select(w => w[..w.IndexOf(':')]));
    }

    [Theory]
    [InlineData("ssh-ed25519")]
    [InlineData("ssh-rsa")]
    [InlineData("ecdsa-sha2-nistp256")]
    public void KeyTypeOf_ReadsTheBlobsOwnType(string type)
    {
        var blob = type switch { "ssh-rsa" => SshKeys.Rsa(1), "ecdsa-sha2-nistp256" => SshKeys.Ecdsa(1), _ => SshKeys.Ed25519(1) };

        Assert.Equal(type, KnownHosts.KeyTypeOf(blob));
    }

    [Fact]
    public void AlgorithmsFor_Ed25519Host_OffersOnlyEd25519()
    {
        var hosts = Parse($"pi ssh-ed25519 {keyText}");

        Assert.Equal(["ssh-ed25519"], hosts.AlgorithmsFor("pi", 22).Order());
    }

    [Fact]
    public void AlgorithmsFor_RsaHost_AllowsRsaSha2Signatures()
    {
        var hosts = Parse($"pi ssh-rsa {SshKeys.Base64(SshKeys.Rsa(3))}");

        Assert.Equal(["rsa-sha2-256", "rsa-sha2-512", "ssh-rsa"], hosts.AlgorithmsFor("pi", 22).Order());
    }

    [Fact]
    public void AlgorithmsFor_EcdsaOnlyHost_DoesNotOfferEd25519()
    {
        var hosts = Parse($"pi ecdsa-sha2-nistp256 {SshKeys.Base64(SshKeys.Ecdsa(4))}", $"qemu ssh-ed25519 {keyText}");

        Assert.Equal(["ecdsa-sha2-nistp256"], hosts.AlgorithmsFor("pi", 22).Order());
    }

    [Fact]
    public void AlgorithmsFor_SeveralKeyTypes_UnionsThem()
    {
        var hosts = Parse($"pi ssh-ed25519 {keyText}", $"pi,qemu ecdsa-sha2-nistp256 {SshKeys.Base64(SshKeys.Ecdsa(4))}", $"*.x ssh-ed25519 {otherKeyText}");

        Assert.Equal(["ecdsa-sha2-nistp256", "ssh-ed25519"], hosts.AlgorithmsFor("pi", 22).Order());
    }

    [Fact]
    public void AlgorithmsFor_IgnoresRevokedKeys()
    {
        var hosts = Parse($"pi ssh-ed25519 {keyText}", $"@revoked pi ssh-rsa {SshKeys.Base64(SshKeys.Rsa(3))}");

        Assert.Equal(["ssh-ed25519"], hosts.AlgorithmsFor("pi", 22).Order());
    }

    [Fact]
    public void AlgorithmsFor_UnknownHostOrPort_IsEmpty()
    {
        var hosts = Parse($"pi ssh-ed25519 {keyText}");

        Assert.Empty(hosts.AlgorithmsFor("qemu", 22));
        Assert.Empty(hosts.AlgorithmsFor("pi", 2222));
    }

    [Fact]
    public void KeysFor_ExcludesRevokedLines()
    {
        var hosts = Parse($"@revoked pi ssh-ed25519 {otherKeyText}", $"pi ssh-ed25519 {keyText}");

        Assert.Equal([key], hosts.KeysFor("pi", 22).Select(e => e.KeyBlob));
    }

    [Fact]
    public void Fingerprint_IsOpenSshSha256WithoutPadding()
    {
        var expected = "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');

        var fingerprint = KnownHosts.Fingerprint(key);

        Assert.Equal(expected, fingerprint);
        Assert.DoesNotContain('=', fingerprint);
        Assert.Equal("SHA256:".Length + 43, fingerprint.Length);
    }

    [Fact]
    public void Fingerprint_DiffersForDifferentKeys() =>
        Assert.NotEqual(KnownHosts.Fingerprint(key), KnownHosts.Fingerprint(otherKey));

    [Theory]
    [InlineData("pi", 22, "pi")]
    [InlineData("192.168.8.202", 22, "192.168.8.202")]
    [InlineData("qemu", 2222, "[qemu]:2222")]
    [InlineData("192.168.8.202", 1, "[192.168.8.202]:1")]
    public void HostName_IsBareOnPort22AndBracketedOtherwise(string host, int port, string expected) =>
        Assert.Equal(expected, KnownHosts.HostName(host, port));

    [Theory]
    [InlineData("pi", 22)]
    [InlineData("qemu", 2222)]
    public void Line_ParsesBackAsATrustedEntry(string host, int port)
    {
        var line = KnownHosts.Line(host, port, key);

        Assert.Equal($"{KnownHosts.HostName(host, port)} ssh-ed25519 {keyText}", line);
        Assert.Equal(HostKeyVerdict.Trusted, KnownHosts.Parse([line]).Verify(host, port, key));
    }

    [Fact]
    public void Load_MissingFile_IsEmpty()
    {
        var hosts = KnownHosts.Load(Path.Combine(Path.GetTempPath(), "qclr-no-such-known-hosts-" + Guid.NewGuid()));

        Assert.Empty(hosts.Entries);
        Assert.Empty(hosts.Warnings);
    }

    [Fact]
    public void Load_ReadsAFileWithCrLfLines()
    {
        using var temp = new TempFolder();
        var path = temp.File("known_hosts", $"# x\r\npi ssh-ed25519 {keyText}\r\n");

        Assert.Equal(HostKeyVerdict.Trusted, KnownHosts.Load(path).Verify("pi", 22, key));
    }
}
