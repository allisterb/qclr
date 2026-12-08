// GcPolicy test for nanoCLR on QNX: no-GC regions, statistics and run-time profiles (QCLR
// docs/internal/agent/tasks/0003-no-gc-region.md and 0004-gc-stats-and-policy-api.md). Runs under nanoCLR,
// built against nanoFramework's mscorlib and QClr.Device by tools/nf_nogc_test.py, which reads the "[NOGC]" lines:
//   [NOGC] check name=<check> pass=<0|1> <details>
//   [NOGC] summary pass=<n> fail=<n>
// A churn thread allocates throughout, so outside a region GC work runs every few milliseconds. Region checks print
// only after the region ends, so the region's own allocations are the test's, not the logging's.

using System;
using System.Diagnostics;
using System.Threading;
using QClr.Device;

namespace QClrNoGcTest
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
            CheckMmuErrors();
            CheckMmuAfterReset();
            CheckMmuAfterCollect();
            CheckFeasibility();
            CheckResetCycles();
            CheckBatchCycles();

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

        private static void CheckMmuErrors()
        {
            bool zero = false, negative = false;

            try
            {
                GcPolicy.GetMinimumMutatorUtilization(0);
            }
            catch (ArgumentOutOfRangeException)
            {
                zero = true;
            }

            try
            {
                GcPolicy.GetMinimumMutatorUtilization(-1);
            }
            catch (ArgumentOutOfRangeException)
            {
                negative = true;
            }

            Report("mmu_errors", zero && negative,
                   "zero=" + (zero ? "1" : "0") + " negative=" + (negative ? "1" : "0"));
        }

        // An empty pause log has an MMU of exactly 1. Stop-the-world after a collection, with the churn paused, so no
        // GC work runs between the reset and the reads; the MMU is read before GetStats, which allocates.
        private static void CheckMmuAfterReset()
        {
            GcProfile original = GcPolicy.Profile;
            QuietBatch();
            GC.Collect();
            GcPolicy.ResetPauseStats();
            double mmu = GcPolicy.GetMinimumMutatorUtilization(1000);
            GcStats s = GcPolicy.GetStats();
            GcPolicy.Profile = original;
            _churnPaused = false;
            Report("mmu_after_reset", s.PauseLogPauses == 0 && s.PauseLogDropped == 0 && mmu == 1.0,
                   "pauses=" + s.PauseLogPauses.ToString() + " dropped=" + s.PauseLogDropped.ToString() + " mmu_1ms=" +
                       mmu.ToString() + " log_us=" + s.PauseLogMicroseconds.ToString());
        }

        // GC.Collect in the run's own profile logs at least one pause, longer than 1 us: a 1 us window inside it has
        // no mutator time, and any window holding it has less than all (the MMU is floored to parts per million).
        private static void CheckMmuAfterCollect()
        {
            _churnPaused = true;
            Thread.Sleep(20);
            GcPolicy.ResetPauseStats();
            GC.Collect();

            // Spin (no sleep, no allocation) so the log's interval is well past 4x the pause and the 4m window below is
            // found by the sliding search, not cut to the whole interval.
            DateTime spinUntil = DateTime.UtcNow.AddMilliseconds(20);
            while (DateTime.UtcNow < spinUntil)
            {
            }

            double mmu1us = GcPolicy.GetMinimumMutatorUtilization(1);
            double mmu10s = GcPolicy.GetMinimumMutatorUtilization(10000000);
            GcStats s = GcPolicy.GetStats();

            // The longest pause, m us (floored), is logged: the main thread stayed ready since the reset, so none of the
            // GC work ran idle (idle pauses count in MaxPauseMicroseconds but not in the log). A window of m fits inside
            // it (MMU 0; up to 2/m allowed for rounding), and a window of 4m holding it is at least a quarter paused
            // (MMU <= 0.75; 0.8 allowed). Pauses after the stats read only lower both.
            long m = s.MaxPauseMicroseconds;
            double mmuM = m >= 2 ? GcPolicy.GetMinimumMutatorUtilization((int)m) : -1;
            double mmu4M = m >= 2 ? GcPolicy.GetMinimumMutatorUtilization((int)(m * 4)) : -1;
            _churnPaused = false;

            Report("mmu_after_collect",
                   s.PauseLogPauses >= 1 && s.PauseLogDropped == 0 && mmu1us == 0.0 && mmu10s >= 0.0 && mmu10s < 1.0 &&
                       s.MaxPauseMicroseconds <= s.PauseLogMicroseconds,
                   "pauses=" + s.PauseLogPauses.ToString() + " dropped=" + s.PauseLogDropped.ToString() + " mmu_1us=" +
                       mmu1us.ToString() + " mmu_10s=" + mmu10s.ToString() + " max_us=" +
                       s.MaxPauseMicroseconds.ToString() + " log_us=" + s.PauseLogMicroseconds.ToString());
            Report("mmu_pause_window", m >= 2 && mmuM >= 0.0 && mmuM <= 2.0 / m && mmu4M >= 0.0 && mmu4M <= 0.8,
                   "max_us=" + m.ToString() + " mmu_max=" + mmuM.ToString() + " limit_max=" + (2.0 / m).ToString() +
                       " mmu_4max=" + mmu4M.ToString() + " limit_4max=0.8");
        }

        private const int GarbageBytes = 1024;
        private const int GarbageBurst = 64; // 64 KB between 1 ms sleeps
        private const int GarbageMinBursts = 500;
        private static int _garbageBursts = GarbageMinBursts; // CheckFeasibility's volume, reused by CheckBatchCycles

        // Short-lived garbage with a small live set: a 256-slot ring of 1 KB arrays.
        private static void Garbage(object[] ring, int bursts)
        {
            for (int b = 0; b < bursts; b++)
            {
                for (int i = 0; i < GarbageBurst; i++)
                {
                    ring[(b * GarbageBurst + i) % ring.Length] = new byte[GarbageBytes];
                }

                Thread.Sleep(1);
            }
        }

        // Incremental profiles: garbage until several cycles have finished and one started after the reset has been
        // swept (or 20 s), then the per-cycle figures against the run's own counts, and the tracked MMU against the log.
        private static void CheckFeasibility()
        {
            if (GcPolicy.Profile == GcProfile.Batch)
            {
                Debug.WriteLine("[NOGC] info name=feasibility skipped=batch_profile");
                return;
            }

            _churnPaused = true;
            Thread.Sleep(20);
            object[] ring = new object[256];
            // Snapshot, then reset: a measured cycle starts after the reset, so its allocation and completion both fall
            // after the snapshot, with no window between the reset and the snapshot (GetStats allocates) to race in.
            GcStats before = GcPolicy.GetStats();
            GcPolicy.ResetPauseStats();
            GcStats s = GcPolicy.GetStats();
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            int bursts = 0;

            while ((s.CyclesCompleted - before.CyclesCompleted < 3 || s.CyclesMeasured < 1) && DateTime.UtcNow < deadline)
            {
                Garbage(ring, 16);
                bursts += 16;
                s = GcPolicy.GetStats();
            }

            // The tracked 1 ms window (NANOCLR_GC_MMU=1) against 1.001 ms, always from the log: over the same interval
            // they differ by at most about 1 us of pause per ms. Read before the churn resumes; GetStats after, since
            // the dropped count only grows.
            double mmuTracked = GcPolicy.GetMinimumMutatorUtilization(1000);
            double mmuLog = GcPolicy.GetMinimumMutatorUtilization(1001);
            GcStats m = GcPolicy.GetStats();

            _sink = ring;
            _churnPaused = false;
            _garbageBursts = bursts > GarbageMinBursts ? bursts : GarbageMinBursts;

            // Every measured cycle allocated (by the runtime's figure, at most everything) between the snapshots and
            // completed between them; the live set (runtime and static data; the ring arrays a cycle allocated are left
            // out) is non-zero and the heap holds it.
            long cycles = s.CyclesCompleted - before.CyclesCompleted;
            long allocated = s.AllocatedBytes - before.AllocatedBytes;
            bool ok = cycles > 0 && s.CyclesMeasured >= 1 && s.CyclesMeasured <= cycles &&
                      s.MaxCycleAllocatedBytes > 0 && s.MaxCycleAllocatedBytes <= allocated &&
                      s.MaxCycleLiveBytes > 0 && s.MaxCycleLiveBytes <= s.HeapBytes;
            Report("feasibility", ok,
                   "cycles_completed=" + cycles.ToString() + " cycles_measured=" + s.CyclesMeasured.ToString() +
                       " allocated=" + allocated.ToString() +
                       " bursts=" + bursts.ToString() + " heap=" + s.HeapBytes.ToString() + " last_live=" +
                       s.LastCycleLiveBytes.ToString() + " last_alloc=" + s.LastCycleAllocatedBytes.ToString() +
                       " max_live=" + s.MaxCycleLiveBytes.ToString() + " max_alloc=" +
                       s.MaxCycleAllocatedBytes.ToString() + " headroom=" + s.FeasibilityHeadroomBytes.ToString() +
                       " recommended_heap=" + s.RecommendedHeapBytes.ToString() + " feasible=" +
                       (s.IsFeasible ? "1" : "0") + " aborted=" + (s.CyclesAborted - before.CyclesAborted).ToString());

            string mmuDetails = "mmu_1000us=" + mmuTracked.ToString() + " mmu_1001us=" + mmuLog.ToString() + " pauses=" +
                                m.PauseLogPauses.ToString() + " dropped=" + m.PauseLogDropped.ToString() + " log_us=" +
                                m.PauseLogMicroseconds.ToString();

            // Overwritten pauses: the tracked window covers the whole run, the log only its end, so they may differ.
            if (m.PauseLogDropped != 0)
            {
                Debug.WriteLine("[NOGC] info name=mmu_tracked skipped=log_dropped " + mmuDetails);
                return;
            }

            double diff = mmuTracked - mmuLog;
            Report("mmu_tracked", mmuTracked >= 0.0 && mmuTracked <= 1.0 && diff <= 0.01 && diff >= -0.01, mmuDetails);
        }

        // ResetPauseStats clears the per-cycle figures and the pause log. Stop-the-world after a collection, so no
        // cycle can be swept and no pause logged between the reset and the read. Under an incremental profile
        // CheckFeasibility has just measured cycles, so the reset has something to clear.
        private static void CheckResetCycles()
        {
            GcProfile original = GcPolicy.Profile;
            GcStats before = GcPolicy.GetStats();
            QuietBatch();
            GC.Collect();
            GcPolicy.ResetPauseStats();
            GcStats s = GcPolicy.GetStats();
            GcPolicy.Profile = original;
            _churnPaused = false;

            bool measured = original == GcProfile.Batch || before.CyclesMeasured >= 1;
            Report("reset_cycles",
                   measured && s.CyclesMeasured == 0 && s.LastCycleLiveBytes == 0 && s.LastCycleAllocatedBytes == 0 &&
                       s.MaxCycleLiveBytes == 0 && s.MaxCycleAllocatedBytes == 0 && s.PauseLogPauses == 0 &&
                       s.PauseLogDropped == 0 && !s.IsFeasible,
                   "measured_before=" + before.CyclesMeasured.ToString() + " max_live_before=" +
                       before.MaxCycleLiveBytes.ToString() + " max_alloc_before=" + before.MaxCycleAllocatedBytes.ToString() +
                       " measured_after=" + s.CyclesMeasured.ToString() + " max_live_after=" +
                       s.MaxCycleLiveBytes.ToString() + " max_alloc_after=" + s.MaxCycleAllocatedBytes.ToString() +
                       " pauses_after=" + s.PauseLogPauses.ToString());
        }

        // Stop-the-world measures no cycles, however much is allocated, so feasibility is never claimed.
        private static void CheckBatchCycles()
        {
            GcProfile original = GcPolicy.Profile;
            QuietBatch();
            object[] ring = new object[256];
            GcPolicy.ResetPauseStats();
            GcStats before = GcPolicy.GetStats();
            Garbage(ring, _garbageBursts);
            GcStats s = GcPolicy.GetStats();
            _sink = ring;
            GcPolicy.Profile = original;
            _churnPaused = false;

            long allocated = s.AllocatedBytes - before.AllocatedBytes;
            Report("batch_cycles",
                   s.CyclesMeasured == 0 && !s.IsFeasible && s.MaxCycleLiveBytes == 0 && s.MaxCycleAllocatedBytes == 0 &&
                       allocated >= (long)_garbageBursts * GarbageBurst * GarbageBytes,
                   "bursts=" + _garbageBursts.ToString() + " allocated=" + allocated.ToString() + " collections=" +
                       (s.Collections - before.Collections).ToString() + " steps=" +
                       (s.IncrementalSteps - before.IncrementalSteps).ToString() + " cycles_measured=" +
                       s.CyclesMeasured.ToString() + " feasible=" + (s.IsFeasible ? "1" : "0"));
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
