// Target for tools/qclr_debug_test.py, which debugs it through qclr-debug (task 0013) on a QNX target as an IDE does: it
// sets breakpoints on lines marked "QCLR-DEBUG: <name>" and checks the values, steps, stops and exit codes named in the
// tool. The first argument picks the mode (none: the full run, exit 42; "crash": an unhandled exception on a worker
// thread; "sleep": prints a line, then sleeps). Change the marked lines and the values they compute only together with
// the tool.
using System;
using System.Threading;

static class DebugApp
{
    static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "full"; // QCLR-DEBUG: main-first
        if (mode == "sleep") // QCLR-DEBUG: second
        {
            Console.WriteLine("[DEBUGAPP] sleeping");
            Thread.Sleep(300_000);
            return 3;
        }
        if (mode == "crash")
        {
            var crasher = new Thread(() => throw new InvalidOperationException("unhandled on a worker")); // QCLR-DEBUG: crash
            crasher.Start();
            crasher.Join();
            return 4;
        }
        int a = 20;
        int b = 22;
        var point = new Point(3, 4);
        int sum = Add(a, b); // QCLR-DEBUG: call
        Console.WriteLine($"[DEBUGAPP] sum {sum} {point.X}"); // QCLR-DEBUG: after-call
        var worker = new Thread(() => Late.Run(sum));
        worker.Start();
        worker.Join();
        try
        {
            throw new InvalidOperationException("caught"); // QCLR-DEBUG: throw
        }
        catch (InvalidOperationException e) // QCLR-DEBUG: catch
        {
            Console.WriteLine($"[DEBUGAPP] {e.Message}"); // QCLR-DEBUG: print-caught
        } // QCLR-DEBUG: end-catch
        return 42;
    }

    static int Add(int x, int y)
    {
        int r = x + y; // QCLR-DEBUG: add-body
        return r;
    }
}

sealed class Point
{
    public int X, Y;

    public Point(int x, int y)
    {
        X = x;
        Y = y;
    }
}

// first used on the worker thread, so its breakpoint is set before the type is loaded
static class Late
{
    public static void Run(int value)
    {
        var box = new Point(value, -value);
        Console.WriteLine($"[DEBUGAPP] late {box.X}"); // QCLR-DEBUG: late
    }
}
