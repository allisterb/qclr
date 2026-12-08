using System;
using System.Runtime.InteropServices;

namespace QClr.Qnx
{
    /// <summary>
    /// The Mono tier's diagnostics natives: the nanoCLR natives' surface (src/QClr.Qnx/NativeDiagnostics.cs) over libc.
    /// Offsets and commands are QNX 8's for x86_64 and aarch64, checked by tools/qnx-diag/qnx_diag_layout.c.
    /// </summary>
    internal static unsafe class NativeDiagnostics
    {
        #region Methods

        internal static int Process(long[] values)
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

        internal static int Threads(long[] values)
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

        internal static string ThreadName(int tid)
        {
            byte* name = stackalloc byte[NameMax];
            return Libc.pthread_getname_np(tid, name, NameMax) != 0 || name[0] == 0
                ? null
                : Marshal.PtrToStringUTF8((IntPtr)name);
        }

        // devctl, retried while a signal (Boehm's GC suspend, for one) interrupts it. Errno.
        private static int Devctl(int fd, int command, void* data, int size)
        {
            int error;
            do
            {
                error = Libc.devctl(fd, command, data, (nuint)size, null);
            }
            while (error == EINTR);

            return error;
        }

        private static long NowNanoseconds()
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
        private static class Libc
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
