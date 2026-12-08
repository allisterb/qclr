using System;

namespace QClr.Qnx
{
    /// <summary>
    /// What QNX says about this process's real-time behaviour, read on demand (task 0016, step 3): each thread's
    /// state, current and assigned priority, policy, last CPU and CPU time, from procfs (<c>DCMD_PROC_TIDSTATUS</c> on
    /// <c>/proc/self/ctl</c>; a process may read its own without extra abilities). Each call costs a procnto message per
    /// thread plus a few more, and a name lookup per thread, so take snapshots for diagnostics, not in a control loop. nanoCLR runs every managed thread on one
    /// OS thread (<see cref="ProcessSnapshot.CallingThreadId"/>); Mono runs each on its own.
    /// </summary>
    public static class RealTimeDiagnostics
    {
        #region Methods

        /// <summary>A snapshot of the process and its threads.</summary>
        /// <exception cref="QnxException">procfs could not be read.</exception>
        public static ProcessSnapshot Capture()
        {
            long[] process = new long[ProcessSnapshot.Count];
            int errno = NativeDiagnostics.Process(process);
            if (errno != 0)
            {
                throw new QnxException("DCMD_PROC_INFO", errno);
            }

            // Threads can start between the count and the read: retry with room for the new ones.
            int capacity = (int)process[ProcessSnapshot.ThreadsIndex] + 4;
            long[] values;
            int found;
            for (;;)
            {
                values = new long[capacity * ThreadSnapshot.Count];
                found = NativeDiagnostics.Threads(values);
                if (found < 0)
                {
                    throw new QnxException("DCMD_PROC_TIDSTATUS", -found);
                }

                if (found <= capacity)
                {
                    break;
                }

                capacity = found + 4;
            }

            ThreadSnapshot[] threads = new ThreadSnapshot[found];
            for (int i = 0; i < found; i++)
            {
                int tid = (int)values[i * ThreadSnapshot.Count];
                threads[i] = new ThreadSnapshot(values, i * ThreadSnapshot.Count, NativeDiagnostics.ThreadName(tid));
            }

            return new ProcessSnapshot(process, threads);
        }

        #endregion
    }

    /// <summary>A QNX thread state (<c>sys/states.h</c>).</summary>
    public enum QnxThreadState
    {
        Dead = 0,
        Running = 1,
        Ready = 2,
        Stopped = 3,
        Send = 4,
        Receive = 5,
        Reply = 6,
        MqSend = 7,
        MqReceive = 8,
        WaitPage = 9,
        SigSuspend = 10,
        SigWaitInfo = 11,
        NanoSleep = 12,
        Mutex = 13,
        CondVar = 14,
        Join = 15,
        Interrupt = 16,
        Semaphore = 17,
        WaitContext = 18,
        RwLockRead = 19,
        RwLockWrite = 20,
        Barrier = 21,
        Pipe = 22,
    }

    /// <summary>A QNX scheduling policy (<c>sched.h</c>).</summary>
    public enum QnxSchedulingPolicy
    {
        Fifo = 1,
        RoundRobin = 2,
        Other = 3,
        Sporadic = 4,
    }

    /// <summary>A process at one moment (<see cref="RealTimeDiagnostics.Capture"/>).</summary>
    public sealed class ProcessSnapshot
    {
        #region Constructors

        internal ProcessSnapshot(long[] values, ThreadSnapshot[] threads)
        {
            ProcessId = (int)values[0];
            ClockPeriodNanoseconds = values[1];
            UserNanoseconds = values[2];
            SystemNanoseconds = values[3];
            PrivateMemoryBytes = values[4];
            CallingThreadId = (int)values[6];
            TimestampNanoseconds = values[7];
            Threads = threads;
        }

        #endregion

        #region Properties

        public int ProcessId { get; }

        /// <summary>
        /// The kernel's clock period (<c>ClockPeriod</c>): the granularity of ordinary timers and round-robin slices.
        /// Shorter timeouts get high-resolution timers.
        /// </summary>
        public long ClockPeriodNanoseconds { get; }

        /// <summary>CPU time, all threads. QNX 8 counts kernel time here too: <see cref="SystemNanoseconds"/> stays 0.</summary>
        public long UserNanoseconds { get; }

        /// <summary>CPU time in the kernel, all threads, where QNX reports it apart (0 on QNX 8 as measured).</summary>
        public long SystemNanoseconds { get; }

        /// <summary>
        /// MAP_PRIVATE memory. QNX 8 commits all memory when it is mapped, so the process never waits for a page.
        /// </summary>
        public long PrivateMemoryBytes { get; }

        /// <summary>
        /// The OS thread that took the snapshot (nanoCLR: the one running every managed thread). Its
        /// <see cref="ThreadSnapshot.State"/> is <see cref="QnxThreadState.Reply"/>: it is waiting for procnto, which is
        /// reading the threads.
        /// </summary>
        public int CallingThreadId { get; }

        /// <summary>CLOCK_MONOTONIC when the snapshot was taken.</summary>
        public long TimestampNanoseconds { get; }

        public ThreadSnapshot[] Threads { get; }

        #endregion

        #region Methods

        public override string ToString() =>
            "pid " + ProcessId + ": " + Threads.Length + " threads, cpu user " + UserNanoseconds / 1000000 + " ms, system " +
            SystemNanoseconds / 1000000 + " ms, clock period " + ClockPeriodNanoseconds / 1000 + " us";

        #endregion

        #region Fields

        internal const int Count = 8;
        internal const int ThreadsIndex = 5;

        #endregion
    }

    /// <summary>One OS thread at one moment.</summary>
    public sealed class ThreadSnapshot
    {
        #region Constructors

        internal ThreadSnapshot(long[] values, int at, string name)
        {
            Id = (int)values[at];
            State = (QnxThreadState)values[at + 1];
            Priority = (int)values[at + 2];
            BasePriority = (int)values[at + 3];
            Policy = (QnxSchedulingPolicy)values[at + 4];
            LastCpu = (int)values[at + 5];
            CpuNanoseconds = values[at + 6];
            StartNanoseconds = values[at + 7];
            Name = name;
        }

        #endregion

        #region Properties

        public int Id { get; }

        /// <summary>The thread's name (<c>pthread_setname_np</c>), or null.</summary>
        public string Name { get; }

        public QnxThreadState State { get; }

        /// <summary>The priority it runs at now, including any inherited through a message or a mutex.</summary>
        public int Priority { get; }

        /// <summary>
        /// The priority QNX holds as its own (<c>real_priority</c>). Receiving a message sets it, as well as
        /// <see cref="Priority"/>, to the sender's, and a server thread keeps it until it receives again: on Mono a
        /// channel's thread runs the rest of a handler, after its reply, at the client's priority. nanoCLR resets its
        /// runtime thread itself when the message is handled.
        /// </summary>
        public int BasePriority { get; }

        /// <summary>
        /// Running above <see cref="BasePriority"/>: a higher-priority thread waiting on a mutex it holds is lending it
        /// priority (QNX mutex priority inheritance). A message's priority shows in both priorities instead, so it does
        /// not count here.
        /// </summary>
        public bool PriorityInherited => Priority > BasePriority;

        public QnxSchedulingPolicy Policy { get; }

        /// <summary>The CPU it last ran on.</summary>
        public int LastCpu { get; }

        /// <summary>CPU time, user and kernel, since it started.</summary>
        public long CpuNanoseconds { get; }

        /// <summary>When it started (the time of day, in nanoseconds since 1970).</summary>
        public long StartNanoseconds { get; }

        #endregion

        #region Methods

        public override string ToString() =>
            "tid " + Id + (Name == null ? "" : " '" + Name + "'") + " " + StateName(State) + " priority " + Priority +
            (PriorityInherited ? " (inherited, base " + BasePriority + ")" : "") + " " + PolicyName(Policy) + " cpu " +
            CpuNanoseconds / 1000000 + " ms on " + LastCpu;

        // Names spelled out: nanoFramework's enum ToString gives the number. A switch, not a table, so the class gains no
        // field (fields are part of the native contract hash).
        private static string StateName(QnxThreadState state)
        {
            switch (state)
            {
                case QnxThreadState.Dead: return "Dead";
                case QnxThreadState.Running: return "Running";
                case QnxThreadState.Ready: return "Ready";
                case QnxThreadState.Stopped: return "Stopped";
                case QnxThreadState.Send: return "Send";
                case QnxThreadState.Receive: return "Receive";
                case QnxThreadState.Reply: return "Reply";
                case QnxThreadState.MqSend: return "MqSend";
                case QnxThreadState.MqReceive: return "MqReceive";
                case QnxThreadState.WaitPage: return "WaitPage";
                case QnxThreadState.SigSuspend: return "SigSuspend";
                case QnxThreadState.SigWaitInfo: return "SigWaitInfo";
                case QnxThreadState.NanoSleep: return "NanoSleep";
                case QnxThreadState.Mutex: return "Mutex";
                case QnxThreadState.CondVar: return "CondVar";
                case QnxThreadState.Join: return "Join";
                case QnxThreadState.Interrupt: return "Interrupt";
                case QnxThreadState.Semaphore: return "Semaphore";
                case QnxThreadState.WaitContext: return "WaitContext";
                case QnxThreadState.RwLockRead: return "RwLockRead";
                case QnxThreadState.RwLockWrite: return "RwLockWrite";
                case QnxThreadState.Barrier: return "Barrier";
                case QnxThreadState.Pipe: return "Pipe";
                default: return "state " + (int)state;
            }
        }

        private static string PolicyName(QnxSchedulingPolicy policy)
        {
            switch (policy)
            {
                case QnxSchedulingPolicy.Fifo: return "FIFO";
                case QnxSchedulingPolicy.RoundRobin: return "RR";
                case QnxSchedulingPolicy.Other: return "OTHER";
                case QnxSchedulingPolicy.Sporadic: return "SPORADIC";
                default: return "policy " + (int)policy;
            }
        }

        #endregion

        #region Fields

        internal const int Count = 8;

        #endregion
    }
}
