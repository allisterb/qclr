namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>QCLR2003: boxing conversions, inherited Equals/GetHashCode on value types, and type patterns.</summary>
public sealed class BoxingTests
{
    private const string Types = """
        using System;
        interface IThing { int Get(); }
        struct S : IThing { public int V; public int Get() => V; }
        enum E { A, B }
        """;

    [Fact]
    public async Task ConversionToObject_IsAnError()
    {
        var result = await Tier0.VerifyAsync(Types + """
            static class P
            {
                static object M(int n) { object o = {|QCLR2003:n|}; return o; }
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("Converting 'int' to 'object' boxes it", d.GetMessage());
    }

    [Fact]
    public async Task ConversionsToInterfaceValueTypeEnumAndObject_AreReported() =>
        await Tier0.VerifyAsync(Types + """
            static class P
            {
                static void Take(object o) { }
                static void M(S s, E e, int? ni)
                {
                    IThing a = {|QCLR2003:s|};
                    ValueType b = {|QCLR2003:s|};
                    Enum c = {|QCLR2003:e|};
                    object d = {|QCLR2003:ni|};
                    var f = {|QCLR2003:(IThing)s|};
                    Take({|QCLR2003:5|});
                }
            }
            """);

    [Fact]
    public async Task InheritedGetHashCodeAndEquals_OnStruct_AreReported()
    {
        var result = await Tier0.VerifyAsync(Types + """
            static class P
            {
                static int M(S s, int n, E e) =>
                    {|QCLR2003:s.GetHashCode()|} + {|QCLR2003:n.GetHashCode()|} + {|QCLR2003:e.GetHashCode()|}
                    + ({|QCLR2003:s.Equals({|QCLR2003:s|})|} ? 1 : 0);
            }
            """);

        Assert.Contains("Calling 'Object.GetHashCode' on 'S', which doesn't override it", result.At("s.GetHashCode()").GetMessage());
        Assert.Contains("override it in 'S'", result.At("s.GetHashCode()").GetMessage());
        // QClr.Rt's types and enums can't be changed by the user
        Assert.Contains("avoid the call", result.At("n.GetHashCode()").GetMessage());
        Assert.Contains("avoid the call", result.At("e.GetHashCode()").GetMessage());
    }

    [Fact]
    public async Task OverriddenGetHashCode_IsSilent() =>
        await Tier0.VerifyAsync("""
            struct S
            {
                public int V;
                public override int GetHashCode() => V;
                public override bool Equals(object o) => false;
            }
            static class P
            {
                static int M(S s, S t) => s.GetHashCode() + (s.Equals(null) ? 1 : 0);
            }
            """);

    [Fact]
    public async Task TypePatterns_OnStruct_AreReported()
    {
        var result = await Tier0.VerifyAsync(Types + """
            interface IOther { }
            struct S2 : IThing, IOther { public int Get() => 0; }
            static class P
            {
                static int M(S s, S2 s2)
                {
                    int n = 0;
                    if (s is {|QCLR2003:IThing t|}) n += t.Get();
                    if (s is {|QCLR2003:object o|}) n++;
                    if (s2 is {|QCLR2003:IThing|} or {|QCLR2003:IOther|}) n++;
                    n += s switch { {|QCLR2003:IThing q|} => q.Get() };
                    switch (s) { case {|QCLR2003:IThing|}: n++; break; }
                    return n;
                }
            }
            """);

        Assert.Contains("Matching 'S' against 'IThing' boxes it", result.At("IThing t").GetMessage());
    }

    [Fact]
    public async Task UnconstrainedGenericCode_IsSilent() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static bool IsNull<T>(T value) => value == null;
                static bool IsNotNull<T>(T value) => null != value;
                static object AsObject<T>(T value) => value;
                static int Hash<T>(T value) => value.GetHashCode();
                static bool M(int n) => IsNull(n) || IsNotNull(n) || AsObject(n) == null || Hash(n) == 0;
            }
            """);

    [Fact]
    public async Task ConstrainedGenericCode_IsSilent() =>
        // Hash(s) does box at run time: S doesn't override GetHashCode, so the constrained call boxes the receiver. It's
        // silent by design (spec 0020 "Not covered"; QCLR1063 catches it at link time), not because constrained calls
        // never box
        await Tier0.VerifyAsync(Types + """
            static class P
            {
                static int Get<T>(T t) where T : IThing => t.Get();
                static int Hash<T>(T t) where T : struct => t.GetHashCode();
                static bool Same<T>(T t) where T : struct, IThing => t.Equals(t);
                static int Use<T>(ref T t) where T : struct, IThing => t.Get();
                static int M(S s) => Get(s) + Hash(s) + (Same(s) ? 1 : 0) + Use(ref s);
            }
            """);

    [Fact]
    public async Task UsingAndForeach_OverStructs_AreSilent() =>
        await Tier0.VerifyAsync("""
            using System;
            struct D : IDisposable { public void Dispose() { } }
            ref struct R { public void Dispose() { } }
            struct Bag
            {
                public Enumerator GetEnumerator() => default;
                public struct Enumerator : IDisposable
                {
                    int i;
                    public bool MoveNext() => ++i < 3;
                    public int Current => i;
                    public void Dispose() { }
                }
            }
            static class P
            {
                static int M(Span<int> span)
                {
                    int n = 0;
                    using (var d = new D()) { n++; }
                    using var e = new D();
                    using (var r = new R()) { n++; }
                    foreach (var x in span) n += x;
                    foreach (var y in new Bag()) n += y;
                    return n;
                }
            }
            """);

    [Fact]
    public async Task ConstantPatternOnObject_IsSilent() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static int M(object o, int? ni)
                {
                    int n = 0;
                    if (o is 5) n++;
                    if (ni is 3) n++;
                    if (ni is null) n++;
                    return n;
                }
            }
            """);
}
