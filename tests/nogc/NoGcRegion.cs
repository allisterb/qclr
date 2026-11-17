// GcPolicy test for nanoCLR on QNX: no-GC regions, statistics and run-time profiles (qflat
// docs/internal/agent/tasks/0003-no-gc-region.md and 0004-gc-stats-and-policy-api.md). Runs under nanoCLR,
// built against nanoFramework's mscorlib and QFlat.Device by tools/nf_nogc_test.py, which reads the "[NOGC]" lines:
//   [NOGC] check name=<check> pass=<0|1> <details>
//   [NOGC] summary pass=<n> fail=<n>
// A churn thread allocates throughout, so outside a region GC work runs every few milliseconds. Region checks print
// only after the region ends, so the region's own allocations are the test's, not the logging's.

using System;
using System.Diagnostics;
using System.Threading;
using QFlat.Device;

namespace QFlatNoGcTest
{
    public static class Program
    {
        private const int ChurnBytes = 256;          // per churn allocation
        private const int ChurnBurst = 32;           // allocations between 1 ms sleeps (about 8 KB/ms)
        private const int RegionBudget = 4 * 1024 * 1024;
        private const int RegionMs = 50;
        private const int Regions = 20;

        // nanoCLR runs every managed thread on one OS thread, and its mscorlib has no IsVolatile: plain fields.
        private static bool _churn = true;
        private static bool _churnPaused;
        private static object _sink; // keeps allocations alive (no GC.KeepAlive in nanoFramework's mscorlib)
        private static int _pass;
        private static int _fail;

        public static void Main()
        {
            Debug.WriteLine("[NOGC] start");
            var churn = new Thread(Churn);
            churn.Start();
            Thread.Sleep(200);

            CheckBaseline();
            CheckRegions();
            CheckOverBudget();
            CheckCollectBreaks();
            CheckErrors();
            CheckExhaustionOutside();
            CheckExhaustion();
            CheckStats();
            CheckResetPauses();
            CheckProfileSwitch();

            _churn = false;
            churn.Join();
            Debug.WriteLine("[NOGC] summary pass=" + _pass.ToString() + " fail=" + _fail.ToString());
        }

        private static void Churn()
        {
            object keep = null;

            while (_churn)
            {
                if (_churnPaused)
                {
                    Thread.Sleep(5);
                    continue;
                }

                for (int i = 0; i < ChurnBurst; i++)
                {
                    keep = new byte[ChurnBytes];
                }

                Thread.Sleep(1);
            }

            _sink = keep;
        }

        private static void Report(string name, bool pass, string details)
        {
            if (pass)
            {
                _pass++;
            }
            else
            {
                _fail++;
            }

            Debug.WriteLine("[NOGC] check name=" + name + " pass=" + (pass ? "1" : "0") + " " + details);
        }

        // Informational: GC work the churn causes in a region's length without a region. Incremental profiles collect
        // continuously; stop-the-world (batch) only when the heap fills, so this is usually 0 there.
        private static void CheckBaseline()
        {
            long before = GcPolicy.GcWorkCount;
            Thread.Sleep(RegionMs);
            long work = GcPolicy.GcWorkCount - before;
            Report("baseline", true, "gc_work=" + work.ToString() + " ms=" + RegionMs.ToString());
        }

        // Repeated regions under churn: no GC work inside, and each holds.
        private static void CheckRegions()
        {
            int started = 0, held = 0, clean = 0;
            long maxWork = 0, after = 0;

            for (int r = 0; r < Regions; r++)
            {
                if (!GcPolicy.TryStartNoGcRegion(RegionBudget))
                {
                    continue;
                }

                started++;
                long before = GcPolicy.GcWorkCount;
                Thread.Sleep(RegionMs);
                long work = GcPolicy.GcWorkCount - before;
                bool ok = GcPolicy.EndNoGcRegion();

                held += ok ? 1 : 0;
                clean += work == 0 ? 1 : 0;
                maxWork = work > maxWork ? work : maxWork;

                // GC resumes after the region.
                long resume = GcPolicy.GcWorkCount;
                Thread.Sleep(RegionMs);
                after += GcPolicy.GcWorkCount - resume;
            }

            // gc_work_between (GC resuming after each region) is informational, as in CheckBaseline.
            Report("regions", started == Regions && clean == Regions && held == Regions,
                   "started=" + started.ToString() + " no_gc_work=" + clean.ToString() + " held=" + held.ToString() +
                       " max_gc_work=" + maxWork.ToString() + " gc_work_between=" + after.ToString());
        }

        // Allocating past the budget is reported by EndNoGcRegion, and still runs no GC.
        private static void CheckOverBudget()
        {
            _churnPaused = true;
            bool started = GcPolicy.TryStartNoGcRegion(64 * 1024);
            long before = GcPolicy.GcWorkCount;
            byte[][] keep = new byte[16][];

            for (int i = 0; i < keep.Length; i++)
            {
                keep[i] = new byte[16 * 1024];
            }

            long work = GcPolicy.GcWorkCount - before;
            bool held = GcPolicy.EndNoGcRegion();
            _churnPaused = false;
            _sink = keep;
            Report("over_budget", started && !held && work == 0,
                   "started=" + (started ? "1" : "0") + " held=" + (held ? "1" : "0") + " gc_work=" + work.ToString());
        }

        // GC.Collect inside a region ends it; EndNoGcRegion reports it.
        private static void CheckCollectBreaks()
        {
            bool started = GcPolicy.TryStartNoGcRegion(RegionBudget);
            long before = GcPolicy.GcWorkCount;
            GC.Collect();
            long work = GcPolicy.GcWorkCount - before;
            bool inRegion = GcPolicy.InNoGcRegion;
            bool held = GcPolicy.EndNoGcRegion();
            bool after = GcPolicy.InNoGcRegion;
            Report("collect_breaks", started && work > 0 && inRegion && !held && !after,
                   "started=" + (started ? "1" : "0") + " gc_work=" + work.ToString() + " in_region=" +
                       (inRegion ? "1" : "0") + " held=" + (held ? "1" : "0") + " in_region_after=" +
                       (after ? "1" : "0"));
        }

        private static void CheckErrors()
        {
            bool badArg = false, nested = false, endTwice;

            try
            {
                GcPolicy.TryStartNoGcRegion(0);
            }
            catch (ArgumentOutOfRangeException)
            {
                badArg = true;
            }

            bool started = GcPolicy.TryStartNoGcRegion(RegionBudget);

            try
            {
                GcPolicy.TryStartNoGcRegion(RegionBudget);
            }
            catch (InvalidOperationException)
            {
                nested = true;
            }

            bool held = GcPolicy.EndNoGcRegion();
            endTwice = !GcPolicy.EndNoGcRegion();
            Report("errors", badArg && started && nested && held && endTwice,
                   "bad_arg=" + (badArg ? "1" : "0") + " nested=" + (nested ? "1" : "0") + " end_twice=" +
                       (endTwice ? "1" : "0"));
        }

        // Stop-the-world with the churn paused, so only the test's own work runs: GC.Collect adds collections and
        // compactions and no incremental steps; an allocation is counted; pauses and the heap figures are ordered.
        private static void QuietBatch()
        {
            _churnPaused = true;
            GcPolicy.Profile = GcProfile.Batch;
            Thread.Sleep(20);
        }

        private static void CheckStats()
        {
            GcProfile original = GcPolicy.Profile;
            QuietBatch();
            GcStats before = GcPolicy.GetStats();
            GC.Collect();
            GcStats collected = GcPolicy.GetStats();
            byte[] block = new byte[Chunk];
            GcStats s = GcPolicy.GetStats();
            _sink = block;
            GcPolicy.Profile = original;
            _churnPaused = false;

            long collections = collected.Collections - before.Collections;
            long compactions = collected.Compactions - before.Compactions;
            long steps = collected.IncrementalSteps - before.IncrementalSteps;
            long work = collected.WorkUnits - before.WorkUnits;
            long allocated = s.AllocatedBytes - collected.AllocatedBytes;
            bool ok = collections >= 1 && steps == 0 && work >= collections && allocated >= Chunk &&
                      s.LastPauseMicroseconds <= s.MaxPauseMicroseconds &&
                      s.MaxPauseMicroseconds <= s.TotalPauseMicroseconds && s.HeapBytes > 0 &&
                      s.FreeBytes <= s.HeapBytes;
            Report("stats", ok,
                   "collect_collections=" + collections.ToString() + " collect_compactions=" + compactions.ToString() +
                       " collect_steps=" + steps.ToString() + " allocated_delta=" + allocated.ToString());
            Report("stats_snapshot", true,
                   "collections=" + s.Collections.ToString() + " compactions=" + s.Compactions.ToString() +
                       " steps=" + s.IncrementalSteps.ToString() + " cycles=" + s.CyclesCompleted.ToString() +
                       " aborted=" + s.CyclesAborted.ToString() + " last_us=" + s.LastPauseMicroseconds.ToString() +
                       " max_us=" + s.MaxPauseMicroseconds.ToString() + " total_us=" +
                       s.TotalPauseMicroseconds.ToString() + " heap=" + s.HeapBytes.ToString() + " free=" +
                       s.FreeBytes.ToString() + " allocated=" + s.AllocatedBytes.ToString());
        }

        // ResetPauseStats zeroes the pause figures: stop-the-world with the churn paused, nothing runs before the read.
        private static void CheckResetPauses()
        {
            GcProfile original = GcPolicy.Profile;
            QuietBatch();
            GcStats before = GcPolicy.GetStats();
            GcPolicy.ResetPauseStats();
            GcStats after = GcPolicy.GetStats();
            GcPolicy.Profile = original;
            _churnPaused = false;
            Report("reset_pauses",
                   before.TotalPauseMicroseconds > 0 && after.LastPauseMicroseconds == 0 &&
                       after.MaxPauseMicroseconds == 0 && after.TotalPauseMicroseconds == 0,
                   "total_before_us=" + before.TotalPauseMicroseconds.ToString() + " total_after_us=" +
                       after.TotalPauseMicroseconds.ToString());
        }

        // Switching profile at run time: no incremental work under Batch while the churn runs (it never fills the heap
        // in the window), incremental steps and finished cycles under LowLatency; Interactive reads back.
        private static void CheckProfileSwitch()
        {
            GcProfile original = GcPolicy.Profile;

            GcPolicy.Profile = GcProfile.Batch;
            GcStats b0 = GcPolicy.GetStats();
            Thread.Sleep(200);
            GcStats b1 = GcPolicy.GetStats();

            try
            {
                GcPolicy.Profile = GcProfile.LowLatency;
            }
            catch (NotSupportedException)
            {
                // A runtime built without the incremental collector: only Batch, and it must still be in effect.
                bool batchOnly = GcPolicy.Profile == GcProfile.Batch && b1.IncrementalSteps == b0.IncrementalSteps;
                Report("profile_switch", batchOnly, "incremental=not_supported batch_steps=" +
                                                        (b1.IncrementalSteps - b0.IncrementalSteps).ToString());
                return;
            }

            GcStats l0 = GcPolicy.GetStats();
            Thread.Sleep(200);
            GcStats l1 = GcPolicy.GetStats();

            GcPolicy.Profile = GcProfile.Interactive;
            bool readBack = GcPolicy.Profile == GcProfile.Interactive;
            GcPolicy.Profile = original;

            long batchSteps = b1.IncrementalSteps - b0.IncrementalSteps;
            long lowSteps = l1.IncrementalSteps - l0.IncrementalSteps;
            long lowCycles = l1.CyclesCompleted - l0.CyclesCompleted;
            Report("profile_switch",
                   batchSteps == 0 && lowSteps > 0 && lowCycles > 0 && readBack && GcPolicy.Profile == original,
                   "original=" + ((int)original).ToString() + " batch_steps=" + batchSteps.ToString() +
                       " lowlatency_steps=" + lowSteps.ToString() + " lowlatency_cycles=" + lowCycles.ToString() +
                       " read_back=" + (readBack ? "1" : "0"));
        }

        private const int Chunk = 64 * 1024;

        // The control for CheckExhaustion: filling the heap outside a region collects before it throws, in every
        // profile.
        private static void CheckExhaustionOutside()
        {
            _churnPaused = true;
            Thread.Sleep(20);

            object[] chunks = new object[4096];
            int count = 0;
            bool caught = false;
            GC.Collect();
            long before = GcPolicy.GcWorkCount, work = -1;

            try
            {
                while (count < chunks.Length)
                {
                    chunks[count] = new byte[Chunk];
                    count++;
                }
            }
            catch (OutOfMemoryException)
            {
                work = GcPolicy.GcWorkCount - before;
                caught = true;
            }

            for (int i = 0; i < count; i++)
            {
                chunks[i] = null;
            }

            _churnPaused = false;
            Report("exhaustion_outside", caught && work > 0,
                   "caught=" + (caught ? "1" : "0") + " chunks=" + count.ToString() + " gc_work=" + work.ToString());
        }

        // Filling the heap inside a region: a catchable OutOfMemoryException, no GC work, and the program carries on
        // once the region has ended.
        private static void CheckExhaustion()
        {
            _churnPaused = true;
            Thread.Sleep(20);

            object[] chunks = new object[4096];
            int count = 0;
            long work = -1;
            string message = null;
            bool caught = false, held = true;
            bool started = GcPolicy.TryStartNoGcRegion(Chunk);
            long before = GcPolicy.GcWorkCount;

            try
            {
                while (count < chunks.Length)
                {
                    chunks[count] = new byte[Chunk];
                    count++;
                }
            }
            catch (OutOfMemoryException e)
            {
                // Nothing here may allocate until the region ends: read the preset message, then end.
                work = GcPolicy.GcWorkCount - before;
                message = e.Message;
                held = GcPolicy.EndNoGcRegion();
                caught = true;
            }

            if (!caught)
            {
                GcPolicy.EndNoGcRegion();
            }

            for (int i = 0; i < count; i++)
            {
                chunks[i] = null;
            }

            _churnPaused = false;
            // The preset message proves the preallocated exception was thrown: nothing was allocated to report the OOM.
            Report("exhaustion", started && caught && work == 0 && message == "Out of memory." && !held,
                   "started=" + (started ? "1" : "0") + " caught=" + (caught ? "1" : "0") + " chunks=" +
                       count.ToString() + " gc_work=" + work.ToString() + " held=" + (held ? "1" : "0") +
                       " message=\"" + (message ?? "") + "\"");
        }
    }
}
