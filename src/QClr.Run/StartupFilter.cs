namespace QClr.Run;

using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// Hides the posix nanoCLR runner's own output (task 0011, "Running"): the banner and assembly dump before the
/// program's first line, and <c>Done.</c>/<c>Exiting.</c> when they are the last two lines. The first line that isn't
/// startup output ends the filter, so <c>BUILD_RTM</c> runners (no <c>Ready.</c>) work too. If the runner exits
/// before the program printed anything, everything is shown. Not used for Mono, nor with <c>-v</c>. A debugger's
/// connect and disconnect lines are hidden only before the program's first line: after it, the program could print the
/// same text.
/// </summary>
public sealed partial class StartupFilter
{
    #region Methods
    /// <summary>Takes one line (a trailing CR is removed) and returns the lines to print now.</summary>
    public IEnumerable<string> Push(string line)
    {
        line = line.TrimEnd('\r');
        if (starting)
        {
            if (StartupLine().IsMatch(line))
            {
                held.Add(line);
                return [];
            }
            starting = false;
            held.Clear();
        }
        var output = new List<string>(tail);
        tail.Clear();
        if (line is "Done.") tail.Add(line);
        else if (line is "Exiting." && output is [.., "Done."])
        {
            output.RemoveAt(output.Count - 1);
            tail.AddRange(["Done.", line]);
        }
        else output.Add(line);
        return output;
    }

    /// <summary>Called when the output ends: returns what is still held back and should be printed.</summary>
    public IEnumerable<string> End()
    {
        IEnumerable<string> rest = starting ? held.ToList() : tail is ["Done.", "Exiting."] ? [] : tail.ToList();
        held.Clear();
        tail.Clear();
        return rest;
    }

    // The startup lines printed by CLRStartup.cpp and the posix host's main.cpp (spike 0002's transcript), and those of
    // a debug run before the program starts (task 0014: the transport's, and Debugger.cpp's discovery loop)
    [GeneratedRegex(@"^(\.NET nanoFramework nanoCLR .*|Copyright .*|Loaded: .*|Loading nanoCLR v.*|Loading Assemblies\.|" +
                    @"Debugger listening on .*|Debugger (connected|disconnected)\.|Debugger found\. Resuming boot sequence\.|No debugger found\.\.\.|" +
                    @"Loading Deployment Assemblies\.|\.\.\.|Created EE\.|Started Hardware\.|Resolving\.|Ready\.|Total: \(.*|" +
                    @"\s+Assembly: .*|\s+[A-Za-z][A-Za-z ]*=\s+\d+ bytes.*|\s*)$")]
    private static partial Regex StartupLine();
    #endregion

    #region Fields
    private readonly List<string> held = [];

    private readonly List<string> tail = [];

    private bool starting = true;
    #endregion
}
