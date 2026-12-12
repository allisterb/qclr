using System;
using System.Runtime.InteropServices;

// QNX's real-time primitives for Tier 0 programs (task 0017 step 2): scheduling, CPU pinning, time and periodic waits,
// pulses and kernel trace events. Calls go straight to libc (or the native layer, for what libc only has inline);
// failures come back as errno values, never as exceptions.
//
// SAFETY MODULE: QNX real-time primitives (scheduling, clocks, periodic waits, pulses, trace events) as a safe API:
// no pointer crosses the public surface.
// Preconditions: every pointer passed to the kernel is to a local (a timespec, a tolerance, a pulse's out values) or a
// stackalloc'd name buffer checked against its size.
// Tests: tools/qclr_tier0_test.py:loop, tools/qclr_tier0_test.py:qnx-errors, tools/qclr_tier0_test.py:pulse_receive,
// tools/qclr_tier0_test.py:name_open_128
// Mitigations: kernel errors come back as errno values; a refused periodic sleep fails fast (ReasonTimer) rather than
// spin at real-time priority.
namespace QClr.Rt.Qnx
{
    /// <summary>A QNX scheduling policy (<c>sched.h</c>).</summary>
    public enum SchedulingPolicy
    {
        Fifo = 1,
        RoundRobin = 2,
        Other = 3,
        Sporadic = 4,
    }

    /// <summary>The calling thread's scheduling: policy, priority and the CPUs it may run on.</summary>
    public static class Scheduling
    {
        #region Properties

        /// <summary>The calling thread's priority now, including any inherited; -1 if it can't be read.</summary>
        public static int CurrentPriority => Native.CurrentPriority();

        #endregion

        #region Methods

        /// <summary>
        /// Sets the calling thread's policy (FIFO, round robin or other) and priority (1-255; above 63 needs the
        /// <c>PROCMGR_AID_PRIORITY</c> ability). Errno, 0 on success.
        /// </summary>
        public static int Set(SchedulingPolicy policy, int priority) => Native.SetScheduling((int)policy, priority);

        /// <summary>
        /// SCHED_SPORADIC: <paramref name="priority"/> while the thread has budget, <paramref name="lowPriority"/>
        /// once <paramref name="budgetNanoseconds"/> is spent, replenished every <paramref name="periodNanoseconds"/>.
        /// The kernel enforces the CPU share. On QNX 8.0 the thread starts at <paramref name="lowPriority"/>: the first
        /// budget arrives with the first replenishment, one period later. Errno.
        /// </summary>
        public static int SetSporadic(int priority, int lowPriority, long budgetNanoseconds, long periodNanoseconds,
            int maxReplenishments = 4) =>
            Native.SetSporadic(priority, lowPriority, budgetNanoseconds, periodNanoseconds, maxReplenishments);

        /// <summary>Restricts the calling thread to the CPUs in <paramref name="cpuMask"/> (bit n: CPU n). Errno.</summary>
        public static int Pin(uint cpuMask) => Native.SetRunmask(cpuMask);

        #endregion
    }

    /// <summary>Time: the monotonic clock, the CPU cycle counter, and absolute sleeps.</summary>
    public static class Clock
    {
        #region Properties

        /// <summary>CLOCK_MONOTONIC, in nanoseconds.</summary>
        // SAFETY: clock_gettime writes one timespec into the local, which outlives the call.
        public static unsafe long MonotonicNanoseconds
        {
            get
            {
                TimeSpec now;
                Native.ClockGetTime(ClockMonotonic, &now);
                return now.Seconds * 1000000000L + now.Nanoseconds;
            }
        }

        /// <summary>The CPU cycle counter (ClockCycles: RDTSC, CNTVCT_EL0), synchronized across cores.</summary>
        public static ulong Cycles => Native.ClockCycles();

        /// <summary>Cycles per second, to convert <see cref="Cycles"/>.</summary>
        public static ulong CyclesPerSecond => Native.CyclesPerSecond();

        #endregion

        #region Methods

        /// <summary>
        /// Sleeps until CLOCK_MONOTONIC reaches <paramref name="deadlineNanoseconds"/> (an absolute time: no drift from
        /// the time spent between calls). Returns at once if it has passed. A signal's interruption is resumed. Errno.
        /// </summary>
        public static int SleepUntil(long deadlineNanoseconds) => Native.SleepUntil(deadlineNanoseconds, timerTolerance);

        /// <summary>
        /// The timer tolerance for <see cref="SleepUntil"/> (and the process's default, for other timers). Below the
        /// tick (1 ms) it makes wake-ups high-resolution; without it a sleep wakes only on a tick, so a 1 kHz loop runs
        /// up to a whole tick late. 0 restores tick timing and the process's original default. Below the tick needs the
        /// <c>PROCMGR_AID_HIGH_RESOLUTION_TIMER</c> ability (root has it); without it the sleeps fail with EPERM. Errno.
        /// </summary>
        // SAFETY: procmgr_timer_tolerance reads and writes one 64-bit value through pointers to locals (previous may be
        // null, which it allows).
        public static unsafe int SetTimerTolerance(long nanoseconds)
        {
            if (nanoseconds < 0)
            {
                return EINVAL;
            }

            if (nanoseconds != 0)
            {
                ulong tolerance = (ulong)nanoseconds, previous;
                if (Native.ProcmgrTimerTolerance(0, &tolerance, &previous) == -1)
                {
                    return Native.Errno();
                }

                if (!defaultSaved)
                {
                    originalDefault = previous;
                    defaultSaved = true;
                }
            }
            else if (defaultSaved)
            {
                ulong original = originalDefault;
                if (Native.ProcmgrTimerTolerance(0, &original, null) == -1)
                {
                    return Native.Errno();
                }

                defaultSaved = false;
            }

            timerTolerance = (ulong)nanoseconds;
            return 0;
        }

        #endregion

        #region Fields

        private const int ClockMonotonic = 2;
        private const int EINVAL = 22;
        private static ulong timerTolerance;
        private static ulong originalDefault;
        private static bool defaultSaved;

        #endregion

        #region Child types

        internal struct TimeSpec
        {
            public long Seconds;
            public long Nanoseconds;
        }

        #endregion
    }

    /// <summary>
    /// A fixed-rate loop: each <see cref="Wait"/> sleeps until the next period's start, an absolute deadline, so the rate
    /// doesn't drift with the loop's own work. A late wake-up doesn't shift later deadlines; a missed period is skipped.
    /// A mutable struct: keep it in a local or a non-readonly field, since <see cref="Wait"/> on a copy never advances.
    /// </summary>
    public struct PeriodicTimer
    {
        #region Constructors

        /// <summary>Starts the schedule now; the first deadline is one period away. Periods up to about 73 years.</summary>
        public PeriodicTimer(long periodNanoseconds)
        {
            if (periodNanoseconds <= 0 || periodNanoseconds > MaxPeriod)
            {
                Internal.Runtime.CompilerHelpers.ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            period = periodNanoseconds;
            next = Clock.MonotonicNanoseconds + periodNanoseconds;
            Missed = 0;
        }

        #endregion

        #region Properties

        /// <summary>
        /// Periods skipped because the loop was still running when they began. After an overrun, <see cref="Wait"/>
        /// serves the latest overdue deadline at once, so its lateness then includes the overrun.
        /// </summary>
        public long Missed { get; private set; }

        /// <summary>The next deadline (CLOCK_MONOTONIC, ns).</summary>
        public readonly long NextDeadline => next;

        #endregion

        #region Methods

        /// <summary>
        /// Sleeps until the next period's start and returns how late it woke, in nanoseconds (≥ 0), measured on
        /// CLOCK_MONOTONIC. Fails fast (<see cref="Runtime.ReasonTimer"/>) if the kernel refuses the sleep, rather than
        /// spin at real-time priority; a default-constructed timer fails fast too.
        /// </summary>
        public long Wait()
        {
            if (period <= 0)
            {
                Runtime.Fail(Runtime.ReasonInvalidOperation, "PeriodicTimer used without a period");
            }

            long now = Clock.MonotonicNanoseconds;
            if (now >= next)
            {
                // Overran: skip whole periods rather than run a burst to catch up.
                long behind = (now - next) / period + 1;
                Missed += behind - 1;
                next += (behind - 1) * period;
            }

            long deadline = next;
            if (Clock.SleepUntil(deadline) != 0)
            {
                Runtime.Fail(Runtime.ReasonTimer, "periodic sleep refused (no high-resolution timer ability?)");
            }

            next = deadline + period;
            long late = Clock.MonotonicNanoseconds - deadline;
            return late < 0 ? 0 : late;
        }

        #endregion

        #region Fields

        private const long MaxPeriod = 1L << 61;
        private readonly long period;
        private long next;

        #endregion
    }

    /// <summary>
    /// Pulses: QNX's non-blocking message (a code and a value, with a priority). Tier 0 tells lower tiers about new
    /// data with them, never waiting on a reply. Handles are QNX channel and connection ids.
    /// </summary>
    public static class Pulses
    {
        #region Methods

        /// <summary>
        /// A channel to receive pulses on: its chid (≥ 0), or -errno. Fixed priority (the default) keeps a pulse from a
        /// lower-priority sender from changing the receiving thread's priority. <paramref name="pulsePool"/> &gt; 0 gives
        /// the channel its own pool of that many kernel pulses: a flood then can't use system memory, and once the pool
        /// is empty further sends fail with EAGAIN in the sender (a pool made without QNX's custom event would SIGKILL
        /// the owner instead). Received pulses return to the pool.
        /// </summary>
        [Allocates]
        public static int CreateChannel(bool fixedPriority = true, int pulsePool = 0)
        {
            if (pulsePool < 0)
            {
                return -EINVAL;
            }

            int flags = fixedPriority ? ChannelFixedPriority : 0;
            if (pulsePool > 0)
            {
                return Native.ChannelCreatePool((uint)flags, (uint)pulsePool);
            }

            int chid = Native.ChannelCreate(flags);
            return chid == -1 ? -Native.Errno() : chid;
        }

        /// <summary>A connection to channel <paramref name="channelId"/> of process <paramref name="processId"/> (0: this one): its coid, or -errno.</summary>
        [Allocates]
        public static int Connect(int processId, int channelId)
        {
            int coid = Native.ConnectAttach(0, processId, channelId, SideChannel, 0);
            return coid == -1 ? -Native.Errno() : coid;
        }

        /// <summary>
        /// A connection to a server registered under <paramref name="name"/> with name_attach (for example a QClr.Qnx
        /// channel in a nanoCLR or Mono process): its coid, or -errno. Printable ASCII names up to 127 characters (our
        /// limit). Start-up only: it waits for the server to answer, which a lower tier's GC can delay, so call it before
        /// the deadline loop (or use <see cref="Connect"/>).
        /// </summary>
        // SAFETY: the name's length is checked against NameMax before it and its terminator are written into the
        // NameMax + 1 byte stackalloc.
        [Allocates]
        public static unsafe int Open(string name)
        {
            byte* text = stackalloc byte[NameMax + 1];
            if (name.Length > NameMax)
            {
                return -ENAMETOOLONG;
            }

            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c < ' ' || c > '~')
                {
                    return -EINVAL;
                }

                text[i] = (byte)c;
            }

            text[name.Length] = 0;
            int coid = Native.NameOpen(text, 0);
            return coid == -1 ? -Native.Errno() : coid;
        }

        /// <summary>
        /// Sends a pulse (<paramref name="code"/> 0-127) without blocking for the receiver. Errno (EINVAL for a bad code).
        /// <paramref name="priority"/> is what a receiver without a fixed-priority channel runs at (nanoCLR's and Mono's
        /// receivers take the highest pending one), so give the lower tier's priority, not Tier 0's: at Tier 0's own,
        /// the receiver's work (a GC included) would compete with Tier 0. -1 sends at the caller's priority.
        /// </summary>
        public static int Send(int connection, int code, int value, int priority)
        {
            if ((uint)code > MaxPulseCode)
            {
                return EINVAL;
            }

            return Native.MsgSendPulse(connection, priority, code, value) == -1 ? Native.Errno() : 0;
        }

        /// <summary>Waits for a pulse on <paramref name="channel"/>. Errno; the pulse's code and value on success.</summary>
        // SAFETY: the native helper writes one int through each pointer, to locals.
        public static unsafe int Receive(int channel, out int code, out int value)
        {
            int c, v;
            int error = Native.ReceivePulse(channel, &c, &v);
            code = c;
            value = v;
            return error;
        }

        /// <summary>
        /// Waits for a pulse with <paramref name="code"/> on <paramref name="channel"/> until CLOCK_MONOTONIC reaches
        /// <paramref name="deadlineNanoseconds"/> (absolute; a passed deadline still takes a queued pulse, so it polls).
        /// Pulses with other codes are dropped. Errno: 0 with the pulse's value, or ETIMEDOUT.
        /// </summary>
        // SAFETY: the native helper writes one int through the pointer, to a local.
        public static unsafe int ReceiveUntil(int channel, int code, long deadlineNanoseconds, out int value)
        {
            int v = 0;
            int error = Native.ReceivePulseUntil(channel, code, deadlineNanoseconds, &v);
            value = v;
            return error;
        }

        /// <summary>
        /// Takes one pulse of any code from <paramref name="channel"/>, waiting until CLOCK_MONOTONIC reaches
        /// <paramref name="deadlineNanoseconds"/> (absolute; a passed deadline polls). Kernel pulses (negative codes)
        /// are returned too, never dropped inside the call, so a caller that budgets calls budgets pulses.
        /// <paramref name="scoid"/> identifies the sender's connection (<see cref="SenderPid"/>). 0, ETIMEDOUT, or
        /// another errno (EBADF, ESRCH for a bad channel).
        /// </summary>
        // SAFETY: the native helper writes one int through each pointer, to locals.
        public static unsafe int ReceiveAnyUntil(int channel, long deadlineNanoseconds, out int code, out int value, out int scoid)
        {
            int c = 0, v = 0, s = 0;
            int error = Native.ReceiveAnyPulseUntil(channel, deadlineNanoseconds, &c, &v, &s);
            code = c;
            value = v;
            scoid = s;
            return error;
        }

        /// <summary>The pid of the process behind <paramref name="scoid"/>, from the kernel, or -errno.</summary>
        public static int SenderPid(int scoid) => Native.SenderPid(scoid);

        /// <summary>Closes a connection from <see cref="Connect"/> or <see cref="Open"/>. Errno.</summary>
        [Allocates]
        public static int Disconnect(int connection) => Native.ConnectDetach(connection) == -1 ? Native.Errno() : 0;

        /// <summary>Destroys a channel from <see cref="CreateChannel"/>. Errno.</summary>
        [Allocates]
        public static int DestroyChannel(int channel) => Native.ChannelDestroy(channel) == -1 ? Native.Errno() : 0;

        #endregion

        #region Fields

        private const int ChannelFixedPriority = 1;
        private const uint SideChannel = 0x40000000;
        private const int NameMax = 127;
        private const uint MaxPulseCode = 127;
        private const int EINVAL = 22;
        private const int ENAMETOOLONG = 78;

        #endregion
    }

    /// <summary>This process.</summary>
    public static class Process
    {
        #region Properties

        /// <summary>The process id (getpid).</summary>
        public static int Id => Native.GetPid();

        #endregion
    }

    /// <summary>
    /// Events in QNX's kernel trace (Momentics System Profiler, tracelogger): user codes 0-1023, two values each.
    /// Costs one kernel call; recorded only while a logger runs. Needs no special ability.
    /// </summary>
    public static class Trace
    {
        #region Methods

        /// <summary>Logs user event <paramref name="code"/> with two values. Errno.</summary>
        public static int Event(int code, uint first, uint second) =>
            Native.TraceLogi(code, first, second) == -1 ? Native.Errno() : 0;

        #endregion
    }

    // SAFETY: libc kernel calls with QNX 8's prototypes (clock_gettime's struct timespec is two 64-bit fields;
    // MsgSendPulse's value is a long; ConnectAttach's nd and index unsigned) and native/qclr_rt.c's helpers, which write
    // only through the out pointers given (int or 64-bit locals) and read their own struct _pulse. None keeps a pointer
    // after returning.
    internal static unsafe class Native
    {
        #region Methods

        [DllImport("libc", EntryPoint = "clock_gettime")]
        internal static extern int ClockGetTime(int clock, Clock.TimeSpec* time);

        [DllImport("libc", EntryPoint = "qclr_rt_sleep_until")]
        internal static extern int SleepUntil(long deadlineNs, ulong toleranceNs);

        [DllImport("libc", EntryPoint = "procmgr_timer_tolerance")]
        internal static extern int ProcmgrTimerTolerance(int pid, ulong* newTolerance, ulong* oldTolerance);

        [DllImport("libc", EntryPoint = "qclr_rt_clock_cycles")]
        internal static extern ulong ClockCycles();

        [DllImport("libc", EntryPoint = "qclr_rt_cycles_per_second")]
        internal static extern ulong CyclesPerSecond();

        [DllImport("libc", EntryPoint = "qclr_rt_set_scheduling")]
        internal static extern int SetScheduling(int policy, int priority);

        [DllImport("libc", EntryPoint = "qclr_rt_set_sporadic")]
        internal static extern int SetSporadic(int priority, int lowPriority, long budgetNs, long periodNs, int maxReplenishments);

        [DllImport("libc", EntryPoint = "qclr_rt_current_priority")]
        internal static extern int CurrentPriority();

        [DllImport("libc", EntryPoint = "qclr_rt_set_runmask")]
        internal static extern int SetRunmask(uint mask);

        [DllImport("libc", EntryPoint = "qclr_rt_receive_pulse")]
        internal static extern int ReceivePulse(int chid, int* code, int* value);

        [DllImport("libc", EntryPoint = "qclr_rt_receive_pulse_until")]
        internal static extern int ReceivePulseUntil(int chid, int code, long deadlineNs, int* value);

        [DllImport("libc", EntryPoint = "qclr_rt_receive_any_pulse_until")]
        internal static extern int ReceiveAnyPulseUntil(int chid, long deadlineNs, int* code, int* value, int* scoid);

        [DllImport("libc", EntryPoint = "qclr_rt_sender_pid")]
        internal static extern int SenderPid(int scoid);

        [Allocates]
        [DllImport("libc", EntryPoint = "qclr_rt_channel_create_pool")]
        internal static extern int ChannelCreatePool(uint flags, uint pulses);

        [DllImport("libc", EntryPoint = "getpid")]
        internal static extern int GetPid();

        [Allocates]
        [DllImport("libc", EntryPoint = "ChannelCreate")]
        internal static extern int ChannelCreate(int flags);

        [Allocates]
        [DllImport("libc", EntryPoint = "ChannelDestroy")]
        internal static extern int ChannelDestroy(int chid);

        [Allocates]
        [DllImport("libc", EntryPoint = "ConnectAttach")]
        internal static extern int ConnectAttach(uint nd, int pid, int chid, uint index, int flags);

        [Allocates]
        [DllImport("libc", EntryPoint = "ConnectDetach")]
        internal static extern int ConnectDetach(int coid);

        [Allocates]
        [DllImport("libc", EntryPoint = "name_open")]
        internal static extern int NameOpen(byte* name, int flags);

        [DllImport("libc", EntryPoint = "MsgSendPulse")]
        // value is a long in QNX 8 (the 64-bit pulse value); passing long sign-extends a negative int.
        internal static extern int MsgSendPulse(int coid, int priority, int code, long value);

        // Read right after the failing call: nothing in between touches errno (no runtime, no GC).
        [DllImport("libc", EntryPoint = "qclr_rt_errno")]
        internal static extern int Errno();

        [DllImport("libc", EntryPoint = "trace_logi")]
        internal static extern int TraceLogi(int code, uint first, uint second);

        #endregion
    }
}
