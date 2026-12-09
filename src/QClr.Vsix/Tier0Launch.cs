namespace QClr.Vsix
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>How F5 treats a project's frameworks (task 0019).</summary>
    public enum Tier0Project
    {
        /// <summary>Not Tier 0: qclr-debug's launch.</summary>
        No,

        /// <summary>Tier 0: VS's MIEngine with the SDP's GDB.</summary>
        Yes,

        /// <summary>Multi-targeted with netrt1.0 and no framework chosen: refused.</summary>
        NeedsFramework
    }

    /// <summary>
    /// The pure parts of Tier 0 F5 in Visual Studio (task 0019): project detection, value checks, quoting and reading
    /// qclr-run's output. No Visual Studio types, so tests/QClr.Run.Tests compiles this file too.
    /// </summary>
    public static class Tier0Launch
    {
        #region Methods
        /// <summary>
        /// Tier 0 or not, from a project file's text (comments ignored) and the launch profile's <c>framework</c>: a
        /// <c>TargetFramework</c> of netrt1.0, or netrt1.0 among <c>TargetFrameworks</c> with that framework chosen.
        /// </summary>
        public static Tier0Project Classify(string projectText, string? framework)
        {
            var text = comment.Replace(projectText, "");
            var declared = frameworks.Matches(text).Cast<Match>()
                .SelectMany(m => m.Groups["value"].Value.Split(';')).Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
            if (!declared.Contains(Framework, StringComparer.OrdinalIgnoreCase)) return Tier0Project.No;
            if (framework is { Length: > 0 }) return string.Equals(framework, Framework, StringComparison.OrdinalIgnoreCase) ? Tier0Project.Yes : Tier0Project.No;
            return declared.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 ? Tier0Project.Yes : Tier0Project.NeedsFramework;
        }

        /// <summary>Whether a project file's text imports QClr.Sdk's <c>Sdk\Sdk.props</c> by path (projects inside the QCLR repository).</summary>
        public static bool ImportsQClrSdk(string projectText) => importsSdk.IsMatch(comment.Replace(projectText, ""));

        /// <summary><paramref name="value"/> if it's a target or configuration name (or null/empty: null); else an <see cref="InvalidOperationException"/>.</summary>
        public static string? Name(string? value, string what) =>
            value is null or "" ? null : namePattern.IsMatch(value) ? value
            : throw new InvalidOperationException($"{what} '{value}' must be a name ([A-Za-z0-9._+-], starting with a letter or digit).");

        /// <summary>
        /// The program's arguments, refusing control characters (the arguments file has one per line, and GDB's line can't
        /// carry them) and empty ones (QNX ends the argument list at an empty one).
        /// </summary>
        public static IReadOnlyList<string> Arguments(IEnumerable<string> arguments) =>
            arguments.Select(a => a.Any(char.IsControl)
                ? throw new InvalidOperationException($"The launch profile argument '{a.Replace("\r", "\\r").Replace("\n", "\\n")}' contains a control character, which can't reach a Tier 0 program.")
                : a.Length == 0 ? throw new InvalidOperationException("A launch profile argument is empty: QNX would drop it and every argument after it.")
                : a).ToList();

        /// <summary>The arguments file's text: one argument per line; empty for none.</summary>
        public static string ArgumentsFileText(IEnumerable<string> arguments) => string.Concat(arguments.Select(a => a + "\n"));

        /// <summary>What qclr-run gdb-options printed: the options file, the upload, the target, and the build's first error.</summary>
        public static (string? Options, string? Remote, string? Target, string? FirstError) ReadOutput(IEnumerable<string> lines)
        {
            string? options = null, remote = null, target = null, error = null;
            foreach (var line in lines)
            {
                if (options is null && optionsLine.Match(line) is { Success: true } o) (options, target) = (o.Groups["file"].Value, o.Groups["target"].Value);
                else if (remote is null && remoteLine.Match(line) is { Success: true } r) remote = r.Groups["remote"].Value;
                // not a warning whose message mentions "error:"
                else if (error is null && errorLine.Match(line) is { Success: true } e && !warning.IsMatch(line.Substring(0, e.Index)) &&
                         e.Groups["message"].Value.Trim() is { Length: > 0 } message)
                    error = (e.Groups["code"].Success ? e.Groups["code"].Value + ": " : "") + message;
            }
            return (options, remote, target, error);
        }

        /// <summary>A path as a <c>-p:</c> value: MSBuild splits at ';' and ',' and unescapes <c>%XX</c> (as qclr-debug's LaunchConfig).</summary>
        public static string MsBuildEscape(string value) => value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C");

        /// <summary>One argument of a Windows command line (CommandLineToArgvW's rules), quoted only when it needs it; as qclr-run's GdbLaunchOptions.</summary>
        public static string WindowsArgument(string value)
        {
            if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return value;
            var quoted = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in value)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
                backslashes = 0;
            }
            return quoted.Append('\\', backslashes * 2).Append('"').ToString();
        }
        #endregion

        #region Fields
        /// <summary>Tier 0's target framework.</summary>
        public const string Framework = "netrt1.0";

        private static readonly Regex comment = new Regex(@"<!--.*?-->", RegexOptions.Singleline);

        // <TargetFramework> or <TargetFrameworks>, attributes allowed
        private static readonly Regex frameworks = new Regex(@"<TargetFrameworks?\b[^>]*>(?<value>[^<]*)</TargetFrameworks?>", RegexOptions.IgnoreCase);

        private static readonly Regex importsSdk =
            new Regex(@"<Import\b[^>]*\bProject\s*=\s*(""[^""]*|'[^']*)(?<![A-Za-z0-9_.-])QClr\.Sdk[\\/]Sdk[\\/]Sdk\.props[""']", RegexOptions.IgnoreCase);

        // \z: $ also matches before a final newline
        private static readonly Regex namePattern = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._+-]*\z");

        private static readonly Regex optionsLine = new Regex(@"\[qclr-run\] gdb options: (?<file>.+) \(target (?<target>[^,]+), ");

        private static readonly Regex remoteLine = new Regex(@"\[qclr-run\] remote program: (?<remote>\S+)");

        // MSBuild's canonical form: "error CODE: message [project]", or qclr-run's uncoded "error: message"
        private static readonly Regex warning = new Regex(@"(^|[\s:])warning(\s+[A-Z]+\d+)?\s*:");

        private static readonly Regex errorLine = new Regex(@"(^|[\s:])error(\s+(?<code>[A-Z]+\d+))?\s*:\s*(?<message>.*?)(\s+\[[^\]]*\])?$");
        #endregion
    }
}
