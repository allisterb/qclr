namespace QClr.Gdb.FakeGdb;

using System;
using System.IO;
using System.Text;
using System.Threading;

/// <summary>
/// fake-gdb: <c>fake-gdb --log FILE [--ignore-eof] [ARGS…]</c>. Logs <c>pid:</c>, <c>arg:</c>, <c>env:</c>, <c>in:</c>,
/// <c>break</c> and <c>eof</c> lines to FILE, then reads commands from stdin:
/// <list type="bullet">
///   <item><c>echo TEXT</c>: TEXT on stdout.</item>
///   <item><c>stderr TEXT</c>: TEXT on stderr.</item>
///   <item><c>groups</c>: QNX GDB's two identical <c>=thread-group-started</c> records.</item>
///   <item><c>run</c>: <c>*running</c>, then, like the synchronous QNX target, reads nothing until a console Ctrl+Break
///     (a signal "0" stop) or 20 s (an exited-normally stop).</item>
///   <item><c>exit N</c>: exits with code N.</item>
///   <item>anything else: <c>^done</c> with the line's leading digits as the token.</item>
/// </list>
/// Streams are bytes (Latin-1) split on LF only, so a CR or any byte value is echoed as received; the log is UTF-8. On end of input it exits 0, or with <c>--ignore-eof</c> sleeps for 60 s.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        var log = args.Length > 1 && args[0] == "--log" ? args[1] : throw new ArgumentException("--log FILE first");
        var ignoreEof = Array.IndexOf(args, "--ignore-eof") >= 0;
        void Log(string text)
        {
            // shared with the test, which reads the log while this writes it
            lock (args)
            {
                using var file = new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                file.Write(Encoding.UTF8.GetBytes(text + "\n"));
            }
        }

        Log("pid:" + Environment.ProcessId);
        foreach (var a in args) Log("arg:" + a);
        Log("env:QNX_HOST=" + (Environment.GetEnvironmentVariable("QNX_HOST") ?? "<unset>"));
        Log("env:QNX_TARGET=" + (Environment.GetEnvironmentVariable("QNX_TARGET") ?? "<unset>"));

        using var broken = new SemaphoreSlim(0);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Log(e.SpecialKey == ConsoleSpecialKey.ControlBreak ? "break" : "ctrl-c");
            broken.Release();
        };
        Log("ready");

        // Bytes as they come (Latin-1), lines split on LF only, like a real GDB's C stdio
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.Latin1);
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), Encoding.Latin1) { AutoFlush = true, NewLine = "\n" });
        Console.SetError(new StreamWriter(Console.OpenStandardError(), Encoding.Latin1) { AutoFlush = true, NewLine = "\n" });
        while (ReadLine(input) is { } line)
        {
            Log("in:" + line);
            if (line.StartsWith("echo ", StringComparison.Ordinal)) Console.Out.WriteLine(line[5..]);
            else if (line.StartsWith("stderr ", StringComparison.Ordinal)) Console.Error.WriteLine(line[7..]);
            else if (line == "groups")
            {
                Console.Out.WriteLine("=thread-group-started,id=\"i1\",pid=\"42\"");
                Console.Out.WriteLine("=thread-group-started,id=\"i1\",pid=\"42\"");
            }
            else if (line == "run")
            {
                Console.Out.WriteLine("*running,thread-id=\"all\"");
                Console.Out.WriteLine(broken.Wait(TimeSpan.FromSeconds(20))
                    ? "*stopped,reason=\"signal-received\",signal-name=\"0\",signal-meaning=\"Signal 0\",thread-id=\"1\""
                    : "*stopped,reason=\"exited-normally\"");
            }
            else if (line.StartsWith("exit ", StringComparison.Ordinal)) return int.Parse(line[5..]);
            else
            {
                var digits = 0;
                while (digits < line.Length && char.IsAsciiDigit(line[digits])) digits++;
                Console.Out.WriteLine(line[..digits] + "^done");
            }
        }

        Log("eof");
        if (ignoreEof) Thread.Sleep(TimeSpan.FromSeconds(60));
        return 0;
    }

    // Up to LF, without it; a CR stays in the line. Null at the end.
    private static string? ReadLine(TextReader reader)
    {
        var line = new StringBuilder();
        for (var c = reader.Read(); c >= 0; c = reader.Read())
        {
            if (c == '\n') return line.ToString();
            line.Append((char)c);
        }
        return line.Length > 0 ? line.ToString() : null;
    }
}
