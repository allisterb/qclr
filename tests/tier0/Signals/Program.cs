// Tier 0's StopSignals (QCLR task 0031): built with QClr.Rt by tools/qclr_native_build.py and run by
// tools/qclr_tier0_test.py on a QNX target.
// No argument: holds the stop signals, then sends itself each of SIGTERM, SIGINT, SIGHUP and SIGQUIT and writes to a
// pipe with no reader; the program goes on, each signal's own bit is pending, and the write fails with EPIPE (SIGPIPE
// then pending too). Each result is a
// "[T0] check name=... pass=0|1 value=..." line; exits 42.
// "restore": holds, sends itself SIGTERM, then Restore delivers it: the program ends by SIGTERM (exit status 143).
using QClr.Rt;
using QClr.Rt.Qnx;

// SAFETY: pointers only to locals (a two-int pipe array, one byte), passed to libc for the call.
static unsafe class Program
{
    private static int failures;

    // SAFETY: sigpending writes one sigset_t (a 64-bit word on QNX 8) into a local.
    private static bool IsPending(int signal)
    {
        ulong set = 0;
        return Libc.SignalPending(&set) == 0 && (set & 1UL << (signal - 1)) != 0;
    }

    // SAFETY: integers only; sends a signal to a process (here, itself).
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill")]
    private static extern int Kill(int pid, int signal);

    // SAFETY: writes two file descriptors into fds, a stackalloc of two ints.
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "pipe")]
    private static extern int Pipe(int* fds);

    static int Main()
    {
        int pid = Process.Id;
        int error = StopSignals.Hold();
        if (Runtime.ArgumentCount > 1)
        {
            Check("restore_hold", error == 0, error);
            Kill(pid, Libc.SIGTERM);
            Check("restore_pending", StopSignals.Pending(), 0);
            Runtime.WriteLine("[T0] restoring");
            StopSignals.Restore();
            Runtime.WriteLine("not reached: SIGTERM did not end the program");
            return 1;
        }

        Check("hold", error == 0 && StopSignals.Holding, error);
        error = StopSignals.Hold();
        Check("hold_again_busy", error == Libc.EBUSY, error);
        Check("nothing_pending", !StopSignals.Pending(), 0);

        // each check is the signal's own bit: reaching it at all shows the signal didn't end the program
        Kill(pid, Libc.SIGTERM);
        Check("held_sigterm", IsPending(Libc.SIGTERM) && StopSignals.Pending(), 0);
        Kill(pid, Libc.SIGINT);
        Check("held_sigint", IsPending(Libc.SIGINT), 0);
        Kill(pid, Libc.SIGHUP);
        Check("held_sighup", IsPending(Libc.SIGHUP), 0);
        Kill(pid, Libc.SIGQUIT);
        Check("held_sigquit", IsPending(Libc.SIGQUIT), 0);

        // a pipe with its read end closed: the write raises SIGPIPE, which is held, so it fails with EPIPE instead
        int* fds = stackalloc int[2];
        error = Pipe(fds) == 0 ? 0 : Libc.Errno();
        Check("pipe", error == 0, error);
        Libc.Close(fds[0]);
        byte one = 1;
        long written = Libc.Write(fds[1], &one, 1);
        error = Libc.Errno();
        Check("sigpipe_write_fails", written == -1 && error == Libc.EPIPE && IsPending(Libc.SIGPIPE), error);
        Libc.Close(fds[1]);

        Runtime.Write("[T0] summary failures=");
        Runtime.Write(failures);
        Runtime.Write("\n");
        return failures == 0 ? 42 : 1;
    }

    private static void Check(string name, bool pass, long value)
    {
        Runtime.Write("[T0] check name=");
        Runtime.Write(name);
        Runtime.Write(pass ? " pass=1 value=" : " pass=0 value=");
        Runtime.Write(value);
        Runtime.Write("\n");
        if (!pass)
        {
            failures++;
        }
    }
}
