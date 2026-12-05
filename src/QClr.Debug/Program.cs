namespace QClr.Debug;

using System;
using System.IO;
using System.Threading;

/// <summary>qclr-debug: the Debug Adapter Protocol on stdin/stdout for QCLR's Mono apps on QNX (task 0013).</summary>
public static class Program
{
    #region Methods
    public static int Main(string[] args)
    {
        if (args is ["-h" or "--help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }
        var logPath = args is ["--log", var file] ? file : args.Length == 0 ? null : throw new ArgumentException(Usage);
        // stdout is the DAP channel: kept for DAP before anything else can write to it, and Console.Out sent elsewhere,
        // since debugger-libs writes to it (DebuggerLoggingService, Connection's receiver thread)
        var dapOut = Console.OpenStandardOutput();
        using var logWriter = logPath is null ? null : new StreamWriter(logPath, append: false) { AutoFlush = true };
        Console.SetOut(logWriter ?? Console.Error);
        Action<string> log = logWriter is null ? _ => { } : line => { lock (logWriter) logWriter.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}"); };
        Mono.Debugging.Client.DebuggerLoggingService.CustomLogger = new Logger(log);

        var dap = new DapStream(Console.OpenStandardInput(), dapOut, log);
        using var debugger = new SoftDebugger(log);
        var session = new DebugSession(dap, debugger);
        var reader = new Thread(() =>
        {
            try { session.Run(); }
            catch (Exception e) when (e is InvalidDataException or IOException) { log("reader: " + e.Message); }
        }) { IsBackground = true, Name = "dap-reader" };
        reader.Start();
        // ends when the session does (after disconnect, or the client closing stdin); the reader may still block on stdin
        session.Finished.Wait();
        return 0;
    }
    #endregion

    #region Types
    // debugger-libs' own logging, into the log file (never stdout)
    private sealed class Logger(Action<string> log) : Mono.Debugging.Client.ICustomLogger
    {
        public string GetNewDebuggerLogFilename() => null!;

        public void LogError(string message, Exception ex) => log($"debugger-libs error: {message} {ex}");

        public void LogAndShowException(string message, Exception ex) => log($"debugger-libs error: {message} {ex}");

        public void LogMessage(string messageFormat, params object[] args) => log("debugger-libs: " + string.Format(messageFormat, args));
    }
    #endregion

    #region Fields
    private const string Usage = """
        qclr-debug [--log FILE]: a Debug Adapter Protocol adapter for QCLR's Mono apps on QNX targets (task 0013).
        VS Code and Visual Studio start it and speak DAP on its stdin/stdout. A launch configuration names the app's
        "project" (absolute .csproj) and optionally "target", "framework", "configuration", "args", "noBuild" and
        "assemblyName"; the app runs through dotnet run -p:QClrDebugPort=0 -p:QClrStopOnStdin=true. An attach
        configuration gives "address" and "port" of a running agent. --log writes the DAP traffic and the debugger's
        log to FILE.
        """;
    #endregion
}
