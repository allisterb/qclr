namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// Parsed command line: a leading <c>@file</c> is a response file (one argument per line, read verbatim); everything
/// after the first <c>--</c> is the program's. Options are <c>--name value</c> (repeatable) or flags.
/// </summary>
public sealed class Arguments
{
    #region Constructors
    private Arguments(List<string> positional, Dictionary<string, List<string>> options, HashSet<string> flags, List<string> program)
    {
        Positional = positional;
        this.options = options;
        this.flags = flags;
        Program = program;
    }
    #endregion

    #region Properties
    public IReadOnlyList<string> Positional { get; }

    /// <summary>The arguments after <c>--</c>, for the program.</summary>
    public IReadOnlyList<string> Program { get; }
    #endregion

    #region Methods
    /// <param name="args">The command line, without the command name.</param>
    /// <param name="flagNames">Options that take no value, e.g. <c>-v</c> or <c>--default</c>.</param>
    public static Arguments Parse(IEnumerable<string> args, params string[] flagNames)
    {
        var list = args.ToList();
        if (list is [var first, ..] && first.StartsWith('@')) list = [.. ReadResponseFile(first[1..]), .. list.Skip(1)];
        var split = list.IndexOf("--");
        var (own, program) = split < 0 ? (list, new List<string>()) : (list[..split], list[(split + 1)..]);
        var positional = new List<string>();
        var options = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < own.Count; i++)
        {
            var a = own[i];
            if (flagNames.Contains(a)) flags.Add(a);
            else if (a.StartsWith("--") && a.Length > 2)
            {
                if (i + 1 >= own.Count) throw new ToolException($"option {a} needs a value");
                (options.TryGetValue(a, out var values) ? values : options[a] = []).Add(own[++i]);
            }
            else if (a.StartsWith('-') && a.Length > 1) throw new ToolException($"unknown option {a}");
            else positional.Add(a);
        }
        return new(positional, options, flags, program);
    }

    /// <summary>A response file's arguments: one per line, read verbatim (UTF-8), empty lines skipped.</summary>
    public static IReadOnlyList<string> ReadResponseFile(string path) =>
        File.Exists(path) ? File.ReadAllLines(path).Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList()
                          : throw new ToolException($"response file '{path}' doesn't exist");

    public string? Option(string name) => options.TryGetValue(name, out var v) ? v[^1] : null;

    public string Required(string name) => Option(name) ?? throw new ToolException($"option {name} is required");

    public IReadOnlyList<string> All(string name) => options.TryGetValue(name, out var v) ? v : [];

    public bool Flag(string name) => flags.Contains(name);

    /// <summary>Fails on any option not in <paramref name="known"/>.</summary>
    public Arguments Only(params string[] known) =>
        options.Keys.FirstOrDefault(k => !known.Contains(k)) is { } unknown ? throw new ToolException($"unknown option {unknown}") : this;
    #endregion

    #region Fields
    private readonly Dictionary<string, List<string>> options;

    private readonly HashSet<string> flags;
    #endregion
}
