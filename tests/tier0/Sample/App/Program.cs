// A Tier 0 sample (task 0017): a 1 kHz loop at SCHED_FIFO priority 50, pinned to CPU 0, recording its wake-up lateness
// in a histogram from the Tier 0 library next door. Argument 1: samples (default 2000). Exits 0, or the errno of a
// scheduling call that failed.
//
// Tier 0 is a subset of C#: no heap (no escaping `new` of a class, no boxing, no `new T[n]`), no exceptions, no string
// concatenation. The Tier 0 analyzer (task 0020) marks these in the editor as you type. Things to try:
//   - `object o = samples;`: boxing, QCLR2003;
//   - `int[] a = new int[samples];`: a heap array, QCLR2002;
//   - `string s = "a" + samples;`: string concatenation, QCLR2007;
//   - `throw new System.Exception();`: QCLR2005, use Runtime.Fail instead.
using QClr.Rt;
using QClr.Rt.Qnx;
using Tier0Sample.Lib;

using System;



static class Program
{
    static int Main()
    {
        
        int samples = Runtime.ArgumentCount > 1 ? ParseInt(Runtime.Argument(1)) : 2000;
        //object o = samples;            // QCLR2003 boxing
        //int[] a = new int[samples];    // QCLR2002 heap array
        var  x = (long) samples; // to avoid a "no heap" warning
        if (samples <= 0)
        {
            Runtime.Fail(2, "the sample count must be a positive number");
        }

        int error = Scheduling.Set(SchedulingPolicy.Fifo, 50);
        if (error == 0)
        {
            error = Scheduling.Pin(1);
        }

        if (error == 0)
        {
            // sub-tick wake-ups: without this a sleep ends on the 1 ms tick
            error = Clock.SetTimerTolerance(1000);
        }

        if (error != 0)
        {
            Runtime.Write("scheduling failed, errno ");
            Runtime.Write(error);
            Runtime.Write("\n");
            return error;
        }

        LatencyHistogram histogram = default;
        var timer = new PeriodicTimer(1000000);
        for (int i = 0; i < samples; i++)
        {
            histogram.Record(timer.Wait());
        }

        Runtime.Write("Tier 0 sample: ");
        Runtime.Write(histogram.Count);
        Runtime.Write(" wake-ups at 1 kHz, lateness median ");
        Runtime.Write(histogram.Percentile(500));
        Runtime.Write(" us, p99 ");
        Runtime.Write(histogram.Percentile(990));
        Runtime.Write(" us, max ");
        Runtime.Write(histogram.MaxNanoseconds / 1000);
        Runtime.Write(" us, missed periods ");
        Runtime.Write(timer.Missed);
        Runtime.Write("\n");
        return 0;
    }

    private static int ParseInt(System.ReadOnlySpan<byte> text)
    {
        int result = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] < (byte)'0' || text[i] > (byte)'9')
            {
                return -1;
            }

            result = result * 10 + (text[i] - '0');
        }

        return text.Length == 0 ? -1 : result;
    }
}
