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
        if (args is not ([] or ["--log", _]))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        // stdout is the DAP channel: kept for DAP before anything else can write to it, and Console.Out sent elsewhere,
        // since debugger-libs writes to it (DebuggerLoggingService, Connection's receiver thread). Without --log, nothing
        // is kept: a host may never read the adapter's stderr
        var dapOut = Console.OpenStandardOutput();
        // an IDE can't pass --log: QCLR_DEBUG_LOG names the file instead
        var logPath = args is [_, var path] ? path : Environment.GetEnvironmentVariable(LogVariable) is { Length: > 0 } env ? env : null;
        TextWriter logWriter;
        try { logWriter = logPath is not null ? TextWriter.Synchronized(new StreamWriter(logPath, append: false) { AutoFlush = true }) : TextWriter.Null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"qclr-debug: can't write the log: {e.Message}");
            return 2;
        }
        Console.SetOut(logWriter);
        Action<string> log = line => logWriter.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
        Mono.Debugging.Client.DebuggerLoggingService.CustomLogger = new Logger(log);

        var dap = new DapStream(Console.OpenStandardInput(), dapOut, log);
        // the session creates the debugger once the runtime is known, and disposes it once the program is stopped or detached
        var session = new DebugSession(dap, target => target.Runtime == DebugTarget.NanoClr
            ? new NanoClr.NanoDebugger(log, target.Token ?? throw new InvalidOperationException("no debugger token for nanoCLR"), target.SymbolFolders,
                                       programOutput: target.ProgramOutput)
            : new SoftDebugger(log));
        var reader = new Thread(() =>
        {
            try { session.Run(); }
            catch (Exception e) when (e is not OutOfMemoryException) { log("reader: " + e.Message); }
        }) { IsBackground = true, Name = "dap-reader" };
        reader.Start();
        // ends when the session does (after disconnect, or the client closing stdin). The reader writes disconnect's
        // answer after Finished, and VS Code sends disconnect after terminate's terminated: it gets ReaderGrace to answer
        // (at once in both cases) before the process exits; past that it may still block on stdin
        session.Finished.Wait();
        reader.Join(ReaderGrace);
        logWriter.Flush();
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

        // some callers pass text already formatted, braces and all
        public void LogMessage(string messageFormat, params object[] args) =>
            log("debugger-libs: " + (args.Length == 0 ? messageFormat : string.Format(messageFormat, args)));
    }
    #endregion

    #region Fields
    private static readonly TimeSpan ReaderGrace = TimeSpan.FromSeconds(3);

    private const string LogVariable = "QCLR_DEBUG_LOG";

    private const string Usage = """
        qclr-debug [--log FILE]: a Debug Adapter Protocol adapter for QCLR's Mono and nanoCLR apps on QNX targets
        (tasks 0013, 0014). VS Code and Visual Studio start it and speak DAP on its stdin/stdout. A launch configuration
        names the app's "project" (absolute .csproj) and optionally "target", "framework", "configuration", "args",
        "noBuild" and "assemblyName"; the app runs through dotnet run -p:QClrDebugPort=0 -p:QClrStopOnStdin=true
        -p:QClrDebugTokenFile=..., and qclr-run's ready line names the runtime. An attach configuration gives "address"
        and "port" of a running agent, and for nanoCLR "runtime": "nanoclr", "tokenFile" and "symbols" (folders).
        --log writes the DAP traffic and the debugger's log to FILE; without it, the QCLR_DEBUG_LOG environment variable
        names the file (for a session an IDE starts).
        """;
    #endregion
}
