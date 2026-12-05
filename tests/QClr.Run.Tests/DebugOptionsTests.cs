namespace QClr.Run.Tests;

using System.Net;
using System.Net.Sockets;
using Xunit;

/// <summary><c>run --debug PORT [--debug-timeout SECONDS]</c> (task 0013, "qclr-run: --debug PORT").</summary>
public sealed class DebugOptionsTests
{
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
