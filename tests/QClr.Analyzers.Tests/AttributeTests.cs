namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Xunit;

/// <summary>Attribute arguments are metadata: no rule reports inside them.</summary>
public sealed class AttributeTests
{
    [Fact]
    public async Task AttributeArguments_AreSilent() =>
        await Tier0.VerifyAsync("""
            using System;
            using System.Runtime.InteropServices;
            [AttributeUsage(AttributeTargets.All)]
            class AAttribute : Attribute
            {
                public AAttribute(int[] xs) { }
                public AAttribute(object o) { }
                public AAttribute(params string[] s) { }
                public AAttribute(Type t) { }
            }
            [StructLayout(LayoutKind.Sequential)]
            struct S { public int V; }
            static class P
            {
                [A(new[] { 1, 2 })] static int M1() => 0;
                [A([1, 2])] static int M2() => 0;
                [A(5)] static int M3() => 0;
                [A("a", "b")] static int M4() => 0;
                [A(typeof(int))] static int M5() => 0;
                [A(new int[] { 3 })] static int M6() => 0;
                [Obsolete] static int M7() => 0;
            }
            """);
}
