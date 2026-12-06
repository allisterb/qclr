namespace QClr.Debug;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

/// <summary>
/// The <c>dotnet run</c> that builds, deploys and starts the app under the debugger agent (task 0013, "The child"):
/// its output is relayed line by line, qclr-run's ready line gives the forwarded port, and its stdin is the stop channel
/// (<c>--stop-on-stdin</c>), never the adapter's own stdin, which carries DAP.
/// </summary>
public sealed partial class ChildRun : IDisposable
{
    #region Constructors
    private ChildRun(Process process) => this.process = process;
    #endregion

    #region Events
    /// <summary>A line of output: category ("stdout" or "stderr") and text without its line end.</summary>
    public event Action<string, string>? Output;

    /// <summary>qclr-run's ready line: the local port forwarded to the agent.</summary>
    public event Action<int>? Ready;
    #endregion

    #region Properties
    /// <summary>Completes with the exit code once the process and its output have ended.</summary>
    public Task<int> Exited => exited.Task;

    /// <summary>The last line that looks like an error (MSBuild's or qclr-run's canonical form), for a failed launch.</summary>
    public string? LastError { get; private set; }

    /// <summary>Whether the ready line has come.</summary>
    public bool IsReady { get; private set; }

    /// <summary>The runtime the ready line names (task 0014): <see cref="DebugTarget.NanoClr"/>, or <see cref="DebugTarget.Mono"/> without one.</summary>
    public string Runtime { get; private set; } = DebugTarget.Mono;

    /// <summary>The folders of qclr-run's symbols lines before the ready line (<c>[qclr-run] symbols: DIR</c>, nanoCLR runs).</summary>
    public IReadOnlyList<string> SymbolFolders => symbolFolders;
    #endregion

    #region Methods
    /// <summary>Starts <c>dotnet</c> with <paramref name="arguments"/> in <paramref name="folder"/>; handlers must be added before <see cref="Begin"/>.</summary>
    public static ChildRun Start(string dotnet, IEnumerable<string> arguments, string folder)
    {
        var info = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in arguments) info.ArgumentList.Add(a);
        // English messages, so LastError and the ready line read the same everywhere
        info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        return new(Process.Start(info) ?? throw new InvalidOperationException($"couldn't start {dotnet}"));
    }

    /// <summary>Starts relaying output; the ready line and exit are reported from here on.</summary>
    public void Begin()
    {
        var outTask = Pump(process.StandardOutput, "stdout");
        var errTask = Pump(process.StandardError, "stderr");
        Task.WhenAll(outTask, errTask).ContinueWith(async _ =>
        {
            await process.WaitForExitAsync();
            exited.TrySetResult(process.ExitCode);
        });
    }

    /// <summary>Asks qclr-run to stop the program as Ctrl+C does: closes its stdin (once).</summary>
    public void Stop()
    {
        try { process.StandardInput.Close(); }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
    }

    /// <summary>Kills dotnet and qclr-run outright, the last resort: qclr-run can't then release the target's lock or stop the program.</summary>
    public void Kill()
    {
        // a tree kill racing the child's own exit fails with "Access is denied" wrapped in an AggregateException
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }

    /// <summary>The port in qclr-run's ready line (<c>[qclr-run] debugger: 127.0.0.1:N</c>, then <c> nanoclr</c> for nanoCLR), or null.</summary>
    public static int? ReadyPort(string line) => ReadyLine(line)?.Port;

    /// <summary>The port and runtime of qclr-run's ready line, or null.</summary>
    public static (int Port, string Runtime)? ReadyLine(string line) =>
        ReadyPattern().Match(line) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var port) && port is > 0 and <= 65535
            ? (port, m.Groups[2].Success ? DebugTarget.NanoClr : DebugTarget.Mono) : null;

    /// <summary>The folder of a symbols line (<c>[qclr-run] symbols: DIR</c>), or null.</summary>
    public static string? SymbolsFolder(string line) =>
        line.StartsWith(SymbolsPrefix, StringComparison.Ordinal) && line.Length > SymbolsPrefix.Length ? line[SymbolsPrefix.Length..] : null;

    public void Dispose() => process.Dispose();

    private Task Pump(StreamReader reader, string category) => Task.Run(async () =>
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            if (ErrorPattern().IsMatch(line)) LastError = line.Trim();
            // a failing handler (the DAP pipe gone) mustn't stop the draining, or the child blocks on a full pipe
            try { Output?.Invoke(category, line); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            // after the line is relayed, so it comes before whatever the attach reports
            if (category != "stderr" || IsReady) continue;
            if (SymbolsFolder(line) is { } folder) symbolFolders.Add(folder);
            else if (ReadyLine(line) is { } ready)
            {
                Runtime = ready.Runtime;
                IsReady = true;
                Ready?.Invoke(ready.Port);
            }
        }
    });

    // qclr-run's line (QClr.Run's Runner.ReadyPrefix, not referenced: it would bring SSH.NET). The program can't print
    // one first: the agent holds Main until the debugger attaches, and only the first line counts
    [GeneratedRegex(@"^\[qclr-run\] debugger: 127\.0\.0\.1:(\d+)( nanoclr)?\z")]
    private static partial Regex ReadyPattern();

    [GeneratedRegex(@"(^|\s|:)error( [A-Z]+[0-9]+)?\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorPattern();
    #endregion

    #region Fields
    // qclr-run's Runner.SymbolsPrefix
    private const string SymbolsPrefix = "[qclr-run] symbols: ";

    private readonly Process process;

    private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // filled by the stderr pump before IsReady, read after Ready
    private readonly List<string> symbolFolders = [];
    #endregion
}
