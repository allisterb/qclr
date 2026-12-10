namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>QCLR2004: delegates, event += / -=, and field-like events.</summary>
public sealed class DelegateTests
{
    [Fact]
    public async Task Lambda_IsAnError()
    {
        var result = await Tier0.VerifyAsync("""
            delegate int Fn(int x);
            static class P
            {
                static int M(int n) { Fn f = {|QCLR2004:x => x + n|}; return f(1); }
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("A lambda or anonymous method converted to 'Fn' allocates a delegate", d.GetMessage());
        Assert.Contains("function pointer", d.GetMessage());
    }

    [Fact]
    public async Task StaticLambdaAnonymousMethodAndMethodGroups_AreReported()
    {
        var result = await Tier0.VerifyAsync("""
            delegate int Fn(int x);
            static class P
            {
                static int Twice(int x) => x * 2;
                static void Take(Fn f) { }
                static void M()
                {
                    Fn a = {|QCLR2004:static x => x + 1|};
                    Fn b = {|QCLR2004:delegate (int q) { return q; }|};
                    Fn c = {|QCLR2004:Twice|};
                    Fn d = {|QCLR2004:new Fn(Twice)|};
                    Take({|QCLR2004:Twice|});
                    int Local(int x) => x;
                    Fn e = {|QCLR2004:Local|};
                }
            }
            """);

        Assert.Contains("Converting method 'Twice' to 'Fn'", result.At("new Fn(Twice)").GetMessage());
        Assert.Contains("Converting method 'Local' to 'Fn'", result.At("Local").GetMessage());
    }

    [Fact]
    public async Task FieldLikeEvent_AndItsAssignments_AreReported()
    {
        var result = await Tier0.VerifyAsync("""
            delegate void Fn();
            static class P
            {
                static event Fn {|QCLR2004:Changed|};
                static void On() { }
                static void M()
                {
                    {|QCLR2004:Changed += On|};
                    {|QCLR2004:Changed -= On|};
                }
            }
            """);

        Assert.Contains("Event 'Changed' stores delegates and combines them with Delegate.Combine", result.Analyzer[0].GetMessage());
        Assert.Contains("'+=' on 'Changed' needs a delegate", result.At("Changed += On").GetMessage());
        Assert.Contains("'-=' on 'Changed'", result.At("Changed -= On").GetMessage());
    }

    [Fact]
    public async Task CustomAccessorEvent_ReportsOnlyItsAssignments() =>
        await Tier0.VerifyAsync("""
            delegate void Fn();
            interface IPub { event Fn Raised; }
            class Pub
            {
                public event Fn Custom { add { } remove { } }
            }
            static class P
            {
                static void On() { }
                static void M(Pub p) { {|QCLR2004:p.Custom += On|}; }
            }
            """);

    [Fact]
    public async Task FunctionPointers_AreSilent() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            static class P
            {
                static int Twice(int x) => x * 2;
                [UnmanagedCallersOnly] static int Callback(int x) => x;
                // SAFETY: test
                static unsafe int M()
                {
                    delegate*<int, int> f = &Twice;
                    delegate* unmanaged<int, int> g = &Callback;
                    return f(1) + g(2);
                }
            }
            """);
}
