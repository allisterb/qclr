// Target program for tools/nf_debug_test.py (task 0010): nanoCLR's debugger over the wire protocol.
// Two threads print "[DBGT]" lines through Debug.WriteLine, which a connected debugger receives as Monitor_Message.
// The worker ticks every 250 ms of run time; a debugger that stops the program stops the ticks.

using System.Diagnostics;
using System.Threading;

namespace QClr.Tests.NfDebug
{
    public static class DebugTarget
    {
        const int Ticks = 24;

        // written by the worker only; main reads it after Join
        static int s_ticks;

        public static void Main()
        {
            Debug.WriteLine("[DBGT] main started");

            var worker = new Thread(Work);
            worker.Start();
            worker.Join();

            Debug.WriteLine("[DBGT] main done ticks=" + s_ticks);
        }

        static void Work()
        {
            Debug.WriteLine("[DBGT] worker started");
            while (s_ticks < Ticks)
            {
                Thread.Sleep(250);
                s_ticks++;
                Debug.WriteLine("[DBGT] tick " + s_ticks);
            }
        }
    }
}
