// SAFETY MODULE: process and thread diagnostics for the Mono tier: procfs devctls on /proc/self/ctl, ClockPeriod and
// pthread names.
// Preconditions: procfs_info and procfs_status field offsets and DCMD values match QNX 8 (printed by
// tools/qnx-diag/qnx_diag_layout.c on x86_64 and aarch64 for manual comparison: not asserted); the DCMDs encode the
// structs' sizes (272, 280), which the kernel won't write past and which equal the stackallocs, so a drifted offset
// reads a wrong value, never outside the buffer; the name buffer meets pthread_getname_np's minimum.
// Tests: tools/nf_qnx_ipc_test.py:rtdiag_snapshot, tools/nf_qnx_ipc_test.py:rtdiag_cpu,
// tools/nf_qnx_ipc_test.py:rtdiag_calling_state
// Mitigations: every read is within a stackalloc of the struct's full size; values past the caller's array are
// skipped, not written.
using System;
using System.Runtime.InteropServices;

namespace QClr.Qnx
{
    /// <summary>
    /// The Mono tier's diagnostics natives: the nanoCLR natives' surface (src/QClr.Qnx/NativeDiagnostics.cs) over libc.
    /// Offsets and commands are QNX 8's for x86_64 and aarch64, printed by tools/qnx-diag/qnx_diag_layout.c.
    /// </summary>
    // SAFETY: devctl fills ProcessInfoSize or ThreadStatusSize bytes of a stackalloc of exactly that size, and every
    // field read is at a constant offset inside it; pthread_getname_np writes at most NameMax bytes, NUL-terminated,
    // into a NameMax-byte buffer; the ClockPeriod and clock_gettime structs are locals.
    internal static class NativeDiagnostics
    {
        #region Methods

        // SAFETY: devctl fills ProcessInfoSize bytes of a stackalloc of that size (its DCMD encodes the same size), and
        // every read is at a constant offset inside it; ClockPeriod writes one struct into a local.
        internal static unsafe int Process(long[] values)
        {
            byte* info = stackalloc byte[ProcessInfoSize];
            int errno = WithControl(fd => Devctl(fd, DcmdProcInfo, info, ProcessInfoSize));
            if (errno != 0)
            {
                return errno;
            }

            ClockPeriodValue period;
            long clock = Libc.ClockPeriod(ClockRealtime, null, &period, 0) == -1 ? 0 : period.Nanoseconds;
            long[] all = { *(int*)info, clock, *(long*)(info + ProcessUtime), *(long*)(info + ProcessStime),
                *(long*)(info + ProcessPrivateMem), *(uint*)(info + ProcessNumThreads), Libc.pthread_self(),
                NowNanoseconds() };
            Array.Copy(all, values, Math.Min(all.Length, values.Length));
            return 0;
        }

        // SAFETY: devctl fills ThreadStatusSize bytes of a stackalloc of that size (its DCMD encodes the same size), every
        // read is at a constant offset inside it, and values past the caller's array are skipped.
        internal static unsafe int Threads(long[] values)
        {
            int found = 0;
            int errno = WithControl(fd =>
            {
                byte* status = stackalloc byte[ThreadStatusSize];
                for (int next = 1;; )
                {
                    new Span<byte>(status, ThreadStatusSize).Clear();
                    *(int*)(status + ThreadTid) = next;
                    // The first thread with a tid at or above the one asked for, and ESRCH past the last (measured,
                    // tools/qnx-diag/qnx_diag_layout.c). Any other error fails the call: a short list would look whole.
                    int error = Devctl(fd, DcmdProcTidStatus, status, ThreadStatusSize);
                    if (error != 0)
                    {
                        return error == ESRCH ? 0 : error;
                    }

                    int tid = *(int*)(status + ThreadTid);
                    int at = found * ThreadSnapshot.Count;
                    if (at + ThreadSnapshot.Count <= values.Length)
                    {
                        values[at] = tid;
                        values[at + 1] = status[ThreadState];
                        values[at + 2] = status[ThreadPriority];
                        values[at + 3] = status[ThreadRealPriority];
                        values[at + 4] = status[ThreadPolicy];
                        values[at + 5] = *(ushort*)(status + ThreadLastCpu);
                        values[at + 6] = *(long*)(status + ThreadSutime);
                        values[at + 7] = *(long*)(status + ThreadStartTime);
                    }

                    found++;
                    next = tid + 1;
                }
            });

            return errno != 0 ? -errno : found;
        }

        // SAFETY: pthread_getname_np NUL-terminates within NameMax bytes on success, so PtrToStringUTF8 stops inside the
        // buffer; on failure the buffer isn't read.
        internal static unsafe string ThreadName(int tid)
        {
            byte* name = stackalloc byte[NameMax];
            return Libc.pthread_getname_np(tid, name, NameMax) != 0 || name[0] == 0
                ? null
                : Marshal.PtrToStringUTF8((IntPtr)name);
        }

        // devctl, retried while a signal (Boehm's GC suspend, for one) interrupts it. Errno.
        // SAFETY: passes the caller's buffer and its size through to devctl unchanged.
        private static unsafe int Devctl(int fd, int command, void* data, int size)
        {
            int error;
            do
            {
                error = Libc.devctl(fd, command, data, (nuint)size, null);
            }
            while (error == EINTR);

            return error;
        }

        // SAFETY: clock_gettime writes one timespec into the local.
        private static unsafe long NowNanoseconds()
        {
            TimeSpec now;
            Libc.clock_gettime(ClockMonotonic, &now);
            return now.Seconds * 1000000000L + now.Nanoseconds;
        }

        // Opens /proc/self/ctl for one use. Errno.
        private static int WithControl(Func<int, int> use)
        {
            int fd = Libc.open("/proc/self/ctl", ReadOnly);
            if (fd == -1)
            {
                return Marshal.GetLastPInvokeError();
            }

            try
            {
                return use(fd);
            }
            finally
            {
                Libc.close(fd);
            }
        }

        #endregion

        #region Fields

        private const int DcmdProcInfo = 0x41100801;
        private const int DcmdProcTidStatus = unchecked((int)0xc1180807);
        private const int ProcessInfoSize = 272;
        private const int ProcessNumThreads = 104;
        private const int ProcessUtime = 120;
        private const int ProcessStime = 128;
        private const int ProcessPrivateMem = 192;
        private const int ThreadStatusSize = 280;
        private const int ThreadTid = 4;
        private const int ThreadPriority = 56;
        private const int ThreadRealPriority = 57;
        private const int ThreadPolicy = 58;
        private const int ThreadState = 59;
        private const int ThreadLastCpu = 62;
        private const int ThreadStartTime = 168;
        private const int ThreadSutime = 176;
        private const int ClockRealtime = 0;
        private const int ClockMonotonic = 2;
        private const int ReadOnly = 0;
        private const int ESRCH = 3;
        private const int EINTR = 4;

        // _NTO_THREAD_NAME_MAX (100) plus the terminator: pthread_getname_np fails on a shorter buffer.
        private const int NameMax = 101;

        #endregion

        #region Child types

        private struct ClockPeriodValue
        {
            internal uint Nanoseconds;
            internal int Fraction;
        }

        private struct TimeSpec
        {
            internal long Seconds;
            internal long Nanoseconds;
        }

        // devctl returns the error number itself (EOK on success), not -1 and errno.
        // SAFETY: QNX 8's prototypes; each writes only through the pointer and size it is given (devctl: bytes at data;
        // ClockPeriod: one struct _clockperiod; clock_gettime: one timespec; pthread_getname_np: length bytes) and keeps
        // none.
        private static unsafe class Libc
        {
            private const string Lib = "libc";

            [DllImport(Lib, SetLastError = true)]
            internal static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

            [DllImport(Lib)]
            internal static extern int close(int fd);

            [DllImport(Lib)]
            internal static extern int devctl(int fd, int dcmd, void* data, nuint bytes, int* info);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int ClockPeriod(int clockId, ClockPeriodValue* newValue, ClockPeriodValue* oldValue,
                int reserved);

            [DllImport(Lib)]
            internal static extern int clock_gettime(int clock, TimeSpec* time);

            // pthread_t is the thread id, an int, on QNX.
            [DllImport(Lib)]
            internal static extern int pthread_self();

            [DllImport(Lib)]
            internal static extern int pthread_getname_np(int thread, byte* name, int length);
        }

        #endregion
    }
}
