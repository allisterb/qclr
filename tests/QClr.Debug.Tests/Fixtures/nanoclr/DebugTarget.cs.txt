// Target program for tools/nf_debug_test.py (task 0010): nanoCLR's debugger over the wire protocol.
// Two threads print "[DBGT]" lines through Debug.WriteLine, which a connected debugger receives as Monitor_Message.
// The worker ticks every 250 ms of run time; a debugger that stops the program stops the ticks.
// The tool sets breakpoints on the lines marked "QCLR-DEBUG: <name>" and checks the values computed here: change
// them only together with the tool (TOTAL, SQUARES, ANSWER, BANNER there). The deploy scenario builds it with
// QCLR_IPC (a named QNX channel the program never closes) and, for the build it deploys, QCLR_DEPLOYED.

using System.Diagnostics;
using System.Threading;
#if QCLR_IPC
using QClr.Qnx;
#endif

namespace QClr.Tests.NfDebug
{
    public static class DebugTarget
    {
        const int Ticks = 24;

        // written by one thread at a time; read after Join
        static int s_ticks;
        static int s_result;
#if QCLR_IPC
        // never closed: a ClrOnly reboot must release its name for the next program
        static Channel s_channel;
#endif

        public static void Main()
        {
#if QCLR_DEPLOYED
            // the build the tool deploys over the wire protocol: it replaces the one on the command line
            Debug.WriteLine("[DBGT] deployed build");
#endif
#if QCLR_IPC
            s_channel = Channel.Create("qclr-dbg-ipc");
            Debug.WriteLine("[DBGT] channel attached");
#endif
            Debug.WriteLine("[DBGT] main started");

            long total = 0;
            for (int i = 0; i < 1000; i++)
            {
                total += i % 7;
            }

            s_result = Compute(total);
            Debug.WriteLine("[DBGT] steps " + Steps());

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
            // 161 UTF-8 bytes; byte 124 is inside an 'é', so the marked preview is cut before it
            string accents = "q" + new string('é', 80);
            // the preview's limits: 127 bytes fit uncut, 128 don't
            string fits = new string('f', 127);
            string over = new string('o', 128);
            int answer = (int)(total % 1000) + squares; // QCLR-DEBUG: break
            // QCLR-DEBUG markers go on the line a statement starts on
            Debug.WriteLine("[DBGT] answer " + answer + " banner " + banner.Length + // QCLR-DEBUG: next
                            " accents " + accents.Length + " fits " + fits.Length + " over " + over.Length +
                            " pair " + pair.A);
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

            // small, instance, no handlers: what nanoCLR inlines when no debugger steps
            public int Sum()
            {
                return A + B;
            }

            // mscorlib's static Object.Equals calls it back
            public override bool Equals(object other)
            {
                return other is Pair p && p.A == A && p.B == B;
            }

            public override int GetHashCode()
            {
                return A ^ B;
            }
        }

        // The stepping scenario: into and out of Pair.Sum, and Just My Code through mscorlib's Object.Equals. The third
        // static method of a type with two static fields: a JMC marking that counted static fields in place of static
        // methods (nanoCLR's SetJMC_Type before task 0014) left it out.
        static int Steps()
        {
            var pair = new Pair(5, 6);
            var other = new Pair(5, 6);
            int sum = SumOf(pair);
            bool same = Equals(pair, other); // QCLR-DEBUG: jmc
            return same ? sum : -sum; // QCLR-DEBUG: after-jmc
        }

        // nanoCLR inlines a call only with room on the caller's evaluation stack: a frame this small has it (Steps,
        // with its locals and short stack, doesn't)
        static int SumOf(Pair p)
        {
            int s = p.Sum(); // QCLR-DEBUG: inline
            return s;
        }

        // A one-line lambda and a lambda with a block, for QClr.Debug.Tests' breakpoint binding (task 0014): not called;
        // and an interface, a type with no base type
        delegate int Op(int x);

        interface INamed
        {
            string Name();
        }

        static int Lambdas()
        {
            Op twice = x => x * 2;
            Op thrice = x =>
            {
                // a comment inside a block lambda
                return x * 3;
            };
            return twice(1) + thrice(1);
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
