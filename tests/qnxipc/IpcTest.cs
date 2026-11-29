// QFlat.Qnx message-passing test for nanoCLR on QNX (qflat docs/internal/agent/tasks/0005-qnx-message-passing-spike.md).
// Runs under nanoCLR, built against nanoFramework's mscorlib and QFlat.Qnx by tools/nf_qnx_ipc_test.py, which also
// runs the C client and server (tools/qnx-ipc/qnx_ipc_client.c) and the C# peer (IpcPeer.cs) against it, and reads:
//   [IPC] check name=<check> pass=<0|1> <details>
//   [IPC] measure name=<M1|M2|M3> load=<idle|busy|alloc> n=<n> median_us=<x> p99_us=<x> max_us=<x>
//   [IPC] summary pass=<n> fail=<n>
// Order: bridge (step 1, all loads), C# client to the C server (step 4), a self-send, then the named server channels
// "qflat-ipc" and "qflat-ipc-fixed" serve the external clients (steps 2, 3, 5) until a DONE message.

using System;
using System.Diagnostics;
using System.Threading;
using QFlat.Qnx;

namespace QFlatIpcTest
{
    public static class Program
    {
        // Message types (first two bytes, little-endian); the C client uses the same values.
        internal const int TypeEcho = 0x1000;
        internal const int TypeError = 0x1001;
        internal const int TypePriority = 0x1002;
        internal const int TypeLoad = 0x1003;
        internal const int TypeThrow = 0x1004;
        internal const int TypeHold = 0x1005;
        internal const int TypeSlow = 0x1006;
        internal const int TypeDone = 0x1FFF;

        // CheckArguments only: the handler checks ReceivedMessage's argument checks.
        private const int TypeArgs = 0x1100;

        private const int CodeBridge = 1;
        private const int CodeStamped = 2;
        private const int CodeEnd = 3;
        private const int CodePriority = 4;

        private const int BridgeCount = 1000;
        private const int BridgeIntervalUs = 1000;
        private const int OverflowCount = 3000;
        private const int SendCount = 1000;

        private static readonly string[] LoadNames = { "idle", "busy", "alloc" };

        // nanoCLR runs every managed thread on one OS thread: plain fields.
        private static long _start;
        private static int _load;
        private static bool _stop;
        private static object _sink;
        private static int _pass;
        private static int _fail;

        // Bridge pulses.
        private static long[] _lateness = new long[OverflowCount];
        private static int _received;
        private static int _expected;
        private static bool _ordered;
        private static int _slowFirst;

        // Server pulses (M2).
        private static long[] _pulseLateness = new long[20000];
        private static int _pulses;
        private static bool _done;
        private static bool _closeHeld;

        // ReceivedMessage checks, recorded by OnArgsMessage on the channel's thread.
        private static string _replyNegativeStatus;
        private static string _replyLongLength;
        private static string _errorZero;
        private static string _replyValid;
        private static string _replyTwice;

        private delegate void Body();

        public static void Main()
        {
            _start = IpcDiagnostics.NowNanoseconds;
            Debug.WriteLine("[IPC] start");
            Thread load = new Thread(Load);
            load.Start();

            // This runtime prints nothing for an uncaught exception, and the load thread would keep the process alive.
            try
            {
                for (int mode = 0; mode < LoadNames.Length; mode++)
                {
                    SetLoad(mode);
                    CheckBridge();
                }

                SetLoad(0);
                CheckOverflow();
                CheckArguments();
                CheckClient();
                CheckSelfSend();
                Serve();
            }
            catch (Exception e)
            {
                QnxException qnx = e as QnxException;
                Report("uncaught", false, e.GetType().Name + " " + e.Message
                    + (qnx == null ? "" : " errno=" + qnx.Errno.ToString()));
            }

            _stop = true;
            load.Join();
            IpcStats stats = IpcDiagnostics.GetStats();
            Report("priority_restored", stats.RuntimePriority == stats.BasePriority,
                "runtime=" + stats.RuntimePriority.ToString() + " base=" + stats.BasePriority.ToString()
                + " boosts=" + stats.Boosts.ToString());
            Debug.WriteLine("[IPC] stats posted=" + stats.Posted.ToString() + " delivered=" + stats.Delivered.ToString()
                + " dropped=" + stats.Dropped.ToString() + " messages=" + stats.Messages.ToString());
            Debug.WriteLine("[IPC] summary pass=" + _pass.ToString() + " fail=" + _fail.ToString());
        }

        // Step 1: the native test poster queues pulses directly; the handler measures post-to-handler lateness (M1).
        private static void CheckBridge()
        {
            using (Channel channel = Channel.Create())
            {
                _received = 0;
                _expected = 0;
                _ordered = true;
                channel.PulseReceived += OnBridgePulse;
                channel.Start();
                IpcDiagnostics.PostTestPulses(channel, CodeBridge, BridgeCount, BridgeIntervalUs);
                WaitFor(BridgeCount, 30000);
                Report("bridge_" + LoadNames[_load], _received == BridgeCount && _ordered,
                    "received=" + _received.ToString() + " ordered=" + (_ordered ? "1" : "0"));
                Measure("M1", _lateness, _received);
            }
        }

        private static void OnBridgePulse(Channel channel, Pulse pulse)
        {
            long now = IpcDiagnostics.NowNanoseconds;
            if (pulse.Code != CodeBridge || pulse.Value != _expected)
            {
                _ordered = false;
            }

            _expected = pulse.Value + 1;
            if (_received < _lateness.Length)
            {
                _lateness[_received] = now - pulse.ReceivedNanoseconds;
            }

            _received++;
        }

        // A handler that stalls lets the native queue fill: the oldest pulses are dropped and counted, never reordered.
        private static void CheckOverflow()
        {
            using (Channel channel = Channel.Create())
            {
                _received = 0;
                _expected = 0;
                _ordered = true;
                _slowFirst = 1;
                channel.PulseReceived += OnSlowPulse;
                channel.Start();
                IpcStats before = IpcDiagnostics.GetStats();
                IpcDiagnostics.PostTestPulses(channel, CodeBridge, OverflowCount, 0);
                long dropped = 0;
                for (int waited = 0; waited < 10000; waited += 10)
                {
                    dropped = IpcDiagnostics.GetStats().Dropped - before.Dropped;
                    if (_received + dropped >= OverflowCount)
                    {
                        break;
                    }

                    Thread.Sleep(10);
                }

                Report("overflow", _ordered && dropped > 0 && _received + dropped == OverflowCount,
                    "received=" + _received.ToString() + " dropped=" + dropped.ToString() + " ordered="
                    + (_ordered ? "1" : "0"));
            }
        }

        private static void OnSlowPulse(Channel channel, Pulse pulse)
        {
            if (_slowFirst != 0)
            {
                _slowFirst = 0;
                Thread.Sleep(200);
            }

            // Drops leave gaps, but values only ever increase.
            if (pulse.Value < _expected)
            {
                _ordered = false;
            }

            _expected = pulse.Value + 1;
            _received++;
        }

        // The managed API's argument and state checks, against an in-process channel; none of the failing calls reach
        // the kernel.
        private static void CheckArguments()
        {
            Expect("args_create_empty", Throws(() => Channel.Create("")), "ArgumentException");
            Expect("args_create_slash", Throws(() => Channel.Create("/x")), "ArgumentException");

            Channel started = Channel.Create();
            started.Start();
            Expect("args_start_twice", Throws(() => started.Start()), "InvalidOperationException");
            started.Dispose();
            Channel unstarted = Channel.Create();
            unstarted.Dispose();
            Expect("args_start_disposed", Throws(() => unstarted.Start()), "InvalidOperationException");
            Expect("args_dispose_twice", Throws(() => unstarted.Dispose()), "none");

            Expect("args_open_null", Throws(() => Connection.Open(null)), "ArgumentNullException");

            using (Channel channel = Channel.Create("qflat-ipc-args"))
            using (Connection connection = Connection.Open("qflat-ipc-args"))
            {
                channel.MessageReceived += OnArgsMessage;
                channel.Start();
                byte[] message = Message(TypeEcho, 16);
                byte[] reply = new byte[16];
                Expect("args_send_null", Throws(() => connection.Send(null, reply)), "ArgumentNullException");
                Expect("args_send_negative_length", Throws(() => connection.Send(message, -1, reply)),
                    "ArgumentOutOfRangeException");
                Expect("args_send_long_length", Throws(() => connection.Send(message, message.Length + 1, reply)),
                    "ArgumentOutOfRangeException");
                Expect("args_pulse_code_negative", Throws(() => connection.SendPulse(-1, 0)),
                    "ArgumentOutOfRangeException");
                Expect("args_pulse_code_128", Throws(() => connection.SendPulse(128, 0)), "ArgumentOutOfRangeException");
                Expect("args_pulse_priority_low", Throws(() => connection.SendPulse(0, 0, -2)),
                    "ArgumentOutOfRangeException");
                Expect("args_pulse_priority_high", Throws(() => connection.SendPulse(0, 0, 256)),
                    "ArgumentOutOfRangeException");

                int status = connection.Send(message, null);
                Report("args_send_null_reply", status == 0, "status=" + status.ToString());

                _replyNegativeStatus = "not_run";
                _replyLongLength = "not_run";
                _errorZero = "not_run";
                _replyValid = "not_run";
                _replyTwice = "not_run";
                status = connection.Send(Message(TypeArgs, 8), new byte[8]);
                Report("args_reply_status", status == 0, "status=" + status.ToString());
                Expect("args_reply_negative_status", _replyNegativeStatus, "ArgumentOutOfRangeException");
                Expect("args_reply_long_length", _replyLongLength, "ArgumentOutOfRangeException");
                Expect("args_error_zero", _errorZero, "ArgumentOutOfRangeException");
                Report("args_reply_valid", _replyValid == "1", "delivered=" + _replyValid);
                Expect("args_reply_twice", _replyTwice, "InvalidOperationException");

                Expect("args_post_null", Throws(() => IpcDiagnostics.PostTestPulses(null, 0, 1, 0)),
                    "ArgumentNullException");
                Expect("args_post_count", Throws(() => IpcDiagnostics.PostTestPulses(channel, 0, -1, 0)),
                    "ArgumentOutOfRangeException");
                Expect("args_post_interval", Throws(() => IpcDiagnostics.PostTestPulses(channel, 0, 1, -1)),
                    "ArgumentOutOfRangeException");

                connection.Dispose();
                Expect("args_send_disposed", Throws(() => connection.Send(message, reply)), "ObjectDisposedException");
                Expect("args_pulse_disposed", Throws(() => connection.SendPulse(0, 0)), "ObjectDisposedException");
                Expect("args_connection_dispose_twice", Throws(() => connection.Dispose()), "none");
            }
        }

        private static void OnArgsMessage(Channel channel, ReceivedMessage message)
        {
            byte[] data = message.Data;
            int type = data.Length >= 2 ? data[0] | (data[1] << 8) : 0;
            if (type == TypeEcho)
            {
                message.Reply(data);
            }
            else if (type == TypeArgs)
            {
                // The failed calls must not complete the message: the valid Reply after them still reaches the sender.
                _replyNegativeStatus = Throws(() => message.Reply(-1, data, 0));
                _replyLongLength = Throws(() => message.Reply(0, data, data.Length + 1));
                _errorZero = Throws(() => message.Error(0));
                _replyValid = message.Reply(data) ? "1" : "0";
                _replyTwice = Throws(() => message.Reply(data));
            }
            else
            {
                message.Error(89);
            }
        }

        // The type name of the exception that body throws, or "none".
        private static string Throws(Body body)
        {
            try
            {
                body();
                return "none";
            }
            catch (Exception e)
            {
                return e.GetType().Name;
            }
        }

        private static void Expect(string name, string thrown, string expected) =>
            Report(name, thrown == expected, "threw=" + thrown + " expected=" + expected);

        // Step 4: C# client to the C server (started before this runtime), under each load (M3 C#->C); a slow reply must
        // not stop other managed threads; a missing name fails with ENOENT.
        private static void CheckClient()
        {
            using (Connection connection = Connection.Open("qflat-ipc-c"))
            {
                for (int mode = 0; mode < LoadNames.Length; mode++)
                {
                    SetLoad(mode);
                    EchoRounds(connection, "cs-c", SendCount);
                }

                SetLoad(0);
                int ticks = 0;
                bool ticking = true;
                Thread ticker = new Thread(() =>
                {
                    while (ticking)
                    {
                        ticks++;
                        Thread.Sleep(10);
                    }
                });
                ticker.Start();
                Thread.Sleep(20);
                int before = ticks;
                byte[] slow = Message(TypeSlow, 8);
                byte[] reply = new byte[8];
                long start = IpcDiagnostics.NowNanoseconds;
                int status = connection.Send(slow, reply);
                long ms = (IpcDiagnostics.NowNanoseconds - start) / 1000000;
                int during = ticks - before;
                ticking = false;
                ticker.Join();
                Report("send_nonblocking", status == 0 && ms >= 190 && during >= 10,
                    "status=" + status.ToString() + " ms=" + ms.ToString() + " ticks=" + during.ToString());
            }

            int errno = 0;
            try
            {
                Connection.Open("qflat-ipc-missing").Dispose();
            }
            catch (QnxException e)
            {
                errno = e.Errno;
            }

            Report("open_missing", errno == 2, "errno=" + errno.ToString());
        }

        // A Send to a channel served by this same runtime: the worker blocks in MsgSend, the channel's managed thread
        // replies.
        private static void CheckSelfSend()
        {
            using (Channel channel = Channel.Create("qflat-ipc-self"))
            using (Connection connection = Connection.Open("qflat-ipc-self"))
            {
                channel.MessageReceived += OnMessage;
                channel.Start();
                EchoRounds(connection, "self", 200);

                // The same channel by process and channel id (ConnectAttach), not by name.
                using (Connection attached = Connection.Attach(channel.ProcessId, channel.ChannelId))
                {
                    EchoRounds(attached, "attach", 50);
                }
            }
        }

        private static void EchoRounds(Connection connection, string label, int count)
        {
            long[] rtt = new long[count];
            byte[] message = Message(TypeEcho, 64);
            byte[] reply = new byte[64];
            int good = 0;
            for (int i = 0; i < count; i++)
            {
                message[2] = (byte)i;
                long start = IpcDiagnostics.NowNanoseconds;
                int status = connection.Send(message, reply);
                rtt[i] = IpcDiagnostics.NowNanoseconds - start;
                if (status == 0 && reply[0] == message[0] && reply[1] == message[1] && reply[2] == message[2]
                    && reply[63] == message[63])
                {
                    good++;
                }
            }

            Report("echo_" + label + "_" + LoadNames[_load], good == count, "good=" + good.ToString());
            Measure("M3 path=" + label, rtt, count);
        }

        // Steps 2, 3 and 5: the external clients drive these channels until a DONE message.
        private static void Serve()
        {
            using (Channel closeChannel = Channel.Create("qflat-ipc-close"))
            using (Channel fixedChannel = Channel.Create("qflat-ipc-fixed", ChannelOptions.FixedPriority))
            using (Channel channel = Channel.Create("qflat-ipc"))
            {
                closeChannel.MessageReceived += OnCloseMessage;
                fixedChannel.MessageReceived += OnMessage;
                channel.MessageReceived += OnMessage;
                channel.PulseReceived += OnServerPulse;
                closeChannel.Start();
                fixedChannel.Start();
                channel.Start();
                Debug.WriteLine("[IPC] ready pid=" + channel.ProcessId.ToString() + " chid=" + channel.ChannelId.ToString());
                while (!_done)
                {
                    if (_closeHeld)
                    {
                        _closeHeld = false;
                        Thread.Sleep(50);
                        closeChannel.Dispose();
                    }

                    Thread.Sleep(10);
                }
            }

            SetLoad(0);
        }

        private static void OnServerPulse(Channel channel, Pulse pulse)
        {
            if (pulse.Code == CodeStamped)
            {
                // The client's value is CLOCK_MONOTONIC in microseconds, truncated to 32 bits.
                long nowUs = IpcDiagnostics.NowNanoseconds / 1000;
                long late = (nowUs - (uint)pulse.Value) & 0xFFFFFFFF;
                if (_pulses < _pulseLateness.Length)
                {
                    _pulseLateness[_pulses] = late * 1000;
                }

                _pulses++;
            }
            else if (pulse.Code == CodeEnd)
            {
                Report("pulses_" + LoadNames[_load], _pulses == pulse.Value,
                    "received=" + _pulses.ToString() + " sent=" + pulse.Value.ToString());
                Measure("M2", _pulseLateness, _pulses);
                _pulses = 0;
            }
            else if (pulse.Code == CodePriority)
            {
                // The client sends its own priority as the value: the pulse must arrive with it.
                Report("pulse_priority", pulse.Priority == pulse.Value,
                    "priority=" + pulse.Priority.ToString() + " sent=" + pulse.Value.ToString());
            }
        }

        // Never replies: Serve disposes the channel while the sender is still blocked, which must fail it with EBADF
        // (checked by the C client) and drop the sender's priority boost (checked by priority_restored).
        private static void OnCloseMessage(Channel channel, ReceivedMessage message)
        {
            _closeHeld = true;
        }

        private static void OnMessage(Channel channel, ReceivedMessage message)
        {
            byte[] data = message.Data;
            int type = data.Length >= 2 ? data[0] | (data[1] << 8) : 0;
            switch (type)
            {
                case TypeEcho:
                    message.Reply(data);
                    break;

                case TypeError:
                    message.Error(22);
                    break;

                case TypePriority:
                    // The runtime thread's priority now, and its base: the client checks one against the other.
                    IpcStats stats = IpcDiagnostics.GetStats();
                    message.Reply(new byte[] { (byte)stats.RuntimePriority, (byte)(stats.RuntimePriority >> 8),
                        (byte)stats.BasePriority, (byte)(stats.BasePriority >> 8) });
                    break;

                case TypeLoad:
                    SetLoad(data.Length > 2 ? data[2] : 0);
                    message.Reply(null);
                    break;

                case TypeThrow:
                    throw new InvalidOperationException();

                case TypeHold:
                    // Replied from another managed thread, later; false if the sender gave up meanwhile.
                    new Thread(() =>
                    {
                        Thread.Sleep(100);
                        bool delivered = message.Reply(data);
                        Debug.WriteLine("[IPC] hold replied delivered=" + (delivered ? "1" : "0"));
                    }).Start();
                    break;

                case TypeDone:
                    message.Reply(null);
                    _done = true;
                    break;

                default:
                    message.Error(89);
                    break;
            }
        }

        private static void SetLoad(int mode)
        {
            _load = mode < 0 || mode >= LoadNames.Length ? 0 : mode;
            Thread.Sleep(50);
        }

        // busy: computes without allocating; alloc: allocates (and keeps a window of) small arrays.
        private static void Load()
        {
            object[] window = new object[256];
            int next = 0;
            int x = 1;
            while (!_stop)
            {
                if (_load == 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                if (_load == 1)
                {
                    for (int i = 0; i < 10000; i++)
                    {
                        x = x * 1103515245 + 12345;
                    }
                }
                else
                {
                    for (int i = 0; i < 64; i++)
                    {
                        window[next] = new byte[64 + (x & 511)];
                        next = (next + 1) & 255;
                        x = x * 1103515245 + 12345;
                    }
                }
            }

            _sink = window[0];
            _sink = x;
        }

        private static void WaitFor(int count, int timeoutMs)
        {
            for (int waited = 0; _received < count && waited < timeoutMs; waited += 10)
            {
                Thread.Sleep(10);
            }
        }

        internal static byte[] Message(int type, int length)
        {
            byte[] message = new byte[length];
            message[0] = (byte)type;
            message[1] = (byte)(type >> 8);
            for (int i = 2; i < length; i++)
            {
                message[i] = (byte)(i * 7);
            }

            return message;
        }

        internal static void Measure(string name, long[] values, int count)
        {
            int n = count < values.Length ? count : values.Length;
            if (n == 0)
            {
                Debug.WriteLine("[IPC] measure name=" + name + " load=" + LoadNames[_load] + " n=0");
                return;
            }

            long[] sorted = new long[n];
            Array.Copy(values, sorted, n);
            Sort(sorted);
            Debug.WriteLine("[IPC] measure name=" + name + " load=" + LoadNames[_load] + " n=" + n.ToString()
                + " median_us=" + Micro(sorted[n / 2]) + " p99_us=" + Micro(sorted[(n * 99) / 100])
                + " max_us=" + Micro(sorted[n - 1]));
        }

        private static string Micro(long ns) => (ns / 1000).ToString() + "." + ((ns % 1000) / 100).ToString();

        // Shell sort: nanoFramework's mscorlib has no Array.Sort.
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

        internal static void Report(string name, bool pass, string details)
        {
            if (pass)
            {
                _pass++;
            }
            else
            {
                _fail++;
            }

            Debug.WriteLine("[IPC] check name=" + name + " pass=" + (pass ? "1" : "0") + " " + details + " at_ms="
                + ((IpcDiagnostics.NowNanoseconds - _start) / 1000000).ToString());
        }
    }
}
