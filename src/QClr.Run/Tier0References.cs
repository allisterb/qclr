namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

/// <summary>
/// A Tier 0 program's compile references (task 0017), checked by <c>qclr-run check-references</c> for QClr.Sdk: each
/// must reference only assemblies inside the set, which grows from QClr.Rt, the one core library (it references
/// nothing). An ordinary .NET assembly references System.Runtime, mscorlib or netstandard, and would otherwise fail at
/// its first use with CS0012; a second core library would clash with QClr.Rt's System types.
/// </summary>
public static class Tier0References
{
    #region Methods
    /// <summary>
    /// The QCLR1065 messages for <paramref name="references"/> (each <c>path</c> or <c>path|label</c>, the label saying
    /// where it came from): one per assembly that references something outside the set, is a core library other than
    /// QClr.Rt, or isn't a .NET assembly.
    /// </summary>
    public static IReadOnlyList<string> Check(IEnumerable<string> references)
    {
        var read = references.Select(Parse).Select(r => (r.Path, r.Label, Assembly: Read(r.Path))).ToList();
        var names = read.Where(r => r.Assembly is not null).Select(r => r.Assembly!.Value.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return read.SelectMany(r => Problems(r.Path, r.Label, r.Assembly, names)).ToList();
    }

    private static IEnumerable<string> Problems(string path, string label, (string Name, string[] References)? assembly, ISet<string> names)
    {
        var what = Path.GetFileName(path) + (label.Length > 0 ? $" ({label})" : "");
        if (assembly is not { } a)
        {
            yield return $"{what} isn't a .NET assembly. {Rule}";
            yield break;
        }

        if (a.References.Length == 0 && !a.Name.Equals(SystemModule, StringComparison.OrdinalIgnoreCase))
            yield return $"{what} is a core library of its own (it references no other assembly), whose System types would clash with QClr.Rt's. {Rule}";
        var outside = a.References.Where(n => !names.Contains(n)).ToArray();
        if (outside.Length > 0)
            yield return $"{what} isn't a Tier 0 assembly: it references {string.Join(", ", outside.Take(3))}" +
                         $"{(outside.Length > 3 ? $" and {outside.Length - 3} more" : "")}, outside Tier 0 (an ordinary .NET library is built on " +
                         $".NET's base library; a Tier 0 library it uses must be referenced too). {Rule}";
    }

    // "path" or "path|label"
    private static (string Path, string Label) Parse(string spec) =>
        spec.LastIndexOf('|') is var bar and > 0 ? (spec[..bar], spec[(bar + 1)..]) : (spec, "");

    // The assembly's name and the names it references, or null if it isn't a .NET assembly
    private static (string Name, string[] References)? Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return null;
            var md = pe.GetMetadataReader();
            if (!md.IsAssembly) return null;
            return (md.GetString(md.GetAssemblyDefinition().Name),
                    md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToArray());
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }
    #endregion

    #region Fields
    /// <summary>Tier 0's system module: the one assembly that may reference nothing.</summary>
    public const string SystemModule = "QClr.Rt";

    private const string Rule = "A Tier 0 (netrt1.0) program can use only QClr.Rt and libraries built on it";
    #endregion
}
