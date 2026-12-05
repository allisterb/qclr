namespace QClr.Debug.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Xunit;

/// <summary><see cref="DapStream"/>: DAP's Content-Length framing in both directions (task 0013, "qclr-debug").</summary>
public sealed class DapStreamTests
{
    private static DapStream Reading(MemoryStream input, Action<string>? trace = null) => new(input, Stream.Null, trace);

    private static IReadOnlyList<JsonObject> ReadAll(DapStream dap)
    {
        var messages = new List<JsonObject>();
        while (dap.Read() is { } m) messages.Add(m);
        return messages;
    }

    [Fact]
    public void Read_OneMessage_ReturnsItsObject()
    {
        var dap = Reading(Frames.Stream(Frames.Of("""{"seq":1,"type":"request","command":"initialize"}""")));

        var message = dap.Read();

        Assert.NotNull(message);
        Assert.Equal(1, (int)message["seq"]!);
        Assert.Equal("initialize", (string?)message["command"]);
    }

    [Theory]
    [InlineData("content-length")]
    [InlineData("CONTENT-LENGTH")]
    [InlineData("Content-length")]
    [InlineData(" Content-Length ")]
    public void Read_HeaderNameInAnyCaseOrPadded_IsAccepted(string name)
    {
        var dap = Reading(Frames.Stream(Frames.Raw($"{name}:  2 \r\n\r\n{{}}")));

        Assert.Equal("{}", dap.Read()!.ToJsonString());
    }

    [Fact]
    public void Read_ExtraHeadersBeforeAndAfter_AreIgnored()
    {
        const string json = """{"a":1}""";
        var dap = Reading(Frames.Stream(Frames.Raw(
            $"Content-Type: application/vscode-jsonrpc; charset=utf-8\r\nContent-Length: {json.Length}\r\nX-Other: 99\r\n\r\n{json}")));

        Assert.Equal(1, (int)dap.Read()!["a"]!);
    }

    [Fact]
    public void Read_BareLineFeeds_AreAccepted()
    {
        var dap = Reading(Frames.Stream(Frames.Of("""{"a":2}""", "\n")));

        Assert.Equal(2, (int)dap.Read()!["a"]!);
    }

    [Fact]
    public void Read_SeveralMessagesInOneStream_ReturnsEachInOrderThenNull()
    {
        var dap = Reading(Frames.Stream(Frames.Of("""{"n":1}"""), Frames.Of("""{"n":2}"""), Frames.Of("""{"n":3}""")));

        var messages = ReadAll(dap);

        Assert.Equal([1, 2, 3], messages.Select(m => (int)m["n"]!));
        Assert.Null(dap.Read());
    }

    [Fact]
    public void Read_EmptyInput_IsNull() =>
        Assert.Null(Reading(new MemoryStream()).Read());

    [Fact]
    public void Read_NonAsciiBody_LengthCountsBytesNotChars()
    {
        const string json = """{"text":"héllo € 😀","n":7}""";
        Assert.NotEqual(json.Length, Encoding.UTF8.GetByteCount(json));
        var dap = Reading(Frames.Stream(Frames.Of(json), Frames.Of("""{"n":8}""")));

        var messages = ReadAll(dap);

        Assert.Equal("héllo € 😀", (string?)messages[0]["text"]);
        Assert.Equal([7, 8], messages.Select(m => (int)m["n"]!));
    }

    [Fact]
    public void Read_DuplicateContentLength_TheLastCounts()
    {
        var dap = Reading(Frames.Stream(Frames.Raw("Content-Length: 99\r\nContent-Length: 2\r\n\r\n{}")));

        Assert.Equal("{}", dap.Read()!.ToJsonString());
    }

    [Fact]
    public void Read_InputEndsInsideAHeaderLine_IsInvalidData()
    {
        var dap = Reading(Frames.Stream(Frames.Raw("Content-Len")));

        Assert.Throws<InvalidDataException>(() => dap.Read());
    }

    [Fact]
    public void Read_InputEndsAfterAHeaderLineBeforeTheBlankLine_IsTheEndOfInput()
    {
        // the actual contract: a header cut off between lines reads as the end of the input, not an error
        var dap = Reading(Frames.Stream(Frames.Raw("Content-Length: 2\r\n")));

        Assert.Null(dap.Read());
    }

    [Fact]
    public void Read_TruncatedBody_IsEndOfStream()
    {
        // the documented contract: input ending inside a body is EndOfStreamException
        var dap = Reading(Frames.Stream(Frames.Raw("Content-Length: 20\r\n\r\n{\"a\":1}")));

        Assert.Throws<EndOfStreamException>(() => dap.Read());
    }

    [Fact]
    public void Read_NoContentLength_IsInvalidData()
    {
        var dap = Reading(Frames.Stream(Frames.Raw("Content-Type: application/json\r\n\r\n{}")));

        var e = Assert.Throws<InvalidDataException>(() => dap.Read());
        Assert.Contains("without Content-Length", e.Message);
    }

    [Fact]
    public void Read_BlankLineFirst_IsInvalidData() =>
        Assert.Throws<InvalidDataException>(() => Reading(Frames.Stream(Frames.Raw("\r\n{}"))).Read());

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("0x10")]
    [InlineData("2 3")]
    [InlineData("99999999999")]
    [InlineData("67108865")]
    public void Read_BadOrOverLimitContentLength_IsInvalidDataNamingTheValue(string value)
    {
        var dap = Reading(Frames.Stream(Frames.Raw($"Content-Length: {value}\r\n\r\n{{}}")));

        var e = Assert.Throws<InvalidDataException>(() => dap.Read());
        Assert.Equal($"a DAP Content-Length of '{value}'", e.Message);
    }

    [Fact]
    public void Read_ContentLengthAtTheLimit_IsAcceptedThenReadsTheBody()
    {
        // 64 MiB is allowed: with a 2-byte body the read fails for want of bytes, not on the length
        var dap = Reading(Frames.Stream(Frames.Raw($"Content-Length: {64 * 1024 * 1024}\r\n\r\n{{}}")));

        Assert.Throws<EndOfStreamException>(() => dap.Read());
    }

    [Fact]
    public void Read_LongHeaderLineWithinTheBound_IsIgnored()
    {
        var pad = "X-Pad: " + new string('a', 1023 - 7);
        var dap = Reading(Frames.Stream(Frames.Raw($"{pad}\r\nContent-Length: 2\r\n\r\n{{}}")));

        Assert.Equal("{}", dap.Read()!.ToJsonString());
    }

    [Fact]
    public void Read_HeaderLineOverTheBound_IsInvalidData()
    {
        var dap = Reading(Frames.Stream(Frames.Raw($"X-Pad: {new string('a', 2000)}\r\nContent-Length: 2\r\n\r\n{{}}")));

        var e = Assert.Throws<InvalidDataException>(() => dap.Read());
        Assert.Contains("too long", e.Message);
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public void Read_BodyThatIsNotAnObject_IsInvalidData(string json)
    {
        var dap = Reading(Frames.Stream(Frames.Of(json)));

        var e = Assert.Throws<InvalidDataException>(() => dap.Read());
        Assert.Contains("isn't a JSON object", e.Message);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("")]
    [InlineData("{\"a\":1} trailing")]
    public void Read_BodyThatIsNotJson_IsInvalidDataWrappingTheJsonError(string json)
    {
        var dap = Reading(Frames.Stream(Frames.Of(json)));

        var e = Assert.Throws<InvalidDataException>(() => dap.Read());
        Assert.StartsWith("a DAP message that isn't JSON (", e.Message);
        Assert.IsAssignableFrom<JsonException>(e.InnerException);
    }

    [Fact]
    public void Read_AfterABadBody_TheNextFrameStillReads()
    {
        var dap = Reading(Frames.Stream(Frames.Of("{bad"), Frames.Of("""{"n":2}""")));

        Assert.Throws<InvalidDataException>(() => dap.Read());
        Assert.Equal(2, (int)dap.Read()!["n"]!);
    }

    [Fact]
    public void Read_Trace_GetsEachBodyWithAnArrowIn()
    {
        var traced = new List<string>();
        var dap = Reading(Frames.Stream(Frames.Of("""{"n":1}""")), traced.Add);

        dap.Read();

        Assert.Equal(["<- {\"n\":1}"], traced);
    }

    [Fact]
    public void Write_FramesTheBodyWithItsLengthInUtf8Bytes()
    {
        var output = new MemoryStream();
        var dap = new DapStream(Stream.Null, output);

        dap.Write(new JsonObject { ["text"] = "é€😀" });

        // System.Text.Json escapes non-ASCII by default, so the length is checked against the bytes that follow
        var written = output.ToArray();
        var text = Encoding.ASCII.GetString(written);
        var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.StartsWith("Content-Length: ", text);
        Assert.Equal(written.Length - headerEnd - 4, int.Parse(text["Content-Length: ".Length..headerEnd]));
        Assert.Equal("é€😀", (string?)Reading(new MemoryStream(written)).Read()!["text"]);
    }

    [Fact]
    public void Write_HeaderIsExactlyContentLengthAndABlankLine()
    {
        var output = new MemoryStream();

        new DapStream(Stream.Null, output).Write(new JsonObject { ["a"] = "b" });

        Assert.Equal("Content-Length: 17\r\n\r\n{\"a\":\"b\",\"seq\":1}", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public void Write_StampsSeqFromOneUpwards_ReplacingAnyGiven()
    {
        var output = new MemoryStream();
        var dap = new DapStream(Stream.Null, output);

        dap.Write(new JsonObject { ["seq"] = 99 });
        dap.Write(new JsonObject());
        dap.Write(new JsonObject { ["seq"] = 1 });

        var messages = ReadAll(Reading(new MemoryStream(output.ToArray())));
        Assert.Equal([1, 2, 3], messages.Select(m => (int)m["seq"]!));
    }

    [Fact]
    public void Write_Trace_GetsEachBodyWithAnArrowOut()
    {
        var traced = new List<string>();
        var dap = new DapStream(Stream.Null, new MemoryStream(), traced.Add);

        dap.Write(new JsonObject { ["n"] = 1 });

        Assert.Equal(["-> {\"n\":1,\"seq\":1}"], traced);
    }

    [Fact]
    public void Write_ThenRead_RoundTripsEveryField()
    {
        var output = new MemoryStream();
        new DapStream(Stream.Null, output).Write(new JsonObject
        {
            ["type"] = "event", ["event"] = "output", ["body"] = new JsonObject { ["output"] = "line 1\nłine 2\r\n", ["n"] = null }
        });

        var message = Reading(new MemoryStream(output.ToArray())).Read()!;

        Assert.Equal("""{"type":"event","event":"output","body":{"output":"line 1\nłine 2\r\n","n":null},"seq":1}""",
                     message.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public void Write_FromManyThreads_FramesNeverInterleaveAndSeqsFollowTheWriteOrder()
    {
        const int threads = 8, each = 100;
        var output = new YieldingStream();
        var dap = new DapStream(Stream.Null, output);
        using var start = new Barrier(threads);

        var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < each; i++)
                dap.Write(new JsonObject { ["thread"] = t, ["i"] = i, ["text"] = new string((char)('a' + t), 50 + i) });
        })).ToList();
        workers.ForEach(w => w.Start());
        Assert.All(workers, w => Assert.True(w.Join(Waits.Long)));

        var messages = ReadAll(Reading(new MemoryStream(output.ToArray())));
        Assert.Equal(threads * each, messages.Count);
        Assert.Equal(Enumerable.Range(1, threads * each), messages.Select(m => (int)m["seq"]!));
        Assert.All(messages, m => Assert.Equal(new string((char)('a' + (int)m["thread"]!), 50 + (int)m["i"]!), (string?)m["text"]));
        // each thread's own messages keep their order
        Assert.All(messages.GroupBy(m => (int)m["thread"]!), g => Assert.Equal(Enumerable.Range(0, each), g.Select(m => (int)m["i"]!)));
    }

    // A memory stream that yields between writes, so unserialized writers would interleave
    private sealed class YieldingStream : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Thread.Yield();
            base.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Thread.Yield();
            base.Write(buffer, offset, count);
        }
    }
}
