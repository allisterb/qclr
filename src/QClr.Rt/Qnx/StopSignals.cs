// SAFETY MODULE: holding the signals that ask a Tier 0 program to stop (task 0031): one sigprocmask to block them,
// sigpending to see one waiting, one sigprocmask to put the old mask back.
// Preconditions: none from callers (no pointer crosses the API); Hold runs before the program creates threads if
// those threads must not take a stop signal's default action (they inherit the mask; threads already running don't).
// Invariants: every pointer is to a local or a field holding one sigset_t (QNX 8's is a single 64-bit word,
// sys/target_nto.h; signal n at bit n - 1), which sigprocmask and sigpending read or write in place and don't keep.
// Tests: tools/qclr_tier0_test.py:hold, tools/qclr_tier0_test.py:hold_again_busy, tools/qclr_tier0_test.py:held_sigterm,
// tools/qclr_tier0_test.py:held_sigint, tools/qclr_tier0_test.py:held_sighup, tools/qclr_tier0_test.py:held_sigquit,
// tools/qclr_tier0_test.py:sigpipe_write_fails, tools/qclr_tier0_test.py:signals-restore
// Mitigations: Restore is a no-op unless Hold succeeded, so it can't install a mask it never saved; Hold refuses a
// second hold (EBUSY) rather than overwrite the saved mask.
namespace QClr.Rt.Qnx
{
    /// <summary>
    /// Holds the signals that ask a program to stop (SIGHUP, SIGINT, SIGQUIT, SIGPIPE, SIGTERM), so it can notice one,
    /// finish cleanly (stop motors, centre servos, put pins back) and only then end. Poll <see cref="Pending"/> in the
    /// main loop; <see cref="Restore"/> last, which delivers any still pending. SIGPIPE held makes a write to a closed
    /// pipe fail with EPIPE instead of ending the program. SIGKILL can't be held.
    /// <para>The mask is per thread: <see cref="Hold"/> and <see cref="Restore"/> on the same (main) thread, and hold
    /// before creating threads (they inherit it); a thread that already exists and doesn't block these signals can still
    /// take one. A SIGPIPE left pending by a failed write also takes effect at Restore (exit status 141).</para>
    /// </summary>
    // SAFETY: pointers only to a local or a field, each one sigset_t; see the module header.
    public static unsafe class StopSignals
    {
        #region Properties

        /// <summary>Whether the signals are held (<see cref="Hold"/> succeeded, <see cref="Restore"/> not yet called).</summary>
        public static bool Holding => _holding;

        #endregion

        #region Methods

        /// <summary>Blocks the stop signals on this thread, saving the old mask. Errno: 0, or EBUSY when already holding.</summary>
        public static int Hold()
        {
            if (_holding)
            {
                return Libc.EBUSY;
            }

            ulong held = Set;
            ulong old;
            if (Libc.SignalMask(Libc.SigBlock, &held, &old) != 0)
            {
                return Libc.Errno();
            }

            previous = old;
            _holding = true;
            return 0;
        }

        /// <summary>Whether a held stop signal is waiting.</summary>
        public static bool Pending()
        {
            ulong pending = 0;
            return Libc.SignalPending(&pending) == 0 && (pending & Set) != 0;
        }

        /// <summary>Puts the saved mask back: a pending stop signal then takes effect. Nothing if not holding.</summary>
        public static void Restore()
        {
            if (_holding)
            {
                ulong old = previous;
                _holding = false;
                Libc.SignalMask(Libc.SigSetMask, &old, null);
            }
        }

        #endregion

        #region Fields

        private const ulong Set = 1UL << (Libc.SIGHUP - 1) | 1UL << (Libc.SIGINT - 1) | 1UL << (Libc.SIGQUIT - 1)
            | 1UL << (Libc.SIGPIPE - 1) | 1UL << (Libc.SIGTERM - 1);

        private static ulong previous;
        private static bool _holding;

        #endregion
    }
}
