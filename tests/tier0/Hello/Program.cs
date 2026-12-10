// Tier 0's step 1 test (QCLR task 0017): built with QClr.Rt by tools/qclr_native_build.py and run on a QNX target.
// No argument: exercises spans, pre-initialized statics, a string literal, an eager static constructor and libc, then
// exits 42. "bounds": an out-of-range index, which must fail fast with reason 64. "fail": Runtime.Fail(7, ...), which
// must exit 7. Each check prints "[T0] check name=... pass=0|1".
using System;
using System.Runtime.InteropServices;
using QClr.Rt;

// SAFETY: no pointers are dereferenced (stackalloc goes into bounds-checked spans, the "bounds" mode's out-of-range
// write fails fast); getpid takes no arguments.
static unsafe class Program
{
    // Pre-initialized by ILCompiler: an array in the image, reached through the GC static base start-up fills.
    private static readonly int[] Primes = { 2, 3, 5, 7, 11, 13 };

    private static readonly string Greeting = "hello from Tier 0";

    private static int failures;

    // Not pre-initializable (it calls libc), so ILCompiler makes the type's constructor eager, run before Main. Its own
    // type: pre-initialization is all or nothing per type, and Program's statics must stay pre-initialized.
    private static class Startup
    {
        public static readonly int ProcessId = getpid();
    }

    static int Main()
    {
        if (Runtime.ArgumentCount > 1)
        {
            ReadOnlySpan<byte> mode = Runtime.Argument(1);
            if (mode.Length == 6 && mode[0] == (byte)'b')
            {
                Span<int> small = stackalloc int[4];
                int index = Runtime.ArgumentCount + 9; // out of range, and not a constant the compiler could see
                small[index] = 1;
                return 1; // not reached: fail-fast with reason 64
            }

            Runtime.Fail(7, "requested failure");
            return 1;
        }

        Runtime.WriteLine(Greeting);

        Span<long> squares = stackalloc long[8];
        for (int i = 0; i < squares.Length; i++)
        {
            squares[i] = (long)i * i;
        }

        long sum = 0;
        foreach (long s in squares)
        {
            sum += s;
        }

        Check("span", sum == 140, sum);

        int primeSum = 0;
        for (int i = 0; i < Primes.Length; i++)
        {
            primeSum += Primes[i];
        }

        Check("preinit_array", Primes.Length == 6 && primeSum == 41, primeSum);
        Check("string_literal", Greeting.Length == 17 && Greeting[0] == 'h', Greeting.Length);
        Check("eager_cctor", Startup.ProcessId > 0 && Startup.ProcessId == getpid(), Startup.ProcessId);

        Point p = new Point { X = 3, Y = 4 };
        Check("struct", p.LengthSquared() == 25, p.LengthSquared());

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

    [DllImport("libc")]
    private static extern int getpid();

    private struct Point
    {
        public int X;
        public int Y;

        public readonly int LengthSquared() => X * X + Y * Y;
    }
}
