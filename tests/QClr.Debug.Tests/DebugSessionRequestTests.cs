namespace QClr.Debug.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

/// <summary>
/// <see cref="DebugSession.Handle"/>: each request reaches the right <see cref="IDebugger"/> call and gets the right
/// response (task 0013, "Requests handled").
/// </summary>
public sealed class DebugSessionRequestTests : IDisposable
{
    private readonly SessionHarness h = new();

    public void Dispose() => h.Dispose();

    private JsonObject Body(string command, string? arguments = null) => h.Call(command, arguments)["body"]!.AsObject();

    private string Failure(string command, string? arguments = null)
    {
        var request = h.Send(command, arguments);
        var response = h.Next();
        SessionHarness.AssertResponse(response, request, success: false);
        return (string)response["message"]!;
    }

    [Fact]
    public void Initialize_RespondsWithTheCapabilitiesThenSendsInitialized()
    {
        var request = h.Send("initialize", """{"adapterID":"qclr","linesStartAt1":true}""");

        var response = h.Next();
        var initialized = h.Next();

        SessionHarness.AssertResponse(response, request);
        var body = response["body"]!;
        foreach (var capability in new[] { "supportsConfigurationDoneRequest", "supportsEvaluateForHovers", "supportsConditionalBreakpoints",
                                           "supportsExceptionInfoRequest", "supportsTerminateRequest" })
            Assert.True((bool)body[capability]!, capability);
        var filter = Assert.Single(body["exceptionBreakpointFilters"]!.AsArray())!;
        Assert.Equal("all", (string?)filter["filter"]);
        Assert.Equal("All exceptions", (string?)filter["label"]);
        Assert.False((bool)filter["default"]!);
        SessionHarness.AssertEvent(initialized, "initialized");
        Assert.Equal(new JsonObject().ToJsonString(), initialized["body"]!.ToJsonString());
        Assert.True((int)initialized["seq"]! > (int)response["seq"]!);
        h.AssertQuiet();
    }

    [Fact]
    public void Response_EchoesTheRequestsSeqAndCommand()
    {
        h.Session.Handle(new JsonObject { ["seq"] = 41, ["type"] = "request", ["command"] = "threads" });

        var response = h.Next();

        Assert.Equal(41, (int)response["request_seq"]!);
        Assert.Equal("threads", (string?)response["command"]);
        Assert.True((bool)response["success"]!);
    }

    [Fact]
    public void Response_RequestWithoutSeq_EchoesZero()
    {
        h.Session.Handle(new JsonObject { ["type"] = "request", ["command"] = "pause" });

        Assert.Equal(0, (int)h.Next()["request_seq"]!);
    }

    [Fact]
    public void Responses_SeqsIncreaseAcrossMessages()
    {
        h.Call("pause");
        h.Call("pause");
        var third = h.Call("pause");

        Assert.Equal(3, (int)third["seq"]!);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("loadedSources")]
    [InlineData("setVariable")]
    [InlineData("noSuchCommand")]
    public void UnknownCommand_IsAnEmptySuccess(string command)
    {
        var response = h.Call(command, """{"x":1}""");

        Assert.Equal("{}", response["body"]!.ToJsonString());
        Assert.Empty(h.Calls);
    }

    [Fact]
    public void SetBreakpoints_PassesPathLinesAndConditions_AndMapsTheResults()
    {
        h.Debugger.Breakpoints =
        [
            new(1, true, 10, null),
            new(2, false, 20, "the module isn't loaded"),
            new(3, false, 30, null),
            new(4, true, 41, "ignored when verified")
        ];

        var body = Body("setBreakpoints", """
            {"source":{"name":"Program.cs","path":"C:\\src\\Program.cs"},
             "breakpoints":[{"line":10},{"line":20,"condition":"i > 3"},{"line":30},{"line":40}]}
            """);

        Assert.Equal(["SetBreakpoints(C:\\src\\Program.cs: 10/-, 20/i > 3, 30/-, 40/-)"], h.Calls);
        var bps = body["breakpoints"]!.AsArray();
        Assert.Equal([1, 2, 3, 4], bps.Select(b => (int)b!["id"]!));
        Assert.Equal([true, false, false, true], bps.Select(b => (bool)b!["verified"]!));
        Assert.Equal([10, 20, 30, 41], bps.Select(b => (int)b!["line"]!));
        Assert.Equal([null, "the module isn't loaded", "not loaded yet", null], bps.Select(b => (string?)b!["message"]));
    }

    [Theory]
    [InlineData("""{"source":{"path":"C:\\a.cs"}}""")]
    [InlineData("""{"source":{"path":"C:\\a.cs"},"breakpoints":[]}""")]
    public void SetBreakpoints_NoneGiven_ClearsTheFile(string arguments)
    {
        var body = Body("setBreakpoints", arguments);

        Assert.Equal(["SetBreakpoints(C:\\a.cs: )"], h.Calls);
        Assert.Empty(body["breakpoints"]!.AsArray());
    }

    [Theory]
    [InlineData("""{"breakpoints":[{"line":1}]}""")]
    [InlineData("""{"source":{"name":"a.cs"},"breakpoints":[{"line":1}]}""")]
    [InlineData("""{"source":{"sourceReference":3}}""")]
    public void SetBreakpoints_NoSourcePath_FailsSayingSo(string arguments)
    {
        Assert.Equal("setBreakpoints needs source.path", Failure("setBreakpoints", arguments));
        Assert.Empty(h.Calls);
    }

    [Theory]
    [InlineData("""{"source":{"path":"C:\\a.cs"},"breakpoints":[{"column":3}]}""")]
    [InlineData("""{"source":{"path":"C:\\a.cs"},"breakpoints":[{"line":"7"}]}""")]
    [InlineData("""{"source":{"path":"C:\\a.cs"},"breakpoints":[{"line":1},{"line":null}]}""")]
    [InlineData("""{"source":{"path":"C:\\a.cs"},"breakpoints":[{"line":2.5}]}""")]
    public void SetBreakpoints_BreakpointWithoutANumericLine_FailsNamingLine(string arguments)
    {
        Assert.Equal("the request needs \"line\"", Failure("setBreakpoints", arguments));
        Assert.Empty(h.Calls);
    }

    [Theory]
    [InlineData("""{"source":{"path":"C:\\a.cs"},"breakpoints":[10]}""")]
    [InlineData("""{"source":{"path":"C:\\a.cs"},"breakpoints":[{"line":1},null]}""")]
    [InlineData("""{"source":{"path":"C:\\a.cs"},"breakpoints":[[10]]}""")]
    public void SetBreakpoints_BreakpointThatIsNotAnObject_Fails(string arguments)
    {
        Assert.Equal("a breakpoint must be an object with \"line\"", Failure("setBreakpoints", arguments));
        Assert.Empty(h.Calls);
    }

    [Fact]
    public void SetBreakpoints_ConditionThatIsNotAString_IsNoCondition()
    {
        Body("setBreakpoints", """{"source":{"path":"C:\\a.cs"},"breakpoints":[{"line":3,"condition":5}]}""");

        Assert.Equal(["SetBreakpoints(C:\\a.cs: 3/-)"], h.Calls);
    }

    [Theory]
    [InlineData("""{"filters":["all"]}""", true)]
    [InlineData("""{"filters":["uncaught","all"]}""", true)]
    [InlineData("""{"filters":[]}""", false)]
    [InlineData("""{"filters":["uncaught"]}""", false)]
    [InlineData("""{"filters":["ALL"]}""", false)]
    [InlineData("""{"filters":[5,null,{"filter":"all"}]}""", false)]
    [InlineData("""{"filters":[5,"all"]}""", true)]
    [InlineData("""{"filters":"all"}""", false)]
    [InlineData("{}", false)]
    [InlineData(null, false)]
    public void SetExceptionBreakpoints_AllFilter_TurnsBreakOnAllOnOrOff(string? arguments, bool on)
    {
        var body = Body("setExceptionBreakpoints", arguments);

        Assert.Equal([$"BreakOnAllExceptions({on})"], h.Calls);
        Assert.Equal("{}", body.ToJsonString());
    }

    [Fact]
    public void Threads_MapsIdsAndNames()
    {
        h.Debugger.ThreadList = [new(1, "Main Thread"), new(7, "Worker")];

        var threads = Body("threads")["threads"]!.AsArray();

        Assert.Equal(["Threads()"], h.Calls);
        Assert.Equal("""[{"id":1,"name":"Main Thread"},{"id":7,"name":"Worker"}]""", threads.ToJsonString());
    }

    [Fact]
    public void StackTrace_PassesThreadStartAndLevels_AndMapsFramesAndTotal()
    {
        h.Debugger.Frames = [new(1, "Program.Main", @"C:\src\App\Program.cs", 12, 9), new(2, "[External Code]", null, 0, 0)];
        h.Debugger.TotalFrames = 17;

        var body = Body("stackTrace", """{"threadId":3,"startFrame":5,"levels":20}""");

        Assert.Equal(["StackTrace(3, 5, 20)"], h.Calls);
        var frames = body["stackFrames"]!.AsArray();
        Assert.Equal(2, frames.Count);
        Assert.Equal(1, (int)frames[0]!["id"]!);
        Assert.Equal("Program.Main", (string?)frames[0]!["name"]);
        Assert.Equal(12, (int)frames[0]!["line"]!);
        Assert.Equal(9, (int)frames[0]!["column"]!);
        Assert.Equal("Program.cs", (string?)frames[0]!["source"]!["name"]);
        Assert.Equal(@"C:\src\App\Program.cs", (string?)frames[0]!["source"]!["path"]);
        Assert.True(frames[1]!.AsObject().ContainsKey("source"));
        Assert.Null(frames[1]!["source"]);
        Assert.Equal(17, (int)body["totalFrames"]!);
    }

    [Fact]
    public void StackTrace_StartAndLevelsDefaultToZero()
    {
        Body("stackTrace", """{"threadId":3}""");

        Assert.Equal(["StackTrace(3, 0, 0)"], h.Calls);
    }

    [Fact]
    public void Scopes_PassesTheFrame_AndMapsNameReferenceAndExpensive()
    {
        h.Debugger.ScopeList = [("Locals", 1000), ("Exception", 1001)];

        var scopes = Body("scopes", """{"frameId":4}""")["scopes"]!.AsArray();

        Assert.Equal(["Scopes(4)"], h.Calls);
        Assert.Equal("""[{"name":"Locals","variablesReference":1000,"expensive":false},{"name":"Exception","variablesReference":1001,"expensive":false}]""",
                     scopes.ToJsonString());
    }

    [Fact]
    public void Variables_PassesTheReference_AndMapsEachValue()
    {
        h.Debugger.VariableList = [new("a", "40", "int", 0, "a"), new("this", "{Worker}", "Worker", 12, null)];

        var variables = Body("variables", """{"variablesReference":1000}""")["variables"]!.AsArray();

        Assert.Equal(["Variables(1000, 5000)"], h.Calls);
        Assert.Equal("""[{"name":"a","value":"40","type":"int","variablesReference":0,"evaluateName":"a"},""" +
                     """{"name":"this","value":"{Worker}","type":"Worker","variablesReference":12,"evaluateName":null}]""",
                     variables.ToJsonString());
    }

    [Theory]
    [InlineData(null, 5000)]
    [InlineData(1, 100)]
    [InlineData(99, 100)]
    [InlineData(100, 100)]
    [InlineData(2500, 2500)]
    [InlineData(60000, 60000)]
    [InlineData(60001, 60000)]
    [InlineData(-5, 100)]
    [InlineData(int.MaxValue, 60000)]
    public void Variables_Timeout_IsClampedTo100To60000Ms(int? timeout, int expected)
    {
        Body("variables", timeout is null ? """{"variablesReference":1}""" : $$"""{"variablesReference":1,"timeout":{{timeout}}}""");

        Assert.Equal([$"Variables(1, {expected})"], h.Calls);
    }

    [Theory]
    [InlineData("\"5000.5\"")]
    [InlineData("2500.5")]
    [InlineData("null")]
    public void Variables_TimeoutThatIsNotAnInteger_IsTheDefault(string timeout)
    {
        Body("variables", $$"""{"variablesReference":1,"timeout":{{timeout}}}""");

        Assert.Equal(["Variables(1, 5000)"], h.Calls);
    }

    [Fact]
    public void Evaluate_MapsTheResultUnderResult()
    {
        h.Debugger.EvaluateResult = new("a + b", "42", "int", 0, "a + b");

        var body = Body("evaluate", """{"expression":"a + b","frameId":2,"context":"watch"}""");

        Assert.Equal(["Evaluate(a + b, 2, False, 5000)"], h.Calls);
        Assert.Equal(["name", "result", "type", "variablesReference", "evaluateName"], body.Select(p => p.Key));
        Assert.Equal("a + b", (string?)body["name"]);
        Assert.Equal("42", (string?)body["result"]);
        Assert.Equal("int", (string?)body["type"]);
        Assert.Equal(0, (int)body["variablesReference"]!);
        Assert.Equal("a + b", (string?)body["evaluateName"]);
    }

    [Theory]
    [InlineData("""{"expression":"x","frameId":1,"context":"hover"}""", true)]
    [InlineData("""{"expression":"x","frameId":1,"context":"hover","noSideEffects":false}""", true)]
    [InlineData("""{"expression":"x","frameId":1,"noSideEffects":true}""", true)]
    [InlineData("""{"expression":"x","frameId":1,"context":"repl","noSideEffects":true}""", true)]
    [InlineData("""{"expression":"x","frameId":1,"context":"watch"}""", false)]
    [InlineData("""{"expression":"x","frameId":1,"context":"repl"}""", false)]
    [InlineData("""{"expression":"x","frameId":1,"context":"clipboard"}""", false)]
    [InlineData("""{"expression":"x","frameId":1,"context":"Hover"}""", false)]
    [InlineData("""{"expression":"x","frameId":1,"noSideEffects":"true"}""", false)]
    [InlineData("""{"expression":"x","frameId":1}""", false)]
    public void Evaluate_HoverOrNoSideEffects_AllowsNoSideEffects(string arguments, bool noSideEffects)
    {
        Body("evaluate", arguments);

        Assert.Equal([$"Evaluate(x, 1, {noSideEffects}, 5000)"], h.Calls);
    }

    [Theory]
    [InlineData(50, 100)]
    [InlineData(1500, 1500)]
    [InlineData(120000, 60000)]
    public void Evaluate_Timeout_IsClamped(int timeout, int expected)
    {
        Body("evaluate", $$"""{"expression":"x","frameId":1,"timeout":{{timeout}}}""");

        Assert.Equal([$"Evaluate(x, 1, False, {expected})"], h.Calls);
    }

    [Fact]
    public void Evaluate_NoFrameOrExpression_EvaluatesEmptyInFrameZero()
    {
        // the actual contract: neither is required
        Body("evaluate");

        Assert.Equal(["Evaluate(, 0, False, 5000)"], h.Calls);
    }

    [Fact]
    public void Evaluate_DebuggerFailure_IsASuccessShowingTheMessage()
    {
        // a failed response would end a VS session: a stale frame or a running program is shown as the result
        h.Debugger.EvaluateFailure = new ArgumentException("no frame 9 (the program has resumed since)");
        var request = h.Send("evaluate", """{"expression":"a + b","frameId":9,"context":"watch"}""");

        var response = h.Next();

        SessionHarness.AssertResponse(response, request);
        var body = response["body"]!.AsObject();
        Assert.Equal("a + b", (string?)body["name"]);
        Assert.Equal("no frame 9 (the program has resumed since)", (string?)body["result"]);
        Assert.Null(body["type"]);
        Assert.Equal(0, (int)body["variablesReference"]!);
        Assert.Null(body["evaluateName"]);
        Assert.Equal(["Evaluate(a + b, 9, False, 5000)"], h.Calls);
    }

    [Theory]
    [InlineData("""{"expression":5,"frameId":1}""")]
    [InlineData("""{"expression":null,"frameId":1}""")]
    public void Evaluate_ExpressionThatIsNotAString_IsEmpty(string arguments)
    {
        Body("evaluate", arguments);

        Assert.Equal(["Evaluate(, 1, False, 5000)"], h.Calls);
    }

    [Fact]
    public void ExceptionInfo_MapsTheException()
    {
        h.Debugger.Exception = new("CLR/System.InvalidOperationException", "boom", "System.InvalidOperationException", "  at Program.Main()");

        var body = Body("exceptionInfo", """{"threadId":2}""");

        Assert.Equal(["ExceptionInfo(2)"], h.Calls);
        Assert.Equal("CLR/System.InvalidOperationException", (string?)body["exceptionId"]);
        Assert.Equal("boom", (string?)body["description"]);
        Assert.Equal("always", (string?)body["breakMode"]);
        Assert.Equal("""{"message":"boom","typeName":"System.InvalidOperationException","stackTrace":"  at Program.Main()"}""",
                     body["details"]!.ToJsonString());
    }

    [Fact]
    public void ExceptionInfo_NoException_Fails()
    {
        h.Debugger.Exception = null;

        Assert.Equal("the thread isn't stopped on an exception", Failure("exceptionInfo", """{"threadId":2}"""));
    }

    [Fact]
    public void Continue_ContinuesAllThreads()
    {
        var body = Body("continue", """{"threadId":1}""");

        Assert.Equal(["Continue()"], h.Calls);
        Assert.True((bool)body["allThreadsContinued"]!);
    }

    [Theory]
    [InlineData("next", "Next(5)")]
    [InlineData("stepIn", "StepIn(5)")]
    [InlineData("stepOut", "StepOut(5)")]
    public void Steps_PassTheThread(string command, string call)
    {
        var body = Body(command, """{"threadId":5,"granularity":"statement"}""");

        Assert.Equal([call], h.Calls);
        Assert.Equal("{}", body.ToJsonString());
    }

    [Fact]
    public void Pause_Pauses()
    {
        Body("pause", """{"threadId":5}""");

        Assert.Equal(["Pause()"], h.Calls);
    }

    [Theory]
    [InlineData("next", "threadId")]
    [InlineData("stepIn", "threadId")]
    [InlineData("stepOut", "threadId")]
    [InlineData("stackTrace", "threadId")]
    [InlineData("exceptionInfo", "threadId")]
    [InlineData("scopes", "frameId")]
    [InlineData("variables", "variablesReference")]
    public void MissingRequiredArgument_FailsNamingIt_WithoutCallingTheDebugger(string command, string argument)
    {
        Assert.Equal($"the request needs \"{argument}\"", Failure(command));
        Assert.Equal($"the request needs \"{argument}\"", Failure(command, $$"""{"{{argument}}":"7"}"""));
        Assert.Empty(h.Calls);
    }

    [Fact]
    public void Failure_HasTheMessageAndAnErrorBodyWithBracesEscaped()
    {
        h.Debugger.ThreadsFailure = new InvalidOperationException("no {thread} here");
        var request = h.Send("threads");

        var response = h.Next();

        SessionHarness.AssertResponse(response, request, success: false);
        Assert.Equal("no {thread} here", (string?)response["message"]);
        Assert.Equal(1, (int)response["body"]!["error"]!["id"]!);
        Assert.Equal("no {{thread}} here", (string?)response["body"]!["error"]!["format"]);
    }

    [Fact]
    public void Failure_DoesNotEndTheSession()
    {
        h.Debugger.ThreadsFailure = new InvalidOperationException("broken");
        Failure("threads");
        h.Debugger.ThreadsFailure = null;

        h.Call("threads");

        Assert.False(h.Session.Finished.IsCompleted);
    }

    [Fact]
    public void ConfigurationDone_IsAnEmptySuccess() =>
        Assert.Equal("{}", Body("configurationDone").ToJsonString());

    [Fact]
    public void Handle_SeqThatIsNotANumber_StillAnswers()
    {
        // was a bug: the (int?) cast threw out of Handle and ended Run's reader
        h.Session.Handle(new JsonObject { ["seq"] = "1", ["type"] = "request", ["command"] = "pause" });

        Assert.Equal("pause", (string?)h.Next()["command"]);
    }

    [Theory]
    [InlineData("\"1\"")]
    [InlineData("1.5")]
    [InlineData("null")]
    [InlineData("[1]")]
    [InlineData("99999999999")]
    public void Handle_SeqThatIsNotAnInt_IsAnsweredWithRequestSeqZero(string seq)
    {
        var request = JsonNode.Parse($$"""{"seq":{{seq}},"type":"request","command":"pause"}""")!.AsObject();

        h.Session.Handle(request);

        var response = h.Next();
        Assert.Equal(0, (int)response["request_seq"]!);
        Assert.Equal("pause", (string?)response["command"]);
        Assert.True((bool)response["success"]!);
        Assert.Equal(["Pause()"], h.Calls);
    }

    [Fact]
    public void Handle_SeqThatIsNotAnInt_StillGetsAFailedResponse()
    {
        h.Session.Handle(JsonNode.Parse("""{"seq":"x","type":"request","command":"next"}""")!.AsObject());

        var response = h.Next();

        Assert.False((bool)response["success"]!);
        Assert.Equal(0, (int)response["request_seq"]!);
        Assert.Equal("the request needs \"threadId\"", (string?)response["message"]);
    }

    [Theory]
    [InlineData("42")]
    [InlineData("[\"threads\"]")]
    [InlineData("null")]
    [InlineData("{\"name\":\"pause\"}")]
    public void Handle_CommandThatIsNotAString_IsAnUnknownCommand(string command)
    {
        var request = JsonNode.Parse($$"""{"seq":3,"type":"request","command":{{command}}}""")!.AsObject();

        h.Session.Handle(request);

        var response = h.Next();
        Assert.True((bool)response["success"]!);
        Assert.Equal(3, (int)response["request_seq"]!);
        Assert.Null(response["command"]);
        Assert.Equal("{}", response["body"]!.ToJsonString());
        Assert.Empty(h.Calls);
    }

    [Fact]
    public void Handle_ArgumentsThatAreNotAnObject_AreTakenAsNone()
    {
        h.Session.Handle(JsonNode.Parse("""{"seq":1,"type":"request","command":"next","arguments":[5]}""")!.AsObject());

        Assert.Equal("the request needs \"threadId\"", (string?)h.Next()["message"]);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(ObjectDisposedException))]
    public void Handle_OutputThatFails_IsSwallowedAndTheSessionGoesOn(Type failure)
    {
        // a client that has gone away: requests are still carried out, events still don't throw
        var output = new FailingStream((Exception)Activator.CreateInstance(failure, "gone")!);
        var calls = new List<string>();
        var debugger = new FakeDebugger(calls.Add);
        var session = new DebugSession(new DapStream(Stream.Null, output), debugger);

        session.Handle(h.Request("initialize"));
        session.Handle(h.Request("next", """{"threadId":2}"""));
        session.Handle(h.Request("next"));
        debugger.RaiseStopped(2, "step");
        debugger.RaiseMessage("hello");

        Assert.Equal(["Next(2)"], calls);
        Assert.Equal(6, output.Writes);
        Assert.False(session.Finished.IsCompleted);
    }

    // An output stream that fails every write, as a closed pipe does
    private sealed class FailingStream(Exception failure) : MemoryStream
    {
        public int Writes { get; private set; }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Writes++;
            throw failure;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes++;
            throw failure;
        }
    }
}
