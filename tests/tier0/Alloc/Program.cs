// Tier 0's allocation test (QCLR task 0017): a heap allocation must fail at link time, naming RhpNewFast, because
// QClr.Rt defines no allocator. tools/qclr_native_build.py --expect-link-error RhpNewFast builds it. The object escapes
// into a static field: .NET 10's JIT allocates an object that doesn't escape on the stack, needing no allocator.
static class Program
{
    private sealed class Box
    {
        public int Value;
    }

    private static Box escaped;

    static int Main()
    {
        escaped = new Box { Value = 1 };
        return escaped.Value;
    }
}
