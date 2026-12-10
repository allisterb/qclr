// Tier 0's real-time loop test (QCLR task 0017 step 2): QClr.Rt.Qnx's scheduling, clock, pulse and trace calls as
// "[T0] check" lines, then a 1 kHz loop at SCHED_FIFO priority 50 pinned to CPU 0 that records each wake-up's lateness
// in a stack histogram (1 us buckets) and prints one "[T0LOOP]" line. Argument 1: samples (default 5000). Exits 42.
using System;
using QClr.Rt;
using QClr.Rt.Qnx;

static class Program
{
    private const int Buckets = 2000;
    private const long PeriodNs = 1000000;
    private static int failures;

    // creates and destroys its channels and connections: start-up and shutdown (QCLR2010)
    // SAFETY: histogram is a stackalloc of Buckets + 1 ints (no bounds check through the pointer); each sample's bucket
    // is clamped to 0..Buckets, and Percentile reads exactly that range.
    [Allocates]
    static unsafe int Main()
    {
        int samples = Runtime.ArgumentCount > 1 ? ParseInt(Runtime.Argument(1)) : 5000;
        Check("samples_arg", samples > 0, samples);

        ulong c0 = Clock.Cycles;
        long t0 = Clock.MonotonicNanoseconds;
        Check("cycles_per_second", Clock.CyclesPerSecond > 0, (long)Clock.CyclesPerSecond);
        Check("monotonic_clock", t0 > 0, t0);

        int error = Scheduling.SetSporadic(40, 10, 5000000, 20000000);
        Check("sporadic_set", error == 0, error);
        // Informational: QNX 8 starts a thread switched to SCHED_SPORADIC at its low priority until the first replenishment.
        Check("sporadic_priority_at_set_info", true, Scheduling.CurrentPriority);
        Clock.SleepUntil(Clock.MonotonicNanoseconds + 30000000);
        int priority = Scheduling.CurrentPriority;
        Check("sporadic_priority_after_period", priority == 40, priority);

        error = Scheduling.Set(SchedulingPolicy.Fifo, 50);
        Check("fifo_set", error == 0, error);
        priority = Scheduling.CurrentPriority;
        Check("fifo_priority", priority == 50, priority);

        error = Scheduling.Pin(1);
        Check("pin_cpu0", error == 0, error);

        int channel = Pulses.CreateChannel();
        Check("channel_create", channel >= 0, channel);
        int connection = Pulses.Connect(0, channel);
        Check("connect", connection >= 0, connection);
        error = Pulses.Send(connection, 5, 1234, 10);
        Check("pulse_send", error == 0, error);
        error = Pulses.Receive(channel, out int code, out int value);
        Check("pulse_receive", error == 0 && code == 5 && value == 1234, value);
        Pulses.Disconnect(connection);
        Pulses.DestroyChannel(channel);

        int missing = Pulses.Open("qclr-tier0-no-such-name");
        Check("name_open_missing", missing < 0, missing);

        error = Trace.Event(17, 1, 2);
        Check("trace_event", error == 0, error);

        error = Clock.SetTimerTolerance(1000);
        Check("timer_tolerance", error == 0, error);

        int* histogram = stackalloc int[Buckets + 1];
        long maxNs = 0;
        var timer = new PeriodicTimer(PeriodNs);
        for (int i = 0; i < samples; i++)
        {
            long late = timer.Wait();
            long us = late / 1000;
            histogram[us > Buckets ? Buckets : us < 0 ? 0 : us]++;
            if (late > maxNs)
            {
                maxNs = late;
            }
        }

        long elapsed = Clock.MonotonicNanoseconds - t0;
        Check("cycles_advance", Clock.Cycles > c0, (long)(Clock.Cycles - c0));
        Check("loop_rate", elapsed >= samples * PeriodNs, elapsed / 1000000);

        Runtime.Write("[T0LOOP] samples=");
        Runtime.Write(samples);
        Runtime.Write(" median_us=");
        Runtime.Write(Percentile(histogram, samples, 50));
        Runtime.Write(" p99_us=");
        Runtime.Write(Percentile(histogram, samples, 99));
        Runtime.Write(" p999_us=");
        Runtime.Write(Percentile(histogram, samples, 999, 1000));
        Runtime.Write(" max_ns=");
        Runtime.Write(maxNs);
        Runtime.Write(" missed=");
        Runtime.Write(timer.Missed);
        Runtime.Write(" over_2ms=");
        Runtime.Write(histogram[Buckets]);
        Runtime.Write("\n");

        Runtime.Write("[T0] summary failures=");
        Runtime.Write(failures);
        Runtime.Write("\n");
        return failures == 0 ? 42 : 1;
    }

    // The bucket (us) holding the sample at rank ceil(count * part / whole).
    // SAFETY: histogram has Buckets + 1 ints (Main's stackalloc); only indexes 0..Buckets are read.
    private static unsafe long Percentile(int* histogram, int count, long part, long whole = 100)
    {
        long rank = (count * part + whole - 1) / whole;
        long seen = 0;
        for (int i = 0; i <= Buckets; i++)
        {
            seen += histogram[i];
            if (seen >= rank)
            {
                return i;
            }
        }

        return Buckets;
    }

    private static int ParseInt(ReadOnlySpan<byte> text)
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
