// qflat's GC latency probe for nanoCLR, modelled on PTC's GCStress as described in the Perc white paper (rev. 1.2):
// a highest-priority Timer thread sleeps 100 ms per sample and records how late it wakes, while a normal-priority
// Hammer thread churns a cache of random keys to byte arrays of 0-255 bytes. Written from the paper's prose; no PTC
// code. Built and run by tools/nf_gcbench.py, which generates the Config class below for each probe shape:
//   Mode: 0 spin (no allocation: the scheduler baseline), 1 flat (entries not linked), 2 linked (entries also in an
//         insertion-order doubly linked list, as java.util.LinkedHashMap keeps them), 3 timer only (no Hammer).
//   KeySpace: cache slots (about half are live at steady state). Samples: timer samples, 100 ms each.
//   ProgressEvery: print a progress line every this many samples.
//   BurstOps, BurstSleepMs: the Hammer sleeps BurstSleepMs after every BurstOps operations, leaving the scheduler idle
//         gaps, as a control loop's telemetry work would (BurstOps 0: it never sleeps).
using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;

[assembly: AssemblyVersion("1.0.0.0")]

namespace QFlatGcStress
{
    public sealed class Entry
    {
        public Entry Before;
        public Entry After;
        public byte[] Value;
    }

    public static class Program
    {
        private const int SleepMs = 100;
        private const int ChunkBits = 12;
        private const int ChunkMask = (1 << ChunkBits) - 1;

        private static readonly long[] lateTicks = new long[Config.Samples];
        // Allocated up front: at the end, a fragmented heap may have no contiguous run for it, and the collection and
        // compaction that would follow take minutes on a large heap of small objects.
        private static readonly long[] sorted = new long[Config.Samples];
        // Not volatile: nanoFramework's mscorlib lacks IsVolatile, and the interpreter reads the field every time.
        private static bool done;
        private static Entry[][] slots;
        private static Entry head;
        private static Entry tail;
        private static long operations;
        private static int live;

        public static void Main()
        {
            slots = new Entry[(Config.KeySpace >> ChunkBits) + 1][];
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = new Entry[1 << ChunkBits];
            }

            Debug.WriteLine("[STRESS] start mode=" + Config.Mode.ToString() + " key_space=" + Config.KeySpace.ToString() +
                            " samples=" + Config.Samples.ToString());
            var hammer = new Thread(Hammer) { Priority = ThreadPriority.Normal };
            var timer = new Thread(Timer) { Priority = ThreadPriority.Highest };
            if (Config.Mode != 3)
            {
                hammer.Start();
            }
            timer.Start();
            timer.Join();
            done = true;
            if (Config.Mode != 3)
            {
                hammer.Join();
            }
            Report();
        }

        // An exception in either thread would otherwise end only that thread, and the run could still look complete.
        private static void Timer()
        {
            try
            {
                Sample();
            }
            catch (Exception e)
            {
                Debug.WriteLine("[STRESS] ERROR in Timer: " + e.Message);
            }
        }

        private static void Hammer()
        {
            try
            {
                Churn();
            }
            catch (Exception e)
            {
                Debug.WriteLine("[STRESS] ERROR in Hammer: " + e.Message);
            }
        }

        // Progress lines allocate on this thread, but between samples, so a collection they cause is not measured.
        private static void Sample()
        {
            for (int i = 0; i < Config.Samples; i++)
            {
                long start = DateTime.UtcNow.Ticks;
                Thread.Sleep(SleepMs);
                lateTicks[i] = DateTime.UtcNow.Ticks - start - SleepMs * TimeSpan.TicksPerMillisecond;
                if (i % Config.ProgressEvery == 0)
                {
                    Debug.WriteLine("[STRESS] progress i=" + i.ToString() + " late_us=" + (lateTicks[i] / 10).ToString() +
                                    " live_entries=" + live.ToString());
                }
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
                if (Config.BurstOps > 0 && operations % Config.BurstOps == 0)
                {
                    Thread.Sleep(Config.BurstSleepMs);
                }
                if (Config.Mode == 0)
                {
                    continue;
                }

                int key = (int)(x % (uint)Config.KeySpace);
                Entry[] chunk = slots[key >> ChunkBits];
                Entry e = chunk[key & ChunkMask];
                if (e != null)
                {
                    chunk[key & ChunkMask] = null;
                    Unlink(e);
                    live--;
                }
                else
                {
                    e = new Entry { Value = new byte[(int)((x >> 8) & 255)] };
                    chunk[key & ChunkMask] = e;
                    Append(e);
                    live++;
                }
            }
        }

        private static void Append(Entry e)
        {
            if (Config.Mode != 2)
            {
                return;
            }
            e.Before = tail;
            if (tail == null)
            {
                head = e;
            }
            else
            {
                tail.After = e;
            }
            tail = e;
        }

        private static void Unlink(Entry e)
        {
            if (Config.Mode != 2)
            {
                return;
            }
            if (e.Before == null)
            {
                head = e.After;
            }
            else
            {
                e.Before.After = e.After;
            }
            if (e.After == null)
            {
                tail = e.Before;
            }
            else
            {
                e.After.Before = e.Before;
            }
            e.Before = null;
            e.After = null;
        }

        private static void Report()
        {
            int n = Config.Samples;
            Array.Copy(lateTicks, sorted, n);
            for (int i = 1; i < n; i++)
            {
                long v = sorted[i];
                int j = i - 1;
                while (j >= 0 && sorted[j] > v)
                {
                    sorted[j + 1] = sorted[j];
                    j--;
                }
                sorted[j + 1] = v;
            }

            int over1 = 0, over10 = 0, over50 = 0;
            for (int i = 0; i < n; i++)
            {
                over1 += sorted[i] > 10000 ? 1 : 0;
                over10 += sorted[i] > 100000 ? 1 : 0;
                over50 += sorted[i] > 500000 ? 1 : 0;
            }

            Debug.WriteLine(
                "[STRESS] summary mode=" + Config.Mode.ToString() + " samples=" + n.ToString() + " ops=" +
                operations.ToString() + " live_entries=" + live.ToString() + " min_us=" + (sorted[0] / 10).ToString() +
                " median_us=" + (sorted[n / 2] / 10).ToString() + " p99_us=" + (sorted[n * 99 / 100] / 10).ToString() +
                " max_us=" + (sorted[n - 1] / 10).ToString() + " over_1ms=" + over1.ToString() + " over_10ms=" +
                over10.ToString() + " over_50ms=" + over50.ToString());
        }
    }
}
