namespace QClr.Run;

using System;

/// <summary>An error of the tool itself, printed in MSBuild's canonical form and ending the run with exit code 125.</summary>
public class ToolException : Exception
{
    #region Constructors
    public ToolException(string message, string? code = null, Exception? inner = null) : base(message, inner) => Code = code;
    #endregion

    #region Properties
    /// <summary>The QCLR error code (task 0011's QCLR10xx; the tool raises 1040, 1042–1044, task 0012's 1049 and task 0013's 1051), or null for an uncoded error.</summary>
    public string? Code { get; }

    /// <summary>The line printed for this error, e.g. <c>qclr-run : error QCLR1040: no QNX target …</c>.</summary>
    public string CanonicalLine => $"qclr-run : error{(Code is null ? "" : " " + Code)}: {Message}";
    #endregion
}
