// A Tier 0 program: QClr.Rt in place of the .NET class library. No heap (no class instances, arrays, boxing, delegates
// or string concatenation), no exceptions, no GC. A method that reserves native memory or kernel resources is marked
// [Allocates] (QCLR2010).
using QClr.Rt;

namespace QClrApp;

static class Program
{
    static int Main()
    {
        Runtime.WriteLine("hello from QCLR Tier 0 on QNX");
        for (int i = 1; i < Runtime.ArgumentCount; i++)
        {
            Runtime.Write("argument ");
            Runtime.Write(i);
            Runtime.Write(": ");
            Runtime.Write(Runtime.Argument(i));
            Runtime.Write("\n");
        }

        return 0;
    }
}
