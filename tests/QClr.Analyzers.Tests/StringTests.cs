namespace QClr.Analyzers.Tests;

using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>QCLR2007: concatenation, interpolation, equality and switches on strings.</summary>
public sealed class StringTests
{
    [Fact]
    public async Task Concatenation_IsReportedOncePerChain_WithoutBoxing()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static void M(int n, string s, char ch)
                {
                    string a = {|QCLR2007:"a" + n|};
                    string b = {|QCLR2007:"a" + s + "b" + n|};
                    string c = {|QCLR2007:"a" + ch|};
                    string d = {|QCLR2007:s + s|};
                }
            }
            """);

        var d = result.At("\"a\" + n");
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("Concatenating strings calls String.Concat", d.GetMessage());
        Assert.Contains("Runtime.Write", d.GetMessage());
    }

    [Fact]
    public async Task CompoundAssignment_IsReportedOnce()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static string M(string s, int n)
                {
                    {|QCLR2007:s += "x"|};
                    {|QCLR2007:s += n|};
                    {|QCLR2007:s += "a" + n|};
                    return s;
                }
            }
            """);

        Assert.Contains("'+=' on a string calls String.Concat", result.Analyzer[0].GetMessage());
    }

    [Fact]
    public async Task Interpolation_IsReported()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static string A(string s) => {|QCLR2007:$"{s}!"|};
                static string B(string s) => {|QCLR2007:$"{s}!" + $"x{s}"|};
                static string C(string s) => {|QCLR2007:$"{$"{s}"}"|};
            }
            """);

        Assert.Contains("This interpolated string calls String.Format or String.Concat", result.At("$\"{s}!\"").GetMessage());
    }

    [Fact]
    public async Task Interpolation_OfAValueType_IsReportedWithoutBoxing()
    {
        // the int hole's box is part of the interpolation, which QCLR2007 reports as a whole. Roslyn 4.8's semantic pass
        // accepts this, 5.0's reports CS0117 (no String.Format in QClr.Rt): compiler errors are allowed so either passes
        await Tier0.VerifyAsync("""
            static class P
            {
                static string A(int n) => {|QCLR2007:$"{n}"|};
                static string B(int n) => {|QCLR2007:$"a{n}b{n}"|};
            }
            """, allowCompilerErrors: true);
    }

    [Fact]
    public async Task ConstantConcatenationAndInterpolation_AreSilent() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                const string K = "k";
                const char Ch = 'z';
                const string K2 = K + "x";
                static void M(int value)
                {
                    string a = "a" + 'b';
                    string b = "a" + K + "c";
                    string c = 'x' + "y" + Ch;
                    string d = "a" + 'b' + "c" + null;
                    string e = (string)null + 'q';
                    string f = "a" + ('b' + "c");
                    string g = $"lit";
                    string h = $"{K}y";
                    string i = nameof(value) + nameof(P);
                }
            }
            """);

    [Fact]
    public async Task Equality_IsReported()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static bool M(string s, string t) => {|QCLR2007:s == "x"|} || {|QCLR2007:s != t|};
            }
            """);

        Assert.Contains("Comparing strings with '==' calls String.op_Equality", result.At("s == \"x\"").GetMessage());
        Assert.Contains("'!='", result.At("s != t").GetMessage());
    }

    [Fact]
    public async Task NullAndReferenceComparisons_AreSilent() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static bool M(string s, object o) =>
                    s != null || null == s || s == null || s == default || (object)s == o || (object)s == (object)s
                    || s is null || s is not null;
            }
            """);

    [Fact]
    public async Task IsPattern_IsReportedPerConstant()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static bool A(string s) => s is {|QCLR2007:"x"|};
                static bool B(string s) => s is not {|QCLR2007:"y"|} and not null;
                static bool C(string s) => s is {|QCLR2007:"p"|} or {|QCLR2007:"q"|};
            }
            """);

        Assert.Contains("Matching a string against \"x\" calls String.op_Equality", result.At("\"x\"").GetMessage());
    }

    [Fact]
    public async Task SwitchStatement_IsReportedOnceAtFirstStringCase()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static int M(string s)
                {
                    switch (s)
                    {
                        case null: return -1;
                        {|QCLR2007:case "a":|} return 1;
                        case "b": return 2;
                        case "c": case "d": return 3;
                        default: return 0;
                    }
                }
            }
            """);

        Assert.Contains("This switch compares strings with String.op_Equality", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task LargeSwitchStatement_IsReportedOnce() =>
        // from 7 cases the compiler switches on a computed string hash; still one report
        await Tier0.VerifyAsync("""
            static class P
            {
                static int M(string s)
                {
                    switch (s)
                    {
                        {|QCLR2007:case "a":|} return 1; case "b": return 2; case "c": return 3; case "d": return 4;
                        case "e": return 5; case "f": return 6; case "g": return 7; case "h": return 8;
                        default: return 0;
                    }
                }
            }
            """);

    [Fact]
    public async Task SwitchExpression_IsReportedOnceAtFirstStringArm() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static int M(string s) => s switch { {|QCLR2007:"q"|} => 1, "r" => 2, "t" or "u" => 3, _ => 0 };
            }
            """);

    [Fact]
    public async Task WhenClause_PatternsStandAlone()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static int M(string s, int n)
                {
                    switch (s)
                    {
                        case var q when q is {|QCLR2007:"z"|}: return 1;
                        {|QCLR2007:case "a":|} return 2;
                    }
                    switch (n)
                    {
                        case 1 when s is {|QCLR2007:"w"|}: return 3;
                    }
                    return s switch { {|QCLR2007:"x"|} => 1, var t when t is {|QCLR2007:"y"|} => 2, _ => 0 };
                }
            }
            """);

        Assert.Contains("Matching a string", result.At("\"z\"").GetMessage());
        Assert.Contains("This switch", result.At("case \"a\":").GetMessage());
        Assert.Contains("This switch", result.At("\"x\"").GetMessage());
    }

    [Fact]
    public async Task NestedSwitches_AreReportedEach() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static int M(string s, string t)
                {
                    switch (s)
                    {
                        {|QCLR2007:case "a":|}
                            switch (t) { {|QCLR2007:case "b":|} return 1; }
                            return 2;
                    }
                    return 0;
                }
            }
            """);

    [Fact]
    public async Task SwitchOnNumbers_IsSilent() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static int M(int n) => n switch { 1 => 1, 2 => 2, _ => 0 };
            }
            """);

    [Fact]
    public async Task RefStructInterpolatedStringHandler_IsSilent()
    {
        // QClr.Rt has no InterpolatedStringHandlerAttribute; the compiler finds it in source
        var result = await Tier0.VerifyAsync("""
            namespace System.Runtime.CompilerServices
            {
                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
                public sealed class InterpolatedStringHandlerAttribute : Attribute { }
            }
            namespace App
            {
                using System.Runtime.CompilerServices;
                [InterpolatedStringHandler]
                ref struct Handler
                {
                    public Handler(int literalLength, int formattedCount) { }
                    public void AppendLiteral(string s) { }
                    public void AppendFormatted(int value) { }
                    public void AppendFormatted(string value) { }
                }
                static class P
                {
                    static void Log(Handler h) { }
                    static void M(int n, string s)
                    {
                        Log($"n = {n}, s = {s}");
                        Log($"lit");
                    }
                }
            }
            """);

        Assert.Empty(result.Analyzer);
    }
}
