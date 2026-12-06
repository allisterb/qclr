// Target for tools/qclr_debug_test.py's nanoCLR leg (task 0014), which debugs it through qclr-debug on a QNX target as an
// IDE does: it sets breakpoints on lines marked "QCLR-DEBUG: <name>" and checks the values, steps, stops and output named
// in the tool. nanoCLR's runner takes no program arguments, so the tool builds this file three times, the mode a
// compile-time symbol: DebugApp (the full run), DebugAppSleep (QCLR_SLEEP: prints a line, then sleeps) and DebugAppCrash
// (QCLR_CRASH: an unhandled exception on a worker thread). Change the marked lines and the values they compute only
// together with the tool. (tests/nfdebug/DebugTarget.cs is the wire-protocol test's program, not this one.)
using System;
using System.Diagnostics;
using System.Threading;

namespace NfDebugApp
{
    public static class DebugApp
    {
        // the worker's input
        internal static int Value;

        public static void Main()
        {
            int a = 20; // QCLR-DEBUG: main-first
            int b = 22; // QCLR-DEBUG: second
#if QCLR_SLEEP
            Debug.WriteLine("[DEBUGAPP] sleeping " + (a + b));
            Thread.Sleep(300000); // QCLR-DEBUG: sleep
#elif QCLR_CRASH
            var crasher = new Thread(Crash);
            crasher.Start();
            crasher.Join();
            Debug.WriteLine("[DEBUGAPP] after the crash " + (a + b));
#else
            var point = new Point(3, 4);
            int[] numbers = { 5, 6, 7 };
            string banner = new string('q', 150) + "|end";
            int sum = Add(a, b); // QCLR-DEBUG: call
            Debug.WriteLine("[DEBUGAPP] sum " + sum + " " + point.X); // QCLR-DEBUG: after-call
            int both = point.Sum(); // QCLR-DEBUG: sum-call
            Debug.WriteLine("[DEBUGAPP] both " + both); // QCLR-DEBUG: after-sum
            Value = sum;
            var worker = new Thread(Late.Run);
            worker.Start();
            worker.Join();
            CatchHere();
            try
            {
                Thrower(); // QCLR-DEBUG: call-thrower
            }
            catch (InvalidOperationException e) // QCLR-DEBUG: catch-caller
            {
                Debug.WriteLine("[DEBUGAPP] " + e.Message);
            }
            // a handler in the thread's outermost frame: a Just My Code step over the throw crashed the runner before
            // the fork's fix (task 0014 step 4)
            // QCLR-DEBUG: unbound (a breakpoint on this comment moves to the next statement)
            try
            {
                throw new InvalidOperationException("caught"); // QCLR-DEBUG: throw
            }
            catch (InvalidOperationException e) // QCLR-DEBUG: catch
            {
                Debug.WriteLine("[DEBUGAPP] " + e.Message); // QCLR-DEBUG: print-caught
            } // QCLR-DEBUG: end-catch
            Debug.WriteLine("[DEBUGAPP] done " + numbers[2] + " " + banner.Length + " " + both); // QCLR-DEBUG: end
#endif
        }

        static int Add(int x, int y)
        {
            int r = x + y; // QCLR-DEBUG: add-body
            return r;
        }

        static void CatchHere()
        {
            try
            {
                throw new InvalidOperationException("caught here"); // QCLR-DEBUG: here-throw
            }
            catch (InvalidOperationException e) // QCLR-DEBUG: here-catch
            {
                Debug.WriteLine("[DEBUGAPP] " + e.Message);
            }
        }

        static void Thrower()
        {
            throw new InvalidOperationException("caught in the caller");
        }

        static void Crash()
        {
            throw new InvalidOperationException("unhandled on a worker"); // QCLR-DEBUG: crash
        }
    }

    sealed class Point
    {
        public int X;
        public int Y;

        public Point(int x, int y)
        {
            X = x;
            Y = y;
        }

        // small, instance, no handlers: what nanoCLR inlines when no debugger steps
        public int Sum()
        {
            return X + Y; // QCLR-DEBUG: sum-body
        }
    }

    // runs on a worker thread
    static class Late
    {
        public static void Run()
        {
            var box = new Point(DebugApp.Value, -DebugApp.Value);
            Debug.WriteLine("[DEBUGAPP] late " + box.X); // QCLR-DEBUG: late
        }
    }
}
