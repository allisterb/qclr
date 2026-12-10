namespace Tier0Sample.Lib;

/// <summary>Wake-up lateness in 1 µs buckets up to 1 ms, plus one for anything later. A struct: Tier 0 has no heap.</summary>
// SAFETY: counts is a fixed buffer (no bounds check); Record clamps the bucket to 0..Buckets and Percentile loops over
// exactly that range.
public unsafe struct LatencyHistogram
{
    public const int Buckets = 1000;

    private fixed int counts[Buckets + 1];

    public int Count { get; private set; }

    public long MaxNanoseconds { get; private set; }

    public void Record(long nanoseconds)
    {
        long micros = nanoseconds / 1000;
        counts[micros > Buckets ? Buckets : micros < 0 ? 0 : (int)micros]++;
        Count++;
        if (nanoseconds > MaxNanoseconds)
        {
            MaxNanoseconds = nanoseconds;
        }
    }

    /// <summary>The bucket (µs) holding the sample at the given rank, in parts per thousand (500 = median).</summary>
    public int Percentile(int perMille)
    {
        long rank = ((long)Count * perMille + 999) / 1000;
        long seen = 0;
        for (int i = 0; i <= Buckets; i++)
        {
            seen += counts[i];
            if (seen >= rank)
            {
                return i;
            }
        }

        return Buckets;
    }
}
