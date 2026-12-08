// QClr.Qnx message-passing test for nanoCLR and Mono on QNX (QCLR docs/internal/agent/tasks/0005 and 0006).
// Runs under nanoCLR, built against nanoFramework's mscorlib and QClr.Qnx, or (QCLR_MONO) under Mono, built against
// .NET 10 and src/QClr.Qnx.Mono, by tools/nf_qnx_ipc_test.py. That tool also runs the C client and server
// (tools/qnx-ipc/qnx_ipc_client.c) and the C# peers (IpcPeer.cs, on either runtime) against it, and reads:
//   [IPC] check name=<check> pass=<0|1> <details>
//   [IPC] measure name=<M1|M2|M3> load=<idle|busy|alloc> n=<n> median_us=<x> p99_us=<x> max_us=<x>
//   [IPC] summary pass=<n> fail=<n>
// Order: bridge (step 1, all loads), C# client to the C server (step 4), a self-send, the lifecycle checks (in-process
// "qclr-ipc-x*" channels), then the named server channels "qclr-ipc" and "qclr-ipc-fixed" serve the external
// clients (steps 2, 3, 5) until a DONE message.

using System;
using System.Diagnostics;
using System.Threading;
using QClr.Qnx;

namespace QClrIpcTest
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

        // CheckLifecycle only: echoed from another managed thread, LateReplyMs after receipt.
        private const int TypeLate = 0x1101;

        private const int CodeBridge = 1;
        private const int CodeStamped = 2;
        private const int CodeEnd = 3;
        private const int CodePriority = 4;
        private const int CodeHeld = 5;

        private const int BridgeCount = 1000;
        private const int BridgeIntervalUs = 1000;
        private const int OverflowCount = 3000;
        private const int SendCount = 1000;
        private const int LateReplyMs = 150;
        private const int ConcurrentThreads = 4;
        private const int ConcurrentRounds = 100;

        private static readonly string[] LoadNames = { "idle", "busy", "alloc" };

        // The rule the TypePriority reply reports: 0, nanoCLR's runtime thread runs at max(sender, base); 1, Mono's
        // handler thread at the sender's priority.
#if QCLR_MONO
        private const byte PriorityRule = 1;
#else
        private const byte PriorityRule = 0;
#endif

        // nanoCLR runs every managed thread on one OS thread: plain fields. Mono's threads are real: the flags that
        // cross threads are volatile there, and Report locks.
        private static long _start;
#if QCLR_MONO
        private static volatile int _load;
        private static volatile bool _stop;
#else
        private static int _load;
        private static bool _stop;
#endif
        private static object _sink;
        private static readonly object _reportLock = new object();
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
#if QCLR_MONO
        private static volatile bool _done;
        private static volatile bool _closeHeld;
#else
        private static bool _done;
        private static bool _closeHeld;
#endif

        // ReceivedMessage checks, recorded by OnArgsMessage on the channel's thread.
        private static string _replyNegativeStatus;
        private static string _replyLongLength;
        private static string _errorZero;
        private static string _replyValid;
        private static string _replyTwice;

        // CheckLifecycle: a helper thread's Send. _sending is read before the Join; the rest only after it.
#if QCLR_MONO
        private static volatile bool _sending;

        // The held_pulse_open check: written by the channel's and an opener's threads, polled here.
        private static volatile int _heldPulse;
        private static volatile bool _heldOpened;

        // held_order: appended to by the channel's thread only.
        private static volatile string _order;
#else
        private static bool _sending;
        private static int _heldPulse;
        private static bool _heldOpened;
        private static string _order;
#endif
        private static int _helperStatus;
        private static string _helperThrew;
        private static int _helperErrno;
        private static long _helperMs;
        private static bool _helperEcho;
        private static int[] _concurrentGood;
        private static string[] _concurrentThrew;

        // The calling thread's priority in CheckDiagnostics, before any message: the base CheckInheritance expects back.
        // nanoCLR's runtime thread and Mono's channel threads (started by the main thread) begin at it.
        private static int _basePriority;

        private delegate void Body();

        public static void Main()
        {
            _start = IpcDiagnostics.NowNanoseconds;
            Print("[IPC] start");
            Thread load = new Thread(Load);
            load.Start();

            // This runtime prints nothing for an uncaught exception, and the load thread would keep the process alive.
            try
            {
#if !QCLR_MONO
                // nanoCLR's native pulse queue (IpcDiagnostics.PostTestPulses); Mono has none.
                for (int mode = 0; mode < LoadNames.Length; mode++)
                {
                    SetLoad(mode);
                    CheckBridge();
                }

                SetLoad(0);
                CheckOverflow();
#endif
                CheckArguments();
                CheckClient();
                CheckSelfSend();
                CheckLifecycle();
                CheckDiagnostics();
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
#if !QCLR_MONO
            // The runtime thread's boost; Mono's are per handler thread, set by the kernel.
            Report("priority_restored", stats.RuntimePriority == stats.BasePriority,
                "runtime=" + stats.RuntimePriority.ToString() + " base=" + stats.BasePriority.ToString()
                + " boosts=" + stats.Boosts.ToString());
#endif
            Print("[IPC] stats posted=" + stats.Posted.ToString() + " delivered=" + stats.Delivered.ToString()
                + " dropped=" + stats.Dropped.ToString() + " messages=" + stats.Messages.ToString());
            Print("[IPC] summary pass=" + _pass.ToString() + " fail=" + _fail.ToString());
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

            using (Channel channel = Channel.Create("qclr-ipc-args"))
            using (Connection connection = Connection.Open("qclr-ipc-args"))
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
            using (Connection connection = Connection.Open("qclr-ipc-c"))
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
                Connection.Open("qclr-ipc-missing").Dispose();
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
            using (Channel channel = Channel.Create("qclr-ipc-self"))
            using (Connection connection = Connection.Open("qclr-ipc-self"))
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

        // Channel and connection lifecycles the two runtimes implement differently (nanoCLR: native receive and send
        // threads; Mono: the channel's managed thread receives, the caller sends) but must expose identically.
        private static void CheckLifecycle()
        {
            // A message sent before Start waits for it, then reaches the handler.
            using (Channel channel = Channel.Create("qclr-ipc-x-early"))
            using (Connection connection = Connection.Open("qclr-ipc-x-early"))
            {
                channel.MessageReceived += OnMessage;
                Thread helper = SendFromHelper(connection, Message(TypeEcho, 32));
                Thread.Sleep(100);
                channel.Start();
                bool joined = helper.Join(2000);
                Report("early_message", joined && _helperThrew == "none" && _helperStatus == 0 && _helperEcho
                    && _helperMs >= 90, HelperDetails(joined));
            }

            // A pulse held before Start must not stop the channel answering name_open (Mono's receive thread keeps
            // receiving), and arrives once it starts.
            using (Channel channel = Channel.Create("qclr-ipc-x-held"))
            using (Connection first = Connection.Open("qclr-ipc-x-held"))
            {
                _heldPulse = -1;
                _heldOpened = false;
                channel.PulseReceived += OnHeldPulse;
                first.SendPulse(CodeHeld, 4242);
                Thread.Sleep(20);
                Thread opener = new Thread(() =>
                {
                    try
                    {
                        Connection.Open("qclr-ipc-x-held").Dispose();
                        _heldOpened = true;
                    }
                    catch (Exception)
                    {
                        // Reported as opened=0.
                    }
                });
                opener.Start();
                bool joined = opener.Join(2000);
                channel.Start();
                for (int waited = 0; _heldPulse == -1 && waited < 1000; waited += 10)
                {
                    Thread.Sleep(10);
                }

                Report("held_pulse_open", joined && _heldOpened && _heldPulse == 4242, "joined=" + (joined ? "1" : "0")
                    + " opened=" + (_heldOpened ? "1" : "0") + " value=" + _heldPulse.ToString());
                opener.Join(2000);
            }

            // Pulses and a message held before Start go out in arrival order after it, ahead of a later pulse.
            using (Channel channel = Channel.Create("qclr-ipc-x-order"))
            using (Connection connection = Connection.Open("qclr-ipc-x-order"))
            {
                _order = "";
                channel.PulseReceived += OnOrderPulse;
                channel.MessageReceived += OnOrderMessage;
                connection.SendPulse(CodeHeld, 1);
                Thread.Sleep(20);
                Thread helper = SendFromHelper(connection, Message(TypeEcho, 16));
                Thread.Sleep(20);
                connection.SendPulse(CodeHeld, 2);
                Thread.Sleep(20);
                channel.Start();
                bool joined = helper.Join(2000);
                connection.SendPulse(CodeHeld, 3);
                const string Expected = "p1,m,p2,p3,";
                for (int waited = 0; _order.Length < Expected.Length && waited < 1000; waited += 10)
                {
                    Thread.Sleep(10);
                }

                Report("held_order", joined && _helperThrew == "none" && _helperEcho && _order == Expected,
                    "order=" + _order + " " + HelperDetails(joined));
            }

            // Disposing a channel that never started fails the waiting sender with EBADF.
            using (Channel channel = Channel.Create("qclr-ipc-x-unstarted"))
            using (Connection connection = Connection.Open("qclr-ipc-x-unstarted"))
            {
                channel.MessageReceived += OnMessage;
                Thread helper = SendFromHelper(connection, Message(TypeEcho, 32));
                Thread.Sleep(100);
                channel.Dispose();
                bool joined = helper.Join(2000);
                Report("dispose_unstarted", joined && _helperThrew == "QnxException" && _helperErrno == 9,
                    HelperDetails(joined));
            }

            // Dispose returns at once; the send in progress still completes, and later sends fail.
            using (Channel channel = Channel.Create("qclr-ipc-x-late"))
            using (Connection connection = Connection.Open("qclr-ipc-x-late"))
            {
                channel.MessageReceived += OnLateMessage;
                channel.Start();
                byte[] message = Message(TypeLate, 32);
                Thread helper = SendFromHelper(connection, message);
                Thread.Sleep(50);
                long start = IpcDiagnostics.NowNanoseconds;
                connection.Dispose();
                long disposeMs = (IpcDiagnostics.NowNanoseconds - start) / 1000000;
                bool joined = helper.Join(2000);
                string later = Throws(() => connection.Send(message, new byte[32]));
                Report("disconnect_during_send", joined && disposeMs < 50 && _helperThrew == "none"
                    && _helperStatus == 0 && _helperEcho && later == "ObjectDisposedException",
                    HelperDetails(joined) + " dispose_ms=" + disposeMs.ToString() + " later=" + later);
            }

            // Overlapping sends on one connection each get their own reply.
            using (Channel channel = Channel.Create("qclr-ipc-x-many"))
            using (Connection connection = Connection.Open("qclr-ipc-x-many"))
            {
                channel.MessageReceived += OnMessage;
                channel.Start();
                _concurrentGood = new int[ConcurrentThreads];
                _concurrentThrew = new string[ConcurrentThreads];
                Thread[] senders = new Thread[ConcurrentThreads];
                for (int t = 0; t < senders.Length; t++)
                {
                    int index = t;
                    senders[t] = new Thread(() => ConcurrentSends(connection, index));
                }

                long start = IpcDiagnostics.NowNanoseconds;
                for (int t = 0; t < senders.Length; t++)
                {
                    senders[t].Start();
                }

                bool joined = true;
                for (int t = 0; t < senders.Length; t++)
                {
                    joined = senders[t].Join(5000) && joined;
                }

                long ms = (IpcDiagnostics.NowNanoseconds - start) / 1000000;
                int good = 0;
                string threw = "none";
                for (int t = 0; t < senders.Length; t++)
                {
                    good += _concurrentGood[t];
                    if (_concurrentThrew[t] != "none")
                    {
                        threw = _concurrentThrew[t];
                    }
                }

                Report("concurrent_sends", joined && good == ConcurrentThreads * ConcurrentRounds && threw == "none",
                    "good=" + good.ToString() + " of=" + (ConcurrentThreads * ConcurrentRounds).ToString() + " threw="
                    + threw + " joined=" + (joined ? "1" : "0") + " ms=" + ms.ToString());
            }
        }

        private static void OnOrderPulse(Channel channel, Pulse pulse)
        {
            if (pulse.Code == CodeHeld)
            {
                _order = _order + "p" + pulse.Value.ToString() + ",";
            }
        }

        private static void OnOrderMessage(Channel channel, ReceivedMessage message)
        {
            _order = _order + "m,";
            message.Reply(message.Data);
        }

        private static void OnHeldPulse(Channel channel, Pulse pulse)
        {
            if (pulse.Code == CodeHeld)
            {
                _heldPulse = pulse.Value;
            }
        }

        // Sends message from a new thread into the _helper fields; returns once that thread is about to call Send.
        private static Thread SendFromHelper(Connection connection, byte[] message)
        {
            _sending = false;
            _helperStatus = -1;
            _helperThrew = "none";
            _helperErrno = 0;
            _helperMs = -1;
            _helperEcho = false;
            Thread helper = new Thread(() =>
            {
                byte[] reply = new byte[message.Length];
                _sending = true;
                long start = IpcDiagnostics.NowNanoseconds;
                try
                {
                    _helperStatus = connection.Send(message, reply);
                    _helperEcho = Same(message, reply);
                }
                catch (Exception e)
                {
                    QnxException qnx = e as QnxException;
                    _helperThrew = e.GetType().Name;
                    _helperErrno = qnx == null ? 0 : qnx.Errno;
                }

                _helperMs = (IpcDiagnostics.NowNanoseconds - start) / 1000000;
            });
            helper.Start();
            for (int waited = 0; !_sending && waited < 1000; waited++)
            {
                Thread.Sleep(1);
            }

            return helper;
        }

        private static string HelperDetails(bool joined) =>
            "joined=" + (joined ? "1" : "0") + " status=" + _helperStatus.ToString() + " echo=" + (_helperEcho ? "1" : "0")
            + " threw=" + _helperThrew + " errno=" + _helperErrno.ToString() + " ms=" + _helperMs.ToString();

        // One of CheckLifecycle's concurrent senders: byte 2 marks the thread, byte 3 the round.
        private static void ConcurrentSends(Connection connection, int index)
        {
            byte[] message = Message(TypeEcho, 32);
            byte[] reply = new byte[32];
            byte marker = (byte)(0xA0 + index);
            message[2] = marker;
            int good = 0;
            try
            {
                for (int i = 0; i < ConcurrentRounds; i++)
                {
                    message[3] = (byte)i;
                    reply[2] = 0;
                    reply[3] = 0;
                    int status = connection.Send(message, reply);
                    if (status == 0 && reply[2] == marker && reply[3] == (byte)i && Same(message, reply))
                    {
                        good++;
                    }
                }

                _concurrentThrew[index] = "none";
            }
            catch (Exception e)
            {
                _concurrentThrew[index] = e.GetType().Name;
            }

            _concurrentGood[index] = good;
        }

        // Echoes from another managed thread, LateReplyMs later.
        private static void OnLateMessage(Channel channel, ReceivedMessage message)
        {
            new Thread(() =>
            {
                Thread.Sleep(LateReplyMs);
                try
                {
                    message.Reply(message.Data);
                }
                catch (Exception e)
                {
                    Print("[IPC] late reply threw " + e.GetType().Name);
                }
            }).Start();
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }

            return true;
        }

        // Steps 2, 3 and 5: the external clients drive these channels until a DONE message.
        private static void Serve()
        {
            using (Channel closeChannel = Channel.Create("qclr-ipc-close"))
            using (Channel fixedChannel = Channel.Create("qclr-ipc-fixed", ChannelOptions.FixedPriority))
            using (Channel channel = Channel.Create("qclr-ipc"))
            {
                closeChannel.MessageReceived += OnCloseMessage;
                fixedChannel.MessageReceived += OnMessage;
                channel.MessageReceived += OnMessage;
                channel.PulseReceived += OnServerPulse;
                closeChannel.Start();
                fixedChannel.Start();
                channel.Start();
                Print("[IPC] ready pid=" + channel.ProcessId.ToString() + " chid=" + channel.ChannelId.ToString());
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

        // RealTimeDiagnostics (task 0016 step 3): a snapshot's basic invariants, the calling thread's CPU time across a
        // busy wait and (nanoCLR) the runtime's named native threads.
        private static void CheckDiagnostics()
        {
            ProcessSnapshot first = CaptureOrReport("rtdiag_snapshot");
            if (first == null)
            {
                return;
            }

            Print("[IPC] rtdiag " + first.ToString() + " private_bytes=" + first.PrivateMemoryBytes.ToString()
                + " calling=" + first.CallingThreadId.ToString());
            for (int i = 0; i < first.Threads.Length; i++)
            {
                Print("[IPC] rtdiag thread " + first.Threads[i].ToString() + " base=" + first.Threads[i].BasePriority
                    .ToString() + " state=" + ((int)first.Threads[i].State).ToString() + " policy="
                    + ((int)first.Threads[i].Policy).ToString() + " start_ns=" + first.Threads[i].StartNanoseconds
                    .ToString());
            }

            ThreadSnapshot calling = FindThread(first, first.CallingThreadId);
            _basePriority = calling == null ? 0 : calling.Priority;
            bool prioritiesValid = true;
            bool cpuValid = true;
            bool policiesValid = true;
            bool distinct = true;
            for (int i = 0; i < first.Threads.Length; i++)
            {
                ThreadSnapshot t = first.Threads[i];
                prioritiesValid = prioritiesValid && t.Priority >= 1 && t.Priority <= 255 && t.BasePriority >= 1
                    && t.BasePriority <= 255;
                cpuValid = cpuValid && t.CpuNanoseconds >= 0;
                policiesValid = policiesValid && (int)t.Policy >= (int)QnxSchedulingPolicy.Fifo
                    && (int)t.Policy <= (int)QnxSchedulingPolicy.Sporadic;
                for (int j = 0; j < i; j++)
                {
                    distinct = distinct && first.Threads[j].Id != t.Id;
                }
            }

            long timestampNow = IpcDiagnostics.NowNanoseconds;
            Report("rtdiag_snapshot", first.ProcessId > 0 && first.ClockPeriodNanoseconds > 0
                && first.ClockPeriodNanoseconds <= 10000000 && first.Threads.Length > 0 && calling != null
                && calling.CpuNanoseconds > 0 && prioritiesValid && cpuValid
                && policiesValid && distinct && first.UserNanoseconds + first.SystemNanoseconds > 0
                && first.TimestampNanoseconds > 0 && first.TimestampNanoseconds <= timestampNow,
                "pid=" + first.ProcessId.ToString() + " clock_ns=" + first.ClockPeriodNanoseconds.ToString() + " threads="
                + first.Threads.Length.ToString() + " calling=" + first.CallingThreadId.ToString() + " calling_found="
                + (calling == null ? "0" : "1") + " calling_state=" + (calling == null ? "-" : ((int)calling.State)
                .ToString()) + " calling_cpu_ns=" + (calling == null ? "-" : calling.CpuNanoseconds.ToString())
                + " user_ns=" + first.UserNanoseconds.ToString() + " system_ns=" + first.SystemNanoseconds.ToString()
                + " priorities=" + (prioritiesValid ? "1" : "0") + " cpu=" + (cpuValid ? "1" : "0") + " policies="
                + (policiesValid ? "1" : "0") + " distinct=" + (distinct ? "1" : "0") + " timestamp_ns="
                + first.TimestampNanoseconds.ToString());
            // The calling thread waits for procnto while its own status is read.
            Report("rtdiag_calling_state", calling != null && calling.State == QnxThreadState.Reply,
                "state=" + (calling == null ? "-" : calling.State.ToString()) + " expected="
                + QnxThreadState.Reply.ToString());

            // CPU time: 50 ms of spinning on the calling thread must show in its CpuNanoseconds.
            ProcessSnapshot before = RealTimeDiagnostics.Capture();
            long end = IpcDiagnostics.NowNanoseconds + 50000000;
            int x = 1;
            while (IpcDiagnostics.NowNanoseconds < end)
            {
                x = x * 1103515245 + 12345;
            }

            _sink = x;
            ProcessSnapshot after = RealTimeDiagnostics.Capture();
            ThreadSnapshot b = FindThread(before, before.CallingThreadId);
            ThreadSnapshot a = FindThread(after, after.CallingThreadId);
            long grew = a == null || b == null ? -1 : a.CpuNanoseconds - b.CpuNanoseconds;
            Report("rtdiag_cpu", a != null && b != null && after.CallingThreadId == before.CallingThreadId
                && grew > 0 && after.TimestampNanoseconds > before.TimestampNanoseconds,
                "tid=" + after.CallingThreadId.ToString() + " grew_ns=" + grew.ToString() + " wall_ns="
                + (after.TimestampNanoseconds - before.TimestampNanoseconds).ToString() + " process_grew_ns="
                + (after.UserNanoseconds + after.SystemNanoseconds - before.UserNanoseconds - before.SystemNanoseconds)
                .ToString());

#if !QCLR_MONO
            // The runtime's own native threads (timer, IPC): reported, not checked.
            string names = "";
            int named = 0;
            for (int i = 0; i < after.Threads.Length; i++)
            {
                ThreadSnapshot t = after.Threads[i];
                if (t.Id != after.CallingThreadId && t.Name != null)
                {
                    names = names + (named == 0 ? "" : ",") + "'" + t.Name + "'";
                    named++;
                }
            }

            Print("[IPC] rtdiag names native_named=" + named.ToString() + " of=" + (after.Threads.Length - 1).ToString()
                + " names=" + names);
#endif
        }

        // Called from a handler for a message from a sender above _basePriority, after its reply: the thread running the
        // handler (nanoCLR: the runtime thread, boosted to max(sender, base); Mono: the channel's receive thread, given
        // the sender's priority by the kernel) ran at the sender's priority or above while handling, and (nanoCLR) is
        // back at the base after the reply; Mono's keeps it until it next receives.
        private static void CheckInheritance(ProcessSnapshot during, int sender)
        {
            ProcessSnapshot after = CaptureOrReport("rtdiag_restored");
            ThreadSnapshot t = FindThread(during, during.CallingThreadId);
            ThreadSnapshot a = after == null ? null : FindThread(after, during.CallingThreadId);
            string others = "";
            for (int i = 0; i < during.Threads.Length; i++)
            {
                if (during.Threads[i].Id != during.CallingThreadId)
                {
                    others = others + during.Threads[i].ToString() + " base=" + during.Threads[i].BasePriority
                        .ToString() + "; ";
                }
            }

            Print("[IPC] rtdiag during " + (t == null ? "-" : t.ToString() + " base=" + t.BasePriority.ToString())
                + " | others: " + others);
            // A message boost raises Priority and BasePriority alike; PriorityInherited is mutex inheritance only.
            Report("rtdiag_boost", t != null && t.Priority >= sender,
                "sender=" + sender.ToString() + " tid=" + during.CallingThreadId.ToString() + " priority="
                + (t == null ? "-" : t.Priority.ToString()) + " base_priority=" + (t == null ? "-" : t.BasePriority
                .ToString()) + " inherited=" + (t == null ? "-" : (t.PriorityInherited ? "1" : "0")) + " start_base="
                + _basePriority.ToString());
            if (after != null)
            {
                string details = "tid=" + during.CallingThreadId.ToString() + " priority=" + (a == null ? "-"
                    : a.Priority.ToString()) + " base_priority=" + (a == null ? "-" : a.BasePriority.ToString())
                    + " expected=" + _basePriority.ToString();
#if QCLR_MONO
                // The receive thread keeps the sender's priority until it next receives (QNX server behaviour).
                Print("[IPC] rtdiag info restored " + details);
#else
                // The runtime resets its thread's boost when the message completes.
                Report("rtdiag_restored", a != null && a.Priority == _basePriority && !a.PriorityInherited, details);
#endif
            }
        }

        // A snapshot, or null after a failed check named name.
        private static ProcessSnapshot CaptureOrReport(string name)
        {
            try
            {
                return RealTimeDiagnostics.Capture();
            }
            catch (Exception e)
            {
                QnxException qnx = e as QnxException;
                Report(name, false, "threw=" + e.GetType().Name + (qnx == null ? "" : " errno=" + qnx.Errno.ToString()));
                return null;
            }
        }

        private static ThreadSnapshot FindThread(ProcessSnapshot snapshot, int tid)
        {
            for (int i = 0; i < snapshot.Threads.Length; i++)
            {
                if (snapshot.Threads[i].Id == tid)
                {
                    return snapshot.Threads[i];
                }
            }

            return null;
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
                    // The priority now, the base and the rule: the client checks the first against the others. nanoCLR:
                    // the runtime thread's; Mono: this handler thread's.
                    IpcStats stats = IpcDiagnostics.GetStats();
                    ProcessSnapshot during = channel.Name == "qclr-ipc" && message.Priority > _basePriority
                        ? CaptureOrReport("rtdiag_inherit") : null;
                    message.Reply(new byte[] { (byte)stats.RuntimePriority, (byte)(stats.RuntimePriority >> 8),
                        (byte)stats.BasePriority, (byte)(stats.BasePriority >> 8), PriorityRule });
                    if (during != null)
                    {
                        CheckInheritance(during, message.Priority);
                    }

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
                        Print("[IPC] hold replied delivered=" + (delivered ? "1" : "0"));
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
                Print("[IPC] measure name=" + name + " load=" + LoadNames[_load] + " n=0");
                return;
            }

            long[] sorted = new long[n];
            Array.Copy(values, sorted, n);
            Sort(sorted);
            Print("[IPC] measure name=" + name + " load=" + LoadNames[_load] + " n=" + n.ToString()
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

        // Debug.WriteLine prints nothing on Mono without a debugger.
        private static void Print(string line)
        {
#if QCLR_MONO
            Console.WriteLine(line);
#else
            Debug.WriteLine(line);
#endif
        }

        internal static void Report(string name, bool pass, string details)
        {
            lock (_reportLock)
            {
                if (pass)
                {
                    _pass++;
                }
                else
                {
                    _fail++;
                }
            }

            Print("[IPC] check name=" + name + " pass=" + (pass ? "1" : "0") + " " + details + " at_ms="
                + ((IpcDiagnostics.NowNanoseconds - _start) / 1000000).ToString());
        }
    }
}
