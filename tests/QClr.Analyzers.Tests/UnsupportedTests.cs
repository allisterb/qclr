namespace QClr.Analyzers.Tests;

using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>QCLR2008: lock, typeof, async and top-level await.</summary>
public sealed class UnsupportedTests
{
    [Fact]
    public async Task Lock_IsReportedAtKeyword()
    {
        var result = await Tier0.VerifyAsync("""
            static class P
            {
                static readonly object Gate = default;
                static void M(int n) { {|QCLR2008:lock|} (Gate) { n++; } }
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("'lock' needs Monitor", d.GetMessage());
    }

    [Fact]
    public async Task TypeOf_IsReported()
    {
        var result = await Tier0.VerifyAsync("""
            using System;
            class Q
            {
                static Type A() => {|QCLR2008:typeof(int)|};
                static Type B<T>() => {|QCLR2008:typeof(T)|};
                static void C() { {|QCLR2008:lock|} ({|QCLR2008:typeof(Q)|}) { } }
            }
            """);

        Assert.Contains("'typeof' needs System.Type at run time", result.At("typeof(int)").GetMessage());
    }

    [Fact]
    public async Task Async_IsReportedAtModifier()
    {
        var result = await Tier0.VerifyAsync("""
            delegate void Fn();
            static class P
            {
                static {|QCLR2008:async|} void Run() { }
                static void M()
                {
                    {|QCLR2008:async|} void Local() { }
                    Fn a = {|QCLR2004:{|QCLR2008:async|} () => { }|};
                    Fn b = {|QCLR2004:{|QCLR2008:async|} delegate { }|};
                }
            }
            """);

        Assert.All(result.Analyzer.Where(d => d.Id == "QCLR2008"), d => Assert.Contains("'async' needs the task machinery", d.GetMessage()));
    }

    private const string Awaitable = """
        struct Awaitable { public Awaiter GetAwaiter() => default; }
        public struct Awaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public bool IsCompleted => true;
            public void GetResult() { }
            public void OnCompleted(System.Action continuation) { }
        }
        namespace System { public delegate void Action(); }
        namespace System.Runtime.CompilerServices { public interface INotifyCompletion { void OnCompleted(System.Action continuation); } }
        namespace System.Threading.Tasks { public class Task { public Awaiter GetAwaiter() => default; } }
        """;

    [Fact]
    public async Task AwaitInAsyncMethod_IsReportedOnlyAtModifier() =>
        await Tier0.VerifyAsync("""
            static class P
            {
                static {|QCLR2008:async|} void Run() { await new Awaitable(); }
            }

            """ + Awaitable);

    [Fact]
    public async Task TopLevelAwait_IsReported()
    {
        // top-level statements have no async modifier to report at, so the await is
        var result = await Tier0.VerifyAsync("""
            int n = 3;
            {|QCLR2008:await new Awaitable()|};

            """ + Awaitable, OutputKind.ConsoleApplication);

        Assert.Contains("'await' needs the task machinery", Assert.Single(result.Analyzer).GetMessage());
    }
}
