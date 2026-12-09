namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

/// <summary>What VS's MIEngine needs to debug a Tier 0 program on a QNX target through qconn and qclr-gdb (task 0019).</summary>
/// <param name="Executable">The local Debug executable (absolute, ASCII).</param>
/// <param name="Arch">x86_64 or aarch64.</param>
/// <param name="AppName">The program's name, part of its remote file name.</param>
/// <param name="Host">The target's host name or IPv4 address.</param>
/// <param name="QconnPort">The target's qconn port.</param>
/// <param name="Relay">qclr-gdb.exe.</param>
/// <param name="QnxHost">The SDP's host folder (<c>…\host\win64\x86_64</c>); GDB is <c>usr\bin\nto&lt;arch&gt;-gdb.exe</c> in it.</param>
/// <param name="QnxTarget">The SDP's target folder (<c>…\target\qnx</c>).</param>
/// <param name="Arguments">The program's arguments.</param>
/// <param name="SessionId">Makes the remote file name unique (32 hex digits).</param>
/// <param name="SourceRoots">Folders whose drives are mapped to themselves, so breakpoints go to GDB as full paths.</param>
/// <param name="SourceMaps">
/// Folders compiled from a copy: the editor's folder and the one the debug info names (QClr.Rt's native layer, which the
/// SDK compiles in obj\). Mapped before the drives, so a breakpoint in the original binds.
/// </param>
public sealed record GdbLaunchRequest(string Executable, string Arch, string AppName, string Host, int QconnPort, string Relay,
                                      string QnxHost, string QnxTarget, IReadOnlyList<string> Arguments, string SessionId,
                                      IReadOnlyList<string> SourceRoots, IReadOnlyList<(string Editor, string CompileTime)>? SourceMaps = null);

/// <summary>
/// Writes MIEngine's <c>LocalLaunchOptions</c> XML for a Tier 0 program (task 0019): MIEngine starts qclr-gdb, which
/// starts the SDP's GDB; the custom launch commands connect to qconn, upload the program to a per-session file in
/// <c>/tmp</c> (QNX GDB's <c>upload</c> can't create folders and it has no <c>remote delete</c>, so cleaning up is the
/// caller's), and stop at <c>main</c> (MIEngine's entry point) and at <c>qclr_rt_fail</c> (a fail-fast, as an exception).
/// Values are refused rather than escaped where GDB can't take them: control characters (a CR or LF would start a new
/// MI command), non-ASCII local paths (MIEngine writes UTF-8, the Windows GDB reads file names in the ANSI code page) and
/// empty program arguments (they end QNX's argument list). A failed upload (a full <c>/tmp</c>, say) still answers
/// <c>^done</c> with only console text, so it shows as <c>exec-run</c>'s "No such file or directory".
/// </summary>
public static class GdbLaunchOptions
{
    #region Methods
    /// <summary>The options XML, or <see cref="ToolException"/> (QCLR1069) for a value GDB can't take.</summary>
    public static string Build(GdbLaunchRequest r)
    {
        Check(r);
        var exe = r.Executable.Replace('\\', '/');
        var remote = RemotePath(r.AppName, r.SessionId);
        var commands = new List<(string Text, string? Description)>
        {
            ($"-file-exec-and-symbols {MiString(exe)}", "Loading the symbols"),
            ($"-target-select qnx {r.Host}:{r.QconnPort}", $"Connecting to qconn on {r.Host}:{r.QconnPort}"),
            (ConsoleCommand($"upload {MiString(exe)} {remote}"), "Uploading the program"),
            (ConsoleCommand($"set nto-executable {remote}"), null),
            (ConsoleCommand($"set nto-cwd {RemoteFolder}"), null),
        };
        if (r.Arguments.Count > 0) commands.Add(("-exec-arguments " + string.Join(' ', r.Arguments.Select(MiString)), null));
        commands.Add(("-break-insert -t main", null));
        commands.Add(("-break-insert -f qclr_rt_fail", null));

        var text = new StringBuilder();
        using (var xml = XmlWriter.Create(text, new XmlWriterSettings { Indent = true, OmitXmlDeclaration = true }))
        {
            xml.WriteStartElement("LocalLaunchOptions", Namespace);
            xml.WriteAttributeString("MIDebuggerPath", r.Relay);
            xml.WriteAttributeString("MIDebuggerArgs", string.Join(' ', new[] { "--gdb", GdbPath(r.QnxHost, r.Arch), "--qnx-host", r.QnxHost,
                                                                                "--qnx-target", r.QnxTarget }.Select(WindowsArgument)) + " -nx");
            xml.WriteAttributeString("ExePath", r.Executable);
            xml.WriteAttributeString("TargetArchitecture", r.Arch == "aarch64" ? "arm64" : "x64");
            xml.WriteAttributeString("MIMode", "gdb");
            xml.WriteAttributeString("WaitDynamicLibLoad", "false");
            // children in the schema's order: CustomLaunchSetupCommands, LaunchCompleteCommand, SourceMap
            xml.WriteStartElement("CustomLaunchSetupCommands", Namespace);
            foreach (var (command, description) in commands)
            {
                xml.WriteStartElement("Command", Namespace);
                if (description is not null) xml.WriteAttributeString("Description", description);
                xml.WriteString(command);
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteElementString("LaunchCompleteCommand", Namespace, "exec-run");
            xml.WriteStartElement("SourceMap", Namespace);
            // MIEngine takes the first entry that matches, either way
            foreach (var (editor, compileTime) in Mappings(r))
            {
                xml.WriteStartElement("SourceMapEntry", Namespace);
                xml.WriteAttributeString("EditorPath", editor);
                xml.WriteAttributeString("CompileTimePath", compileTime);
                xml.WriteAttributeString("UseForBreakpoints", "true");
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        return text.ToString();
    }

    /// <summary>The program's file on the target: <c>/tmp/qclr-debug-&lt;session&gt;-&lt;app&gt;</c>.</summary>
    public static string RemotePath(string appName, string sessionId) => $"{RemoteFolder}/qclr-debug-{sessionId}-{appName}";

    /// <summary>Whether <paramref name="path"/> has <see cref="RemotePath"/>'s form (a 32-hex session, a valid app name).</summary>
    public static bool IsRemotePath(string path) =>
        path.StartsWith(RemoteFolder + "/qclr-debug-", StringComparison.Ordinal) && path[(RemoteFolder.Length + 12)..] is var rest &&
        rest.Length > 33 && rest[32] == '-' && rest[..32].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && RemoteShell.IsName(rest[33..]);

    /// <summary>The SDP's GDB for <paramref name="arch"/>: <c>&lt;QNX_HOST&gt;\usr\bin\nto&lt;arch&gt;-gdb.exe</c>.</summary>
    public static string GdbPath(string qnxHost, string arch) => Path.Combine(qnxHost, "usr", "bin", $"nto{arch}-gdb.exe");

    /// <summary>An MI C string (and GDB's CLI argument quoting, which escapes the same way): <c>"…"</c> with <c>\</c> and <c>"</c> escaped.</summary>
    public static string MiString(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>One argument of a Windows command line (CommandLineToArgvW's rules), quoted only when it needs it.</summary>
    public static string WindowsArgument(string value)
    {
        if (value.Length > 0 && value.IndexOfAny([' ', '\t', '"']) < 0) return value;
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in value)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            // backslashes before a quote are doubled, and the quote escaped
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        // and so are those before the closing quote
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    // The explicit maps, then each distinct drive (or UNC share) of the executable and the source roots mapped to itself;
    // every path ending in a separator
    private static IEnumerable<(string Editor, string CompileTime)> Mappings(GdbLaunchRequest r) =>
        (r.SourceMaps ?? []).Select(m => (Folder(m.Editor), Folder(m.CompileTime)))
            .Concat(r.SourceRoots.Prepend(r.Executable).Select(p => Path.GetPathRoot(Path.GetFullPath(p))!)
                                 .Where(root => root.Length > 0)
                                 .Select(Folder)
                                 .Distinct(StringComparer.OrdinalIgnoreCase)
                                 .Select(root => (root, root)));

    private static string Folder(string path) => path.EndsWith('\\') || path.EndsWith('/') ? path : path + "\\";

    private static string ConsoleCommand(string command) => "-interpreter-exec console " + MiString(command);

    private static void Check(GdbLaunchRequest r)
    {
        static ToolException Bad(string message) => new(message, "QCLR1069");

        foreach (var (what, value) in new[] { ("the executable path", r.Executable), ("the app name", r.AppName), ("the host", r.Host),
                                               ("the qclr-gdb path", r.Relay), ("the QNX host folder", r.QnxHost), ("the QNX target folder", r.QnxTarget) }
                                      .Concat(r.SourceRoots.Select(s => ("a source root", s)))
                                      .Concat((r.SourceMaps ?? []).SelectMany(m => new[] { ("a source map folder", m.Editor), ("a source map folder", m.CompileTime) }))
                                      .Concat(r.Arguments.Select(a => ("a program argument", a))))
            if (value.Any(char.IsControl)) throw Bad($"{what} contains a control character, which GDB's command line can't carry");
        if (!Path.IsPathFullyQualified(r.Executable)) throw Bad($"the executable path '{r.Executable}' isn't absolute");
        if (r.Executable.Any(c => c > '~')) throw Bad($"the executable path '{r.Executable}' has non-ASCII characters, which the SDP's GDB can't open as MIEngine sends them: build in an ASCII folder");
        if (!Target.Architectures.Contains(r.Arch)) throw Bad($"architecture '{r.Arch}' is not one of {string.Join(", ", Target.Architectures)}");
        if (!RemoteShell.IsName(r.AppName)) throw Bad($"the app name '{r.AppName}' must be {RemoteShell.NameCharacters}, not '.', '..' or starting with '-'");
        if ((r.SourceMaps ?? []).SelectMany(m => new[] { m.Editor, m.CompileTime }).FirstOrDefault(f => !Path.IsPathFullyQualified(f)) is { } relative)
            throw Bad($"the source map folder '{relative}' isn't absolute");
        if (Uri.CheckHostName(r.Host) is not (UriHostNameType.Dns or UriHostNameType.IPv4)) throw Bad($"the target host '{r.Host}' must be a host name or IPv4 address for GDB's 'target qnx HOST:PORT'");
        if (r.QconnPort is < 1 or > 65535) throw Bad($"qconn port {r.QconnPort} is not 1-65535");
        if (r.SessionId.Length != 32 || !r.SessionId.All(Uri.IsHexDigit)) throw Bad($"session id '{r.SessionId}' must be 32 hex digits");
        if (r.Arguments.Any(a => a.Length == 0)) throw Bad("a program argument is empty: QNX ends the argument list at an empty one, dropping the rest");
    }
    #endregion

    #region Fields
    /// <summary>MIEngine's launch options namespace.</summary>
    public const string Namespace = "http://schemas.microsoft.com/vstudio/MDDDebuggerOptions/2014";

    /// <summary>Where the program is uploaded on the target, and its working folder.</summary>
    public const string RemoteFolder = "/tmp";
    #endregion
}
