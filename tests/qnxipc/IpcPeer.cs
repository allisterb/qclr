// C# client for the QFlat.Qnx test (IpcTest.cs): a second process, on nanoCLR or (QFLAT_MONO) Mono, that sends echo
// messages to the test's "qflat-ipc" channel (tasks 0005 and 0006, C# to C# within and across the two runtimes).
// Prints "[IPC] check name=echo_<client>-<server>" and "[IPC] measure name=M3 path=<client>-<server>" lines in the
// format IpcTest.cs documents, where each runtime is cs (nanoCLR) or mono; tools/nf_qnx_ipc_test.py runs it.

using System;
using System.Diagnostics;
using QFlat.Qnx;

namespace QFlatIpcPeer
{
    public static class Program
    {
        private const int TypeEcho = 0x1000;
        private const int TypePriority = 0x1002;
        private const int Count = 1000;
#if QFLAT_MONO
        private const string Client = "mono";
#else
        private const string Client = "cs";
#endif

        public static void Main()
        {
            long[] rtt = new long[Count];
            byte[] message = new byte[64];
            byte[] reply = new byte[64];
            int good = 0;
            string path = Client + "-unknown";

            // nanoCLR prints nothing for an uncaught exception: report it as a failed check.
            try
            {
                using (Connection connection = Connection.Open("qflat-ipc"))
                {
                    // The server's priority reply names its rule, 1 on Mono (IpcTest.PriorityRule).
                    message[0] = TypePriority & 0xFF;
                    message[1] = TypePriority >> 8;
                    connection.Send(message, reply);
                    path = Client + (reply[4] == 1 ? "-mono" : "-cs");
                    message[0] = TypeEcho & 0xFF;
                    message[1] = TypeEcho >> 8;
                    for (int i = 0; i < Count; i++)
                    {
                        message[2] = (byte)i;
                        message[63] = (byte)(i * 3);
                        long start = IpcDiagnostics.NowNanoseconds;
                        int status = connection.Send(message, reply);
                        rtt[i] = IpcDiagnostics.NowNanoseconds - start;
                        if (status == 0 && reply[2] == message[2] && reply[63] == message[63])
                        {
                            good++;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Print("[IPC] check name=echo_" + path + " pass=0 " + e.GetType().Name + " " + e.Message);
                return;
            }

            Print("[IPC] check name=echo_" + path + " pass=" + (good == Count ? "1" : "0") + " good=" + good.ToString());
            Sort(rtt);
            Print("[IPC] measure name=M3 path=" + path + " load=idle n=" + Count.ToString() + " median_us="
                + Micro(rtt[Count / 2]) + " p99_us=" + Micro(rtt[(Count * 99) / 100]) + " max_us=" + Micro(rtt[Count - 1]));
        }

        // Debug.WriteLine prints nothing on Mono without a debugger.
        private static void Print(string line)
        {
#if QFLAT_MONO
            Console.WriteLine(line);
#else
            Debug.WriteLine(line);
#endif
        }

        private static string Micro(long ns) => (ns / 1000).ToString() + "." + ((ns % 1000) / 100).ToString();

        private static void Sort(long[] a)
        {
            for (int gap = a.Length / 2; gap > 0; gap /= 2)
            {
                for (int i = gap; i < a.Length; i++)
                {
                    long v = a[i];
                    int j = i;
                    for (; j >= gap && a[j - gap] > v; j -= gap)
                    {
                        a[j] = a[j - gap];
                    }

                    a[j] = v;
                }
            }
        }
    }
}
