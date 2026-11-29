using System;

namespace QFlat.Qnx
{
    /// <summary>Clock, counters and a test hook for measuring the message-passing bridge.</summary>
    public static class IpcDiagnostics
    {
        #region Properties

        /// <summary>CLOCK_MONOTONIC in nanoseconds, the clock of <see cref="Pulse.ReceivedNanoseconds"/>.</summary>
        public static long NowNanoseconds => NativeIpc.NowNanoseconds();

        #endregion

        #region Methods

        public static IpcStats GetStats()
        {
            long[] values = new long[IpcStats.Count];
            NativeIpc.GetStats(values);
            return new IpcStats(values);
        }

        /// <summary>
        /// Starts a native thread that queues <paramref name="count"/> pulses on <paramref name="channel"/> directly,
        /// bypassing the kernel: code <paramref name="code"/>, values 0 to count - 1, every
        /// <paramref name="intervalMicroseconds"/> (0: as fast as it can). Each pulse's received time is its post time.
        /// nanoCLR only.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="channel"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> or the interval is negative.</exception>
        /// <exception cref="QnxException">On Mono, which has no native queue: errno ENOSYS.</exception>
        public static void PostTestPulses(Channel channel, int code, int count, int intervalMicroseconds)
        {
            if (channel == null)
            {
                throw new ArgumentNullException(nameof(channel));
            }

            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            if (intervalMicroseconds < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(intervalMicroseconds));
            }

            int errno = NativeIpc.TestPost(channel.Handle, code, count, intervalMicroseconds);
            if (errno != 0)
            {
                throw new QnxException("TestPost", errno);
            }
        }

        #endregion
    }

    /// <summary>
    /// A snapshot of the bridge's counters, since startup. Mono: Posted counts the pulses and messages received,
    /// Delivered Posted less Dropped (including messages whose sender gave up, or that a disposed channel failed, before
    /// a handler saw them), Dropped the pulses a channel dropped before Start, Boosts stays 0, and the priorities are the
    /// calling thread's current and assigned ones.
    /// </summary>
    public sealed class IpcStats
    {
        #region Constructors

        internal IpcStats(long[] values)
        {
            Posted = values[0];
            Delivered = values[1];
            Dropped = values[2];
            Messages = values[3];
            Boosts = values[4];
            RuntimePriority = (int)values[5];
            BasePriority = (int)values[6];
        }

        #endregion

        #region Properties

        /// <summary>Pulses and messages queued by native threads.</summary>
        public long Posted { get; }

        /// <summary>Taken by a channel's managed thread.</summary>
        public long Delivered { get; }

        /// <summary>Pulses dropped because a channel's queue was full (oldest first).</summary>
        public long Dropped { get; }

        public long Messages { get; }

        /// <summary>Times the runtime thread's priority was raised for a pending message.</summary>
        public long Boosts { get; }

        /// <summary>The runtime thread's priority now.</summary>
        public int RuntimePriority { get; }

        /// <summary>The runtime thread's priority with no messages pending.</summary>
        public int BasePriority { get; }

        #endregion

        #region Fields

        internal const int Count = 7;

        #endregion
    }
}
