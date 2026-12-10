namespace QClr.Analyzers.Tests;

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

/// <summary>
/// QCLR2010 (task 0022): an [Allocates] member (QClr.Rt.AllocatesAttribute) used from a function that isn't [Allocates]
/// itself; [Allocates] overrides and implementations of unmarked members; unmarked imports of known allocating natives.
/// </summary>
public sealed class AllocationTests
{
    // ---- calls ----

    [Fact]
    public async Task Call_FromAnUnmarkedMethod_IsAnError()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class P
            {
                [Allocates] static int Grow() => 1;
                static int Run() => {|QCLR2010:Grow()|};
            }
            """);

        var d = Assert.Single(result.Analyzer);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
    }

    [Fact]
    public async Task Message_NamesTheCallerTheTargetAndTheAttribute()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class P
            {
                [Allocates] static int Grow() => 1;
                static int Run() => {|QCLR2010:Grow()|};
            }
            """);

        var message = Assert.Single(result.Analyzer).GetMessage();
        Assert.Contains("'Run'", message);
        Assert.Contains("'P.Grow'", message);
        Assert.Contains("[Allocates]", message);
        Assert.StartsWith("'Run' calls 'P.Grow'", message);
    }

    [Fact]
    public async Task Call_FromAMarkedMethod_IsSilent() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class P
            {
                [Allocates] static int Grow() => 1;
                [Allocates] static int Start() => Grow();
            }
            """);

    [Fact]
    public async Task Calls_AreCheckedTransitively()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class P
            {
                [Allocates] static int B() => 1;
                [Allocates] static int A() => B();
                static int C() => {|QCLR2010:A()|};
            }
            """);

        Assert.StartsWith("'C' calls 'P.A'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task Call_ToAMarkedMethodInQClrRt_IsReported()
    {
        // the attribute travels in metadata: QClr.Rt's own marks reach programs
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt.Qnx;
            static class P
            {
                static int Run() => {|QCLR2010:Pulses.CreateChannel()|};
                [QClr.Rt.Allocates] static int Start() => Pulses.CreateChannel();
            }
            """);

        Assert.Contains("'Pulses.CreateChannel'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task ExtensionMethod_CalledAsAnExtension_IsReported() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class E
            {
                [Allocates] public static int Grow(this int x) => x;
            }
            static class P
            {
                static int Run(int n) => {|QCLR2010:n.Grow()|} + {|QCLR2010:E.Grow(n)|};
            }
            """);

    [Fact]
    public async Task GenericMethod_CalledWithTypeArguments_IsReported() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class P
            {
                [Allocates] static T Make<T>(T t) => t;
                static int Run() => {|QCLR2010:Make<int>(1)|} + {|QCLR2010:Make(2)|};
            }
            """);

    // ---- constructors, properties, operators, conversions ----

    [Fact]
    public async Task StructConstructor_IsReportedWithAConstructorMessage()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                public int X;
                [Allocates] public S(int x) { X = x; }
            }
            static class P
            {
                static int Run() => {|QCLR2010:new S(1)|}.X;
                [Allocates] static int Start() => new S(1).X;
            }
            """);

        Assert.StartsWith("'Run' calls constructor 'S'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task ConstructorCallingAllocates_IsNamedAsTheConstructor()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                public int X;
                [Allocates] static int Grow() => 1;
                public S(int x) { X = {|QCLR2010:Grow()|}; }
            }
            """);

        Assert.StartsWith("'S' constructor calls 'S.Grow'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task Property_MarkedOnThePropertyOrOnlyTheGetter_IsReportedWhenRead()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                [Allocates] public int P => 1;
                public int Q { [Allocates] get => 2; }
                public int R => 3;
            }
            static class Use
            {
                static int Run(S s) => {|QCLR2010:s.P|} + {|QCLR2010:s.Q|} + s.R;
                [Allocates] static int Start(S s) => s.P + s.Q;
            }
            """);

        Assert.Contains("uses property 'S.P'", result.At("s.P").GetMessage());
        Assert.Contains("uses property 'S.Q'", result.At("s.Q").GetMessage());
    }

    [Fact]
    public async Task Property_MarkedSetter_IsReportedWhenWritten() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                int v;
                public int P { get => v; [Allocates] set => v = value; }
            }
            static class Use
            {
                static void Run(ref S s) { {|QCLR2010:s.P|} = 1; }
            }
            """);

    [Fact]
    public async Task Property_MarkedSetter_ReadIsSilent_WritesAreReported()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                int v;
                public int P { get => v; [Allocates] set => v = value; }
            }
            static class Use
            {
                static int Run(S s)
                {
                    int x = s.P;
                    {|QCLR2010:s.P|} = 1;
                    {|QCLR2010:s.P|} += 1;   // at the property reference: int's += has no operator method
                    {|QCLR2010:s.P|}++;
                    S t = new S { {|QCLR2010:P|} = 1 };
                    return x + t.P;
                }
                [Allocates] static int Start(S s) { s.P = 1; s.P += 1; s.P++; return new S { P = 2 }.P; }
            }
            """);

        Assert.All(result.Analyzer, d => Assert.Contains("'S.P'", d.GetMessage()));
        Assert.All(result.Analyzer, d => Assert.DoesNotContain("set_P", d.GetMessage()));
    }

    // review round 3: ??= is an ICoalesceAssignmentOperation, which may call the setter
    [Fact]
    public async Task Property_MarkedSetter_CoalesceAssignmentIsReported() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                string v;
                public string P { get => v; [Allocates] set => v = value; }
            }
            static class Use
            {
                static void Run(ref S s) { {|QCLR2010:s.P|} ??= "x"; }
                [Allocates] static void Start(ref S s) { s.P ??= "x"; }
            }
            """);

    [Fact]
    public async Task Property_MarkedGetter_ReadIsReported_PlainAssignmentIsSilent()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                int v;
                public int P { [Allocates] get => v; set => v = value; }
            }
            static class Use
            {
                static int Run(S s)
                {
                    s.P = 1;
                    S t = new S { P = 2 };
                    return {|QCLR2010:s.P|} + {|QCLR2010:t.P|};
                }
            }
            """);

        Assert.All(result.Analyzer, d => Assert.Contains("uses property 'S.P'", d.GetMessage()));
        Assert.All(result.Analyzer, d => Assert.DoesNotContain("get_P", d.GetMessage()));
    }

    [Fact]
    public async Task Property_MarkedOnTheProperty_ReadAndWriteAreBothReported() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                int v;
                [Allocates] public int P { get => v; set => v = value; }
            }
            static class Use
            {
                static int Run(S s)
                {
                    {|QCLR2010:s.P|} = 1;
                    {|QCLR2010:s.P|} += 1;
                    {|QCLR2010:s.P|}--;
                    S t = new S { {|QCLR2010:P|} = 1 };
                    return {|QCLR2010:s.P|} + {|QCLR2010:t.P|};
                }
            }
            """);

    // ---- deconstruction (QClr.Rt has no ValueTuple: only forms whose tuple value is discarded) ----

    [Fact]
    public async Task Deconstruction_WithAnAllocatesDeconstruct_IsReportedAtTheAssignment()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                [Allocates] public void Deconstruct(out int a, out int b) { a = 1; b = 2; }
            }
            static class P
            {
                static int Run(S s)
                {
                    {|QCLR2010:var (a, b) = s|};
                    return a + b;
                }
                [Allocates] static int Start(S s)
                {
                    var (a, b) = s;
                    return a + b;
                }
            }
            """);

        Assert.StartsWith("'Run' deconstructs with 'S.Deconstruct'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task Deconstruction_IntoExistingVariables_IsReported() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                [Allocates] public void Deconstruct(out int a, out int b) { a = 1; b = 2; }
            }
            static class P
            {
                static int Run(S s)
                {
                    int a, b;
                    {|QCLR2010:(a, b) = s|};
                    return a + b;
                }
            }
            """);

    [Fact]
    public async Task NestedDeconstruction_WithAnAllocatingInnerDeconstruct_IsReported()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct Inner
            {
                [Allocates] public void Deconstruct(out int a, out int b) { a = 1; b = 2; }
            }
            struct Outer
            {
                public void Deconstruct(out Inner i, out int c) { i = default; c = 3; }
            }
            static class P
            {
                static int Run(Outer o)
                {
                    {|QCLR2010:var ((a, b), c) = o|};
                    return a + b + c;
                }
                [Allocates] static int Start(Outer o)
                {
                    var ((a, b), c) = o;
                    return a + b + c;
                }
            }
            """);

        Assert.Contains("'Inner.Deconstruct'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task UnmarkedDeconstruct_IsSilent() =>
        await Tier0.VerifyAsync("""
            struct S
            {
                public void Deconstruct(out int a, out int b) { a = 1; b = 2; }
            }
            static class P
            {
                static int Run(S s) { var (a, b) = s; return s is (1, 2) ? a : b; }
            }
            """);

    [Fact]
    public async Task PositionalPattern_WithAnAllocatesDeconstruct_IsReportedAtThePattern()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                [Allocates] public void Deconstruct(out int a, out int b) { a = 1; b = 2; }
            }
            static class P
            {
                static bool Run(S s) => s is {|QCLR2010:(1, 2)|} || s is {|QCLR2010:S(3, _)|};
                [Allocates] static bool Start(S s) => s is (1, 2);
            }
            """);

        Assert.All(result.Analyzer, d => Assert.StartsWith("'Run' deconstructs with 'S.Deconstruct'", d.GetMessage()));
    }

    [Fact]
    public async Task ForeachDeconstruction_WithAnAllocatesElementDeconstruct_IsReportedAtTheKeyword()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct Pair
            {
                [Allocates] public void Deconstruct(out int a, out int b) { a = 1; b = 2; }
            }
            struct Bag
            {
                public Enumerator GetEnumerator() => default;
                public struct Enumerator
                {
                    int i;
                    public bool MoveNext() => ++i < 3;
                    public Pair Current => default;
                }
            }
            static class P
            {
                static int Run(Bag bag)
                {
                    int n = 0;
                    {|QCLR2010:foreach|} (var (a, b) in bag) n += a + b;
                    return n;
                }
                [Allocates] static int Start(Bag bag)
                {
                    int n = 0;
                    foreach (var (a, b) in bag) n += a + b;
                    return n;
                }
            }
            """);

        Assert.StartsWith("'Run' enumerates with 'Pair.Deconstruct'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task UserDefinedOperatorAndConversion_AreReported()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct S
            {
                public int X;
                [Allocates] public static S operator +(S a, S b) => a;
                [Allocates] public static S operator -(S a) => a;
                [Allocates] public static implicit operator int(S s) => s.X;
                public static S operator *(S a, S b) => b;
            }
            static class P
            {
                static int Run(S a, S b)
                {
                    S c = {|QCLR2010:a + b|};
                    S d = {|QCLR2010:-a|};
                    S e = a * b;
                    {|QCLR2010:c += d|};
                    int i = {|QCLR2010:e|};
                    return i;
                }
                [Allocates] static int Start(S a, S b) { S c = a + b; return c; }
            }
            """);

        Assert.Contains("uses operator 'S.op_Addition'", result.At("a + b").GetMessage());
        Assert.Contains("uses conversion 'S.op_Implicit'", result.At("e").GetMessage());
    }

    // ---- method references ----

    [Fact]
    public async Task FunctionPointerToAnAllocatesMethod_InUnmarkedCode_IsReported()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class P
            {
                [Allocates] static int Grow() => 1;
                // SAFETY: test
                static unsafe int Run()
                {
                    delegate*<int> f = &{|QCLR2010:Grow|};
                    return 0;
                }
                // SAFETY: test
                [Allocates] static unsafe int Start() { delegate*<int> f = &Grow; return f(); }
            }
            """);

        Assert.StartsWith("'Run' takes a reference to 'P.Grow'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task CallThroughAFunctionPointer_IsNotFollowed() =>
        // the documented gap: the address was taken in marked code, the call isn't traced
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            // SAFETY: test
            static unsafe class P
            {
                [Allocates] static int Grow() => 1;
                static delegate*<int> f;
                [Allocates] static void Start() { f = &Grow; }
                static int Run() => f();
            }
            """);

    [Fact]
    public async Task NameOfAndAttributeArguments_AreSilent() =>
        await Tier0.VerifyAsync("""
            using System;
            using QClr.Rt;
            static class P
            {
                [Allocates] static int Grow() => 1;
                [Obsolete(nameof(Grow))] static string Run() => nameof(Grow);
            }
            """);

    // ---- using and foreach ----

    [Fact]
    public async Task Using_OverAStructWithAnAllocatesDispose_IsReportedAtItsResources()
    {
        var result = await Tier0.VerifyAsync("""
            using System;
            using QClr.Rt;
            struct D : IDisposable { [Allocates] public void Dispose() { } }
            ref struct R { [Allocates] public void Dispose() { } }
            static class P
            {
                static int Run()
                {
                    int n = 0;
                    using ({|QCLR2010:var d = new D()|}) { n++; }
                    using ({|QCLR2010:var r = new R()|}) { n++; }
                    {|QCLR2010:using var e = new D();|}
                    return n;
                }
                [Allocates] static int Start()
                {
                    int n = 0;
                    using (var d = new D()) { n++; }
                    using (var r = new R()) { n++; }
                    using var e = new D();
                    return n;
                }
            }
            """);

        Assert.All(result.Analyzer, d => Assert.Contains("disposes with", d.GetMessage()));
        Assert.Contains("'R.Dispose'", result.At("var r = new R()").GetMessage());
    }

    [Fact]
    public async Task Using_OverAnExistingValue_IsReportedAtTheExpression() =>
        await Tier0.VerifyAsync("""
            using System;
            using QClr.Rt;
            struct D : IDisposable { [Allocates] public void Dispose() { } }
            static class P
            {
                static void Run(D d) { using ({|QCLR2010:d|}) { } }
            }
            """);

    [Theory]
    [InlineData("[Allocates] public Enumerator GetEnumerator() => default;", "public bool MoveNext() => ++i < 3;", "GetEnumerator")]
    [InlineData("public Enumerator GetEnumerator() => default;", "[Allocates] public bool MoveNext() => ++i < 3;", "MoveNext")]
    public async Task Foreach_OverAnAllocatingStructEnumerator_IsReportedAtTheKeyword(string getEnumerator, string moveNext, string member)
    {
        var result = await Tier0.VerifyAsync($$"""
            using QClr.Rt;
            struct Bag
            {
                {{getEnumerator}}
                public struct Enumerator
                {
                    int i;
                    {{moveNext}}
                    public int Current => i;
                }
            }
            static class P
            {
                static int Run()
                {
                    int n = 0;
                    {|QCLR2010:foreach|} (var x in new Bag()) n += x;
                    return n;
                }
                [Allocates] static int Start()
                {
                    int n = 0;
                    foreach (var x in new Bag()) n += x;
                    return n;
                }
            }
            """);

        var message = Assert.Single(result.Analyzer).GetMessage();
        Assert.Contains("'Run' enumerates with", message);
        Assert.Contains($".{member}'", message);
    }

    [Fact]
    public async Task Foreach_OverAnEnumeratorWithAnAllocatesDispose_IsReported() =>
        // ForEachStatementInfo.DisposeMethod is the interface's IDisposable.Dispose for such an enumerator; the analyzer
        // resolves the enumerator's own implementation, which the IDisposable.Dispose exemption relies on
        await Tier0.VerifyAsync("""
            using System;
            using QClr.Rt;
            struct Bag
            {
                public Enumerator GetEnumerator() => default;
                public struct Enumerator : IDisposable
                {
                    int i;
                    public bool MoveNext() => ++i < 3;
                    public int Current => i;
                    [Allocates] public void Dispose() { }
                }
            }
            static class P
            {
                static int Run() { int n = 0; {|QCLR2010:foreach|} (var x in new Bag()) n += x; return n; }
            }
            """);

    [Fact]
    public async Task Foreach_OverARefStructEnumeratorWithAnAllocatesPatternDispose_IsReported() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            struct Bag
            {
                public Enumerator GetEnumerator() => default;
                public ref struct Enumerator
                {
                    int i;
                    public bool MoveNext() => ++i < 3;
                    public int Current => i;
                    [Allocates] public void Dispose() { }
                }
            }
            static class P
            {
                static int Run() { int n = 0; {|QCLR2010:foreach|} (var x in new Bag()) n += x; return n; }
            }
            """);

    // ---- local functions, lambdas, initializers ----

    [Fact]
    public async Task UnmarkedLocalFunction_InAMarkedMethod_DoesNotInheritTheMark()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class P
            {
                [Allocates] static int Grow() => 1;
                [Allocates] static int Start()
                {
                    int Local() => {|QCLR2010:Grow()|};
                    [Allocates] int Marked() => Grow();
                    return Local() + Marked() + Grow();
                }
            }
            """);

        Assert.StartsWith("'Local' calls 'P.Grow'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task MarkedLocalFunction_InAnUnmarkedMethod_IsSilentButCallingItIsNot() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class P
            {
                [Allocates] static int Grow() => 1;
                static int Run()
                {
                    [Allocates] int Marked() => Grow();
                    return {|QCLR2010:Marked()|};
                }
            }
            """);

    [Fact]
    public async Task Lambda_DoesNotInheritTheMark_UnlessMarkedItself()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            delegate int Fn();
            static class P
            {
                [Allocates] static int Grow() => 1;
                [Allocates] static int Start()
                {
                    Fn a = {|QCLR2004:() => {|QCLR2010:Grow()|}|};
                    Fn b = {|QCLR2004:[Allocates] () => Grow()|};
                    return a() + b();
                }
            }
            """);

        Assert.StartsWith("This lambda calls 'P.Grow'", result.At("Grow()").GetMessage());
    }

    [Fact]
    public async Task FieldInitializer_IsReportedWithAnInitializerMessage()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            static class P
            {
                [Allocates] static int Grow() => 1;
                static int Size = {|QCLR2010:Grow()|};
            }
            """);

        var message = Assert.Single(result.Analyzer).GetMessage();
        Assert.StartsWith("The initializer of 'Size' calls 'P.Grow'", message);
        Assert.Contains("move it into a method marked [Allocates]", message);
    }

    // ---- overrides and implementations ----

    [Fact]
    public async Task AllocatesOverride_OfAnUnmarkedVirtual_IsReportedAtTheOverride()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            abstract class B
            {
                public virtual void M() { }
                [Allocates] public virtual void N() { }
            }
            sealed class D : B
            {
                [Allocates] public override void {|QCLR2010:M|}() { }
                [Allocates] public override void N() { }
            }
            """);

        var message = Assert.Single(result.Analyzer).GetMessage();
        Assert.Contains("'M' is [Allocates] but replaces 'B.M'", message);
    }

    [Fact]
    public async Task AllocatesPropertyOverride_OfAnUnmarkedProperty_IsReported() =>
        await Tier0.VerifyAsync("""
            using QClr.Rt;
            abstract class B { public abstract int P { get; } }
            sealed class D : B { [Allocates] public override int {|QCLR2010:P|} => 1; }
            """);

    [Fact]
    public async Task InterfaceImplementations_MarkedWhileTheInterfaceIsnt_AreReported()
    {
        var result = await Tier0.VerifyAsync("""
            using QClr.Rt;
            interface I { void M(); void N(); [Allocates] void O(); }
            struct S : I
            {
                [Allocates] public void {|QCLR2010:M|}() { }
                [Allocates] void I.{|QCLR2010:N|}() { }
                [Allocates] public void O() { }
            }
            """);

        Assert.Contains("replaces 'I.M'", result.At("M").GetMessage());
        Assert.Contains("replaces 'I.N'", result.At("N").GetMessage());
    }

    [Fact]
    public async Task DisposableDispose_MarkedAllocates_IsExempt() =>
        await Tier0.VerifyAsync("""
            using System;
            using QClr.Rt;
            struct D : IDisposable { [Allocates] public void Dispose() { } }
            struct E : IDisposable { [Allocates] void IDisposable.Dispose() { } }
            """);

    // ---- native imports ----

    [Fact]
    public async Task UnmarkedImportOfAKnownAllocator_IsReportedAtTheMethod()
    {
        var result = await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            using QClr.Rt;
            // SAFETY: test
            static unsafe class P
            {
                [DllImport("libc", EntryPoint = "malloc")] static extern void* {|QCLR2010:Alloc|}(nuint size);
                [Allocates, DllImport("libc", EntryPoint = "free")] static extern void Free(void* p);
                [DllImport("libc", EntryPoint = "getpid")] static extern int Pid();
                [DllImport("libc")] static extern void* {|QCLR2010:mmap|}(void* a, nuint n, int prot, int flags, int fd, long off);
            }
            """);

        Assert.StartsWith("Native function 'malloc' allocates", result.At("Alloc").GetMessage());
        Assert.Contains("mark 'Alloc' [Allocates]", result.At("Alloc").GetMessage());
        Assert.StartsWith("Native function 'mmap'", result.At("mmap").GetMessage());
    }

    [Theory]
    [InlineData("ThreadCreate")]
    [InlineData("dlopen")]
    [InlineData("sem_open")]
    public async Task UnmarkedImportsOfFurtherKnownAllocators_AreReported(string entry)
    {
        var result = await Tier0.VerifyAsync($$"""
            using System.Runtime.InteropServices;
            // SAFETY: test
            static unsafe class P
            {
                [DllImport("libc", EntryPoint = "{{entry}}")] static extern void* {|QCLR2010:Import|}(void* a);
                [DllImport("libc")] static extern void* {|QCLR2010:{{entry}}|}(void* a);
            }
            """);

        Assert.All(result.Analyzer, d => Assert.StartsWith($"Native function '{entry}'", d.GetMessage()));
    }

    [Fact]
    public async Task ExternLocalFunctionImportingAnAllocator_IsReportedAtItsName()
    {
        var result = await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            using QClr.Rt;
            // SAFETY: test
            static unsafe class P
            {
                static void Run()
                {
                    // SAFETY: test
                    [DllImport("libc")] static extern void* {|QCLR2010:malloc|}(nuint n);
                    // SAFETY: test
                    [Allocates, DllImport("libc")] static extern void free(void* p);
                    // SAFETY: test
                    [DllImport("libc")] static extern int getpid();
                }
            }
            """);

        Assert.StartsWith("Native function 'malloc'", Assert.Single(result.Analyzer).GetMessage());
    }

    [Fact]
    public async Task MarkedImport_IsReportedWhereItsCalled() =>
        await Tier0.VerifyAsync("""
            using System.Runtime.InteropServices;
            using QClr.Rt;
            // SAFETY: test
            static unsafe class P
            {
                [Allocates, DllImport("libc", EntryPoint = "malloc")] static extern void* Alloc(nuint size);
                static void* Run() => {|QCLR2010:Alloc(16)|};
            }
            """);
}
