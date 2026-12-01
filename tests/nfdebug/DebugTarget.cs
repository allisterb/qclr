// Target program for tools/nf_debug_test.py (task 0010): nanoCLR's debugger over the wire protocol.
// Two threads print "[DBGT]" lines through Debug.WriteLine, which a connected debugger receives as Monitor_Message.
// The worker ticks every 250 ms of run time; a debugger that stops the program stops the ticks.
// The tool sets breakpoints on the lines marked "QCLR-DEBUG: <name>" and checks the values computed here: change
// them only together with the tool (TOTAL, SQUARES, ANSWER, BANNER there).

using System.Diagnostics;
using System.Threading;

namespace QClr.Tests.NfDebug
{
    public static class DebugTarget
    {
        const int Ticks = 24;

        // written by one thread at a time; read after Join
        static int s_ticks;
        static int s_result;

        public static void Main()
        {
            Debug.WriteLine("[DBGT] main started");

            long total = 0;
            for (int i = 0; i < 1000; i++)
            {
                total += i % 7;
            }

            s_result = Compute(total);

            var worker = new Thread(Work);
            worker.Start();
            worker.Join();

            Debug.WriteLine("[DBGT] main done ticks=" + s_ticks + " result=" + s_result);
        }

        static int Compute(long total)
        {
            int squares = 0;
            for (int i = 1; i <= 10; i++)
            {
                squares += i * i;
            }

            var pair = new Pair(3, 4);
            string banner = new string('q', 150) + "|end";
            int answer = (int)(total % 1000) + squares; // QCLR-DEBUG: break
            Debug.WriteLine("[DBGT] answer " + answer + " banner " + banner.Length + " pair " + pair.A); // QCLR-DEBUG: next
            return answer;
        }

        // two instance fields: the tool reads the first and checks that the slot past the second is refused
        sealed class Pair
        {
            public int A;
            public int B;

            public Pair(int a, int b)
            {
                A = a;
                B = b;
            }
        }

        static void Work()
        {
            int doubled = s_result * 2;
            Debug.WriteLine("[DBGT] worker started " + doubled); // QCLR-DEBUG: thread
            while (s_ticks < Ticks)
            {
                Thread.Sleep(250);
                s_ticks++;
                Debug.WriteLine("[DBGT] tick " + s_ticks);
            }
        }
    }
}
