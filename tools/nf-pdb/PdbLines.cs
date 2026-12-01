// Dumps a portable PDB's sequence points and local variable names as JSON, for tools/nf_debug_test.py (task 0010).
// Usage: dotnet PdbLines.dll ASSEMBLY.dll ASSEMBLY.pdb
// Output: {"0x06000003": {"name": "Main", "points": [[il, startLine, endLine], ...], "locals": {"slot": "name"}}}
// Hidden sequence points (line 0xFEEFEE) are left out. Uses System.Reflection.Metadata from the BCL only.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

static class PdbLines
{
    static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            System.Console.Error.WriteLine("usage: PdbLines ASSEMBLY.dll ASSEMBLY.pdb");
            return 2;
        }

        using var pe = new PEReader(File.OpenRead(args[0]));
        var assembly = pe.GetMetadataReader();
        using var provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(args[1]));
        var pdb = provider.GetMetadataReader();

        var methods = new SortedDictionary<string, object>();
        foreach (var handle in assembly.MethodDefinitions)
        {
            var token = MetadataTokens.GetToken(handle);
            var debug = pdb.GetMethodDebugInformation(MetadataTokens.MethodDebugInformationHandle(MetadataTokens.GetRowNumber(handle)));
            var points = debug.GetSequencePoints()
                .Where(p => !p.IsHidden)
                .Select(p => new[] { p.Offset, p.StartLine, p.EndLine })
                .ToList();
            var locals = pdb.GetLocalScopes(handle)
                .SelectMany(s => pdb.GetLocalScope(s).GetLocalVariables())
                .Select(v => pdb.GetLocalVariable(v))
                .GroupBy(v => v.Index)
                .ToDictionary(g => g.Key.ToString(), g => pdb.GetString(g.First().Name));

            methods[$"0x{token:X8}"] = new
            {
                name = assembly.GetString(assembly.GetMethodDefinition(handle).Name),
                points,
                locals,
            };
        }

        System.Console.WriteLine(JsonSerializer.Serialize(methods));
        return 0;
    }
}
