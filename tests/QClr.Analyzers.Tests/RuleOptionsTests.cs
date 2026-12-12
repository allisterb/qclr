namespace QClr.Analyzers.Tests;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>
/// The global options: build_property.QClrAnalyzerRules=safety runs QCLR2011 alone in QCLR's own trusted libraries, which
/// don't reference QClr.Rt (compiled here against <see cref="Tier0.Bcl"/>), and is ignored where QClr.Rt is referenced;
/// build_property.QClrSafetyCommentsAsErrors=true reports QCLR2011 as an Error.
/// </summary>
public sealed class RuleOptionsTests
{
    private const string Rules = "build_property.QClrAnalyzerRules";
    private const string AsErrors = "build_property.QClrSafetyCommentsAsErrors";

    // a heap allocation (QCLR2001), a throw (QCLR2005) and an undocumented unsafe block (QCLR2011)
    private static string Mixed(bool all, string unsafeId = "QCLR2011!") => $$"""
        using System;
        class Ex : Exception { }
        class Holder { }
        static class P
        {
            static int M(int n)
            {
                var h = {{(all ? "{|QCLR2001:new Holder()|}" : "new Holder()")}};
                if (n > 9) {{(all ? "{|QCLR2005:throw new Ex();|}" : "throw new Ex();")}}
                int x = n;
                {|{{unsafeId}}:unsafe|} { return *&x; }
            }
        }
        """;

    private static Dictionary<string, string> Options(params (string Key, string? Value)[] options) =>
        options.Where(o => o.Value is not null).ToDictionary(o => o.Key, o => o.Value!);

    // ---- QClrAnalyzerRules ----

    [Theory]
    [InlineData("safety")]
    [InlineData("SAFETY")]
    [InlineData(" Safety ")]
    [InlineData("\tsafety\t")]
    public async Task RulesSafety_WithoutQClrRt_RunsOnlyQclr2011(string value)
    {
        var result = await Tier0.VerifyAsync(Mixed(all: false), globalOptions: Options((Rules, value)), references: Tier0.Bcl);

        Assert.Equal("QCLR2011", Assert.Single(result.Analyzer).Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("all")]
    [InlineData("")]
    [InlineData("safety,all")]
    [InlineData("safetyonly")]
    public async Task RulesUnsetOrUnrecognised_RunsEveryRule(string? value) =>
        await Tier0.VerifyAsync(Mixed(all: true), globalOptions: Options((Rules, value)));

    [Theory]
    [InlineData(null)]
    [InlineData("all")]
    public async Task RulesUnsetOrUnrecognised_WithoutQClrRt_RunsEveryRule(string? value) =>
        await Tier0.VerifyAsync(Mixed(all: true), globalOptions: Options((Rules, value)), references: Tier0.Bcl);

    // a .globalconfig can't switch the Tier 0 rules off in Tier 0 code
    [Theory]
    [InlineData("safety")]
    [InlineData(" SAFETY ")]
    public async Task RulesSafety_WithQClrRtReferenced_IsIgnored_AndRunsEveryRule(string value) =>
        await Tier0.VerifyAsync(Mixed(all: true), globalOptions: Options((Rules, value)));

    [Fact]
    public async Task RulesSafety_WithQClrRtReferenced_StillReportsQclr2009() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static class P
            {
                [{|QCLR2009:DllImport("nowhere")|}] static extern int f();
            }
            """, globalOptions: Options((Rules, "safety")));

    [Fact]
    public async Task RulesSafety_StillReportsUncheckedCallsAndImports() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            static class P
            {
                [DllImport("nowhere")] static extern int {|QCLR2011!:f|}();
                static int M() => {|QCLR2011!:Unsafe.SizeOf<long>()|};
            }
            """, globalOptions: Options((Rules, "safety")), references: Tier0.Bcl);

    [Fact]
    public async Task RulesSafety_WithAsErrors_ReportsQclr2011AsAnError() =>
        await Tier0.VerifyAsync(Mixed(all: false, unsafeId: "QCLR2011"), globalOptions: Options((Rules, "safety"), (AsErrors, "true")),
            references: Tier0.Bcl);

    // ---- QClrSafetyCommentsAsErrors ----

    // an import, an unsafe member, an unsafe block, an Unsafe call and a MemoryMarshal call
    private static string EveryKind(string id) => $$"""
        using System;
        using System.Runtime.CompilerServices;
        using System.Runtime.InteropServices;
        static class P
        {
            [DllImport("libc")] static extern int {|{{id}}:getpid|}();
            static {|{{id}}:unsafe|} int M(int* p) => *p;
            static int N()
            {
                int x = 1;
                {|{{id}}:unsafe|} { return *&x; }
            }
            static int S() => {|{{id}}:Unsafe.SizeOf<int>()|};
            static int G(Span<int> s) => {|{{id}}:MemoryMarshal.GetReference(s)|};
        }
        """;

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData(" TRUE ")]
    public async Task AsErrorsTrue_ReportsEveryKindAsAnError(string value)
    {
        var result = await Tier0.VerifyAsync(EveryKind("QCLR2011"), globalOptions: Options((AsErrors, value)));

        Assert.Equal(5, result.Analyzer.Length);
        Assert.All(result.Analyzer, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("1")]
    public async Task AsErrorsUnsetOrNotTrue_ReportsEveryKindAsAWarning(string? value)
    {
        var result = await Tier0.VerifyAsync(EveryKind("QCLR2011!"), globalOptions: Options((AsErrors, value)));

        Assert.Equal(5, result.Analyzer.Length);
    }

    [Fact]
    public async Task AsErrorsTrue_LeavesOtherRulesSeverityAlone()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static readonly Holder H = {|QCLR2001!:new Holder()|};
                static Holder M() => {|QCLR2001:new Holder()|};
            }
            class Holder { }
            """, globalOptions: Options((AsErrors, "true")));

        Assert.Equal(2, result.Analyzer.Length);
    }
}
