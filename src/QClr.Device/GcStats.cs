namespace QClr.Device
{
    /// <summary>
    /// A snapshot of GC statistics (<see cref="GcPolicy.GetStats"/>). Counts and allocation are since startup; pauses
    /// since startup or the last <see cref="GcPolicy.ResetPauseStats"/>. A pause is the time a thread waits for the GC
    /// work run at one point (a thread-quantum boundary, an allocation, a collection), idle-time work included.
    /// </summary>
    public sealed class GcStats
    {
        #region Constructors

        internal GcStats(long[] values)
        {
            Collections = values[0];
            Compactions = values[1];
            IncrementalSteps = values[2];
            CyclesCompleted = values[3];
            CyclesAborted = values[4];
            WorkUnits = values[5];
            LastPauseMicroseconds = values[6];
            MaxPauseMicroseconds = values[7];
            TotalPauseMicroseconds = values[8];
            HeapBytes = values[9];
            FreeBytes = values[10];
            AllocatedBytes = values[11];
            CyclesMeasured = values[12];
            LastCycleLiveBytes = values[13];
            LastCycleAllocatedBytes = values[14];
            MaxCycleLiveBytes = values[15];
            MaxCycleAllocatedBytes = values[16];
            PauseLogMicroseconds = values[17];
            PauseLogPauses = values[18];
            PauseLogDropped = values[19];
        }

        #endregion

        #region Properties

        /// <summary>
        /// Full collections, an incremental cycle's final pause included. A collection nested in another (one a
        /// finalizer's allocation needed) is part of the outer one.
        /// </summary>
        public long Collections { get; }

        /// <summary>Heap compactions.</summary>
        public long Compactions { get; }

        /// <summary>Incremental initial pauses, mark slices, pace steps and sweep steps, finished sweeps included.</summary>
        public long IncrementalSteps { get; }

        /// <summary>Incremental cycles that reached their final pause.</summary>
        public long CyclesCompleted { get; }

        /// <summary>
        /// Incremental cycles discarded: by a requested collection, compaction, grey-stack overflow, no-GC region or
        /// <c>Profile = Batch</c>.
        /// </summary>
        public long CyclesAborted { get; }

        /// <summary>
        /// All GC work units: <see cref="Collections"/>, <see cref="Compactions"/> and <see cref="IncrementalSteps"/>.
        /// </summary>
        public long WorkUnits { get; }

        /// <summary>The last pause.</summary>
        public long LastPauseMicroseconds { get; }

        /// <summary>The longest pause.</summary>
        public long MaxPauseMicroseconds { get; }

        /// <summary>All pauses.</summary>
        public long TotalPauseMicroseconds { get; }

        /// <summary>Heap size as of the last collection or completed sweep (0 before the first).</summary>
        public long HeapBytes { get; }

        /// <summary>
        /// Free heap as of the last collection or completed sweep; while an incremental sweep runs, the collection
        /// before it. Not reduced by allocation since.
        /// </summary>
        public long FreeBytes { get; }

        /// <summary>
        /// Bytes the allocator has handed out since startup, the runtime's own allocations included (blocks reused
        /// from its event cache are not).
        /// </summary>
        public long AllocatedBytes { get; }

        /// <summary>
        /// Incremental cycles swept since startup or <see cref="GcPolicy.ResetPauseStats"/>: the sample
        /// <see cref="IsFeasible"/> is judged on.
        /// </summary>
        public long CyclesMeasured { get; }

        /// <summary>
        /// The last measured cycle's live memory: in use after its sweep, less what it allocated meanwhile. An
        /// overestimate: it includes floating garbage.
        /// </summary>
        public long LastCycleLiveBytes { get; }

        /// <summary>
        /// Bytes the last measured cycle allocated from memory free at its start: everything while it marked, plus what
        /// its sweep's allocation took from clusters not yet swept. An estimate that can come out low: allocation from
        /// clusters already swept is left out as reclaimed memory, though their free lists also hold memory that was free
        /// before the cycle.
        /// </summary>
        public long LastCycleAllocatedBytes { get; }

        /// <summary>The largest <see cref="LastCycleLiveBytes"/> seen.</summary>
        public long MaxCycleLiveBytes { get; }

        /// <summary>The largest <see cref="LastCycleAllocatedBytes"/> seen.</summary>
        public long MaxCycleAllocatedBytes { get; }

        /// <summary>
        /// Time the pause log covers: the interval <see cref="GcPolicy.GetMinimumMutatorUtilization"/> measures for a
        /// window it does not track.
        /// </summary>
        public long PauseLogMicroseconds { get; }

        /// <summary>Pauses in the log.</summary>
        public long PauseLogPauses { get; }

        /// <summary>Older pauses overwritten since the last reset; non-zero means the log covers only the recent past.</summary>
        public long PauseLogDropped { get; }

        /// <summary>
        /// Robertz and Henriksson's bound (LCTES 2003): a cycle can allocate at most (heap − live) / 2 and still find the
        /// memory its successor needs. This is that bound less <see cref="MaxCycleAllocatedBytes"/>, with
        /// <see cref="MaxCycleLiveBytes"/> as the live set; negative means a cycle allocated more than the bound.
        /// </summary>
        public long FeasibilityHeadroomBytes => (HeapBytes - MaxCycleLiveBytes) / 2 - MaxCycleAllocatedBytes;

        /// <summary>
        /// True when at least one cycle was measured and the largest live set and the largest allocation, together, are
        /// within the bound (<see cref="FeasibilityHeadroomBytes"/> not negative). Sufficient, not necessary: false means
        /// no guarantee for this workload (cycles may abort), and a heap that fails it can still run clean. A measurement,
        /// not a proof: it holds for the workload seen.
        /// </summary>
        public bool IsFeasible => CyclesMeasured > 0 && FeasibilityHeadroomBytes >= 0;

        /// <summary>The smallest heap that meets the bound for the workload seen: live + 2 × allocated per cycle.</summary>
        public long RecommendedHeapBytes => MaxCycleLiveBytes + 2 * MaxCycleAllocatedBytes;

        #endregion

        #region Fields

        internal const int Count = 20;

        #endregion
    }
}
