namespace QFlat.Device
{
    /// <summary>
    /// GC presets, chosen at startup (<c>NANOCLR_GC_PROFILE</c>) or with <see cref="GcPolicy.Profile"/>.
    /// </summary>
    public enum GcProfile
    {
        /// <summary>Stop-the-world collection when allocation fails: most throughput, multi-millisecond pauses.</summary>
        Batch,

        /// <summary>Incremental, 15% trigger: for programs with idle time to collect in.</summary>
        Interactive,

        /// <summary>
        /// Incremental, 1% trigger (25% with allocation pacing off): short pauses for allocation-bound loops with
        /// little idle time.
        /// </summary>
        LowLatency,
    }
}
