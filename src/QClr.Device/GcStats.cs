namespace QFlat.Device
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

        #endregion

        #region Fields

        internal const int Count = 12;

        #endregion
    }
}
