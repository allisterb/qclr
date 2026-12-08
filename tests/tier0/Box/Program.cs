// Tier 0's boxing test (QCLR task 0017): a box the JIT cannot remove (a struct passed as object to a method that isn't
// inlined and stores it in a static) needs a heap object, so it must fail: at link time on the allocator (RhpNewFast)
// or, if it reaches RuntimeExports.RhBox, at run time with reason 71 (Runtime.ReasonAllocation).
// tools/qclr_tier0_test.py checks which.
using System.Runtime.CompilerServices;
using QClr.Rt;

static class Program
{
    private struct Sample
    {
        public int Value;
    }

    private static object stored;

    static int Main()
    {
        Store(new Sample { Value = Runtime.ArgumentCount });
        return stored == null ? 1 : 42;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Store(object value) => stored = value;
}
