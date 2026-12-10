// Tier 0's stackalloc-initializer test (QCLR task 0017): stackalloc buffers initialized from constant data, which the
// spec's subset promises ("stackalloc"). For elements wider than a byte Roslyn reads the data through
// RuntimeHelpers.CreateSpan(ldtoken field), so ILCompiler needs the system module's ldtoken support. Each form is a
// "[T0] check"; exits 42. SpanData has the ReadOnlySpan-over-constant-data forms.
using System;
using QClr.Rt;

// SAFETY: tests stackalloc initializers; the one pointer, text, is read only at indexes 0-3 of its 4 bytes.
static unsafe class Program
{
    private static int failures;

    static int Main()
    {
        Span<int> ints = stackalloc int[] { 1, 2, 3, 4 };
        Check("stackalloc_int_init", ints[0] + ints[1] + ints[2] + ints[3] == 10, ints[3]);

        Span<long> longs = stackalloc long[] { 1L << 40, 2 };
        Check("stackalloc_long_init", longs[0] + longs[1] == (1L << 40) + 2, longs[1]);

        byte* text = stackalloc byte[] { (byte)'q', (byte)'n', (byte)'x', 0 };
        Check("stackalloc_byte_init", text[0] == 'q' && text[3] == 0, text[1]);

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
