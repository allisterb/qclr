// Tier 0's language and implicit-check test (QCLR task 0017, step 1): built with QClr.Rt by
// tools/qclr_native_build.py and run by tools/qclr_tier0_test.py on a QNX target.
// No argument: exercises language features Tier 0 promises without a runtime (generics over structs, constrained
// interface calls on structs, [InlineArray], ref structs, function pointers, direct P/Invoke returning a value, a box
// the JIT removes, an eager static constructor storing a reference into a GC static base), each a "[T0] check name=... pass=0|1" line, then exits 42.
// One argument picks an implicit check that must fail fast with its reason code (Runtime.Reason*):
//   overflow   checked int addition          -> 66
//   narrow     checked long-to-int narrowing -> 66
//   convert    checked double-to-int         -> 66 (Math.ConvertToInt32Checked)
//   divide     int divide by zero            -> 67
//   array      static readonly int[] index   -> 64
//   nullstring a null string's Length         -> 65
// Operands come from the argument count, so no fault is a constant the compiler could fold or reject.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using QClr.Rt;

// SAFETY: exercises pointer features on purpose: text is a 4-byte stackalloc written at 0-3 and NUL-terminated before
// strlen; Sum<T> reinterprets a local and is called only with int and long (4 and 8 bytes); the function pointers
// target methods in this class with matching signatures. The imports take integers or that terminated text.
static unsafe class Program
{
    private static readonly int[] Table = { 10, 20, 30 };

    private static int failures;

    static int Main()
    {
        int argc = Runtime.ArgumentCount; // 2 in every fault mode
        if (argc > 1)
        {
            ReadOnlySpan<byte> mode = Runtime.Argument(1);
            if (Is(mode, "overflow"))
            {
                Runtime.Write(AddChecked(int.MaxValue - argc + 2, argc - 1)); // MaxValue + 1
            }
            else if (Is(mode, "narrow"))
            {
                Runtime.Write(NarrowChecked((long)int.MaxValue + argc));
            }
            else if (Is(mode, "convert"))
            {
                Runtime.Write(ConvertChecked(3.0e9 * argc));
            }
            else if (Is(mode, "divide"))
            {
                Runtime.Write(Divide(100, argc - 2));
            }
            else if (Is(mode, "array"))
            {
                Runtime.Write(ReadTable(argc + 1));
            }
            else if (Is(mode, "nullstring"))
            {
                Runtime.Write(LengthOf(argc == 2 ? null : "x"));
            }
            else
            {
                Runtime.Fail(2, "unknown mode");
            }

            Runtime.WriteLine("\nnot reached: the check did not fail fast");
            return 1;
        }

        // Buffers are filled element by element; initializer forms are SpanInit's.
        Span<int> ints = stackalloc int[4];
        for (int i = 0; i < ints.Length; i++)
        {
            ints[i] = i + 1;
        }

        Check("generic_sum_int", Sum<int>(ints) == 10, Sum<int>(ints));
        Span<long> longs = stackalloc long[2];
        longs[0] = 1L << 40;
        longs[1] = 2;
        Check("generic_sum_long", Sum<long>(longs) == (1L << 40) + 2, Sum<long>(longs));
        Check("generic_sizeof", SizeOf<Pair<long>>() == 16 && SizeOf<Pair<byte>>() == 2, SizeOf<Pair<long>>());

        Pair<int> swapped = Swap(new Pair<int> { First = 1, Second = 2 });
        Check("generic_struct", swapped.First == 2 && swapped.Second == 1, swapped.First);

        Span<Square> squares = stackalloc Square[2];
        squares[0].Side = 2;
        squares[1].Side = 3;
        Span<Rect> rects = stackalloc Rect[1];
        rects[0] = new Rect { W = 2, H = 5 };
        Check("constrained_call", TotalArea<Square>(squares) == 13 && TotalArea<Rect>(rects) == 10,
            TotalArea<Square>(squares));

        Buffer8 buffer = default;
        for (int i = 0; i < 8; i++)
        {
            buffer[i] = i * 3;
        }

        int inlineSum = 0;
        foreach (int v in buffer)
        {
            inlineSum += v;
        }

        Span<int> bufferSpan = buffer;
        Check("inline_array", inlineSum == 84 && bufferSpan.Length == 8 && bufferSpan[7] == 21, inlineSum);

        Span<byte> storage = stackalloc byte[16];
        Writer writer = new Writer(storage);
        writer.Put(7);
        writer.Put(8);
        writer.Put(9);
        Check("ref_struct", writer.Count == 3 && storage[0] == 7 && storage[2] == 9, writer.Count);

        delegate*<int, int, int> op = &Multiply;
        int product = op(6, argc + 6); // argc is 1 here
        Check("function_pointer", product == 42, product);
        delegate* unmanaged<int, int> callback = &Twice;
        Check("unmanaged_callers_only", callback(21) == 42, callback(21));

        byte* text = stackalloc byte[4];
        text[0] = (byte)'q';
        text[1] = (byte)'n';
        text[2] = (byte)'x';
        text[3] = 0;
        nuint length = strlen(text);
        Check("pinvoke_return", length == 3, (long)length);
        int absolute = abs(argc - 43);
        Check("pinvoke_int", absolute == 42, absolute);

        Check("generic_box_elided", !IsNull(argc) && IsNull<string>(null), argc);

        string tag = EagerReference.Tag;
        Check("eager_cctor_reference", tag != null && tag.Length == 1 && tag[0] == 'a', tag == null ? -1 : tag.Length);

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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AddChecked(int a, int b) => checked(a + b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int NarrowChecked(long value) => checked((int)value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ConvertChecked(double value) => checked((int)value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Divide(int a, int b) => a / b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadTable(int index) => Table[index];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LengthOf(string text) => text.Length;

    // Generics over value types: ILCompiler specializes each instantiation; no runtime lookup.
    private static long Sum<T>(Span<T> values) where T : unmanaged
    {
        long total = 0;
        for (int i = 0; i < values.Length; i++)
        {
            T v = values[i];
            total += sizeof(T) == 4 ? *(int*)&v : *(long*)&v;
        }

        return total;
    }

    private static int SizeOf<T>() where T : unmanaged => sizeof(T);

    private static Pair<T> Swap<T>(Pair<T> pair) where T : unmanaged => new Pair<T> { First = pair.Second, Second = pair.First };

    // A constrained call on a struct type parameter: no boxing.
    private static int TotalArea<T>(Span<T> shapes) where T : struct, IShape
    {
        int total = 0;
        for (int i = 0; i < shapes.Length; i++)
        {
            total += shapes[i].Area();
        }

        return total;
    }

    // `value == null` on an unconstrained T is a box in IL, which the JIT removes for value types.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsNull<T>(T value) => value == null;

    private static int Multiply(int a, int b) => a * b;

    [UnmanagedCallersOnly]
    private static int Twice(int value) => value * 2;

    [DllImport("libc")]
    private static extern nuint strlen(byte* text);

    [DllImport("libc")]
    private static extern int abs(int value);

    [DllImport("libc")]
    private static extern int getpid();

    // Not pre-initializable (it calls libc), and its only static is a reference: start-up allocates a zeroed GC static
    // base with no pre-initialized data to copy, then the eager constructor stores the literal through the write
    // barrier. A missed or late constructor leaves Tag null.
    private static class EagerReference
    {
        public static readonly string Tag = getpid() > 0 ? "a" : "b";
    }

    private interface IShape
    {
        int Area();
    }

    private struct Square : IShape
    {
        public int Side;

        public readonly int Area() => Side * Side;
    }

    private struct Rect : IShape
    {
        public int W;
        public int H;

        public readonly int Area() => W * H;
    }

    private struct Pair<T> where T : unmanaged
    {
        public T First;
        public T Second;
    }

    [InlineArray(8)]
    private struct Buffer8
    {
        private int element;
    }

    // A ref struct holding a span: a cursor over caller-provided storage.
    private ref struct Writer
    {
        private readonly Span<byte> target;
        private int count;

        public Writer(Span<byte> target)
        {
            this.target = target;
            count = 0;
        }

        public readonly int Count => count;

        public void Put(byte value) => target[count++] = value;
    }
}
