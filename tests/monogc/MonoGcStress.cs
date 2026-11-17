// The GcStress latency probe (tests/gcstress/GcStress.cs) for full .NET runtimes (Mono/SGen on QNX), so that their
// GC can be compared with nanoCLR's: a highest-priority Timer thread sleeps 100 ms per sample and records how late it
// wakes, while a Hammer thread (default priority) churns a cache of random keys to byte arrays of 0-255 bytes.
// Configured by QFLAT_PROBE=MODE,KEY_SPACE,SAMPLES[,BURST_OPS,BURST_MS] (modes as in GcStress.cs: 0 spin, 1 flat,
// 2 linked, 3 timer only). At the end it checks the cache's integrity, to catch a GC freeing live objects. Built and
// run by tools/mono_gcbench.py.
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace QFlatGcStress
{
    public sealed class Entry
    {
        public Entry? Before;
        public Entry? After;
        public byte[]? Value;
        public int Key; // for the integrity check: an Entry freed and reused for another key fails it
    }

    public static class Program
    {
        private const int SleepMs = 100;
        private const int ChunkBits = 12;
        private const int ChunkMask = (1 << ChunkBits) - 1;

        private static int mode, keySpace, samples, burstOps, burstMs;
        private static long[] lateTicks = [];
        private static volatile bool done;
        private static Entry?[][] slots = [];
        private static Entry? head, tail;
        private static long operations;
        private static int live;

        public static int Main()
        {
            var cfg = (Environment.GetEnvironmentVariable("QFLAT_PROBE") ?? "2,140000,300").Split(',');
            int Arg(int i, int dflt) => i < cfg.Length ? int.Parse(cfg[i]) : dflt;
            (mode, keySpace, samples, burstOps, burstMs) = (Arg(0, 2), Arg(1, 140000), Arg(2, 300), Arg(3, 0), Arg(4, 0));
            lateTicks = new long[samples];
            slots = new Entry?[(keySpace >> ChunkBits) + 1][];
            for (int i = 0; i < slots.Length; i++)
                slots[i] = new Entry?[1 << ChunkBits];

            Console.WriteLine($"[STRESS] start mode={mode} key_space={keySpace} samples={samples} burst={burstOps},{burstMs}");
            var hammer = new Thread(Guard(Churn, "Hammer"));
            var timer = new Thread(Guard(Sample, "Timer")) { Priority = ThreadPriority.Highest };
            if (mode != 3)
                hammer.Start();
            timer.Start();
            timer.Join();
            done = true;
            if (mode != 3)
                hammer.Join();
            Report();
            return CheckIntegrity() ? 0 : 1;
        }

        private static byte Tag(int key) => (byte)(key * 31 + 7);

        // A GC that frees a live object (a missed write barrier, say) shows up here, even when the memory was
        // reused for another object of the same size: every entry must sit in the slot of its own key, its value
        // must carry that key's tag at both ends, and the cache, the list and the live count must agree.
        private static bool CheckIntegrity()
        {
            string? error = null;
            int inSlots = 0;
            for (int c = 0; c < slots.Length; c++)
                for (int i = 0; i < slots[c].Length; i++)
                    if (slots[c][i] is Entry e)
                    {
                        inSlots++;
                        int key = (c << ChunkBits) | i;
                        if (e.Key != key)
                            error ??= $"slot {key} holds the entry of key {e.Key}";
                        else if (e.Value is not { Length: <= 255 } v || (v.Length > 0 && (v[0] != Tag(key) || v[^1] != Tag(key))))
                            error ??= $"entry {key} has a bad value";
                    }
            if (inSlots != live)
                error ??= $"slots hold {inSlots}, live is {live}";
            if (mode == 2)
            {
                int inList = 0;
                Entry? last = null;
                for (Entry? e = head; e != null && error == null; last = e, e = e.After)
                {
                    inList++;
                    if (e.Before != last)
                        error = $"broken back link at list position {inList}";
                    else if (inList > live)
                        error = "list longer than live";
                    else if ((uint)e.Key >= (uint)keySpace || slots[e.Key >> ChunkBits][e.Key & ChunkMask] != e)
                        error = $"list entry {inList} (key {e.Key}) is not in its slot";
                }
                if (error == null && inList != live)
                    error = $"list holds {inList}, live is {live}";
                if (error == null && last != tail)
                    error = "the list's last entry is not the tail";
            }
            Console.WriteLine(error == null ? $"[STRESS] integrity ok entries={live}" : $"[STRESS] integrity FAILED: {error}");
            return error == null;
        }

        // An exception in either thread would otherwise end only that thread, and the run could still look complete.
        private static ThreadStart Guard(Action body, string name) => () =>
        {
            try { body(); }
            catch (Exception e) { Console.WriteLine($"[STRESS] ERROR in {name}: {e}"); Environment.Exit(1); }
        };

        private static void Sample()
        {
            long sleepTicks = SleepMs * Stopwatch.Frequency / 1000;
            // Mono compiles methods on first call: keep Sleep's JIT time out of sample 0.
            Thread.Sleep(1);
            for (int i = 0; i < samples; i++)
            {
                long start = Stopwatch.GetTimestamp();
                Thread.Sleep(SleepMs);
                lateTicks[i] = Stopwatch.GetTimestamp() - start - sleepTicks;
                if (i % 50 == 0)
                    Console.WriteLine($"[STRESS] progress i={i} late_us={Us(lateTicks[i])} live_entries={live}");
            }
        }

        private static void Churn()
        {
            uint x = 2463534242;
            while (!done)
            {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                operations++;
                if (burstOps > 0 && operations % burstOps == 0)
                    Thread.Sleep(burstMs);
                if (mode == 0)
                    continue;

                int key = (int)(x % (uint)keySpace);
                var chunk = slots[key >> ChunkBits];
                var e = chunk[key & ChunkMask];
                if (e != null)
                {
                    chunk[key & ChunkMask] = null;
                    Unlink(e);
                    live--;
                }
                else
                {
                    var value = new byte[(int)((x >> 8) & 255)];
                    if (value.Length > 0)
                        value[0] = value[^1] = Tag(key);
                    e = new Entry { Value = value, Key = key };
                    chunk[key & ChunkMask] = e;
                    Append(e);
                    live++;
                }
            }
        }

        private static void Append(Entry e)
        {
            if (mode != 2)
                return;
            e.Before = tail;
            if (tail == null)
                head = e;
            else
                tail.After = e;
            tail = e;
        }

        private static void Unlink(Entry e)
        {
            if (mode != 2)
                return;
            if (e.Before == null)
                head = e.After;
            else
                e.Before.After = e.After;
            if (e.After == null)
                tail = e.Before;
            else
                e.After.Before = e.Before;
            e.Before = null;
            e.After = null;
        }

        private static long Us(long ticks) => ticks * 1_000_000 / Stopwatch.Frequency;

        private static void Report()
        {
            var sorted = (long[])lateTicks.Clone();
            Array.Sort(sorted);
            int n = sorted.Length;
            int Over(long ms) => sorted.Count(t => Us(t) > ms * 1000);
            Console.WriteLine(
                $"[STRESS] summary mode={mode} samples={n} ops={operations} live_entries={live} " +
                $"min_us={Us(sorted[0])} median_us={Us(sorted[n / 2])} p99_us={Us(sorted[n * 99 / 100])} " +
                $"max_us={Us(sorted[n - 1])} over_1ms={Over(1)} over_10ms={Over(10)} over_50ms={Over(50)}");
            // On SGen, gen1 and gen2 both count major collections; GC.GetTotalPauseDuration is a stub (always 0).
            Console.WriteLine(
                $"[STRESS] gc gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)} " +
                $"heap_bytes={GC.GetTotalMemory(false)}");
        }
    }
}
