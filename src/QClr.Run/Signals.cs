namespace QClr.Run;

using System.Collections.Generic;

/// <summary>QNX 8 signal numbers by name, for the <c>128 + n</c> exit code of a program that ended on a signal.</summary>
public static class Signals
{
    #region Methods
    /// <summary>The QNX number of a signal name as SSH reports it (<c>TERM</c>, with or without <c>SIG</c>), or null.</summary>
    public static int? Number(string name) =>
        numbers.TryGetValue(name.StartsWith("SIG") ? name[3..] : name, out var n) ? n : null;
    #endregion

    #region Fields
    // From `kill -l` on the QEMU guest (QNX 8.0, 2026-12-04). Several differ from Linux's (USR1 is 16, not 10).
    private static readonly Dictionary<string, int> numbers = new()
    {
        ["HUP"] = 1, ["INT"] = 2, ["QUIT"] = 3, ["ILL"] = 4, ["TRAP"] = 5, ["ABRT"] = 6, ["EMT"] = 7, ["FPE"] = 8,
        ["KILL"] = 9, ["BUS"] = 10, ["SEGV"] = 11, ["SYS"] = 12, ["PIPE"] = 13, ["ALRM"] = 14, ["TERM"] = 15,
        ["USR1"] = 16, ["USR2"] = 17, ["CHLD"] = 18, ["PWR"] = 19, ["WINCH"] = 20, ["URG"] = 21, ["IO"] = 22,
        ["STOP"] = 23, ["TSTP"] = 24, ["CONT"] = 25, ["TTIN"] = 26, ["TTOU"] = 27, ["VTALRM"] = 28, ["PROF"] = 29,
        ["XCPU"] = 30, ["XFSZ"] = 31,
    };
    #endregion
}
