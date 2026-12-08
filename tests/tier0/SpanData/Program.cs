// Tier 0's constant-data span test (QCLR task 0017): `ReadOnlySpan<T> x = new T[] { ... }` with constant elements is
// C#'s allocation-free way to embed a table: Roslyn points the span at data in the image (no newarr), through
// ReadOnlySpan<T>'s implicit conversion from T[] and, for elements wider than a byte, RuntimeHelpers.CreateSpan.
// Each form is a "[T0] check"; exits 42.
using System;
using QClr.Rt;

static class Program
{
    private static int failures;

    static int Main()
    {
        ReadOnlySpan<byte> bytes = new byte[] { 9, 8, 7 };
        Check("readonly_span_byte_data", bytes.Length == 3 && bytes[0] == 9 && bytes[2] == 7, bytes[0]);

        ReadOnlySpan<int> ints = new int[] { 5, 6, 7 };
        Check("readonly_span_int_data", ints.Length == 3 && ints[0] == 5 && ints[2] == 7, ints[2]);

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
