namespace QClr.Debug;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>
/// A launch request's configuration (task 0013, "Launch configuration"): the project, and how <c>dotnet run</c> runs it on
/// the target under the debugger. The program's environment comes from the project's QClrRunEnvironment items.
/// <see cref="GcTrace"/> records the run's GC pauses (task 0027, <c>QClrGcTrace=true</c>; Mono only, which the SDK and
/// qclr-run decide).
/// </summary>
public sealed partial record LaunchConfig(string Project, string? Target, string? Framework, string Configuration,
                                          IReadOnlyList<string> Args, bool NoBuild, string AssemblyName, bool JustMyCode = true,
                                          bool GcTrace = false)
{
    #region Methods
    /// <summary>Reads a launch request's arguments; a missing or bad value is an <see cref="ArgumentException"/> whose message the client shows.</summary>
    public static LaunchConfig Parse(JsonObject? arguments)
    {
        var a = arguments ?? [];
        string? Text(string name) => a[name] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0 ? s : null,
            _ => throw new ArgumentException($"\"{name}\" must be a string")
        };
        var project = Text("project") ?? throw new ArgumentException("the launch configuration needs \"project\": the app's .csproj");
        if (!Path.IsPathFullyQualified(project))
            throw new ArgumentException($"\"project\" must be an absolute path (Visual Studio's DebugAdapterHost.Launch doesn't expand ${{workspaceFolder}}): {project}");
        if (!File.Exists(project)) throw new ArgumentException($"\"project\" {project} doesn't exist");
        var target = Text("target");
        if (target is not null && !NamePattern().IsMatch(target))
            throw new ArgumentException($"\"target\" '{target}' must be a target name ([A-Za-z0-9._+-], starting with a letter or digit)");
        var framework = Text("framework");
        if (framework is not null && !NamePattern().IsMatch(framework))
            throw new ArgumentException($"\"framework\" '{framework}' isn't a target framework name");
        var configuration = Text("configuration") ?? "Debug";
        if (!NamePattern().IsMatch(configuration)) throw new ArgumentException($"\"configuration\" '{configuration}' isn't a configuration name");
        var args = a["args"] switch
        {
            null => [],
            JsonArray array => array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s
                                                 : throw new ArgumentException("\"args\" must be an array of strings")).ToList(),
            _ => throw new ArgumentException("\"args\" must be an array of strings")
        };
        return new(Path.GetFullPath(project), target, framework, configuration, args, Flag(a, "noBuild", false),
                   Text("assemblyName") ?? Path.GetFileNameWithoutExtension(project), Flag(a, "justMyCode", true),
                   Flag(a, "gcTrace", false));
    }

    /// <summary>A true/false argument, <paramref name="absent"/> when missing (launch and attach).</summary>
    public static bool Flag(JsonObject arguments, string name, bool absent) => arguments[name] switch
    {
        null => absent,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        _ => throw new ArgumentException($"\"{name}\" must be true or false")
    };

    /// <summary>
    /// <c>dotnet</c>'s arguments: <c>run</c> with qclr-run's debugger agent on a free port (<c>QClrDebugPort=0</c>) and its
    /// stdin as the stop channel (<c>QClrStopOnStdin</c>); <c>-f</c> only when a framework is given. A
    /// <paramref name="tokenFile"/> is nanoCLR's debugger token (<c>QClrDebugTokenFile</c>, which the SDK passes on the
    /// nanoCLR leg only).
    /// </summary>
    public IReadOnlyList<string> DotnetArguments(string? tokenFile = null) =>
    [
        "run", "--project", Project, "-c", Configuration, "-p:QClrDebugPort=0", "-p:QClrStopOnStdin=true",
        .. tokenFile is null ? Array.Empty<string>() : [$"-p:QClrDebugTokenFile={MsBuildEscape(tokenFile)}"],
        .. Framework is null ? Array.Empty<string>() : ["-f", Framework],
        .. Target is null ? Array.Empty<string>() : [$"-p:QClrTarget={Target}"],
        .. GcTrace ? ["-p:QClrGcTrace=true"] : Array.Empty<string>(),
        .. NoBuild ? ["--no-build"] : Array.Empty<string>(),
        .. Args.Count > 0 ? ["--", .. Args] : Array.Empty<string>()
    ];

    /// <summary>
    /// A path as a <c>-p:</c> value: MSBuild splits a value at ';' and ',' (MSB1006) and unescapes <c>%XX</c>, so those and
    /// '%' are escaped (measured 2026-12-06: <c>-p:P=a%3Bb%2Cc%25d</c> gives <c>a;b,c%d</c>).
    /// </summary>
    public static string MsBuildEscape(string value) => value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C");

    // Names that reach MSBuild's -p: and -f/-c unquoted: no ';', '=', spaces or quotes, and no leading '-' (an option)
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]*\z")]
    private static partial Regex NamePattern();
    #endregion
}
