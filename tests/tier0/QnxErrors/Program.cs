// Tier 0's QNX API failure paths (QCLR task 0017 step 2): built with QClr.Rt by tools/qclr_native_build.py and run by
// tools/qclr_tier0_test.py on a QNX target.
// No argument: each QClr.Rt.Qnx call given a bad argument returns its error (errno or -errno) instead of failing, as a
// "[T0] check name=... pass=0|1 value=..." line, and a PeriodicTimer whose loop overruns skips the missed periods and
// keeps going; exits 42.
// One argument picks a call that must fail fast with its reason code (Runtime.Reason*):
//   zeroperiod    new PeriodicTimer(0)                                  -> 68
//   defaulttimer  default(PeriodicTimer).Wait()                         -> 70
//   nohrtimer     Wait with a sub-tick tolerance, ability dropped       -> 76
// Bad values come from the argument count where the compiler could otherwise fold them.
using System;
using QClr.Rt;
using QClr.Rt.Qnx;

static class Program
{
    // Errno values as measured on QNX 8.0 (QEMU x86_64 and Pi 4 aarch64).
    private const int EBADF = 9;
    private const int EINVAL = 22;
    private const int ENAMETOOLONG = 78;
    private const long PeriodNs = 2000000;

    // sys/procmgr.h (QNX 8.0).
    private const uint AidHighResolutionTimer = 66;
    private const uint AidEol = 0xffff;
    private const uint AopDeny = 0x00010000;
    private const uint AopLock = 0x00080000;
    private const uint AdnRoot = 0x10000000;
    private const uint AdnNonroot = 0x20000000;
    private static int failures;

    // Variadic in C; one extra argument goes in a register on both x86_64 and aarch64 QNX.
    // SAFETY: integers only, no memory crosses; the variadic call is sound only for the register-passed case above
    // (on x86_64, %al is left unset; libc's prologue only tests it for nonzero before saving vector registers).
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "procmgr_ability")]
    private static extern int ProcmgrAbility(int pid, uint ability, uint end);

    // opens and closes connections (Pulses.Open, Disconnect): QCLR2010, should it build with the analyzer
    [Allocates]
    static int Main()
    {
        int argc = Runtime.ArgumentCount; // 2 in every fault mode
        if (argc > 1)
        {
            ReadOnlySpan<byte> mode = Runtime.Argument(1);
            if (Is(mode, "zeroperiod"))
            {
                var bad = new PeriodicTimer(argc - 2);
                Runtime.Write(bad.NextDeadline);
            }
            else if (Is(mode, "defaulttimer"))
            {
                PeriodicTimer unset = default;
                Runtime.Write(unset.Wait());
            }
            else if (Is(mode, "nohrtimer"))
            {
                // Drop (and lock) the high-resolution timer ability: a sub-tick sleep is then refused (EPERM), and Wait
                // must fail fast rather than spin.
                int dropped = ProcmgrAbility(0, AdnRoot | AdnNonroot | AopDeny | AopLock | AidHighResolutionTimer, AidEol);
                Runtime.Write("[T0] ability_dropped=");
                Runtime.Write(dropped);
                Runtime.Write("\n");
                Clock.SetTimerTolerance(1000);
                var refused = new PeriodicTimer(PeriodNs);
                Runtime.Write(refused.Wait());
            }
            else
            {
                Runtime.Fail(2, "unknown mode");
            }

            Runtime.WriteLine("\nnot reached: the call did not fail fast");
            return 1;
        }

        // Scheduling: a rejected change leaves the thread as it was.
        int before = Scheduling.CurrentPriority;
        int error = Scheduling.Set(SchedulingPolicy.Fifo, 299 + argc);
        Check("set_priority_300", error == EINVAL, error);
        Check("set_priority_300_unchanged", Scheduling.CurrentPriority == before, Scheduling.CurrentPriority);
        error = Scheduling.Pin((uint)(argc - 1));
        Check("pin_empty_mask", error == EINVAL, error);

        // Clock: a negative tolerance is refused before reaching the kernel; a valid one still works afterwards.
        error = Clock.SetTimerTolerance(-argc);
        Check("timer_tolerance_negative", error == EINVAL, error);
        error = Clock.SetTimerTolerance(1000);
        Check("timer_tolerance_after_negative", error == 0, error);
        error = Clock.SetTimerTolerance(argc - 1);
        Check("timer_tolerance_restore", error == 0, error);
        error = Clock.SetTimerTolerance(1000);
        Check("timer_tolerance_again", error == 0, error);

        // Pulses: a name over 127 characters is refused without calling name_open; one of exactly 127 reaches it and
        // fails as an unknown name. A pulse to a connection that doesn't exist fails.
        int coid = Pulses.Open(
            "qclr-tier0-name-too-long-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        Check("name_open_128", coid == -ENAMETOOLONG, coid);
        coid = Pulses.Open(
            "qclr-tier0-name-max-len-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        Check("name_open_127_missing", coid < 0 && coid != -ENAMETOOLONG, coid);
        error = Pulses.Send(12344 + argc, 5, 1, 10);
        Check("pulse_send_bad_connection", error == EBADF, error);
        error = Pulses.Send(12344 + argc, 127 + argc, 1, 10);
        Check("pulse_send_bad_code", error == 22, error);
        coid = Pulses.Open("qclr\ttab");
        Check("name_open_control_char", coid == -22, coid);
        error = Pulses.Disconnect(12344 + argc);
        Check("disconnect_bad_connection", error != 0, error);
        error = Clock.SleepUntil(-argc);
        Check("sleep_until_negative", error == 22, error);
        error = Clock.SleepUntil(Clock.MonotonicNanoseconds - 1000000);
        Check("sleep_until_past", error == 0, error);

        // PeriodicTimer: one loop body runs ~3.5 periods, so the next Wait skips the periods already past (Missed >= 2)
        // and returns at once; the one after that is back on the schedule.
        var timer = new PeriodicTimer(PeriodNs);
        timer.Wait();
        long busyUntil = Clock.MonotonicNanoseconds + PeriodNs * 7 / 2;
        while (Clock.MonotonicNanoseconds < busyUntil)
        {
        }

        long late = timer.Wait();
        Check("overrun_missed", timer.Missed >= 2, timer.Missed);
        Check("overrun_wait_returns", late >= 0 && late < PeriodNs, late);
        long deadline = timer.NextDeadline;
        late = timer.Wait();
        Check("overrun_next_on_schedule", late >= 0 && late < PeriodNs && timer.NextDeadline == deadline + PeriodNs,
            late);

        Runtime.Write("[T0] summary failures=");
        Runtime.Write(failures);
        Runtime.Write("\n");
        return failures == 0 ? 42 : 1;
    }

    private static bool Is(ReadOnlySpan<byte> argument, string name)
    {
        if (argument.Length != name.Length)
        {
            return false;
        }

        for (int i = 0; i < name.Length; i++)
        {
            if (argument[i] != name[i])
            {
                return false;
            }
        }

        return true;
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
