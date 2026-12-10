namespace QClr.Analyzers.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

/// <summary>
/// A compilation built like <see cref="Tier0"/>'s but with compilation options, an editorconfig or globalconfig, a
/// configurable control analyzer (CTRL0001 at each object creation) and an optional suppressor; returns every
/// diagnostic left after the compiler applies pragmas, options and suppressions.
/// </summary>
internal static class Suppression
{
    private static readonly string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "qclr-suppression"));

    public static async Task<ImmutableArray<Diagnostic>> RunAsync(string source,
        Func<CSharpCompilationOptions, CSharpCompilationOptions>? configure = null, string? editorconfig = null,
        string? globalconfig = null, DiagnosticSuppressor? suppressor = null)
    {
        var cancel = TestContext.Current.CancellationToken;
        var path = Path.Combine(root, "Test.cs");
        var tree = CSharpSyntaxTree.ParseText(source, Tier0.ParseOptions, path, cancellationToken: cancel);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true,
            nullableContextOptions: NullableContextOptions.Disable);
        var configs = new List<AnalyzerConfig>();
        if (editorconfig != null) configs.Add(AnalyzerConfig.Parse(editorconfig, Path.Combine(root, ".editorconfig")));
        if (globalconfig != null) configs.Add(AnalyzerConfig.Parse(globalconfig, Path.Combine(root, "Test.globalconfig")));
        if (configs.Count > 0)
        {
            var set = AnalyzerConfigSet.Create(configs);
            options = options.WithSyntaxTreeOptionsProvider(
                new TreeOptions(set.GetOptionsForSourcePath(path).TreeOptions, set.GlobalConfigOptions.TreeOptions));
        }

        options = configure?.Invoke(options) ?? options;
        var compilation = CSharpCompilation.Create("Tier0Snippet", [tree], [MetadataReference.CreateFromFile(Tier0.RtPath)], options);
        var exceptions = new ConcurrentQueue<string>();
        var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new Tier0Analyzer(), new Control());
        if (suppressor != null) analyzers = analyzers.Add(suppressor);
        var withAnalyzers = compilation.WithAnalyzers(analyzers, new CompilationWithAnalyzersOptions(new AnalyzerOptions([]),
            (e, analyzer, d) => exceptions.Enqueue($"{analyzer.GetType().Name}: {e}"), concurrentAnalysis: false,
            logAnalyzerExecutionTime: false));
        var all = await withAnalyzers.GetAllDiagnosticsAsync(cancel);

        Assert.Empty(exceptions);
        Assert.DoesNotContain(all, d => d.Id == "AD0001");
        return all.Where(d => !d.IsSuppressed).ToImmutableArray();
    }

    /// <summary>The snippet's QCLR2001s are all there, unsuppressed, at their default severities.</summary>
    public static void AssertTier0Kept(ImmutableArray<Diagnostic> all)
    {
        var tier0 = all.Where(d => d.Id == "QCLR2001").ToArray();
        Assert.Equal(2, tier0.Length);
        Assert.Single(tier0, d => d.Severity == DiagnosticSeverity.Error);     // in M
        Assert.Single(tier0, d => d.Severity == DiagnosticSeverity.Warning);   // the static initializer
    }

    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    private sealed class Control : DiagnosticAnalyzer
    {
        private static readonly DiagnosticDescriptor descriptor = new("CTRL0001", "Control", "Control", "Test",
            DiagnosticSeverity.Warning, isEnabledByDefault: true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [descriptor];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(c => c.ReportDiagnostic(Diagnostic.Create(descriptor, c.Node.GetLocation())),
                Microsoft.CodeAnalysis.CSharp.SyntaxKind.ObjectCreationExpression);
        }
    }

    /// <summary>Tries to suppress every reported diagnostic with one of its IDs; what Roslyn refuses is ignored.</summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class Suppressor(params string[] ids) : DiagnosticSuppressor
    {
        public ConcurrentBag<string> Seen { get; } = [];

        public override ImmutableArray<SuppressionDescriptor> SupportedSuppressions =>
            [.. ids.Select(id => new SuppressionDescriptor("SPR" + id, id, "test"))];

        public override void ReportSuppressions(SuppressionAnalysisContext context)
        {
            foreach (var diagnostic in context.ReportedDiagnostics)
            {
                Seen.Add(diagnostic.Id);
                var descriptor = SupportedSuppressions.FirstOrDefault(s => s.SuppressedDiagnosticId == diagnostic.Id);
                if (descriptor == null) continue;
                try
                {
                    context.ReportSuppression(Microsoft.CodeAnalysis.Diagnostics.Suppression.Create(descriptor, diagnostic));
                }
                catch (ArgumentException)
                {
                    // Roslyn may refuse a non-configurable diagnostic outright
                }
            }
        }
    }

    private sealed class TreeOptions(ImmutableDictionary<string, ReportDiagnostic> tree, ImmutableDictionary<string, ReportDiagnostic> global)
        : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) => GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken,
            out ReportDiagnostic severity) => this.tree.TryGetValue(diagnosticId, out severity);

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken,
            out ReportDiagnostic severity) => global.TryGetValue(diagnosticId, out severity);

        private readonly ImmutableDictionary<string, ReportDiagnostic> tree = tree;
    }
}

/// <summary>The analyzer as a whole: its descriptors, generated code, incomplete code, and the test markup.</summary>
public sealed class AnalyzerTests
{
    [Fact]
    public void SupportedDiagnostics_AreQclr2001To2011_InQClrTier0()
    {
        var descriptors = new Tier0Analyzer().SupportedDiagnostics;

        // QCLR2010 (allocation outside [Allocates] code) and QCLR2011 (undocumented unsafe) joined in task 0022
        Assert.Equal(Enumerable.Range(2001, 11).Select(n => $"QCLR{n}"), descriptors.Select(d => d.Id).Order());
        Assert.All(descriptors, d =>
        {
            Assert.Equal(d.Id == "QCLR2011" ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error, d.DefaultSeverity);
            Assert.Equal("QClr.Tier0", d.Category);
            Assert.True(d.IsEnabledByDefault);
        });
    }

    [Fact]
    public void EveryDescriptor_IsNotConfigurable()
    {
        Assert.Equal(11, Tier0Descriptors.All.Length);
        Assert.All(Tier0Descriptors.All, d => Assert.Contains(WellKnownDiagnosticTags.NotConfigurable, d.CustomTags));
        Assert.Equal(Tier0Descriptors.All.Select(d => d.Id).Order(), new Tier0Analyzer().SupportedDiagnostics.Select(d => d.Id).Order());
    }

    // ---- nothing in the build can silence QCLR20xx (a configurable control and CS0168 show each mechanism works) ----

    // a QCLR2001 Error in M, a QCLR2001 Warning in a static initializer, a CTRL0001 control at each `new`, and CS0168
    private const string Suppressible = """
        class Holder { }
        static class P
        {
            static Holder s = new Holder();
            static void M() { int unused; var h = new Holder(); }
        }
        """;

    [Fact]
    public async Task WithoutSuppression_EveryDiagnosticIsReported()
    {
        var all = await Suppression.RunAsync(Suppressible);

        Suppression.AssertTier0Kept(all);
        Assert.Equal(2, all.Count(d => d.Id == "CTRL0001"));
        Assert.Contains(all, d => d.Id == "CS0168");
    }

    [Fact]
    public async Task Pragma_DoesNotSilenceTier0Rules()
    {
        var all = await Suppression.RunAsync("#pragma warning disable QCLR2001, CTRL0001, CS0168\n" + Suppressible);

        Suppression.AssertTier0Kept(all);
        Assert.DoesNotContain(all, d => d.Id is "CTRL0001" or "CS0168");
    }

    [Theory]
    [InlineData(ReportDiagnostic.Suppress)]
    [InlineData(ReportDiagnostic.Hidden)]
    [InlineData(ReportDiagnostic.Info)]
    [InlineData(ReportDiagnostic.Warn)]
    public async Task SpecificDiagnosticOptions_DoNotSilenceOrDowngradeTier0Rules(ReportDiagnostic report)
    {
        var all = await Suppression.RunAsync(Suppressible, options => options.WithSpecificDiagnosticOptions(
            new[] { "QCLR2001", "CTRL0001", "CS0168" }.Select(id => KeyValuePair.Create(id, ReportDiagnostic.Suppress))
                .Select(kv => kv.Key == "QCLR2001" ? KeyValuePair.Create(kv.Key, report) : kv)));

        Suppression.AssertTier0Kept(all);
        Assert.DoesNotContain(all, d => d.Id is "CTRL0001" or "CS0168");
    }

    [Fact]
    public async Task EditorconfigSeverityNone_DoesNotSilenceTier0Rules()
    {
        var all = await Suppression.RunAsync(Suppressible, editorconfig: """
            root = true

            [*.cs]
            dotnet_diagnostic.QCLR2001.severity = none
            dotnet_diagnostic.CTRL0001.severity = none
            dotnet_diagnostic.CS0168.severity = none
            """);

        Suppression.AssertTier0Kept(all);
        Assert.DoesNotContain(all, d => d.Id is "CTRL0001" or "CS0168");
    }

    [Fact]
    public async Task GlobalconfigSeverityNone_DoesNotSilenceTier0Rules()
    {
        var all = await Suppression.RunAsync(Suppressible, globalconfig: """
            is_global = true
            dotnet_diagnostic.QCLR2001.severity = none
            dotnet_diagnostic.CTRL0001.severity = none
            dotnet_diagnostic.CS0168.severity = none
            """);

        Suppression.AssertTier0Kept(all);
        Assert.DoesNotContain(all, d => d.Id is "CTRL0001" or "CS0168");
    }

    [Fact]
    public async Task DiagnosticSuppressor_DoesNotSilenceTier0Rules()
    {
        var suppressor = new Suppression.Suppressor("QCLR2001", "CTRL0001", "CS0168");

        var all = await Suppression.RunAsync(Suppressible, suppressor: suppressor);

        Suppression.AssertTier0Kept(all);
        Assert.DoesNotContain(all, d => d.Id is "CTRL0001" or "CS0168");
        Assert.Contains("CTRL0001", suppressor.Seen);   // the suppressor ran and saw the diagnostics
    }

    [Theory]
    [InlineData("Gen.g.cs", "")]
    [InlineData("Gen.cs", "// <auto-generated/>\n")]
    public async Task GeneratedCode_IsAnalyzed(string path, string header) =>
        await Tier0.VerifyAsync(header + """
            class Holder { }
            static class P
            {
                static void M(int n) { var h = {|QCLR2001:new Holder()|}; object o = {|QCLR2003:n|}; }
            }
            """, path: path);

    [Fact]
    public async Task CleanTier0Code_IsSilent() =>
        await Tier0.VerifyAsync("""
            using System;
            using QClr.Rt;
            struct Point { public int X, Y; }
            static class P
            {
                static readonly int[] Table = [1, 2, 3];
                static int Main()
                {
                    Span<Point> points = stackalloc Point[2];
                    points[0].X = Runtime.ArgumentCount;
                    Runtime.Write("hello");
                    Runtime.Write(points[0].X);
                    int sum = 0;
                    foreach (var t in (ReadOnlySpan<int>)Table) sum += t;
                    return sum;
                }
            }
            """, OutputKind.ConsoleApplication);

    [Theory]
    [InlineData("""
        using System;
        class Holder { public int X; public Holder(int a) { } }
        interface IThing { int Get(); }
        struct S { }
        static class P
        {
            static object o = new Holder(;
            static int Main()
            {
                var h = new Holder();
                var u = new Unknown();
                var z = new Holder(1, 2, 3);
                int[] a = [1, foo, ..bar];
                object b = s.;
                IThing t = new S();
                var arr = new int[];
                var arr2 = new [] { 1, Missing };
                Fn f = Nope;
                int q = new
            }
            static event Action Ev
        }
        """)]
    [InlineData("""
        using System;
        using System.Runtime.InteropServices;
        static class P
        {
            [DllImport(] static extern int X();
            [DllImport("libq" static extern int Y();
            static int Main()
            {
                string s = "a";
                switch (s) { case : break; case "b" }
                var q = s is "x" or;
                throw
                try { } catch (
                lock ()
                string t = $"{s" + ;
                async
            }
            static async void Z() { await ; }
        }
        """)]
    [InlineData("""
        class C : Missing
        {
            event Missing E;
            void M<T>() where T : Missing { var x = new T(); x += y; var s = $"{x}"; }
            [DllImport("m")] extern void N();
        }
        """)]
    public async Task IncompleteCode_DoesNotThrow(string source)
    {
        // RunAsync asserts no analyzer exception (AD0001)
        var result = await Tier0.RunAsync(source, allowCompilerErrors: true);

        Assert.Contains(result.Compiler, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Markup_ParsesNestedSpansAndSeverity()
    {
        var (source, expected) = Markup.Parse("a {|X1:b {|X2!:c|} d|} e");

        Assert.Equal("a b c d e", source);
        Assert.Equal([new Expected("X2", new(4, 1), DiagnosticSeverity.Warning), new Expected("X1", new(2, 5), DiagnosticSeverity.Error)], expected);
    }
}
