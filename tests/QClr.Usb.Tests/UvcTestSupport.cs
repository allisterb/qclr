namespace QClr.Usb.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using QClr.Usb.Video;

/// <summary>The C270 test data (Data/README.md).</summary>
internal static class TestData
{
    public const int Iface = 1;
    public const uint FrameSize = 160 * 120 * 2;

    public static byte[] Config => Read("c270-160x120-5-config.bin");

    public static byte[] Probe => Read("c270-160x120-5-probe.bin");

    public static Capture Urbs => capture.Value;

    public static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", name));

    private static readonly Lazy<Capture> capture = new(() => Capture.Parse(Read("c270-160x120-5-urbs.bin.gz")));
}

/// <summary>One URB: its packets at a stride of the packet size, as the shim hands them over.</summary>
internal sealed record Urb(uint Status, long CompletedNs, UvcPacketStatus[] Packets, byte[] Data, int PacketSize)
{
    /// <summary>The bytes of packet <paramref name="k"/> (none if it errored).</summary>
    public ReadOnlySpan<byte> Packet(int k) =>
        Packets[k].Status != 0 ? default : Data.AsSpan(k * PacketSize, (int)Math.Min(Packets[k].Length, (uint)PacketSize));

    /// <summary>A URB of the given packets (null: an errored packet), each placed at its stride slot.</summary>
    public static Urb Of(int packetSize, long completedNs, params byte[]?[] packets)
    {
        var data = new byte[packets.Length * packetSize];
        var statuses = new UvcPacketStatus[packets.Length];
        for (int k = 0; k < packets.Length; k++)
        {
            if (packets[k] is { } p)
            {
                p.CopyTo(data, k * packetSize);
                statuses[k] = new UvcPacketStatus { Length = (uint)p.Length };
            }
            else
            {
                statuses[k] = new UvcPacketStatus { Length = 0, Status = 0x3000 };
            }
        }

        return new Urb(0, completedNs, statuses, data, packetSize);
    }
}

/// <summary>The parsed URB capture.</summary>
internal sealed class Capture
{
    public int PacketSize { get; private init; }
    public int PacketsPerUrb { get; private init; }
    public IReadOnlyList<Urb> Urbs { get; private init; } = [];

    public static Capture Parse(byte[] gz)
    {
        using var input = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        var r = new BinaryReader(new MemoryStream(buffer.ToArray()));
        if (new string(r.ReadChars(4)) != "QUVC" || r.ReadUInt32() != 1)
        {
            throw new InvalidDataException("not a QUVC v1 capture");
        }

        int packetSize = (int)r.ReadUInt32(), perUrb = (int)r.ReadUInt32(), count = (int)r.ReadUInt32();
        var urbs = new List<Urb>();
        for (int i = 0; i < count; i++)
        {
            uint status = r.ReadUInt32();
            r.ReadUInt32();
            long ns = r.ReadInt64();
            var packets = Enumerable.Range(0, perUrb)
                .Select(_ => new UvcPacketStatus { Length = r.ReadUInt32(), Status = r.ReadUInt32() }).ToArray();
            var data = new byte[perUrb * packetSize];
            for (int k = 0; k < perUrb; k++)
            {
                if (packets[k].Status == 0)
                {
                    int n = (int)Math.Min(packets[k].Length, (uint)packetSize);
                    r.BaseStream.ReadExactly(data, k * packetSize, n);
                }
            }

            urbs.Add(new Urb(status, ns, packets, data, packetSize));
        }

        if (r.BaseStream.Position != r.BaseStream.Length)
        {
            throw new InvalidDataException("trailing bytes");
        }

        return new Capture { PacketSize = packetSize, PacketsPerUrb = perUrb, Urbs = urbs };
    }

    /// <summary>The same capture with every header's EOF bit (bit 1 of the second byte) cleared.</summary>
    public Capture WithoutEof() => new()
    {
        PacketSize = PacketSize,
        PacketsPerUrb = PacketsPerUrb,
        Urbs = Urbs.Select(u =>
        {
            var data = (byte[])u.Data.Clone();
            for (int k = 0; k < u.Packets.Length; k++)
            {
                if (u.Packets[k].Status == 0 && u.Packets[k].Length >= 2)
                {
                    data[k * PacketSize + 1] &= 0xFD;
                }
            }

            return u with { Data = data };
        }).ToList(),
    };

    /// <summary>
    /// Every (URB, packet) in order, with its bytes (empty for errored ones).
    /// </summary>
    public IEnumerable<(int Urb, int Packet, byte[] Bytes, bool Errored)> AllPackets() =>
        Urbs.SelectMany((u, i) => Enumerable.Range(0, u.Packets.Length)
            .Select(k => (i, k, u.Packet(k).ToArray(), u.Packets[k].Status != 0)));

    /// <summary>
    /// An independent reference: the payloads between consecutive FID toggles, leaving out the segment before the first
    /// toggle (its start wasn't captured) and the one after the last (its end wasn't), with the URB of the toggle that
    /// ends each one.
    /// </summary>
    public List<(byte[] Bytes, int EndUrb)> ReferenceFrames()
    {
        var frames = new List<(byte[], int)>();
        List<byte>? segment = null;
        int fid = -1;
        foreach (var (urb, _, bytes, errored) in AllPackets())
        {
            if (errored || bytes.Length < 2)
            {
                continue;
            }

            int f = bytes[1] & 1;
            if (fid >= 0 && f != fid)
            {
                if (segment != null)
                {
                    frames.Add((segment.ToArray(), urb));
                }

                segment = [];
            }

            fid = f;
            segment?.AddRange(bytes.Skip(bytes[0]));
        }

        return frames;
    }
}

/// <summary>Synthetic UVC payloads: a 2-byte header (or longer, zero-padded) then data.</summary>
internal static class Pkt
{
    public const byte Fid = 0x01, Eof = 0x02, PtsFlag = 0x04, Err = 0x40;

    public static byte[] Of(int fid, byte[] data, bool eof = false, bool err = false, int headerLength = 2) =>
        [(byte)headerLength, (byte)(0x80 | fid | (eof ? Eof : 0) | (err ? Err : 0)), .. new byte[headerLength - 2], .. data];

    public static byte[] Header(int fid, bool eof = false) => Of(fid, [], eof);

    /// <summary>Bytes start, start + 1, …</summary>
    public static byte[] Data(int length, int start) => Enumerable.Range(start, length).Select(i => (byte)i).ToArray();
}

/// <summary>
/// A scripted buffer source for <see cref="UvcPump"/>: URBs that arrive at set times on a fake clock, errors, and a log
/// of takes and releases. It also owns the test's frame storage (<paramref name="frames"/> × <paramref name="frameSize"/>
/// bytes of 0xEE).
/// </summary>
internal sealed class Replay(int frames, int frameSize)
{
    public byte[] Storage { get; } = Filled(frames * frameSize);

    /// <summary>Copies of the storage's frame slots, as they are now.</summary>
    public IReadOnlyList<byte[]> Frames => Slots(Storage, frameSize);

    public long Clock { get; set; }
    public List<string> Log { get; } = [];
    public List<long> Waits { get; } = [];

    /// <summary>
    /// Storage of 0xEE on the pinned object heap: the pump identifies storage by address, so a movable array would make
    /// tests depend on when the GC runs (the Next_StorageMovedByTheGc tests cover that case).
    /// </summary>
    public static byte[] Filled(int length)
    {
        var storage = GC.AllocateArray<byte>(length, pinned: true);
        storage.AsSpan().Fill(0xEE);
        return storage;
    }

    public static byte[][] Slots(byte[] storage, int frameSize) =>
        Enumerable.Range(0, storage.Length / frameSize).Select(i => storage[(i * frameSize)..((i + 1) * frameSize)]).ToArray();

    /// <summary>Calls that broke the source's contract (a release or buffer of an index not taken).</summary>
    public List<string> Violations { get; } = [];

    /// <summary>The capture number of the URB taken last.</summary>
    public int LastTaken { get; private set; } = -1;

    public int TakenCount => taken.Count;

    public Replay Add(Urb urb, int number = -1, long arriveNs = 0, bool afterGap = false)
    {
        steps.Enqueue(new Step(urb, number < 0 ? added : number, arriveNs, afterGap, 0, 0));
        added++;
        return this;
    }

    public Replay AddAll(IEnumerable<Urb> urbs, int first = 0)
    {
        int n = first;
        foreach (var u in urbs)
        {
            Add(u, n++);
        }

        return this;
    }

    /// <summary>A Take result instead of a URB. EAGAIN is used once; failures stick.</summary>
    public Replay AddError(int code, long retryNs = 0)
    {
        steps.Enqueue(new Step(null, -1, 0, false, code, retryNs));
        return this;
    }

    public FakeSource Source => new(this);

    internal int Take(out int index, out long completedNs, out bool afterGap, out long retryNs)
    {
        index = -1;
        completedNs = 0;
        afterGap = false;
        retryNs = 0;
        if (steps.Count == 0 || steps.Peek() is { Urb: not null } s0 && s0.ArriveNs > Clock)
        {
            Log.Add("take EAGAIN");
            return UvcPump.EAGAIN;
        }

        var s = steps.Peek();
        if (s.Urb == null)
        {
            if (s.Code == UvcPump.EAGAIN)
            {
                steps.Dequeue();
                retryNs = s.RetryNs;
            }

            Log.Add($"take error {s.Code}");
            return s.Code;
        }

        steps.Dequeue();
        index = nextIndex++ % 16;
        taken[index] = s;
        LastTaken = s.Number;
        completedNs = s.Urb.CompletedNs;
        afterGap = s.AfterGap;
        Log.Add($"take {s.Number}");
        return 0;
    }

    internal int Buffer(int index, out ReadOnlySpan<byte> data, out ReadOnlySpan<UvcPacketStatus> packets)
    {
        if (!taken.TryGetValue(index, out var s))
        {
            Violations.Add($"buffer {index}");
            data = default;
            packets = default;
            return 22;
        }

        data = s.Urb!.Data;
        packets = s.Urb.Packets;
        return 0;
    }

    internal int Release(int index)
    {
        if (!taken.Remove(index, out var s))
        {
            Violations.Add($"release {index}");
            return 22;
        }

        Log.Add($"release {s.Number}");
        return 0;
    }

    internal void Wait(long deadlineNs)
    {
        Waits.Add(deadlineNs);
        Log.Add("wait");
        long next = steps.Count > 0 && steps.Peek() is { Urb: not null } s && s.ArriveNs > Clock ? s.ArriveNs : long.MaxValue;
        Clock = Math.Max(Clock, Math.Min(deadlineNs, next));
    }

    private sealed record Step(Urb? Urb, int Number, long ArriveNs, bool AfterGap, int Code, long RetryNs);

    private readonly Queue<Step> steps = new();
    private readonly Dictionary<int, Step> taken = [];
    private int added;
    private int nextIndex;
}

/// <summary>The struct the pump is generic over; all its state is the shared <see cref="Replay"/>.</summary>
internal readonly struct FakeSource(Replay replay) : IUvcBufferSource
{
    public int Take(out int index, out long completedNs, out bool afterGap, out long retryNs) =>
        replay.Take(out index, out completedNs, out afterGap, out retryNs);

    public int Buffer(int index, out ReadOnlySpan<byte> data, out ReadOnlySpan<UvcPacketStatus> packets) =>
        replay.Buffer(index, out data, out packets);

    public int Release(int index) => replay.Release(index);

    public void Wait(long deadlineNs) => replay.Wait(deadlineNs);

    public long Now() => replay.Clock;
}
