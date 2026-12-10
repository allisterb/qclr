namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Xunit;

/// <summary>
/// Static field/property initializers and static constructors: QCLR2001/2002 become warnings (ILCompiler may
/// pre-initialize them), constant pre-initializable arrays stored in the type's own statics are silent, arrays ILCompiler
/// can't pre-initialize are errors, and other rules stay errors. Severity is in the markup: <c>{|ID!:…|}</c> = Warning.
/// </summary>
public sealed class StaticInitializationTests
{
    private const string Holder = """
        class Holder { public int X; public Holder() { } public Holder(int x) { X = x; } }

        """;

    private const string PreInitializes = "in static initialization links only if ILCompiler pre-initializes it";

    private const string CantPreInitialize = "can't be pre-initialized by ILCompiler";

    [Fact]
    public async Task NewClass_InStaticInitialization_IsAWarning()
    {
        var result = await Tier0.VerifyAsync(Holder + """
            static class P
            {
                static readonly Holder Field = {|QCLR2001!:new Holder()|};
                static Holder Prop { get; } = {|QCLR2001!:new Holder(1)|};
                static P() { var q = {|QCLR2001!:new Holder(2)|}; }
            }
            class Inst { static Holder s = {|QCLR2001!:new Holder(3)|}; }
            """);

        Assert.All(result.Analyzer, d =>
        {
            Assert.Contains(PreInitializes, d.GetMessage());
            Assert.Contains("QCLR1063", d.GetMessage());
        });
    }

    [Fact]
    public async Task NewClass_OutsideStaticInitialization_IsAnError() =>
        await Tier0.VerifyAsync(Holder + """
            static class P
            {
                static Holder Expr => {|QCLR2001:new Holder()|};
                static Holder Acc { get { return {|QCLR2001:new Holder(1)|}; } }
            }
            class Inst
            {
                Holder h = {|QCLR2001:new Holder(2)|};
                int[] a = {|QCLR2002:[1, 2]|};
                Inst() { }
            }
            """);

    [Fact]
    public async Task LambdasAndLocalFunctions_InStaticInitialization_AreErrors() =>
        await Tier0.VerifyAsync(Holder + """
            delegate int Fn(int x);
            static class P
            {
                delegate int[] Func0();
                static readonly Fn F = {|QCLR2004:x => { var h = {|QCLR2001:new Holder()|}; return x; }|};
                static readonly int[] Inner = Make({|QCLR2004:() => {|QCLR2002:[1, 2]|}|});
                static int[] Make(Func0 f) => f();
                static P()
                {
                    int Loc() { var h = {|QCLR2001:new Holder()|}; int[] a = {|QCLR2002:[1, 2]|}; return h.X + a[0]; }
                    var q = {|QCLR2001!:new Holder(Loc())|};
                }
            }
            """);

    [Fact]
    public async Task ConstantArrays_StoredInOwnStatics_AreSilent() =>
        await Tier0.VerifyAsync("""
            enum E { A, B }
            static class P
            {
                static readonly int[] A1 = new int[] { 1, 2 };
                static readonly int[] A2 = [1, 2];
                static readonly E[] A3 = { E.A, E.B };
                static readonly E[] A3b = new E[] { E.B };
                static readonly int[] A4 = new int[3];
                static readonly byte[] Max = new byte[8192];
                // zero-length arrays freeze even with reference elements
                static readonly string[] None = new string[0];
                static readonly string[] None2 = [];
                static int[] Prop { get; } = [3, 4];
                static int[] A5;
                static int[] A6;
                static int[] Prop2 { get; set; }
                static P()
                {
                    A5 = new int[] { 5 };
                    A6 = [6];
                    Prop2 = new int[] { 7 };
                }
            }
            """);

    [Fact]
    public async Task ArraysIlcCantPreInitialize_InStaticInitialization_AreErrors()
    {
        // ILCompiler freezes only arrays of up to 8192 elements whose element type holds no references
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static readonly string[] Names = {|QCLR2002:{ "a" }|};
                static readonly string[] Names2 = {|QCLR2002:new[] { "b" }|};
                static readonly string[] Names3 = {|QCLR2002:["c"]|};
                static readonly byte[] TooBig = {|QCLR2002:new byte[8193]|};
                static object[] Objects;
                static P() { Objects = {|QCLR2002:new object[1]|}; }
            }
            """);

        Assert.All(result.Analyzer, d => Assert.Contains(CantPreInitialize, d.GetMessage()));
        Assert.StartsWith("This collection expression ('string[]')", result.At("[\"c\"]").GetMessage());
    }

    [Fact]
    public async Task MultiDimensionalArrays_AreErrorsEverywhere()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static readonly int[,] Grid = {|QCLR2002:{ { 1, 2 }, { 3, 4 } }|};
                static readonly int[,] Empty = {|QCLR2002:new int[2, 2]|};
                static int M()
                {
                    var g = {|QCLR2002:new int[2, 3]|};
                    var h = {|QCLR2002:new byte[1, 1, 1]|};
                    return g.Length + h.Length;
                }
            }
            """);

        Assert.All(result.Analyzer, d => Assert.Contains("is a multi-dimensional array", d.GetMessage()));
        Assert.StartsWith("'new int[,]' is a multi-dimensional array", result.At("new int[2, 3]").GetMessage());
        Assert.StartsWith("'new byte[,,]'", result.At("new byte[1, 1, 1]").GetMessage());
    }

    [Fact]
    public async Task OtherArrays_InStaticInitialization_AreWarnings()
    {
        var result = await Tier0.VerifyAsync("""
            static class Other { public static int[] Arr; }
            static class P
            {
                static int Seed() => 3;
                static int Sum(params int[] xs) => xs.Length;
                static int[] Pick(int[] a) => a;
                static readonly int[] B1 = {|QCLR2002!:new int[Seed()]|};
                static readonly int[] B2 = {|QCLR2002!:[Seed(), 2]|};
                static readonly int L = {|QCLR2002!:Sum(1, 2, 3)|};
                static readonly int[] B3 = Pick({|QCLR2002!:new int[] { 1 }|});
                static readonly int[] B4 = (int[]){|QCLR2002!:new int[] { 2 }|};
                static readonly int[] B5 = true ? {|QCLR2002!:new int[] { 3 }|} : null;
                static int Len { get; } = {|QCLR2002!:new int[2]|}.Length;
                static P()
                {
                    Other.Arr = {|QCLR2002!:new int[] { 7 }|};
                    int[] local = {|QCLR2002!:new int[] { 8 }|};
                }
            }
            """);

        Assert.All(result.Analyzer, d => Assert.Contains(PreInitializes, d.GetMessage()));
        Assert.StartsWith("This call's params array ('int[]')", result.At("Sum(1, 2, 3)").GetMessage());
        Assert.StartsWith("This collection expression ('int[]')", result.At("[Seed(), 2]").GetMessage());
    }

    [Fact]
    public async Task OtherRules_InStaticInitialization_StayErrors() =>
        await Tier0.VerifyAsync("""
            using System;
            class Ex : Exception { }
            static class P
            {
                static string S1 = "a";
                static readonly string S2 = {|QCLR2007:S1 + "b"|};
                static readonly object Boxed = {|QCLR2003:5|};
                static readonly object Anon = {|QCLR2001:new { X = 1 }|};
                static int Len { get; } = 1;
                static P()
                {
                    {|QCLR2007:S1 += "x"|};
                    if (Len > 100) {|QCLR2005:throw new Ex();|}
                }
            }
            """);

    [Fact]
    public async Task NewT_InStaticInitialization_StaysAnError() =>
        await Tier0.VerifyAsync("""
            static class Box<T> where T : new()
            {
                static readonly T Value = {|QCLR2001:new T()|};
            }
            """);
}
