// SAFETY MODULE: the calling thread's scheduling for the Mono tier (task 0031): pthread_setschedparam and
// pthread_getschedparam on pthread_self(), SchedGet, and ThreadCtl(_NTO_TCTL_RUNMASK).
// Preconditions: struct sched_param matches QNX 8's (sys/target_nto.h): priority (int32, 0), current priority (4),
// sporadic low priority (8), max replenishments (12), replenishment period (16) and initial budget (32) as timespecs of
// two 64-bit fields; 48 bytes. Policies FIFO 1, RR 2, OTHER 3, SPORADIC 4; _NTO_TCTL_RUNMASK 4 (sched.h, neutrino.h).
// Invariants: every struct passed is a local SchedParam of 64 bytes, zeroed then filled, so the kernel reads and writes
// within it; no pointer is kept after a call.
// Tests: tools/qclr_sched_test.py:set_fifo, tools/qclr_sched_test.py:set_round_robin, tools/qclr_sched_test.py:sporadic,
// tools/qclr_sched_test.py:sporadic_fields, tools/qclr_sched_test.py:bad_priority_refused,
// tools/qclr_sched_test.py:pin_cpu0, tools/qclr_sched_test.py:pin_empty_refused
// Mitigations: the struct is a 64-byte blob with explicit offsets (QNX's is 48), so a smaller drift reads a wrong
// value, never outside it, and sporadic_fields reads every sporadic field back; errors come back as errno for
// Scheduling to throw.
using System.Runtime.InteropServices;

namespace QClr.Qnx
{
    /// <summary>libc scheduling calls for <see cref="Scheduling"/>, on the calling thread. Each returns errno (0: ok).</summary>
    // SAFETY: each call gets a pointer to a local 64-byte SchedParam (or a policy int) for the call only.
    internal static unsafe class NativeScheduling
    {
        #region Methods

        internal static int Set(int policy, int priority)
        {
            var param = new SchedParam { Priority = priority };
            return Libc.pthread_setschedparam(Libc.pthread_self(), policy, &param);
        }

        internal static int SetSporadic(int priority, int lowPriority, long budgetNs, long periodNs, int maxReplenishments)
        {
            var param = new SchedParam
            {
                Priority = priority,
                LowPriority = lowPriority,
                MaxReplenishments = maxReplenishments,
                PeriodSeconds = periodNs / NsPerSecond,
                PeriodNanoseconds = periodNs % NsPerSecond,
                BudgetSeconds = budgetNs / NsPerSecond,
                BudgetNanoseconds = budgetNs % NsPerSecond,
            };
            return Libc.pthread_setschedparam(Libc.pthread_self(), SchedSporadic, &param);
        }

        /// <summary>The calling thread's priority now (running: with anything inherited) or as assigned.</summary>
        internal static int Priority(bool running, out int priority)
        {
            SchedParam param = default;
            if (Libc.SchedGet(0, 0, &param) == -1)
            {
                priority = -1;
                return Marshal.GetLastPInvokeError();
            }
            priority = running ? param.CurrentPriority : param.Priority;
            return 0;
        }

        internal static int Policy(out int policy)
        {
            int value;
            SchedParam param = default;
            int error = Libc.pthread_getschedparam(Libc.pthread_self(), &value, &param);
            policy = error == 0 ? value : -1;
            return error;
        }

        /// <summary>The sporadic fields as the kernel holds them (for the on-target checks).</summary>
        internal static int Sporadic(out int lowPriority, out int maxReplenishments, out long periodNs, out long budgetNs)
        {
            int policy;
            SchedParam param = default;
            int error = Libc.pthread_getschedparam(Libc.pthread_self(), &policy, &param);
            if (error != 0)
            {
                lowPriority = maxReplenishments = -1;
                periodNs = budgetNs = -1;
                return error;
            }
            lowPriority = param.LowPriority;
            maxReplenishments = param.MaxReplenishments;
            periodNs = param.PeriodSeconds * NsPerSecond + param.PeriodNanoseconds;
            budgetNs = param.BudgetSeconds * NsPerSecond + param.BudgetNanoseconds;
            return error;
        }

        internal static int Pin(uint mask) =>
            Libc.ThreadCtl(TctlRunmask, (void*)(nuint)mask) == -1 ? Marshal.GetLastPInvokeError() : 0;

        #endregion

        #region Fields

        private const int SchedSporadic = 4;
        private const int TctlRunmask = 4;
        private const long NsPerSecond = 1000000000;

        #endregion

        #region Child types

        /// <summary>struct sched_param (QNX 8, 48 bytes) in a 64-byte blob.</summary>
        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct SchedParam
        {
            [FieldOffset(0)] internal int Priority;
            [FieldOffset(4)] internal int CurrentPriority;
            [FieldOffset(8)] internal int LowPriority;
            [FieldOffset(12)] internal int MaxReplenishments;
            [FieldOffset(16)] internal long PeriodSeconds;
            [FieldOffset(24)] internal long PeriodNanoseconds;
            [FieldOffset(32)] internal long BudgetSeconds;
            [FieldOffset(40)] internal long BudgetNanoseconds;
        }

        // SAFETY: QNX 8 prototypes; each reads or writes only the struct or int its pointer names, during the call.
        private static class Libc
        {
            private const string Lib = "libc";

            [DllImport(Lib)]
            internal static extern int pthread_self();

            // returns errno itself (pthread functions don't set errno)
            [DllImport(Lib)]
            internal static extern int pthread_setschedparam(int thread, int policy, SchedParam* param);

            [DllImport(Lib)]
            internal static extern int pthread_getschedparam(int thread, int* policy, SchedParam* param);

            // pid 0, tid 0: the calling thread
            [DllImport(Lib, SetLastError = true)]
            internal static extern int SchedGet(int pid, int tid, SchedParam* param);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int ThreadCtl(int command, void* data);
        }

        #endregion
    }
}
