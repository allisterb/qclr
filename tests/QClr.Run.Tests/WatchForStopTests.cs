namespace QClr.Run.Tests;

using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using Xunit;

/// <summary><c>--stop-on-stdin</c>'s reader (task 0013): "stop" lines and the end of input become stop requests.</summary>
public sealed class WatchForStopTests
{
    private static readonly TimeSpan wait = TimeSpan.FromSeconds(10);

    // Runs the watcher over the whole of text and returns how many stops it requested
    private static int StopsFor(string text) => StopsFor(new StringReader(text));

    private static int StopsFor(TextReader input)
    {
        var stops = 0;
        var thread = Program.WatchForStop(input, () => Interlocked.Increment(ref stops));
        Assert.True(thread.Join(wait), "the watcher didn't end with its input");
        return stops;
    }

    [Fact]
    public void EndOfInputOnly_IsOneStop() =>
        Assert.Equal(1, StopsFor(""));

    [Fact]
    public void StopThenEndOfInput_IsOneStopNotAKill() =>
        Assert.Equal(1, StopsFor("stop\n"));

    [Fact]
    public void TwoStopsThenEndOfInput_IsTwoStops() =>
        Assert.Equal(2, StopsFor("stop\nstop\n"));

    [Fact]
    public void ThreeStops_AreThreeRequests() =>
        Assert.Equal(3, StopsFor("stop\r\nstop\r\nstop"));

    [Theory]
    [InlineData(" stop ")]
    [InlineData("\tstop\r")]
    [InlineData("stop")]
    public void StopLine_IsTrimmed(string line) =>
        Assert.Equal(2, StopsFor(line + "\nstop\n"));

    [Theory]
    [InlineData("STOP")]
    [InlineData("Stop")]
    [InlineData("stopper")]
    [InlineData("stop now")]
    [InlineData("s top")]
    [InlineData("")]
    [InlineData("hello")]
    public void OtherLines_AreIgnored_SoOnlyTheEndOfInputStops(string line) =>
        Assert.Equal(1, StopsFor(line + "\n" + line + "\n"));

    [Fact]
    public void OtherLinesAroundAStop_OnlyTheStopCounts() =>
        Assert.Equal(1, StopsFor("hello\nSTOP\nstop\nstopper\n"));

    // A reader that gives its lines, then fails as a broken pipe would
    private sealed class FailingReader(params string[] lines) : TextReader
    {
        private int next;

        public override string? ReadLine() => next < lines.Length ? lines[next++] : throw new IOException("the pipe is broken");
    }

    [Fact]
    public void ReaderThatThrowsIOException_IsLikeTheEndOfInput() =>
        Assert.Equal(1, StopsFor(new FailingReader()));

    [Fact]
    public void ReaderThatThrowsIOExceptionAfterAStop_IsStillOneStop() =>
        Assert.Equal(1, StopsFor(new FailingReader("stop")));

    [Fact]
    public void ReaderThatThrowsIOExceptionAfterTwoStops_IsTwoStops() =>
        Assert.Equal(2, StopsFor(new FailingReader("stop", "x", "stop")));

    // A reader that gives its lines, then throws a given exception
    private sealed class ThrowingReader(Exception error, params string[] lines) : TextReader
    {
        private int next;

        public override string? ReadLine() => next < lines.Length ? lines[next++] : throw error;
    }

    public static TheoryData<Exception> ReaderErrors() =>
    [
        new ObjectDisposedException("stdin"),
        new InvalidOperationException("no console"),
        new UnauthorizedAccessException("denied"),
        new Exception("anything")
    ];

    [Theory]
    [MemberData(nameof(ReaderErrors))]
    public void ReaderThatThrowsAnyException_IsLikeTheEndOfInput_AndTheThreadEndsNormally(Exception error)
    {
        var stops = 0;
        var thread = Program.WatchForStop(new ThrowingReader(error), () => Interlocked.Increment(ref stops));

        Assert.True(thread.Join(wait), "the watcher didn't end after its reader failed");
        Assert.Equal(1, stops);
    }

    [Theory]
    [MemberData(nameof(ReaderErrors))]
    public void ReaderThatThrowsAnyExceptionAfterAStop_IsStillOneStop(Exception error) =>
        Assert.Equal(1, StopsFor(new ThrowingReader(error, "stop")));

    [Fact]
    public void ReturnsAStartedBackgroundThread()
    {
        // input that stays open until the thread has been looked at: with an empty one the thread could already have
        // ended, and IsBackground throws on a dead thread
        using var open = new ManualResetEventSlim();
        var thread = Program.WatchForStop(new HeldReader(open), () => { });

        Assert.True(thread.IsAlive);
        Assert.True(thread.IsBackground);
        open.Set();
        Assert.True(thread.Join(wait));
    }

    // Ends its input once released
    private sealed class HeldReader(ManualResetEventSlim released) : TextReader
    {
        public override string? ReadLine()
        {
            released.Wait();
            return null;
        }
    }

    [Fact]
    public void Pipe_StopsArriveAsTheLinesAreWritten_AndClosingAfterAStopAddsNone()
    {
        using var server = new AnonymousPipeServerStream(PipeDirection.Out);
        using var client = new AnonymousPipeClientStream(PipeDirection.In, server.ClientSafePipeHandle);
        var writer = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var calls = new BlockingQueue();

        var thread = Program.WatchForStop(new StreamReader(client), () => calls.Add(Volatile.Read(ref calls.Written)));

        // nothing has been written: no stop, and the watcher is still reading
        Assert.False(calls.TryTake(TimeSpan.FromMilliseconds(200), out _));
        Assert.True(thread.IsAlive);

        Volatile.Write(ref calls.Written, 1);
        writer.WriteLine("stop");
        Assert.True(calls.TryTake(wait, out var first));
        Assert.Equal(1, first);
        Assert.True(thread.IsAlive);

        Volatile.Write(ref calls.Written, 2);
        writer.WriteLine("stop");
        Assert.True(calls.TryTake(wait, out var second));
        Assert.Equal(2, second);

        writer.Dispose();
        server.Dispose();
        Assert.True(thread.Join(wait), "the watcher didn't end when the pipe closed");
        Assert.False(calls.TryTake(TimeSpan.Zero, out _));
    }

    [Fact]
    public void Pipe_ClosedWithoutAStop_IsOneStop()
    {
        using var server = new AnonymousPipeServerStream(PipeDirection.Out);
        using var client = new AnonymousPipeClientStream(PipeDirection.In, server.ClientSafePipeHandle);
        var stops = 0;

        var thread = Program.WatchForStop(new StreamReader(client), () => Interlocked.Increment(ref stops));
        server.Dispose();

        Assert.True(thread.Join(wait));
        Assert.Equal(1, stops);
    }

    // The stop calls, each tagged with how many lines had been written when it arrived
    private sealed class BlockingQueue
    {
        public int Written;

        private readonly System.Collections.Concurrent.BlockingCollection<int> items = new();

        public void Add(int item) => items.Add(item);

        public bool TryTake(TimeSpan timeout, out int item) => items.TryTake(out item, timeout);
    }
}
