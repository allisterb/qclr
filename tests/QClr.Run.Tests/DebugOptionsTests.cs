namespace QClr.Run.Tests;

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

/// <summary>
/// <c>run --debug PORT [--debug-timeout SECONDS]</c> (task 0013, "qclr-run: --debug PORT"), and nanoCLR's runner options
/// and token file (task 0014, "qclr-run: --debug for nanoCLR").
/// </summary>
public sealed class DebugOptionsTests : IDisposable
{
    private readonly TempFolder temp = new();

    public void Dispose() => temp.Dispose();

    private string TokenFile(byte[] content)
    {
        var path = temp.Combine("token-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void Parse_NoDebugAndNoTimeout_IsNull() =>
        Assert.Null(DebugOptions.Parse(null, null));

    [Theory]
    [InlineData("0", 0)]
    [InlineData("1024", 1024)]
    [InlineData("5555", 5555)]
    [InlineData("65535", 65535)]
    public void Parse_PortZeroOrInRange_IsAccepted(string port, int expected) =>
        Assert.Equal(new DebugOptions(expected, 300), DebugOptions.Parse(port, null));

    [Theory]
    [InlineData("1")]
    [InlineData("22")]
    [InlineData("1023")]
    [InlineData("65536")]
    [InlineData("-1")]
    [InlineData("-5555")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("5555x")]
    [InlineData("99999999999")]
    public void Parse_BadPort_IsQclr1043NamingTheValue(string port)
    {
        var e = Assert.Throws<ToolException>(() => DebugOptions.Parse(port, null));

        Assert.Equal("QCLR1043", e.Code);
        Assert.Equal($"--debug '{port}' must be 0 (a free port) or a port number from 1024 to 65535", e.Message);
    }

    [Fact]
    public void Parse_NoTimeout_DefaultsTo300Seconds()
    {
        Assert.Equal(300, DebugOptions.DefaultTimeoutSeconds);
        Assert.Equal(300, DebugOptions.Parse("0", null)!.TimeoutSeconds);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("5", 5)]
    [InlineData("86400", 86400)]
    public void Parse_TimeoutInRange_IsAccepted(string timeout, int expected) =>
        Assert.Equal(new DebugOptions(5555, expected), DebugOptions.Parse("5555", timeout));

    [Theory]
    [InlineData("0")]
    [InlineData("86401")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("1.5")]
    public void Parse_BadTimeout_IsQclr1043NamingTheValue(string timeout)
    {
        var e = Assert.Throws<ToolException>(() => DebugOptions.Parse("0", timeout));

        Assert.Equal("QCLR1043", e.Code);
        Assert.Equal($"--debug-timeout '{timeout}' must be from 1 to 86400 seconds", e.Message);
    }

    [Fact]
    public void Parse_TimeoutWithoutPort_IsQclr1043()
    {
        var e = Assert.Throws<ToolException>(() => DebugOptions.Parse(null, "30"));

        Assert.Equal("QCLR1043", e.Code);
        Assert.Equal("--debug-timeout needs --debug", e.Message);
    }

    [Fact]
    public void Parse_BadPortAndBadTimeout_ReportsThePort()
    {
        var e = Assert.Throws<ToolException>(() => DebugOptions.Parse("1", "0"));

        Assert.StartsWith("--debug '1'", e.Message);
    }

    [Fact]
    public void AgentOptions_GoldenString_TimeoutInMilliseconds()
    {
        var options = new DebugOptions(0, 300).AgentOptions(40123);

        Assert.Equal(["--debug", "--debugger-agent=transport=dt_socket,address=127.0.0.1:40123,server=y,suspend=y,timeout=300000"], options);
    }

    [Theory]
    [InlineData(1, "1000")]
    [InlineData(86400, "86400000")]
    public void AgentOptions_TimeoutBoundaries_AreConvertedWithoutOverflow(int seconds, string milliseconds) =>
        Assert.EndsWith($",timeout={milliseconds}", new DebugOptions(5555, seconds).AgentOptions(5555)[1]);

    [Fact]
    public void AgentOptions_UsesTheRemotePortNotTheLocalOne() =>
        Assert.Contains("address=127.0.0.1:6000,", new DebugOptions(5555, 300).AgentOptions(6000)[1]);

    // nanoCLR's runner options (task 0014): the debugger's flags, which go before the .pe files

    private const string RemoteToken = "/data/var/tmp/qclr/apps/App-nanoclr/.qclr-debug/token";

    [Fact]
    public void NanoClrOptions_GoldenString()
    {
        var options = new DebugOptions(0, 300).NanoClrOptions(40123, RemoteToken);

        Assert.Equal(["--debug-listen", "127.0.0.1:40123", "--debug-token-file", RemoteToken, "--wait-for-debugger", "--debug-attach-timeout", "300"], options);
    }

    [Theory]
    [InlineData(1, "1")]
    [InlineData(86400, "86400")]
    public void NanoClrOptions_TimeoutBoundaries_AreWholeSeconds(int seconds, string expected) =>
        Assert.Equal(["--debug-attach-timeout", expected], new DebugOptions(5555, seconds).NanoClrOptions(5555, RemoteToken)[^2..]);

    [Fact]
    public void NanoClrOptions_UsesTheRemotePortAndTokenNotTheLocalOnes()
    {
        var options = new DebugOptions(5555, 300, "C:/Users/someone/token").NanoClrOptions(6000, RemoteToken);

        Assert.Equal("127.0.0.1:6000", options[1]);
        Assert.Equal(RemoteToken, options[3]);
        Assert.DoesNotContain(options, o => o.Contains("5555") || o.Contains("someone"));
    }

    [Fact]
    public void TokenFile_DefaultsToNull()
    {
        Assert.Null(new DebugOptions(0, 300).TokenFile);
        Assert.Null(DebugOptions.Parse("0", null)!.TokenFile);
    }

    [Fact]
    public void MaxTokenBytes_IsTheRunnersLimit() => Assert.Equal(64, DebugOptions.MaxTokenBytes);

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    public static TheoryData<string, byte[]> AcceptedTokens => new()
    {
        { "1 byte", Ascii("a") },
        { "1 byte and LF", Ascii("a\n") },
        { "64 bytes", Ascii(new string('f', 64)) },
        { "64 bytes and LF", Ascii(new string('f', 64) + "\n") },
        { "64 bytes and CRLF", Ascii(new string('f', 64) + "\r\n") },
        { "63 bytes and a lone CR, which is a token byte", Ascii(new string('f', 63) + "\r") },
        { "binary bytes", [0x00, 0xFF, 0x80, 0x0A, 0x7F] },
        { "32 two-byte UTF-8 characters", Encoding.UTF8.GetBytes(new string('\u00E9', 32)) },
    };

    [Theory]
    [MemberData(nameof(AcceptedTokens))]
    public void WithTokenFile_OneTo64Bytes_IsAcceptedWithTheFullPath(string what, byte[] content)
    {
        var path = TokenFile(content);
        var debug = new DebugOptions(5555, 7);

        var result = debug.WithTokenFile(path);

        Assert.True(result == new DebugOptions(5555, 7, Path.GetFullPath(path)), what);
        Assert.True(Path.IsPathFullyQualified(result.TokenFile!));
        Assert.Null(debug.TokenFile);
    }

    public static TheoryData<string, byte[]> RefusedTokens => new()
    {
        { "empty", [] },
        { "only LF", Ascii("\n") },
        { "only CRLF", Ascii("\r\n") },
        { "65 bytes", Ascii(new string('f', 65)) },
        { "65 bytes and LF", Ascii(new string('f', 65) + "\n") },
        { "64 bytes and two LFs: only one is dropped", Ascii(new string('f', 64) + "\n\n") },
        { "64 bytes and a lone CR", Ascii(new string('f', 64) + "\r") },
        { "33 two-byte UTF-8 characters: bytes count, not characters", Encoding.UTF8.GetBytes(new string('\u00E9', 33)) },
        { "67 bytes: past the size check, refused before it is read", Ascii(new string('f', 64) + "\r\n\n") },
        { "a megabyte", Ascii(new string('f', 1 << 20)) },
    };

    [Theory]
    [MemberData(nameof(RefusedTokens))]
    public void WithTokenFile_EmptyOrOver64Bytes_IsQclr1043(string what, byte[] content)
    {
        var path = TokenFile(content);

        var e = Assert.Throws<ToolException>(() => new DebugOptions(0, 300).WithTokenFile(path));

        Assert.Equal("QCLR1043", e.Code);
        Assert.True($"--debug-token-file {path}: the token must be 1 to 64 bytes" == e.Message, $"{what}: {e.Message}");
    }

    [Fact]
    public void WithTokenFile_MissingFile_IsQclr1043NamingThePathAndTheReason()
    {
        var path = temp.Combine("no-such-token");

        var e = Assert.Throws<ToolException>(() => new DebugOptions(0, 300).WithTokenFile(path));

        Assert.Equal("QCLR1043", e.Code);
        Assert.StartsWith($"--debug-token-file {path}: ", e.Message);
        Assert.DoesNotContain("the token must be", e.Message);
        Assert.True(e.Message.Length > $"--debug-token-file {path}: ".Length);
    }

    [Fact]
    public void WithTokenFile_MissingFolder_IsQclr1043() =>
        Assert.Equal("QCLR1043", Assert.Throws<ToolException>(() => new DebugOptions(0, 300).WithTokenFile(temp.Combine("gone", "token"))).Code);

    [Fact]
    public void WithTokenFile_AFolder_IsQclr1043() =>
        Assert.Equal("QCLR1043", Assert.Throws<ToolException>(() => new DebugOptions(0, 300).WithTokenFile(temp.Path)).Code);

    [Fact]
    public void WithTokenFile_EmptyPath_IsQclr1043()
    {
        var e = Assert.Throws<ToolException>(() => new DebugOptions(0, 300).WithTokenFile(""));

        Assert.Equal("QCLR1043", e.Code);
        Assert.StartsWith("--debug-token-file : ", e.Message);
    }

    [Fact]
    public void WithTokenFile_RelativePath_IsStoredFull()
    {
        var path = TokenFile(Ascii("token"));
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), path);

        Assert.Equal(path, new DebugOptions(0, 300).WithTokenFile(relative).TokenFile);
    }

    [Fact]
    public void WithTokenFile_LeavesTheFileAsItWas()
    {
        var path = TokenFile(Ascii("secret\r\n"));

        new DebugOptions(0, 300).WithTokenFile(path);

        Assert.Equal(Ascii("secret\r\n"), File.ReadAllBytes(path));
    }

    [Fact]
    public void CheckLocalPort_PortHeldByAListener_IsQclr1051InUse()
    {
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        try
        {
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;

            var e = Assert.Throws<ToolException>(() => DebugOptions.CheckLocalPort(port));

            Assert.Equal("QCLR1051", e.Code);
            Assert.StartsWith($"--debug {port}: 127.0.0.1:{port} is in use (", e.Message);
            Assert.EndsWith("); choose another, or 0", e.Message);
        }
        finally { holder.Stop(); }
    }

    [Fact]
    public void CheckLocalPort_FreePort_PassesAndReleasesIt()
    {
        var port = DebugOptions.FreeLocalPort();

        DebugOptions.CheckLocalPort(port);

        // the check doesn't keep the port: the forward binds it next
        var after = new TcpListener(IPAddress.Loopback, port);
        after.Start();
        after.Stop();
    }

    [Fact]
    public void CheckLocalPort_Zero_Passes() =>
        DebugOptions.CheckLocalPort(0);

    [Fact]
    public void FreeLocalPort_ReturnsABindableLoopbackPortInTheUsableRange()
    {
        var port = DebugOptions.FreeLocalPort();

        Assert.InRange(port, DebugOptions.MinPort, DebugOptions.MaxPort);
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try { Assert.Equal(port, ((IPEndPoint)listener.LocalEndpoint).Port); }
        finally { listener.Stop(); }
    }
}
