using System;
using System.Runtime.CompilerServices;

namespace QFlat.Device
{
    /// <summary>
    /// Garbage-collector policy for nanoCLR on QNX. A no-GC region suspends all GC work, on every managed thread,
    /// until <see cref="EndNoGcRegion"/>. Inside it allocation never collects: a full heap throws
    /// <see cref="OutOfMemoryException"/> (its <c>Message</c> does not allocate). End the region in the handler
    /// before allocating there. Any requested collection (<c>GC.Collect</c>, <c>GC.GetTotalMemory</c>) ends the region.
    /// </summary>
    public static class GcPolicy
    {
        #region Properties

        /// <summary>True from a successful <see cref="TryStartNoGcRegion"/> until <see cref="EndNoGcRegion"/>.</summary>
        public static extern bool InNoGcRegion
        {
            [MethodImpl(MethodImplOptions.InternalCall)]
            get;
        }

        /// <summary>
        /// GC work units run since startup: full collections, compactions and incremental cycle steps. For
        /// diagnostics: it does not change while a no-GC region holds.
        /// </summary>
        public static extern long GcWorkCount
        {
            [MethodImpl(MethodImplOptions.InternalCall)]
            get;
        }

        /// <summary>
        /// The GC profile in effect. Setting it applies the preset: <see cref="GcProfile.Batch"/> stops any incremental
        /// cycle; the others start incremental collection with their trigger, which replaces
        /// <c>NANOCLR_GC_INCREMENTAL_TRIGGER</c>. Other startup settings (<c>NANOCLR_GC_INCREMENTAL_*</c>) are kept.
        /// </summary>
        /// <exception cref="NotSupportedException">An incremental profile, on a runtime built without it.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Not a <see cref="GcProfile"/> value.</exception>
        public static GcProfile Profile
        {
            get => (GcProfile)NativeGetProfile();
            set => NativeSetProfile((int)value);
        }

        #endregion

        #region Methods

        /// <summary>A snapshot of the GC statistics. Allocates (an array and the snapshot), also inside a no-GC region.</summary>
        public static GcStats GetStats()
        {
            long[] values = new long[GcStats.Count];
            NativeGetStats(values);
            return new GcStats(values);
        }

        /// <summary>Resets the last, maximum and total pause, e.g. at the start of a measurement phase.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void ResetPauseStats();

        /// <summary>
        /// Collects (with compaction), runs pending finalizers, then starts a no-GC region if at least
        /// <paramref name="bytes"/> are free. Returns false, with no region, otherwise.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is not positive.</exception>
        /// <exception cref="InvalidOperationException">A region is already active.</exception>
        public static bool TryStartNoGcRegion(int bytes)
        {
            // Checked here, before GC.Collect, which would break an active region; the native start checks again.
            if (bytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes));
            }

            if (InNoGcRegion)
            {
                throw new InvalidOperationException();
            }

            // Finalizers queued by the collection would otherwise run, and allocate, inside the region.
            GC.Collect();
            GC.WaitForPendingFinalizers();

            return NativeStartNoGcRegion(bytes);
        }

        /// <summary>
        /// Ends the no-GC region. Returns true if it held: allocation stayed within the declared bytes and no collection
        /// was requested inside it. Returns false if it did not, or if no region was active.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern bool EndNoGcRegion();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern bool NativeStartNoGcRegion(int bytes);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int NativeGetProfile();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void NativeSetProfile(int profile);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void NativeGetStats(long[] values);

        #endregion
    }
}
