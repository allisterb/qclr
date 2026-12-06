namespace QClr.Debug.NanoClr;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

/// <summary>A sequence point in nanoCLR terms: its nanoCLR IL offset, and its source span; <see cref="Path"/> is null for a hidden one.</summary>
public sealed record NanoSequencePoint(uint NanoIL, string? Path, int Line, int Column, int EndLine, int EndColumn)
{
    public bool IsHidden => Path is null;
}

/// <summary>Where a source line puts a breakpoint: a method (row in its assembly) and the nanoCLR IL offset of the line it lands on.</summary>
public sealed record BreakpointLocation(string Assembly, int MethodRow, uint NanoIL, int Line);

/// <summary>
/// A method: its row, names, parameters by position (without <c>this</c>; an unnamed one is <c>arg{n}</c>), local slots'
/// names, and sequence points by nanoCLR offset.
/// </summary>
public sealed record MethodSymbols(string Assembly, int Row, string Name, string TypeName, bool IsStatic, IReadOnlyList<string> Parameters,
                                   IReadOnlyDictionary<int, string> Locals, IReadOnlyList<NanoSequencePoint> Points);

/// <summary>A field the type declares: its name, row and whether it is static.</summary>
public sealed record FieldSymbols(string Name, int Row, bool IsStatic);

/// <summary>
/// A type: its row, full name (a nested type after '/', as the pdbx writes it; the target's Resolve_Type writes '+', so
/// look types up by row), the fields it declares, and its base type's full name (a generic one's definition, e.g.
/// <c>System.Collections.Generic.List`1</c>).
/// </summary>
public sealed record TypeSymbols(string Assembly, int Row, string FullName, bool IsEnum, IReadOnlyList<FieldSymbols> Fields, string? BaseType);

/// <summary>
/// Symbols for nanoCLR debugging (task 0014): per assembly, the MetadataProcessor's JSON <c>.pdbx</c> (the CLR to nanoCLR
/// token and IL maps, type, method and field rows) joined with the portable <c>.pdb</c> (sequence points, local names)
/// and the assembly's own metadata (static-ness, parameter names, base types). nanoCLR's IL differs from the CLR's: a
/// CLR offset maps to the last <c>ILMap</c> entry at or below it, plus the difference. An assembly without a
/// <c>.dll</c>, or whose <c>.pdb</c> isn't the <c>.dll</c>'s, has its rows and names but no lines.
/// </summary>
public sealed class NanoSymbols
{
    #region Constructors
    private NanoSymbols(IReadOnlyDictionary<string, AssemblySymbols> assemblies) => this.assemblies = assemblies;
    #endregion

    #region Properties
    /// <summary>The loaded assemblies' names.</summary>
    public IEnumerable<string> Assemblies => assemblies.Keys;

    /// <summary>The assembly whose <c>.dll</c> has an entry point (the app), or null (none, or more than one).</summary>
    public string? EntryAssembly => assemblies.Values.Where(a => a.HasEntryPoint).Select(a => a.Name).ToList() is [var only] ? only : null;
    #endregion

    #region Methods
    /// <summary>
    /// The symbols of every <c>.pdbx</c> in <paramref name="folders"/> (not their subfolders), with the <c>.pdb</c> and
    /// <c>.dll</c> beside each. The first folder's copy of an assembly wins. Files that can't be read, and a <c>.pdb</c>
    /// that doesn't belong to its <c>.dll</c>, are reported to <paramref name="warn"/>.
    /// </summary>
    public static NanoSymbols Load(IEnumerable<string> folders, Action<string>? warn = null)
    {
        var loaded = new Dictionary<string, AssemblySymbols>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders.Where(Directory.Exists))
            foreach (var pdbx in Directory.EnumerateFiles(folder, "*.pdbx").Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var a = AssemblySymbols.Read(pdbx, warn);
                    loaded.TryAdd(a.Name, a);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or BadImageFormatException or
                                              InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException or
                                              OverflowException)
                {
                    warn?.Invoke($"symbols: {pdbx} can't be read ({e.Message})");
                }
            }
        return new(loaded);
    }

    /// <summary>The method at <paramref name="row"/> of <paramref name="assembly"/>, or null.</summary>
    public MethodSymbols? Method(string assembly, int row) =>
        assemblies.TryGetValue(assembly, out var a) && a.Methods.TryGetValue(row, out var m) ? m : null;

    /// <summary>Whether <paramref name="assembly"/> has source lines (its own <c>.pdb</c>).</summary>
    public bool HasLines(string assembly) => assemblies.TryGetValue(assembly, out var a) && a.Methods.Values.Any(m => m.Points.Count > 0);

    /// <summary>The type at <paramref name="row"/> of <paramref name="assembly"/>, or null.</summary>
    public TypeSymbols? Type(string assembly, int row) =>
        assemblies.TryGetValue(assembly, out var a) && a.Types.TryGetValue(row, out var t) ? t : null;

    /// <summary>A type by its full name (as <see cref="TypeSymbols.FullName"/>), in any assembly, or null.</summary>
    public TypeSymbols? FindType(string fullName) =>
        assemblies.Values.SelectMany(a => a.Types.Values).FirstOrDefault(t => t.FullName == fullName);

    /// <summary>
    /// Where a breakpoint on <paramref name="line"/> of <paramref name="path"/> goes, as Visual Studio binds one, among the
    /// methods whose lines span it:
    /// <list type="number">
    /// <item>a statement that starts on the line, the leftmost, in any of them (on <c>list.ForEach(x => F(x));</c> the
    /// outer statement, not the lambda's body; on a line inside a lambda's block, the lambda's statement);</item>
    /// <item>else, in the innermost of them, the shortest statement that covers the line (a multi-line statement's later
    /// lines), else the next statement (a comment or blank line, also inside a block lambda).</item>
    /// </list>
    /// Null if no method spans the line. Paths match whole (case and separators aside), else by file name when only one
    /// document has that name.
    /// </summary>
    public BreakpointLocation? Breakpoint(string path, int line)
    {
        if (Document(path) is not { } document) return null;
        var spanning = assemblies.Values.SelectMany(a => a.Methods.Values)
                                 .Select(m => (Method: m, Visible: m.Points.Where(p => p.Path is { } d && SamePath(d, document)).ToList()))
                                 .Where(x => x.Visible.Count > 0 && x.Visible.Min(p => p.Line) <= line && x.Visible.Max(p => p.EndLine) >= line)
                                 .Select(x => (x.Method, x.Visible, Span: x.Visible.Max(p => p.EndLine) - x.Visible.Min(p => p.Line)))
                                 .ToList();
        if (spanning.Count == 0) return null;
        // a statement starting on the line, in any spanning method (the outer one's, left of a one-line lambda)
        if (spanning.SelectMany(x => x.Visible.Where(p => p.Line == line).Select(p => (x.Method, x.Span, Point: p)))
                    .OrderBy(c => c.Point.Column).ThenByDescending(c => c.Span).ThenBy(c => c.Point.NanoIL).FirstOrDefault() is { Method: not null } starts)
            return new(starts.Method.Assembly, starts.Method.Row, starts.Point.NanoIL, starts.Point.Line);
        // else within the innermost method (a block lambda's lines are its own, though the outer statement covers them):
        // the statement covering the line, else the next one, which exists since the method's points span the line
        var (method, visible, _) = spanning.MinBy(x => x.Span);
        var target = visible.Where(p => p.Line < line && p.EndLine >= line).OrderBy(p => p.EndLine - p.Line).ThenBy(p => p.NanoIL).FirstOrDefault()
                     ?? visible.Where(p => p.Line > line).OrderBy(p => p.Line).ThenBy(p => p.NanoIL).First();
        return new(method.Assembly, method.Row, target.NanoIL, target.Line);
    }

    /// <summary>
    /// The source of a nanoCLR IP in a method: the last visible sequence point at or before it, or null. (The target
    /// reports a caller frame's IP minus one, inside the call's statement.)
    /// </summary>
    public NanoSequencePoint? Location(string assembly, int methodRow, uint nanoIP) =>
        Method(assembly, methodRow)?.Points.LastOrDefault(p => !p.IsHidden && p.NanoIL <= nanoIP);

    /// <summary>
    /// The nanoCLR IL range [start, end) of the sequence point a nanoCLR IP is in (hidden ones included, so a step stops at
    /// them), for a step's <see cref="BreakpointDef.IPStart"/>/<see cref="BreakpointDef.IPEnd"/>; the last runs to the
    /// method's end (<see cref="uint.MaxValue"/>). Null without sequence points.
    /// </summary>
    public (uint Start, uint End)? LineRange(string assembly, int methodRow, uint nanoIP)
    {
        if (Method(assembly, methodRow)?.Points is not { Count: > 0 } points) return null;
        var start = points.LastOrDefault(p => p.NanoIL <= nanoIP)?.NanoIL ?? 0;
        var end = points.FirstOrDefault(p => p.NanoIL > start)?.NanoIL ?? uint.MaxValue;
        return (start, end);
    }

    /// <summary>A CLR IL offset in nanoCLR terms, through a method's <c>ILMap</c> ((CLR, nanoCLR) pairs, sorted).</summary>
    public static uint NanoOffset(IReadOnlyList<(uint Clr, uint Nano)> ilMap, uint clr)
    {
        var (baseClr, baseNano) = (0u, 0u);
        foreach (var (c, n) in ilMap)
            if (c <= clr) (baseClr, baseNano) = (c, n);
            else break;
        return baseNano + clr - baseClr;
    }

    /// <summary>Whether two source paths name the same file (case and separators aside).</summary>
    public static bool SamePath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    // The document a path names: itself if any sequence point is in it, else the one document with its file name (a build
    // made elsewhere), else null
    private string? Document(string path)
    {
        var documents = assemblies.Values.SelectMany(a => a.Methods.Values).SelectMany(m => m.Points).Where(p => p.Path is not null)
                                  .Select(p => p.Path!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (documents.FirstOrDefault(d => SamePath(d, path)) is { } exact) return exact;
        var named = documents.Where(d => string.Equals(FileName(d), FileName(path), StringComparison.OrdinalIgnoreCase))
                             .Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return named.Count == 1 ? named[0] : null;
    }

    private static string FileName(string path) => System.IO.Path.GetFileName(Normalize(path));

    private static string Normalize(string path) => path.Replace('\\', '/');
    #endregion

    #region Fields
    private readonly IReadOnlyDictionary<string, AssemblySymbols> assemblies;
    #endregion

    #region Types
    // One assembly's symbols
    private sealed record AssemblySymbols(string Name, bool HasEntryPoint, IReadOnlyDictionary<int, MethodSymbols> Methods,
                                          IReadOnlyDictionary<int, TypeSymbols> Types)
    {
        #region Methods
        public static AssemblySymbols Read(string pdbxPath, Action<string>? warn)
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(pdbxPath));
            var assembly = doc.RootElement.GetProperty("Assembly");
            var fileName = assembly.GetProperty("FileName").GetString() ?? throw new FormatException("no FileName");
            var name = System.IO.Path.GetFileNameWithoutExtension(fileName);
            var stem = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(pdbxPath)!, System.IO.Path.GetFileNameWithoutExtension(pdbxPath));
            // the SDK names an app's assembly .exe (netnano1.0), a library's .dll
            var image = new[] { ".dll", ".exe" }.Select(e => stem + e).FirstOrDefault(File.Exists);
            using var meta = image is null ? null : new Meta(image, File.Exists(stem + ".pdb") ? stem + ".pdb" : null, warn);

            var methods = new Dictionary<int, MethodSymbols>();
            var types = new Dictionary<int, TypeSymbols>();
            foreach (var cls in Items(assembly, "Classes"))
            {
                var (clsClr, clsRow) = Token(cls);
                var clsName = cls.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
                var fields = Items(cls, "Fields").Select(f => (Field: f, Token: Token(f)))
                                                 .Select(x => new FieldSymbols(x.Field.GetProperty("Name").GetString() ?? "", x.Token.Row,
                                                                               meta?.IsStaticField(x.Token.Clr) ?? false)).ToList();
                types[clsRow] = new(name, clsRow, clsName, cls.TryGetProperty("IsEnum", out var e) && e.ValueKind == JsonValueKind.True, fields,
                                    meta?.BaseTypeName(clsClr));
                foreach (var m in Items(cls, "Methods"))
                {
                    var (clr, row) = Token(m);
                    var ilMap = Items(m, "ILMap").Select(i => Token(i.GetProperty("Token"), raw: true)).Select(t => ((uint)t.Clr, (uint)t.Row))
                                                 .OrderBy(t => t.Item1).ToList();
                    var (isStatic, parameters, locals, points) = meta?.Method(clr, ilMap) ?? (false, [], new Dictionary<int, string>(), []);
                    methods[row] = new(name, row, m.GetProperty("Name").GetString() ?? "", clsName, isStatic, parameters, locals, points);
                }
            }
            return new(name, meta?.HasEntryPoint ?? false, methods, types);
        }

        private static IEnumerable<JsonElement> Items(JsonElement e, string property) =>
            e.TryGetProperty(property, out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : [];

        // (CLR token, nanoCLR row) from an element's Token; raw: the two values as given (ILMap offsets)
        private static (int Clr, int Row) Token(JsonElement e, bool raw = false)
        {
            var t = raw ? e : e.GetProperty("Token");
            var clr = int.Parse(t.GetProperty("CLR").GetString()!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var nano = int.Parse(t.GetProperty("NanoCLR").GetString()!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return (clr, raw ? nano : nano & 0xFFFF);
        }
        #endregion
    }

    // The assembly's metadata and, if it is the assembly's own, its portable PDB
    private sealed class Meta : IDisposable
    {
        #region Constructors
        public Meta(string dll, string? pdb, Action<string>? warn)
        {
            pe = new PEReader(File.OpenRead(dll));
            try
            {
                md = pe.GetMetadataReader();
                if (pdb is null) return;
                provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdb));
                var reader = provider.GetMetadataReader();
                if (BelongsTo(reader)) debug = reader;
                else warn?.Invoke($"symbols: {pdb} isn't {dll}'s PDB (another build): no lines for it");
            }
            catch
            {
                Dispose();
                throw;
            }
        }
        #endregion

        #region Properties
        public bool HasEntryPoint => pe.PEHeaders.CorHeader is { EntryPointTokenOrRelativeVirtualAddress: not 0 };
        #endregion

        #region Methods
        public bool IsStaticField(int token) =>
            Row(token, TableIndex.Field) is { } row && (md.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(row)).Attributes & FieldAttributes.Static) != 0;

        public string? BaseTypeName(int token) =>
            Row(token, TableIndex.TypeDef) is { } row ? TypeName(md.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(row)).BaseType) : null;

        public (bool IsStatic, IReadOnlyList<string> Parameters, IReadOnlyDictionary<int, string> Locals, IReadOnlyList<NanoSequencePoint> Points) Method(
            int token, IReadOnlyList<(uint Clr, uint Nano)> ilMap)
        {
            if (Row(token, TableIndex.MethodDef) is not { } row) return (false, [], new Dictionary<int, string>(), []);
            var handle = MetadataTokens.MethodDefinitionHandle(row);
            var def = md.GetMethodDefinition(handle);
            // by position: a parameter without a Param row (or a name) keeps its place
            var parameters = Enumerable.Range(1, ParameterCount(def)).Select(i => $"arg{i - 1}").ToArray();
            foreach (var p in def.GetParameters().Select(md.GetParameter))
                if (p.SequenceNumber >= 1 && p.SequenceNumber <= parameters.Length && md.GetString(p.Name) is { Length: > 0 } pn)
                    parameters[p.SequenceNumber - 1] = pn;
            var locals = new Dictionary<int, string>();
            var points = new List<NanoSequencePoint>();
            if (debug is { } d)
            {
                foreach (var scope in d.GetLocalScopes(handle).Select(d.GetLocalScope))
                    foreach (var v in scope.GetLocalVariables().Select(d.GetLocalVariable))
                        if ((v.Attributes & LocalVariableAttributes.DebuggerHidden) == 0) locals.TryAdd(v.Index, d.GetString(v.Name));
                var info = d.GetMethodDebugInformation(MetadataTokens.MethodDebugInformationHandle(row));
                points.AddRange(info.GetSequencePoints().Select(p => new NanoSequencePoint(
                    NanoOffset(ilMap, (uint)p.Offset), p.IsHidden ? null : d.GetString(d.GetDocument(p.Document).Name),
                    p.IsHidden ? 0 : p.StartLine, p.IsHidden ? 0 : p.StartColumn, p.IsHidden ? 0 : p.EndLine, p.IsHidden ? 0 : p.EndColumn)));
            }
            return ((def.Attributes & MethodAttributes.Static) != 0, parameters, locals, points.OrderBy(p => p.NanoIL).ToList());
        }

        public void Dispose()
        {
            provider?.Dispose();
            pe.Dispose();
        }

        // Whether the PDB is the one the assembly's CodeView entry names (its id: the GUID and stamp)
        private bool BelongsTo(MetadataReader pdb)
        {
            var codeView = pe.ReadDebugDirectory().FirstOrDefault(e => e.Type == DebugDirectoryEntryType.CodeView);
            if (pdb.DebugMetadataHeader is null) return false;
            if (codeView.DataSize == 0) return true;
            var id = new BlobContentId(pdb.DebugMetadataHeader.Id);
            return pe.ReadCodeViewDebugDirectoryData(codeView).Guid == id.Guid && codeView.Stamp == id.Stamp;
        }

        // The parameter count from the method's signature blob
        private int ParameterCount(MethodDefinition def)
        {
            var blob = md.GetBlobReader(def.Signature);
            if (blob.ReadSignatureHeader().IsGeneric) blob.ReadCompressedInteger();
            return blob.ReadCompressedInteger();
        }

        // The row of a token of the given table, if that row exists
        private int? Row(int token, TableIndex table) =>
            token >> 24 == (int)table && (token & 0xFFFFFF) is var row && row >= 1 && row <= md.GetTableRowCount(table) ? row : null;

        // A type's full name, nested types after '/'; a generic instantiation's definition (a TypeSpec base)
        private string? TypeName(EntityHandle h) => h.IsNil ? null : h.Kind switch
        {
            HandleKind.TypeDefinition => Name((TypeDefinitionHandle)h),
            HandleKind.TypeReference => Name((TypeReferenceHandle)h),
            HandleKind.TypeSpecification => GenericDefinition((TypeSpecificationHandle)h),
            _ => null
        };

        private string? GenericDefinition(TypeSpecificationHandle h)
        {
            var blob = md.GetBlobReader(md.GetTypeSpecification(h).Signature);
            if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return null;
            blob.ReadSignatureTypeCode(); // CLASS or VALUETYPE
            var definition = blob.ReadTypeHandle();
            return definition.Kind == HandleKind.TypeSpecification ? null : TypeName(definition);
        }

        private string Name(TypeDefinitionHandle h)
        {
            var t = md.GetTypeDefinition(h);
            var own = md.GetString(t.Name);
            return t.GetDeclaringType() is { IsNil: false } outer ? Name(outer) + "/" + own : Qualified(md.GetString(t.Namespace), own);
        }

        private string Name(TypeReferenceHandle h)
        {
            var t = md.GetTypeReference(h);
            var own = md.GetString(t.Name);
            return t.ResolutionScope.Kind == HandleKind.TypeReference ? Name((TypeReferenceHandle)t.ResolutionScope) + "/" + own
                                                                      : Qualified(md.GetString(t.Namespace), own);
        }

        private static string Qualified(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;
        #endregion

        #region Fields
        private readonly PEReader pe;

        private readonly MetadataReader md = null!;

        private readonly MetadataReaderProvider? provider;

        private readonly MetadataReader? debug;
        #endregion
    }
    #endregion
}
