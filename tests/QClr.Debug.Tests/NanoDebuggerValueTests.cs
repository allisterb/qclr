namespace QClr.Debug.Tests;

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using QClr.Debug.NanoClr;
using Xunit;
using static NanoValues;
using static NfFixture;

/// <summary>
/// <see cref="NanoDebugger"/>'s values against <see cref="FakeNanoDevice"/> (task 0014, "Values", "Evaluate",
/// "Exceptions"): scopes, argument and local names, C#-style formatting, objects' fields and arrays' elements, the
/// name-only evaluator and its refusals, and exception info. The symbols are the nfdebug fixture plus a pdbx-only
/// mscorlib with System.Exception and System.MulticastDelegate (<see cref="NfFixture.WriteCorlibPdbx"/>).
/// </summary>
public sealed class NanoDebuggerValueTests : IDisposable
{
    public NanoDebuggerValueTests()
    {
        WriteCorlibPdbx(corlib.Path);
        rig = new NanoRig([Folder, corlib.Path]);
        rig.Device.Types[IntTd] = "System.Int32";
        rig.Device.Types[DateTimeTd] = "System.DateTime";
        rig.Device.Types[InvalidOperationTd] = "System.InvalidOperationException";
    }

    public void Dispose()
    {
        rig.Dispose();
        corlib.Dispose();
    }

    private readonly TempFolder corlib = new();

    private readonly NanoRig rig;

    private const uint Pid = NanoRig.MainPid;

    private static readonly uint IntTd = Wire.Index(CorAsm, 40), DateTimeTd = Wire.Index(CorAsm, 41), InvalidOperationTd = Wire.Index(CorAsm, 42);

    // mscorlib.pdbx's rows (WriteCorlibPdbx)
    private static readonly uint ExceptionTd = Wire.Index(CorAsm, 1), MessageFd = Wire.Index(CorAsm, 0x11), TargetFd = Wire.Index(CorAsm, 0x14);

    private const uint PairRef = 0x100, ArrayRef = 0x200, BoxRef = 0x300, ExceptionRef = 0x700, DelegateRef = 0x800;

    private static WireFrame[] AtBreak => [MainCallingCompute, FrameAt(Marker("break"))];

    private static uint ComputeLocals => (uint)Method("Compute").Locals.Keys.Max() + 2;

    private static uint Local(string name) => Slot("Compute", name);

    // Connected, with Compute's frame (depth 1) holding one argument and its locals plus an unnamed slot past them
    private async Task<int> Stopped(params WireFrame[] stack)
    {
        rig.Device.FrameCounts[(Pid, 1)] = (1, ComputeLocals);
        rig.Device.FrameCounts[(Pid, 0)] = (0, (uint)Method("Main").Locals.Keys.Max() + 1);
        await rig.Connect();
        rig.Until("Thread ");
        return rig.StopAt(Pid, stack.Length > 0 ? stack : AtBreak);
    }

    private void SetLocal(string name, byte[] value) => rig.Device.StackValues[(Pid, 1, Wire.StackLocal, Local(name))] = value;

    private void SetArgument(uint depth, uint index, byte[] value) => rig.Device.StackValues[(Pid, depth, Wire.StackArgument, index)] = value;

    private DebugValue Eval(string expression, int frameId = 0) => rig.Debugger.Evaluate(expression, frameId, true, Waits.Long);

    private string Refused(string expression) => Assert.Throws<InvalidOperationException>(() => Eval(expression)).Message;

    // The Locals scope of the stopped thread's frame at index (0: innermost)
    private DebugValue[] Locals(int thread, int index = 0)
    {
        var frame = rig.Debugger.StackTrace(thread, 0, 0, out _)[index].Id;
        return [.. rig.Debugger.Variables(rig.Debugger.Scopes(frame).Single(s => s.Name == "Locals").Reference, Waits.Long)];
    }

    private void PairAt(string local)
    {
        SetLocal(local, Object(PairRef, Td(PairType)));
        rig.Device.Fields[(PairRef, 0, Wire.Index(NfAsm, 0))] = I4(3);
        rig.Device.Fields[(PairRef, 0, Wire.Index(NfAsm, 1))] = I4(4);
    }

    private void ArrayAt(string local, params int[] elements)
    {
        SetLocal(local, Ref(Value(WireValue.SzArray, ArrayRef, arrayLength: (uint)elements.Length, arrayDepth: 1, arrayTd: IntTd)));
        for (var i = 0; i < elements.Length; i++) rig.Device.Elements[(ArrayRef, (uint)i)] = I4(elements[i]);
    }

    // --- scopes and names

    [Fact]
    public async Task Scopes_AtABreakpoint_AreLocalsOnly()
    {
        var thread = await Stopped();
        var frames = rig.Debugger.StackTrace(thread, 0, 0, out _);

        Assert.Equal(["Locals"], rig.Debugger.Scopes(frames[0].Id).Select(s => s.Name));
        Assert.Equal(["Locals"], rig.Debugger.Scopes(frames[1].Id).Select(s => s.Name));
    }

    [Fact]
    public async Task Locals_AreTheArgumentsThenThePdbsNamedLocalsInSlotOrder()
    {
        var thread = await Stopped();

        var names = Locals(thread).Select(v => v.Name);

        var named = Method("Compute").Locals.OrderBy(l => l.Key).Select(l => l.Value);
        Assert.Equal(["total", .. named], names);
        Assert.Equal(names, Locals(thread).Select(v => v.EvaluateName));
    }

    [Fact]
    public async Task Locals_OfAnOuterFrame_AreThatFramesOwn()
    {
        var thread = await Stopped();

        Assert.Equal(Method("Main").Locals.OrderBy(l => l.Key).Select(l => l.Value), Locals(thread, 1).Select(v => v.Name));
    }

    [Fact]
    public async Task Locals_SlotWithoutAValue_IsNotAvailable()
    {
        var thread = await Stopped();

        var total = Locals(thread)[0];

        Assert.Equal(("total", "(not available)", 0), (total.Name, total.Value, total.Reference));
    }

    [Theory]
    [InlineData("Sum", 1u, new[] { "this" })]
    [InlineData(".ctor", 3u, new[] { "this", "a", "b" })]
    [InlineData("Equals", 2u, new[] { "this", "other" })]
    public async Task Locals_InstanceMethod_StartWithThis(string method, uint arguments, string[] names)
    {
        var frame = new WireFrame(Md(method, PairType), Method(method, PairType).Points[0].NanoIL);
        rig.Device.FrameCounts[(Pid, 1)] = (arguments, 0);
        await rig.Connect();
        rig.Until("Thread ");
        var thread = rig.StopAt(Pid, MainCallingCompute, frame);

        Assert.Equal(names, Locals(thread).Select(v => v.Name));
    }

    [Fact]
    public async Task Locals_MethodWithoutSymbols_AreNumbered()
    {
        rig.Device.FrameCounts[(Pid, 1)] = (2, 2);
        await rig.Connect();
        rig.Until("Thread ");
        var thread = rig.StopAt(Pid, MainCallingCompute, new WireFrame(Wire.Index(CorAsm, 7), 3));

        Assert.Equal(["arg0", "arg1", "local0", "local1"], Locals(thread).Select(v => v.Name));
    }

    [Fact]
    public async Task Locals_WithoutAnySymbols_AreNumbered()
    {
        using var empty = new TempFolder();
        using var bare = new NanoRig([empty.Path]);
        bare.Device.FrameCounts[(Pid, 1)] = (1, 2);
        await bare.Connect();
        bare.Until("Thread ");
        var thread = bare.StopAt(Pid, AtBreak);
        var frame = bare.Debugger.StackTrace(thread, 0, 1, out _).Single();

        var values = bare.Debugger.Variables(bare.Debugger.Scopes(frame.Id).Single().Reference, Waits.Long);

        Assert.Equal(["arg0", "local0", "local1"], values.Select(v => v.Name));
        Assert.Equal((null, 0), (frame.Path, frame.Line));
    }

    // --- formatting

    private static byte[] Builtin(uint dataType, byte[] bytes, uint td = 0) => Value(dataType, builtin: bytes, td: td);

    private static readonly DateTime When = new(2026, 12, 6, 10, 20, 30);

    private static ulong NanoTicks(DateTime t) => (ulong)(t.Ticks - 504911232000000000);

    private static byte[] Sample(string kind) => kind switch
    {
        "true" => Builtin(WireValue.Boolean, [1]),
        "false" => Builtin(WireValue.Boolean, [0]),
        "char" => Builtin(WireValue.Char, BitConverter.GetBytes((ushort)'A')),
        "quote char" => Builtin(WireValue.Char, BitConverter.GetBytes((ushort)'\'')),
        "newline char" => Builtin(WireValue.Char, BitConverter.GetBytes((ushort)'\n')),
        "sbyte" => Builtin(WireValue.I1, [0xFB]),
        "byte" => Builtin(WireValue.U1, [200]),
        "short" => Builtin(WireValue.I2, BitConverter.GetBytes((short)-300)),
        "ushort" => Builtin(WireValue.U2, BitConverter.GetBytes(ushort.MaxValue)),
        "int" => I4(-7),
        "uint" => Builtin(WireValue.U4, BitConverter.GetBytes(4_000_000_000u)),
        "long" => Builtin(WireValue.I8, BitConverter.GetBytes(long.MinValue)),
        "ulong" => Builtin(WireValue.U8, BitConverter.GetBytes(ulong.MaxValue)),
        "float" => Builtin(WireValue.R4, BitConverter.GetBytes(0.1f)),
        "double" => Builtin(WireValue.R8, BitConverter.GetBytes(0.1)),
        "big double" => Builtin(WireValue.R8, BitConverter.GetBytes(1e300)),
        "string" => Str("hi there"),
        "escapes" => Str("a\"b\\c\n\r\t\0'"),
        "datetime" => Builtin(WireValue.DateTime, BitConverter.GetBytes(NanoTicks(When))),
        "utc datetime" => Builtin(WireValue.DateTime, BitConverter.GetBytes(NanoTicks(When.AddTicks(1234567)) | 0x8000_0000_0000_0000)),
        "datetime as long" => Builtin(WireValue.I8, BitConverter.GetBytes(NanoTicks(When)), DateTimeTd),
        "timespan" => Builtin(WireValue.TimeSpan, BitConverter.GetBytes(new TimeSpan(1, 2, 3).Ticks)),
        "null" => Null(),
        "void" => Value(WireValue.Void),
        _ => throw new ArgumentException(kind)
    };

    [Theory]
    [InlineData("true", "true", "bool")]
    [InlineData("false", "false", "bool")]
    [InlineData("char", "65 'A'", "char")]
    [InlineData("quote char", "39 '\\''", "char")]
    [InlineData("newline char", "10 '\\n'", "char")]
    [InlineData("sbyte", "-5", "sbyte")]
    [InlineData("byte", "200", "byte")]
    [InlineData("short", "-300", "short")]
    [InlineData("ushort", "65535", "ushort")]
    [InlineData("int", "-7", "int")]
    [InlineData("uint", "4000000000", "uint")]
    [InlineData("long", "-9223372036854775808", "long")]
    [InlineData("ulong", "18446744073709551615", "ulong")]
    [InlineData("float", "0.1", "float")]
    [InlineData("double", "0.1", "double")]
    [InlineData("big double", "1E+300", "double")]
    [InlineData("string", "\"hi there\"", "string")]
    [InlineData("escapes", "\"a\\\"b\\\\c\\n\\r\\t\\0'\"", "string")]
    [InlineData("datetime", "2026-12-06 10:20:30", "System.DateTime")]
    [InlineData("utc datetime", "2026-12-06 10:20:30.1234567Z", "System.DateTime")]
    [InlineData("datetime as long", "2026-12-06 10:20:30", "System.DateTime")]
    [InlineData("timespan", "01:02:03", "System.TimeSpan")]
    [InlineData("null", "null", null)]
    [InlineData("void", "void", null)]
    public async Task Value_IsFormattedAsCSharpShowsIt(string kind, string text, string? type)
    {
        await Stopped();
        SetLocal("answer", Sample(kind));

        var v = Eval("answer");

        Assert.Equal(("answer", text, type, 0, "answer"), (v.Name, v.Value, v.Type, v.Reference, v.EvaluateName));
    }

    [Fact]
    public async Task Value_NullReferenceOfAKnownType_IsNullWithItsType()
    {
        await Stopped();
        SetLocal("pair", Null(Td(PairType)));

        var v = Eval("pair");

        Assert.Equal(("null", "QClr.Tests.NfDebug.DebugTarget.Pair", 0), (v.Value, v.Type, v.Reference));
    }

    [Fact]
    public async Task Value_LongString_IsReadWholeThroughItsWindow()
    {
        var text = new string('q', 150) + "é|end";
        await Stopped();
        rig.Device.Memory[0x4000] = Encoding.UTF8.GetBytes(text);
        SetLocal("banner", Str(text, window: 0x4000));

        Assert.Equal("\"" + text + "\"", Eval("banner").Value);
        Assert.Equal(text.Length.ToString(), Eval("banner.Length").Value);
    }

    [Fact]
    public async Task Value_BoxedPrimitive_ShowsItsValue()
    {
        await Stopped();
        SetLocal("answer", Ref(Value(WireValue.ValueType, BoxRef, td: IntTd)));
        rig.Device.Fields[(BoxRef, 1, 0)] = I4(42);

        var v = Eval("answer");

        Assert.Equal(("42", "int", 0), (v.Value, v.Type, v.Reference));
    }

    [Fact]
    public async Task Value_Object_ShowsItsTypeAndHasItsInstanceFieldsAsChildren()
    {
        await Stopped();
        PairAt("pair");

        var v = Eval("pair");
        var fields = rig.Debugger.Variables(v.Reference, Waits.Long);

        Assert.Equal(("{QClr.Tests.NfDebug.DebugTarget.Pair}", "QClr.Tests.NfDebug.DebugTarget.Pair"), (v.Value, v.Type));
        Assert.True(v.Reference > 0);
        Assert.Equal([("A", "3", "pair.A"), ("B", "4", "pair.B")], fields.Select(f => (f.Name, f.Value, f.EvaluateName!)));
    }

    [Fact]
    public async Task Value_ObjectOfATypeWithOnlyStaticFields_HasNoChildren()
    {
        await Stopped();
        SetLocal("pair", Object(PairRef, Td(TargetType)));

        Assert.Equal(("{QClr.Tests.NfDebug.DebugTarget}", 0), (Eval("pair").Value, Eval("pair").Reference));
    }

    [Fact]
    public async Task Value_Object_IncludesItsBaseTypesFieldsWithAutoPropertiesByName()
    {
        // Op's base type is System.MulticastDelegate (from the fixture's dll), whose fields are in mscorlib.pdbx
        await Stopped();
        SetLocal("pair", Object(DelegateRef, Td(OpType)));
        rig.Device.Fields[(DelegateRef, 0, TargetFd)] = I4(7);

        var children = rig.Debugger.Variables(Eval("pair").Reference, Waits.Long);

        Assert.Equal(["_invocationList", "Target"], children.Select(c => c.Name));
        Assert.Equal("pair.Target", children[1].EvaluateName);
        Assert.Equal("7", children[1].Value);
        Assert.Equal("7", Eval("pair.Target").Value);
        Assert.Contains("isn't a field", Refused("pair.Nope"));
    }

    [Fact]
    public async Task Value_Array_ShowsElementTypeAndLengthAndHasItsElementsAsChildren()
    {
        await Stopped();
        ArrayAt("squares", 1, 4, 9);

        var v = Eval("squares");
        var elements = rig.Debugger.Variables(v.Reference, Waits.Long);

        Assert.Equal(("{int[3]}", "int[]"), (v.Value, v.Type));
        Assert.Equal([("[0]", "1", "squares[0]"), ("[1]", "4", "squares[1]"), ("[2]", "9", "squares[2]")],
                     elements.Select(e => (e.Name, e.Value, e.EvaluateName!)));
    }

    [Fact]
    public async Task Value_EmptyArray_HasNoChildren()
    {
        await Stopped();
        ArrayAt("squares");

        Assert.Equal(("{int[0]}", 0), (Eval("squares").Value, Eval("squares").Reference));
    }

    [Fact]
    public async Task Value_JaggedArray_ShowsItsRanks()
    {
        await Stopped();
        SetLocal("squares", Ref(Value(WireValue.SzArray, ArrayRef, arrayLength: 2, arrayDepth: 2, arrayTd: IntTd)));

        var v = Eval("squares");

        Assert.Equal(("{int[2][]}", "int[][]"), (v.Value, v.Type));
    }

    [Fact]
    public async Task Variables_References_LapseWhenTheProgramResumes()
    {
        await Stopped();
        PairAt("pair");
        var reference = Eval("pair").Reference;
        rig.Debugger.Continue();

        Assert.Throws<InvalidOperationException>(() => rig.Debugger.Variables(reference, Waits.Long));
        rig.StopAt(Pid, AtBreak);
        Assert.Contains($"no variables with reference {reference}", Assert.Throws<ArgumentException>(() => rig.Debugger.Variables(reference, Waits.Long)).Message);
        Assert.Throws<ArgumentException>(() => rig.Debugger.Variables(0, Waits.Long));
        // the new stop's references never reuse an earlier one
        var again = Eval("pair").Reference;
        Assert.True(again > reference, $"references went back: {reference} then {again}");
        Assert.Throws<ArgumentException>(() => rig.Debugger.Variables(reference, Waits.Long));
        Assert.Equal(2, rig.Debugger.Variables(again, Waits.Long).Count);
    }

    // --- evaluate

    [Theory]
    [InlineData("pair.A", "3")]
    [InlineData(" pair . B ", "4")]
    [InlineData("squares[1]", "4")]
    [InlineData("squares [ 2 ]", "9")]
    [InlineData("squares.Length", "3")]
    [InlineData("banner.Length", "2")]
    public async Task Evaluate_NamesFieldsElementsAndLengths(string expression, string value)
    {
        await Stopped();
        PairAt("pair");
        ArrayAt("squares", 1, 4, 9);
        SetLocal("banner", Str("hi"));

        var v = Eval(expression);

        Assert.Equal((expression, value, expression), (v.Name, v.Value, v.EvaluateName));
    }

    [Fact]
    public async Task Evaluate_AnArgument()
    {
        await Stopped();
        SetArgument(1, 0, Builtin(WireValue.I8, BitConverter.GetBytes(2994L)));

        Assert.Equal(("2994", "long"), (Eval("total").Value, Eval("total").Type));
    }

    [Fact]
    public async Task Evaluate_This_InAnInstanceMethod()
    {
        rig.Device.FrameCounts[(Pid, 1)] = (1, 0);
        await rig.Connect();
        rig.Until("Thread ");
        rig.StopAt(Pid, MainCallingCompute, FrameAt(LineOf("return A + B;")));
        SetArgument(1, 0, Object(PairRef, Td(PairType)));
        rig.Device.Fields[(PairRef, 0, Wire.Index(NfAsm, 1))] = I4(4);

        Assert.Equal("{QClr.Tests.NfDebug.DebugTarget.Pair}", Eval("this").Value);
        Assert.Equal("4", Eval("this.B").Value);
    }

    [Fact]
    public async Task Evaluate_InAGivenFrame_UsesThatFramesNames()
    {
        var thread = await Stopped();
        var main = rig.Debugger.StackTrace(thread, 0, 0, out _)[1].Id;
        rig.Device.StackValues[(Pid, 0, Wire.StackLocal, Slot("Main", "total"))] = Builtin(WireValue.I8, BitConverter.GetBytes(2994L));

        Assert.Equal("2994", Eval("total", main).Value);
        Assert.Contains("does not exist", Assert.Throws<InvalidOperationException>(() => Eval("squares", main)).Message);
    }

    [Theory]
    [InlineData("a + b")]
    [InlineData("Compute(1)")]
    [InlineData("pair.A.ToString()")]
    [InlineData("1")]
    [InlineData("")]
    [InlineData("pair.")]
    [InlineData("squares[-1]")]
    [InlineData("squares[i]")]
    [InlineData("pair?.A")]
    [InlineData("(pair).A")]
    public async Task Evaluate_AnythingButAPath_IsRefusedNamingNanoClr(string expression)
    {
        await Stopped();

        Assert.Contains("nanoCLR", Refused(expression));
    }

    [Fact]
    public void Evaluate_AnythingButAPath_IsRefusedEvenBeforeAStop() =>
        Assert.Contains("nanoCLR", Assert.Throws<InvalidOperationException>(() => rig.Debugger.Evaluate("a + b", 0, false, Waits.Long)).Message);

    [Theory]
    [InlineData("nope", "the name 'nope' does not exist in this frame")]
    [InlineData("this", "the name 'this' does not exist in this frame")]
    [InlineData("pair.Nope", "'Nope' isn't a field of QClr.Tests.NfDebug.DebugTarget.Pair")]
    [InlineData("pair.Sum", "'Sum' isn't a field of QClr.Tests.NfDebug.DebugTarget.Pair")]
    [InlineData("pair.Length", "'Length' isn't a field")]
    [InlineData("fits.A", "'fits.A': a null reference on the way")]
    [InlineData("pair[0]", "'pair[0]': not an array")]
    [InlineData("squares[3]", "'squares[3]': index 3 is outside the array (length 3)")]
    [InlineData("squares[0].A", "isn't a field")]
    public async Task Evaluate_PathThatDoesNotResolve_FailsSayingWhy(string expression, string message)
    {
        await Stopped();
        PairAt("pair");
        ArrayAt("squares", 1, 4, 9);
        SetLocal("fits", Null());

        Assert.Contains(message, Refused(expression));
    }

    [Fact]
    public async Task Evaluate_UnknownFrame_Fails()
    {
        await Stopped();

        Assert.Throws<ArgumentException>(() => Eval("total", 42));
    }

    // --- exceptions

    // Stopped on an exception thrown on Pid in Compute, with a message
    private async Task<int> StoppedOnException(uint td, string? message = "boom")
    {
        rig.Device.FrameCounts[(Pid, 1)] = (1, ComputeLocals);
        rig.Device.Exceptions[Pid] = Object(ExceptionRef, td);
        if (message is not null) rig.Device.Fields[(ExceptionRef, 0, MessageFd)] = Ref(Str(message));
        await rig.Connect();
        rig.Until("Thread ");
        return rig.StopOn(Pid, NanoRig.Thrown(Pid, BreakpointDef.DepthUncaught), "exception", AtBreak);
    }

    [Fact]
    public async Task ExceptionStop_InnermostFrameHasAnExceptionScope()
    {
        var thread = await StoppedOnException(ExceptionTd);
        var frames = rig.Debugger.StackTrace(thread, 0, 0, out _);

        Assert.Equal(["Locals", "Exception"], rig.Debugger.Scopes(frames[0].Id).Select(s => s.Name));
        Assert.Equal(["Locals"], rig.Debugger.Scopes(frames[1].Id).Select(s => s.Name));
    }

    [Fact]
    public async Task ExceptionScope_IsTheExceptionWithItsFields()
    {
        var thread = await StoppedOnException(ExceptionTd);
        var frame = rig.Debugger.StackTrace(thread, 0, 1, out _).Single().Id;
        var scope = rig.Debugger.Scopes(frame).Single(s => s.Name == "Exception").Reference;

        var exception = Assert.Single(rig.Debugger.Variables(scope, Waits.Long));
        var fields = rig.Debugger.Variables(exception.Reference, Waits.Long);

        Assert.Equal(("$exception", "{System.Exception}", "System.Exception"), (exception.Name, exception.Value, exception.Type));
        Assert.Null(exception.EvaluateName);
        Assert.Equal(["_message", "Data"], fields.Select(f => f.Name));
        Assert.Equal("\"boom\"", fields[0].Value);
        Assert.Null(fields[0].EvaluateName);
    }

    [Fact]
    public async Task ExceptionInfo_HasTheTypeTheMessageAndAStackTrace()
    {
        var thread = await StoppedOnException(ExceptionTd);

        var info = rig.Debugger.ExceptionInfo(thread);

        Assert.NotNull(info);
        Assert.Equal(("CLR/System.Exception", "boom", "System.Exception"), (info.Id, info.Description, info.TypeName));
        var compute = Symbols.Location(Assembly, Row("Compute"), AtBreak[1].IP)!;
        var main = Symbols.Location(Assembly, Row("Main"), MainCallingCompute.IP)!;
        Assert.Equal($"   at QClr.Tests.NfDebug.DebugTarget.Compute() in {compute.Path}:line {compute.Line}\n" +
                     $"   at QClr.Tests.NfDebug.DebugTarget.Main() in {main.Path}:line {main.Line}", info.StackTrace);
    }

    [Fact]
    public async Task ExceptionInfo_TypeWithoutAMessageField_IsDescribedByItsType()
    {
        var thread = await StoppedOnException(InvalidOperationTd, message: null);

        var info = rig.Debugger.ExceptionInfo(thread);

        Assert.Equal(("CLR/System.InvalidOperationException", "System.InvalidOperationException"), (info!.Id, info.Description));
    }

    [Fact]
    public async Task ExceptionInfo_AtABreakpointStop_IsNull()
    {
        rig.Device.Exceptions[Pid] = Object(ExceptionRef, ExceptionTd);
        var thread = await Stopped();

        Assert.Null(rig.Debugger.ExceptionInfo(thread));
    }

    [Fact]
    public async Task ExceptionInfo_OnAnotherThread_IsNull()
    {
        rig.Device.Threads = [Pid, 9];
        var thread = await StoppedOnException(ExceptionTd);

        Assert.NotNull(rig.Debugger.ExceptionInfo(thread));
        Assert.Null(rig.Debugger.ExceptionInfo(rig.ThreadId(9)));
    }

    [Fact]
    public async Task ExceptionStop_ThenContinue_ForgetsTheException()
    {
        var thread = await StoppedOnException(ExceptionTd);
        rig.Debugger.Continue();

        rig.StopAt(Pid, AtBreak);

        Assert.Null(rig.Debugger.ExceptionInfo(thread));
        Assert.Equal(["Locals"], rig.Debugger.Scopes(rig.Debugger.StackTrace(thread, 0, 1, out _).Single().Id).Select(s => s.Name));
    }
}
