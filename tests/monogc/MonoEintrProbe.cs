// Checks that blocking calls survive GC stops on QNX. Boehm stops the world by signalling every thread, and QNX has no
// SA_RESTART, so a blocking call the signal interrupts must retry by itself. A Churn thread allocates so the GC runs
// constantly while one thread per check repeatedly makes a blocking call and verifies it:
// - sleep, event (WaitHandle.WaitOne), monitor (Monitor.Wait), join (Thread.Join on a parked thread), tryenter
//   (Monitor.TryEnter on a lock two other threads keep taking, so the waiter is woken often), poll (Socket.Poll on an
//   idle socket): a wait that times out is never early, nor more than LateLimitMs late (a wait that keeps restarting);
// - pipe, socket: a writer streams a known byte pattern with pauses, the reader must read it intact;
// - process: /bin/sh -c "exit 3" must report exit code 3.
// Configured by QFLAT_EINTR=SECONDS[,CHECKS] (default 20, all checks; CHECKS is a :-separated subset). Prints one
// [EINTR] line per check and exits 1 if any failed, or if the GC ran fewer than SECONDS times. Built and run by tools/mono_eintr.py. poll, pipe and socket need
// .NET's socket engine, which has no QNX event port yet.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace QFlatEintrProbe
{
    public static class Program
    {
        private const double EarlyToleranceMs = 0.02;
        // Catches a timed wait that keeps restarting, not ordinary lateness (SGen pauses reach ~90 ms on 2 vCPUs).
        private const double LateLimitMs = 1000;
        private static readonly int[] Durations = [1, 2, 3, 5];

        private static volatile bool done;

        private sealed class Result
        {
            public long Calls, Timeouts, Early, TooLate, Errors, Bytes;
            public double WorstEarlyMs, WorstLateMs;
            public string? FirstError;

            public void Error(string what)
            {
                Interlocked.Increment(ref Errors);
                Interlocked.CompareExchange(ref FirstError, what, null);
            }

            // A wait for ms that timed out after elapsedMs.
            public void TimedOut(int ms, double elapsedMs)
            {
                Timeouts++;
                if (elapsedMs < ms - EarlyToleranceMs)
                {
                    Early++;
                    WorstEarlyMs = Math.Max(WorstEarlyMs, ms - elapsedMs);
                }
                WorstLateMs = Math.Max(WorstLateMs, elapsedMs - ms);
                if (elapsedMs - ms > LateLimitMs)
                    TooLate++;
            }
        }

        public static int Main()
        {
            var cfg = (Environment.GetEnvironmentVariable("QFLAT_EINTR") ?? "20").Split(',');
            int seconds = int.Parse(cfg[0]);
            var all = new Dictionary<string, Action<Result>>
            {
                ["sleep"] = Sleep, ["event"] = Event, ["monitor"] = MonitorWait, ["join"] = Join,
                ["tryenter"] = TryEnter, ["poll"] = Poll,
                ["pipe"] = Pipe, ["socket"] = SocketStream, ["process"] = ProcessExit,
            };
            var names = cfg.Length > 1 ? cfg[1].Split(':') : all.Keys.ToArray();
            var unknown = names.Where(n => !all.ContainsKey(n)).ToArray();
            if (unknown.Length > 0 || names.Distinct().Count() != names.Length)
            {
                Console.WriteLine($"[EINTR] unknown or repeated check(s): {string.Join(" ", names)}");
                return 2;
            }

            var results = names.ToDictionary(n => n, _ => new Result());
            var churn = new Thread(Churn) { IsBackground = true, Name = "Churn" };
            churn.Start();
            var threads = names.Select(n => new Thread(() =>
            {
                try { all[n](results[n]); }
                catch (Exception e) { results[n].Error($"{e.GetType().Name}: {e.Message}"); }
            }) { IsBackground = true, Name = n }).ToArray();
            foreach (var t in threads) t.Start();
            Thread.Sleep(seconds * 1000);
            done = true;
            var hung = threads.Where(t => !t.Join(10000)).Select(t => t.Name).ToArray();

            bool ok = hung.Length == 0;
            foreach (var (n, r) in results)
            {
                bool pass = r.Calls > 0 && r.Early == 0 && r.TooLate == 0 && r.Errors == 0 && !hung.Contains(n);
                ok &= pass;
                Console.WriteLine($"[EINTR] {n} {(pass ? "ok" : "FAILED")} calls={r.Calls} timeouts={r.Timeouts} " +
                                  $"early={r.Early} worst_early_ms={r.WorstEarlyMs:0.000} too_late={r.TooLate} " +
                                  $"worst_late_ms={r.WorstLateMs:0.000} errors={r.Errors} bytes={r.Bytes}" +
                                  (hung.Contains(n) ? " HUNG" : "") +
                                  (r.FirstError is null ? "" : $" first_error=\"{r.FirstError}\""));
            }
            // Without collections nothing was tested: Churn must keep the GC running.
            int collections = GC.CollectionCount(0);
            bool gcRan = collections >= seconds;
            ok &= gcRan;
            Console.WriteLine($"[EINTR] gc collections={collections}{(gcRan ? "" : $" FAILED: fewer than {seconds}")}");
            Console.WriteLine($"[EINTR] summary {(ok ? "ok" : "FAILED")}");
            return ok ? 0 : 1;
        }

        // Keeps a ring of live byte arrays so that each collection has real marking work and runs often.
        private static void Churn()
        {
            var ring = new byte[20000][];
            var rng = new Random(1);
            for (long i = 0; !done; i++)
                ring[i % ring.Length] = new byte[rng.Next(256)];
        }

        // call(ms) waits for ms and returns whether it timed out; unless mayAcquire, it must always time out.
        private static void Timed(Result r, Func<int, bool> call, bool mayAcquire = false)
        {
            for (int i = 0; !done; i++)
            {
                int ms = Durations[i % Durations.Length];
                long start = Stopwatch.GetTimestamp();
                bool timedOut = call(ms);
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                r.Calls++;
                if (timedOut)
                    r.TimedOut(ms, elapsed);
                else if (!mayAcquire)
                    r.Error("a wait that nothing signals returned as signalled");
            }
        }

        private static void Sleep(Result r) => Timed(r, ms => { Thread.Sleep(ms); return true; });

        private static void Event(Result r)
        {
            using var ev = new ManualResetEvent(false);
            Timed(r, ms => !ev.WaitOne(ms));
        }

        private static void MonitorWait(Result r)
        {
            var o = new object();
            Timed(r, ms => { lock (o) return !Monitor.Wait(o, ms); });
        }

        private static void Join(Result r)
        {
            // Released only after the last Join, so no Join can see it end.
            using var release = new ManualResetEvent(false);
            var parked = new Thread(() => release.WaitOne()) { IsBackground = true };
            parked.Start();
            Timed(r, ms => !parked.Join(ms));
            release.Set();
        }

        // Two threads keep taking the lock for short spells, so every exit wakes the waiting TryEnter, which mostly
        // loses the race and waits again. The timed-out attempts must neither end early nor keep running.
        private static void TryEnter(Result r)
        {
            var o = new object();
            void Hold()
            {
                while (!done)
                    lock (o)
                    {
                        long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 3000;
                        while (Stopwatch.GetTimestamp() < until) { }
                    }
            }
            var holders = new[] { new Thread(Hold) { IsBackground = true }, new Thread(Hold) { IsBackground = true } };
            foreach (var h in holders) h.Start();
            Timed(r, ms =>
            {
                if (!Monitor.TryEnter(o, ms))
                    return true;
                Monitor.Exit(o);
                return false;
            }, mayAcquire: true);
            if (r.Timeouts == 0)
                r.Error("TryEnter never timed out, so its timeout path was not tested");
        }

        private static void Poll(Result r)
        {
            var (a, b, l) = Connected();
            using (a) using (b) using (l)
                Timed(r, ms => !a.Poll(ms * 1000, SelectMode.SelectRead));
        }

        private static (Socket, Socket, Socket) Connected()
        {
            var l = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            l.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            l.Listen(1);
            var c = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            c.Connect(l.LocalEndPoint!);
            return (c, l.Accept(), l);
        }

        private static byte Pattern(long i) => (byte)(i * 7 + (i >> 8));

        // The writer sends the pattern in random-sized chunks with short pauses so the reader often blocks in read().
        private static void Stream(Result r, Stream writer, Stream reader)
        {
            var w = new Thread(() =>
            {
                try
                {
                    var rng = new Random(2);
                    var buf = new byte[4096];
                    for (long pos = 0; !done;)
                    {
                        int n = rng.Next(1, buf.Length);
                        for (int i = 0; i < n; i++) buf[i] = Pattern(pos + i);
                        writer.Write(buf, 0, n);
                        pos += n;
                        if (rng.Next(4) == 0) Thread.Sleep(1);
                    }
                }
                catch (Exception e) { r.Error($"writer {e.GetType().Name}: {e.Message}"); }
                finally { writer.Dispose(); }
            }) { IsBackground = true };
            w.Start();
            var rbuf = new byte[8192];
            for (int n; (n = reader.Read(rbuf, 0, rbuf.Length)) > 0;)
            {
                r.Calls++;
                for (int i = 0; i < n; i++)
                    if (rbuf[i] != Pattern(r.Bytes + i))
                    {
                        r.Error($"byte {r.Bytes + i} corrupt");
                        return;
                    }
                r.Bytes += n;
            }
            w.Join();
        }

        private static void Pipe(Result r)
        {
            using var server = new AnonymousPipeServerStream(PipeDirection.Out);
            using var client = new AnonymousPipeClientStream(PipeDirection.In, server.ClientSafePipeHandle);
            Stream(r, server, client);
        }

        private static void SocketStream(Result r)
        {
            var (a, b, l) = Connected();
            using (l) using (var reader = new NetworkStream(b, ownsSocket: true))
                Stream(r, new NetworkStream(a, ownsSocket: true), reader);
        }

        private static void ProcessExit(Result r)
        {
            while (!done)
            {
                using var p = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "exit 3"]) { UseShellExecute = false })!;
                p.WaitForExit();
                r.Calls++;
                if (p.ExitCode != 3)
                    r.Error($"exit code {p.ExitCode}, expected 3");
            }
        }
    }
}
