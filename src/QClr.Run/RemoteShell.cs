namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>Validation and quoting for everything that reaches the target's shell (task 0011, "SSH sessions").</summary>
public static partial class RemoteShell
{
    #region Methods
    /// <summary>Single-quotes <paramref name="value"/> for a POSIX shell, writing <c>'</c> as <c>'\''</c>.</summary>
    public static string Quote(string value) =>
        value.Contains('\0') ? throw new ToolException("a value for the target's shell contains NUL", "QCLR1043")
                             : "'" + value.Replace("'", "'\\''") + "'";

    /// <summary>Quotes and space-joins <paramref name="values"/>.</summary>
    public static string QuoteAll(IEnumerable<string> values) => string.Join(' ', values.Select(Quote));

    /// <summary>True for a file or folder name: <c>[A-Za-z0-9._-]</c>, not <c>.</c> or <c>..</c>, not starting with <c>-</c>.</summary>
    public static bool IsName(string s) => NamePattern().IsMatch(s) && s is not "." and not ".." && !s.StartsWith('-');

    /// <summary>True for an absolute path of names (<see cref="IsName"/>) separated by single slashes, or <c>/</c>.</summary>
    public static bool IsAbsolutePath(string s) =>
        s == "/" || (s.StartsWith('/') && !s.EndsWith('/') && s[1..].Split('/').All(IsName));

    /// <summary>True for a relative path of names (<see cref="IsName"/>) separated by single slashes.</summary>
    public static bool IsRelativePath(string s) => s.Length > 0 && !s.StartsWith('/') && s.Split('/').All(IsName);

    public static string Name(string s, string what) =>
        IsName(s) ? s : throw new ToolException($"{what} '{s}' must be [A-Za-z0-9._-], not '.', '..' or starting with '-'");

    public static string AbsolutePath(string s, string what) =>
        IsAbsolutePath(s) ? s : throw new ToolException($"{what} '{s}' must be an absolute path of [A-Za-z0-9._-] names");

    public static string RelativePath(string s, string what) =>
        IsRelativePath(s) ? s : throw new ToolException($"{what} '{s}' must be a relative path of [A-Za-z0-9._-] names");

    /// <summary>Parses and checks a <c>NAME=value</c> environment assignment.</summary>
    public static KeyValuePair<string, string> EnvironmentVariable(string assignment)
    {
        var eq = assignment.IndexOf('=');
        var (name, value) = eq < 0 ? (assignment, "") : (assignment[..eq], assignment[(eq + 1)..]);
        return !EnvNamePattern().IsMatch(name) ? throw new ToolException($"environment variable name '{name}' must be [A-Z_][A-Z0-9_]*", "QCLR1043")
             : eq < 0 ? throw new ToolException($"environment variable '{name}' has no '=value'", "QCLR1043")
             : value.IndexOfAny(['\0', '\n', '\r']) >= 0 ? throw new ToolException($"the value of environment variable '{name}' contains NUL or a newline", "QCLR1043")
             : new(name, value);
    }

    /// <summary>Joins an absolute remote path and relative parts with <c>/</c>.</summary>
    public static string Join(string root, params string[] parts) =>
        parts.Aggregate(root.TrimEnd('/'), (path, part) => path + "/" + part.Trim('/'));

    // \z, not $: .NET's $ also matches before a final \n
    [GeneratedRegex(@"^[A-Za-z0-9._-]+\z")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[A-Z_][A-Z0-9_]*\z")]
    private static partial Regex EnvNamePattern();
    #endregion
}
