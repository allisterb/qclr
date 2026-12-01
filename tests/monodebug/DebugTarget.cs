// Target for tools/mono_debug_test.py, which drives Mono's soft debugger against it on a QNX target: it sets a
// breakpoint on each line marked "QCLR-DEBUG: <name>", reads the values named in the tool, steps over one line and
// checks the exit code. Change the marked lines and the values they compute only together with the tool.
using System;
using System.Threading;

static class DebugTarget
{
    static int Main()
    {
        long total = 0;
        for (int i = 0; i < 100_000; i++)
            total += i % 7;
        int result = Work(total);
        var worker = new Thread(() => Worker(result));
        worker.Start();
        worker.Join();
        Console.WriteLine($"[DBGTARGET] done {result}");
        return 42;
    }

    static int Work(long total)
    {
        int squares = 0;
        for (int i = 1; i <= 10; i++)
            squares += i * i;
        int answer = (int)(total % 1000) + squares; // QCLR-DEBUG: break
        Console.WriteLine($"[DBGTARGET] answer {answer}"); // QCLR-DEBUG: next
        return answer;
    }

    static void Worker(int value)
    {
        int doubled = value * 2;
        Console.WriteLine($"[DBGTARGET] worker {doubled}"); // QCLR-DEBUG: thread
    }
}
