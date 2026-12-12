namespace QClr.Analyzers.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

/// <summary>An expected diagnostic from markup: its ID, source span and severity.</summary>
public readonly record struct Expected(string Id, TextSpan Span, DiagnosticSeverity Severity = DiagnosticSeverity.Error);

/// <summary>
/// Test markup: <c>{|QCLR2001:new Holder()|}</c> marks a span and the ID expected there, as an Error;
/// <c>{|QCLR2001!:new Holder()|}</c> expects a Warning. Marks may nest
/// (<c>{|QCLR2005:throw (Exception){|QCLR2001:new Ex()|};|}</c>).
/// </summary>
public static class Markup
{
    public static (string Source, ImmutableArray<Expected> Expected) Parse(string markup)
    {
        var source = new StringBuilder(markup.Length);
        var open = new Stack<(string Id, DiagnosticSeverity Severity, int Start)>();
        var expected = ImmutableArray.CreateBuilder<Expected>();
        for (var i = 0; i < markup.Length; i++)
        {
            if (markup[i] == '{' && i + 1 < markup.Length && markup[i + 1] == '|')
            {
                var colon = markup.IndexOf(':', i + 2);
                if (colon < 0) throw new FormatException($"markup at {i} has no ':' after its ID");
                var id = markup[(i + 2)..colon];
                open.Push(id.EndsWith('!') ? (id[..^1], DiagnosticSeverity.Warning, source.Length) : (id, DiagnosticSeverity.Error, source.Length));
                i = colon;
            }
            else if (markup[i] == '|' && i + 1 < markup.Length && markup[i + 1] == '}')
            {
                if (open.Count == 0) throw new FormatException($"'|}}' at {i} closes no markup");
                var (id, severity, start) = open.Pop();
                expected.Add(new Expected(id, TextSpan.FromBounds(start, source.Length), severity));
                i++;
            }
            else
            {
                source.Append(markup[i]);
            }
        }
        if (open.Count > 0) throw new FormatException($"markup '{open.Peek().Id}' isn't closed");
        return (source.ToString(), expected.ToImmutable());
    }
}

/// <summary>A snippet's compiler and analyzer diagnostics, and the analyzer's in source order.</summary>
public sealed record Tier0Result(SyntaxTree Tree, ImmutableArray<Diagnostic> Compiler, ImmutableArray<Diagnostic> Analyzer)
{
    public string Text(Diagnostic d) => Tree.GetText().ToString(d.Location.SourceSpan);

    /// <summary>The one analyzer diagnostic whose span text is <paramref name="text"/>.</summary>
    public Diagnostic At(string text) => Assert.Single(Analyzer, d => Text(d) == text);
}

/// <summary>
/// Compiles C# snippets against QClr.Rt.dll alone (the system module: no mscorlib) and runs <see cref="Tier0Analyzer"/>
/// over them with <see cref="CompilationWithAnalyzers"/>.
/// </summary>
public static class Tier0
{
    public static readonly string RtPath = typeof(Tier0).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "QClrRtDll").Value!;

    // C# 12: what Roslyn 4.8 parses
    public static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.CSharp12);

    private static readonly MetadataReference rt = MetadataReference.CreateFromFile(RtPath);

    /// <summary>
    /// The running .NET's own core assemblies instead of QClr.Rt.dll: a compilation that doesn't reference an assembly named
    /// QClr.Rt, as QCLR's trusted libraries (QClr.Qnx.Mono) are, where QClrAnalyzerRules=safety applies. Has the real
    /// Marshal, CollectionsMarshal and NativeMemory.
    /// </summary>
    public static readonly ImmutableArray<MetadataReference> Bcl =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(System.IO.Path.PathSeparator)
            .Where(f => System.IO.Path.GetFileNameWithoutExtension(f) is "System.Private.CoreLib" or "System.Runtime"
                or "System.Runtime.InteropServices" or "System.Collections" or "System.Memory")
            .Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)),
    ];

    /// <summary>
    /// Checks that the analyzer reports exactly the markup's diagnostics (ID, span and severity), throws nothing, and, unless
    /// <paramref name="allowCompilerErrors"/>, that the snippet has no compiler errors.
    /// </summary>
    public static async Task<Tier0Result> VerifyAsync(string markup, OutputKind kind = OutputKind.DynamicallyLinkedLibrary,
        bool allowCompilerErrors = false, string path = "Test.cs", IReadOnlyDictionary<string, string>? globalOptions = null,
        ImmutableArray<MetadataReference>? references = null)
    {
        var (source, expected) = Markup.Parse(markup);
        var result = await RunAsync(source, kind, allowCompilerErrors, path, globalOptions, references);
        var text = result.Tree.GetText();
        string Show(string id, TextSpan span, DiagnosticSeverity severity) => $"{id} {severity} {span} [{text.ToString(span)}]";
        Assert.Equal(
            expected.OrderBy(e => e.Span.Start).ThenBy(e => e.Span.End).ThenBy(e => e.Id, StringComparer.Ordinal).Select(e => Show(e.Id, e.Span, e.Severity)),
            result.Analyzer.Select(d => Show(d.Id, d.Location.SourceSpan, d.Severity)));
        return result;
    }

    /// <summary>
    /// Runs the analyzer over <paramref name="source"/> (no markup), checking only that it throws nothing.
    /// <paramref name="globalOptions"/> are the global analyzer config options (e.g. <c>build_property.QClrNativeModules</c>).
    /// </summary>
    public static async Task<Tier0Result> RunAsync(string source, OutputKind kind = OutputKind.DynamicallyLinkedLibrary,
        bool allowCompilerErrors = false, string path = "Test.cs", IReadOnlyDictionary<string, string>? globalOptions = null,
        ImmutableArray<MetadataReference>? references = null)
    {
        var cancel = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, ParseOptions, path, cancellationToken: cancel);
        var compilation = CSharpCompilation.Create("Tier0Snippet", [tree], references ?? [rt],
            new CSharpCompilationOptions(kind, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Disable));
        var compiler = compilation.GetDiagnostics(cancel);
        if (!allowCompilerErrors)
            Assert.True(!compiler.Any(d => d.Severity == DiagnosticSeverity.Error),
                "the snippet has compiler errors:\n" + string.Join("\n", compiler.Where(d => d.Severity == DiagnosticSeverity.Error)));

        var exceptions = new ConcurrentQueue<string>();
        var analyzerOptions = globalOptions is null ? new AnalyzerOptions([]) : new AnalyzerOptions([], new GlobalOptionsProvider(globalOptions));
        var options = new CompilationWithAnalyzersOptions(analyzerOptions,
            (e, analyzer, d) => exceptions.Enqueue($"{analyzer.GetType().Name}: {e}"), concurrentAnalysis: true, logAnalyzerExecutionTime: false);
        var withAnalyzers = compilation.WithAnalyzers([new Tier0Analyzer()], options);
        var analyzerDiagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync(cancel);
        var all = await withAnalyzers.GetAllDiagnosticsAsync(cancel);

        Assert.Empty(exceptions);
        Assert.DoesNotContain(all, d => d.Id == "AD0001");
        Assert.All(analyzerDiagnostics, d => Assert.StartsWith("QCLR20", d.Id));
        return new Tier0Result(tree, compiler,
            [.. analyzerDiagnostics.OrderBy(d => d.Location.SourceSpan.Start).ThenBy(d => d.Location.SourceSpan.End).ThenBy(d => d.Id, StringComparer.Ordinal)]);
    }

    /// <summary>Global analyzer config options only (what the SDK's CompilerVisibleProperty items become); no per-file options.</summary>
    private sealed class GlobalOptionsProvider(IReadOnlyDictionary<string, string> global) : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions globalOptions = new DictionaryOptions(global);

        public override AnalyzerConfigOptions GlobalOptions => globalOptions;
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => DictionaryOptions.Empty;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => DictionaryOptions.Empty;
    }

    private sealed class DictionaryOptions(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public static readonly DictionaryOptions Empty = new(new Dictionary<string, string>());

        public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) =>
            values.TryGetValue(key, out value);
    }
}
