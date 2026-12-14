using System;

namespace QClr.Qnx
{
    /// <summary>
    /// The calling thread's QNX scheduling: policy, priority and the CPUs it may run on, as QClr.Rt's for Tier 0.
    /// Native threads it creates afterwards (such as TensorFlow Lite's workers) inherit its policy and priority, so set
    /// it before creating them. A managed <c>Thread</c> started afterwards inherits the policy but gets its priority from
    /// <c>Thread.Priority</c> (around the process's, 10 by default): call this in that thread too. Mono's own threads
    /// (GC, finalizer) keep theirs. .NET's <c>Thread.Priority</c> only moves a thread a little around the process's
    /// priority: this is the way to FIFO, round robin or sporadic. Every failure throws <see cref="QnxException"/>.
    /// </summary>
    public static class Scheduling
    {
        #region Properties

        /// <summary>The calling thread's priority now, including any inherited (from a client it serves, say).</summary>
        public static int CurrentPriority => Read(NativeScheduling.Priority(true, out int priority), priority, "SchedGet");

        /// <summary>The calling thread's assigned priority.</summary>
        public static int Priority => Read(NativeScheduling.Priority(false, out int priority), priority, "SchedGet");

        /// <summary>The calling thread's policy.</summary>
        public static QnxSchedulingPolicy Policy =>
            (QnxSchedulingPolicy)Read(NativeScheduling.Policy(out int policy), policy, "pthread_getschedparam");

        #endregion

        #region Methods

        /// <summary>
        /// Sets the calling thread's policy (FIFO, round robin or other) and priority (1-255; above 63 needs the
        /// <c>PROCMGR_AID_PRIORITY</c> ability, as root has).
        /// </summary>
        /// <exception cref="ArgumentException">Sporadic: use <see cref="SetSporadic"/>.</exception>
        /// <exception cref="QnxException">The kernel refused it (EINVAL for a bad priority, EPERM without the ability).</exception>
        public static void Set(QnxSchedulingPolicy policy, int priority)
        {
            if (policy == QnxSchedulingPolicy.Sporadic)
            {
                throw new ArgumentException("use SetSporadic for SCHED_SPORADIC", nameof(policy));
            }
            Check(NativeScheduling.Set((int)policy, priority), "pthread_setschedparam");
        }

        /// <summary>
        /// SCHED_SPORADIC: <paramref name="priority"/> while the thread has budget, <paramref name="lowPriority"/> once
        /// <paramref name="budget"/> is spent, replenished every <paramref name="period"/> (budget no more than period).
        /// The kernel enforces the CPU share.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">A budget or period that isn't positive.</exception>
        /// <exception cref="QnxException">The kernel refused it.</exception>
        public static void SetSporadic(int priority, int lowPriority, TimeSpan budget, TimeSpan period, int maxReplenishments = 4) =>
            Check(NativeScheduling.SetSporadic(priority, lowPriority, Nanoseconds(budget, nameof(budget)),
                Nanoseconds(period, nameof(period)), maxReplenishments), "pthread_setschedparam");

        /// <summary>Restricts the calling thread to the CPUs in <paramref name="cpuMask"/> (bit n: CPU n).</summary>
        /// <exception cref="QnxException">The kernel refused it (EINVAL for no CPU).</exception>
        public static void Pin(uint cpuMask) => Check(NativeScheduling.Pin(cpuMask), "ThreadCtl(_NTO_TCTL_RUNMASK)");

        private static void Check(int errno, string operation)
        {
            if (errno != 0)
            {
                throw new QnxException(operation, errno);
            }
        }

        private static int Read(int errno, int value, string operation)
        {
            Check(errno, operation);
            return value;
        }

        /// <summary>A positive span in nanoseconds (TimeSpan's 100 ns ticks can't overflow a long this way).</summary>
        private static long Nanoseconds(TimeSpan span, string name) =>
            span > TimeSpan.Zero && span.Ticks <= long.MaxValue / 100
                ? span.Ticks * 100
                : throw new ArgumentOutOfRangeException(name, span, "must be positive");

        #endregion
    }
}
