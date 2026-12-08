using System.Runtime.CompilerServices;

namespace QClr.Qnx
{
    /// <summary>The diagnostics natives (ext/nf-interpreter/src/QClr.Qnx).</summary>
    internal static class NativeDiagnostics
    {
        #region Methods

        /// <summary>
        /// Errno. Fills pid, clock period, user and system time (ns), MAP_PRIVATE bytes, thread count, the calling OS
        /// thread and CLOCK_MONOTONIC (ProcessSnapshot order).
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int Process(long[] values);

        /// <summary>
        /// The number of threads (more than fit when values is too short), or -errno (any procfs error but the ESRCH that
        /// ends the walk; EINTR is retried). Fills ThreadSnapshot.Count values
        /// per thread: tid, state, priority, assigned priority, policy, last CPU, CPU time, start time.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int Threads(long[] values);

        /// <summary>The thread's name, or null.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern string ThreadName(int tid);

        #endregion
    }
}
