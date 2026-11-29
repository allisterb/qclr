// C# client for the QFlat.Qnx test (IpcTest.cs): a second nanoCLR process that sends echo messages to the test's
// "qflat-ipc" channel (task 0005 step 4, C# to C#). Prints "[IPC] check" and "[IPC] measure name=M3 path=cs-cs" lines
// in the format IpcTest.cs documents; tools/nf_qnx_ipc_test.py runs it.

using System;
using System.Diagnostics;
using QFlat.Qnx;

namespace QFlatIpcPeer
{
    public static class Program
    {
        private const int TypeEcho = 0x1000;
        private const int Count = 1000;

        public static void Main()
        {
            long[] rtt = new long[Count];
            byte[] message = new byte[64];
            byte[] reply = new byte[64];
            message[0] = TypeEcho & 0xFF;
            message[1] = TypeEcho >> 8;
            int good = 0;

            // This runtime prints nothing for an uncaught exception: report it as a failed check.
            try
            {
                using (Connection connection = Connection.Open("qflat-ipc"))
                {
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
                Debug.WriteLine("[IPC] check name=echo_cs-cs pass=0 " + e.GetType().Name + " " + e.Message);
                return;
            }

            Debug.WriteLine("[IPC] check name=echo_cs-cs pass=" + (good == Count ? "1" : "0") + " good=" + good.ToString());
            Sort(rtt);
            Debug.WriteLine("[IPC] measure name=M3 path=cs-cs load=idle n=" + Count.ToString() + " median_us="
                + Micro(rtt[Count / 2]) + " p99_us=" + Micro(rtt[(Count * 99) / 100]) + " max_us=" + Micro(rtt[Count - 1]));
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
