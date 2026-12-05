namespace QClr.Run;

using System.Net;
using System.Net.Sockets;

/// <summary>
/// <c>run --debug PORT [--debug-timeout SECONDS]</c> (task 0013): Mono starts under its soft-debugger agent, which waits
/// for a debugger before <c>Main</c>, reached through an SSH forward from <c>127.0.0.1:PORT</c> (0: a free port).
/// </summary>
public sealed record DebugOptions(int Port, int TimeoutSeconds)
{
    #region Methods
    /// <summary>The options from <c>--debug</c> and <c>--debug-timeout</c>, or null without <c>--debug</c>; bad values are QCLR1043.</summary>
    public static DebugOptions? Parse(string? port, string? timeout)
    {
        if (port is null)
            return timeout is null ? null : throw new ToolException("--debug-timeout needs --debug", "QCLR1043");
        if (!int.TryParse(port, out var p) || (p != 0 && p is < MinPort or > MaxPort))
            throw new ToolException($"--debug '{port}' must be 0 (a free port) or a port number from {MinPort} to {MaxPort}", "QCLR1043");
        var t = DefaultTimeoutSeconds;
        if (timeout is not null && (!int.TryParse(timeout, out t) || t is < 1 or > MaxTimeoutSeconds))
            throw new ToolException($"--debug-timeout '{timeout}' must be from 1 to {MaxTimeoutSeconds} seconds", "QCLR1043");
        return new(p, t);
    }

    /// <summary>Mono's options for an agent on the target's loopback port <paramref name="remotePort"/>, holding <c>Main</c> until a debugger attaches.</summary>
    public string[] AgentOptions(int remotePort) =>
        ["--debug", $"--debugger-agent=transport=dt_socket,address=127.0.0.1:{remotePort},server=y,suspend=y,timeout={TimeoutSeconds * 1000}"];

    /// <summary>Fails with QCLR1051 if 127.0.0.1:<paramref name="port"/> can't be listened on (in use, or reserved by Windows).</summary>
    public static void CheckLocalPort(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (SocketException e)
        {
            throw new ToolException(e.SocketErrorCode == SocketError.AccessDenied
                ? $"--debug {port}: the port is reserved on this PC (netsh int ipv4 show excludedportrange protocol=tcp); choose another, or 0"
                : $"--debug {port}: 127.0.0.1:{port} is in use ({e.SocketErrorCode}); choose another, or 0", "QCLR1051");
        }
        finally { listener.Stop(); }
    }

    /// <summary>A port that was free on 127.0.0.1 a moment ago, for <c>--debug 0</c>.</summary>
    public static int FreeLocalPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }
    #endregion

    #region Fields
    public const int MinPort = 1024, MaxPort = 65535, DefaultTimeoutSeconds = 300, MaxTimeoutSeconds = 86400;
    #endregion
}
