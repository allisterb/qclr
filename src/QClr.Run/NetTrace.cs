namespace QClr.Run;

using System;
using System.Collections.Generic;
using System.Text;

/// <summary>
/// A NetTrace (EventPipe) file as the .NET 10 runtimes write it: format version 4, the FastSerialization layout
/// (task 0027, phase 1). Written from the format's description (perfview's <c>NetTraceFormat_v5.md</c>), reading only
/// what GC tracing needs: the trace header, metadata (provider and event ID) and event rows (timestamp, capture thread,
/// sequence number, payload). Stack and sequence-point blocks are skipped by size. A file that ends early (a program
/// killed while it streamed) gives what was complete, with <see cref="Truncated"/> set.
/// </summary>
public sealed class NetTrace
{
    #region Constructors
    private NetTrace(DateTime syncTimeUtc, long syncTicks, long ticksPerSecond, int processId, IReadOnlyList<Event> events,
                     long lostEvents, bool truncated, long lastTicks)
    {
        SyncTimeUtc = syncTimeUtc;
        SyncTicks = syncTicks;
        TicksPerSecond = ticksPerSecond;
        ProcessId = processId;
        Events = events;
        LostEvents = lostEvents;
        Truncated = truncated;
        LastTicks = lastTicks;
    }
    #endregion

    #region Properties
    /// <summary>When the trace started (UTC), at <see cref="SyncTicks"/>.</summary>
    public DateTime SyncTimeUtc { get; }

    /// <summary>The timestamp, in ticks, at <see cref="SyncTimeUtc"/>.</summary>
    public long SyncTicks { get; }

    public long TicksPerSecond { get; }

    public int ProcessId { get; }

    /// <summary>The events in file order (not sorted: each capture thread's are in time order).</summary>
    public IReadOnlyList<Event> Events { get; }

    /// <summary>Events the writer dropped, from gaps in each capture thread's sequence numbers.</summary>
    public long LostEvents { get; }

    /// <summary>The file ended before its end tag: the events are those of the complete blocks.</summary>
    public bool Truncated { get; }

    /// <summary>The latest timestamp any event block declared, in ticks (<see cref="SyncTicks"/> if none).</summary>
    public long LastTicks { get; }
    #endregion

    #region Methods
    /// <summary>Microseconds from the start of the trace to <paramref name="ticks"/>.</summary>
    public double Microseconds(long ticks) => (ticks - SyncTicks) * 1e6 / TicksPerSecond;

    /// <summary>
    /// Reads a whole file, keeping only the events whose type <paramref name="keep"/> accepts (all if null): a trace of
    /// many providers then costs memory only for the events wanted. Throws <see cref="FormatException"/> if it isn't a
    /// version 4 NetTrace file or is malformed.
    /// </summary>
    public static NetTrace Read(byte[] data, Func<Metadata, bool>? keep = null) => Read(data, keep, MaxEvents, MaxMetadata);

    // The limits are parameters so tests can reach them with small files
    internal static NetTrace Read(byte[] data, Func<Metadata, bool>? keep, int maxEvents, int maxMetadata)
    {
        var r = new Reader(data);
        if (data.Length < 8 || Encoding.ASCII.GetString(data, 0, 8) != "Nettrace")
            throw new FormatException("not a NetTrace file (no 'Nettrace' magic)");
        r.Position = 8;
        try
        {
            if (r.Int32() != Serialization.Length || Encoding.ASCII.GetString(r.Bytes(Serialization.Length)) != Serialization)
                throw new FormatException($"unsupported NetTrace layout (expected {Serialization}; format version 6 isn't supported)");
        }
        catch (EndOfDataException)
        {
            throw new FormatException("NetTrace file cut short inside its stream header");
        }

        var metadata = new Dictionary<int, Metadata>();
        var events = new List<Event>();
        var lastSequence = new Dictionary<long, uint>();
        (DateTime Utc, long Ticks, long Frequency, int Pid)? header = null;
        long lost = 0, lastTicks = long.MinValue;
        var truncated = false;
        try
        {
            while (true)
            {
                var tag = r.Byte();
                if (tag == NullReference) break;
                if (tag != BeginPrivateObject) throw new FormatException($"unexpected tag {tag} at offset {r.Position - 1}");
                var (type, version, minimum) = ReadType(r);
                if (type == "Trace")
                {
                    if (minimum > 4) throw new FormatException($"NetTrace Trace object version {version} needs a newer reader");
                    header = ReadTraceFields(r);
                }
                else if (type is "EventBlock" or "MetadataBlock" or "StackBlock" or "SPBlock")
                {
                    if (header is null) throw new FormatException($"{type} before the Trace object");
                    if (minimum > 2) throw new FormatException($"NetTrace {type} version {version} needs a newer reader");
                    var size = r.Int32();
                    if (size < 0) throw new FormatException($"{type} with negative size at offset {r.Position - 4}");
                    r.Align4();
                    // a size past the end is a file cut short (or a corrupt size): either way only complete blocks count
                    r.Require(size);
                    var end = r.Position + size;
                    if (type == "EventBlock") lastTicks = Math.Max(lastTicks, ReadRows(r, end, metadata, events, lastSequence, ref lost, isMetadata: false, keep, (maxEvents, maxMetadata)));
                    else if (type == "MetadataBlock") ReadRows(r, end, metadata, events, lastSequence, ref lost, isMetadata: true, keep, (maxEvents, maxMetadata));
                    r.Position = end;
                }
                else throw new FormatException($"unknown NetTrace object '{type}' at offset {r.Position}");
                if (r.Byte() != EndObject) throw new FormatException($"{type} object not closed at offset {r.Position - 1}");
            }
        }
        catch (EndOfDataException)
        {
            truncated = true;
        }
        if (header is not { } h) throw new FormatException("NetTrace file has no Trace object");
        if (h.Frequency <= 0) throw new FormatException($"NetTrace tick frequency {h.Frequency} isn't positive");
        return new NetTrace(h.Utc, h.Ticks, h.Frequency, h.Pid, events, lost, truncated, lastTicks == long.MinValue ? h.Ticks : lastTicks);
    }

    // A type object: BeginPrivateObject, NullReference (the type's own type), version, minimum reader version, name, EndObject
    private static (string Name, int Version, int Minimum) ReadType(Reader r)
    {
        if (r.Byte() != BeginPrivateObject || r.Byte() != NullReference)
            throw new FormatException($"malformed type object at offset {r.Position - 2}");
        var version = r.Int32();
        var minimum = r.Int32();
        var length = r.Int32();
        if (length is < 0 or > 256) throw new FormatException($"type name of {length} bytes at offset {r.Position - 4}");
        var name = Encoding.UTF8.GetString(r.Bytes(length));
        if (r.Byte() != EndObject) throw new FormatException($"type object '{name}' not closed at offset {r.Position - 1}");
        return (name, version, minimum);
    }

    // Trace object fields (version 4): SyncTimeUTC as 8 shorts, SyncTimeQPC, QPCFrequency, PointerSize, ProcessId,
    // NumberOfProcessors, ExpectedCPUSamplingRate
    private static (DateTime, long, long, int) ReadTraceFields(Reader r)
    {
        var f = new int[8];
        for (var i = 0; i < 8; i++) f[i] = r.Int16();
        DateTime utc;
        try { utc = new DateTime(f[0], f[1], f[3], f[4], f[5], f[6], f[7], DateTimeKind.Utc); }
        catch (ArgumentOutOfRangeException) { utc = DateTime.UnixEpoch; }
        var ticks = r.Int64();
        var frequency = r.Int64();
        r.Int32(); // pointer size
        var pid = r.Int32();
        r.Int32(); // processors
        r.Int32(); // expected sampling rate
        return (utc, ticks, frequency, pid);
    }

    // The rows of an event or metadata block, up to end; returns the block's maximum timestamp
    private static long ReadRows(Reader r, int end, Dictionary<int, Metadata> metadata, List<Event> events,
                                 Dictionary<long, uint> lastSequence, ref long lost, bool isMetadata, Func<Metadata, bool>? keep,
                                 (int Events, int Metadata) max)
    {
        var start = r.Position;
        if (end - start < 20) throw new FormatException($"block of {end - start} bytes at offset {start}, shorter than its header");
        var headerSize = r.Int16();
        var flags = r.Int16();
        r.Int64(); // min timestamp
        var maxTicks = r.Int64();
        if (headerSize < 20 || start + headerSize > end) throw new FormatException($"block header of {headerSize} bytes at offset {start}");
        r.Position = start + headerSize;
        var compressed = (flags & 1) != 0;
        // header compression: fields not present repeat the previous row's; a block starts from all zeros
        int metadataId = 0, payloadSize = 0, rowEnd = 0;
        uint sequence = 0;
        long captureThread = 0, ticks = 0;
        while (r.Position < end)
        {
            if (compressed)
            {
                var f = r.Byte();
                if ((f & 1) != 0) metadataId = (int)r.VarUInt32();
                // the writer (ep-block.c) stores sequence - previous - 1 whenever it writes the group, metadata rows
                // included; without the group an event row's number is the previous one's plus one
                if ((f & 2) != 0)
                {
                    sequence += r.VarUInt32() + 1;
                    captureThread = (long)r.VarUInt64();
                    r.VarUInt32(); // processor
                }
                else if (metadataId != 0) sequence++;
                if ((f & 4) != 0) r.VarUInt64(); // thread
                if ((f & 8) != 0) r.VarUInt32(); // stack
                ticks += (long)r.VarUInt64();
                if ((f & 16) != 0) r.Bytes(16); // activity
                if ((f & 32) != 0) r.Bytes(16); // related activity
                if ((f & 128) != 0) payloadSize = (int)r.VarUInt32();
            }
            else
            {
                var rowSize = r.Int32();
                if (rowSize < 0 || rowSize > end - r.Position) throw new FormatException($"event row of {rowSize} bytes overruns its block at offset {r.Position - 4}");
                rowEnd = r.Position + rowSize;
                metadataId = r.Int32() & 0x7FFFFFFF;
                sequence = (uint)r.Int32();
                r.Int64(); // thread
                captureThread = r.Int64();
                r.Int32(); // processor
                r.Int32(); // stack
                ticks = r.Int64();
                r.Bytes(32); // activity, related activity
                payloadSize = r.Int32();
                if (payloadSize < 0 || payloadSize > rowEnd - r.Position) throw new FormatException($"event payload overruns its row at offset {r.Position}");
            }
            if (payloadSize < 0 || payloadSize > end - r.Position) throw new FormatException($"event payload of {payloadSize} bytes overruns its block at offset {r.Position}");
            var payloadStart = r.Position;
            r.Position += payloadSize;
            // an uncompressed row may carry more than this reader knows: its stated size says where the next one starts
            if (!compressed)
            {
                r.Position = rowEnd;
                r.Align4();
            }
            if (isMetadata)
            {
                if (ParseMetadata(r.Slice(payloadStart, payloadSize)) is { Id: > 0 } m)
                {
                    if (metadata.Count >= max.Metadata && !metadata.ContainsKey(m.Id))
                        throw new FormatException($"more than {max.Metadata} event types; not a trace this reader is for");
                    metadata[m.Id] = m;
                }
            }
            else
            {
                // gaps only: a sequence that restarts at 1 is a new thread with a reused ID, and one that goes back is corrupt
                if (lastSequence.TryGetValue(captureThread, out var previous) && sequence > previous + 1)
                    lost += sequence - previous - 1;
                lastSequence[captureThread] = sequence;
                if (metadataId != 0 && metadata.TryGetValue(metadataId, out var m) && (keep is null || keep(m)))
                {
                    if (events.Count >= max.Events) throw new FormatException($"more than {max.Events} events kept; not a trace this reader is for");
                    events.Add(new Event(m, ticks, captureThread, sequence, r.Slice(payloadStart, payloadSize)));
                }
            }
        }
        return maxTicks;
    }

    // Metadata payload: int id, provider (UTF-16, NUL-terminated), int event id, event name (UTF-16), keywords, version,
    // level, then the V1 field list (int count, then type code, nested fields for objects, name)
    private static Metadata? ParseMetadata(byte[] payload)
    {
        var r = new Reader(payload);
        try
        {
            var id = r.Int32();
            var provider = r.Utf16z();
            var eventId = r.Int32();
            var name = r.Utf16z();
            r.Int64(); // keywords
            r.Int32(); // version
            r.Int32(); // level
            var fields = new List<int>();
            if (r.Position < payload.Length)
            {
                var count = r.Int32();
                for (var i = 0; i < count; i++)
                {
                    var typeCode = r.Int32();
                    if (typeCode == 1) return new Metadata(id, provider, eventId, name, null); // nested objects: fields not needed
                    r.Utf16z();
                    fields.Add(typeCode);
                }
            }
            return new Metadata(id, provider, eventId, name, fields);
        }
        catch (EndOfDataException)
        {
            return null;
        }
    }
    #endregion

    #region Fields
    private const string Serialization = "!FastSerialization.1";

    private const byte NullReference = 1;

    private const byte BeginPrivateObject = 5;

    private const byte EndObject = 6;

    // Events kept, at most: a GC trace has a few per collection, so this bounds memory against a crafted file
    private const int MaxEvents = 5_000_000;

    // Event types, at most: a runtime defines a few hundred
    private const int MaxMetadata = 100_000;
    #endregion

    #region Child types
    /// <summary>An event type: its provider, ID and name, and its fields' System.TypeCode values (null if not read).</summary>
    public sealed record Metadata(int Id, string Provider, int EventId, string Name, IReadOnlyList<int>? FieldTypes);

    /// <summary>One event: its type, timestamp in ticks, capture thread, sequence number and raw payload.</summary>
    public sealed record Event(Metadata Metadata, long Ticks, long CaptureThread, uint Sequence, byte[] Payload);

    private sealed class EndOfDataException : Exception
    {
    }

    // Little-endian reads over a byte array; running off the end throws EndOfDataException
    private sealed class Reader(byte[] data)
    {
        public int Position { get; set; }

        public byte[] Slice(int start, int count) => data.AsSpan(start, count).ToArray();

        public void Require(int count)
        {
            if (count < 0 || Position + (long)count > data.Length) throw new EndOfDataException();
        }

        public byte Byte()
        {
            Require(1);
            return data[Position++];
        }

        public short Int16()
        {
            Require(2);
            var v = BitConverter.ToInt16(data, Position);
            Position += 2;
            return v;
        }

        public int Int32()
        {
            Require(4);
            var v = BitConverter.ToInt32(data, Position);
            Position += 4;
            return v;
        }

        public long Int64()
        {
            Require(8);
            var v = BitConverter.ToInt64(data, Position);
            Position += 8;
            return v;
        }

        public byte[] Bytes(int count)
        {
            Require(count);
            var v = data.AsSpan(Position, count).ToArray();
            Position += count;
            return v;
        }

        public ulong VarUInt64()
        {
            ulong v = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                var b = Byte();
                v |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return v;
            }
            throw new FormatException($"variable-length integer too long at offset {Position}");
        }

        public uint VarUInt32() => (uint)VarUInt64();

        // Positions are file offsets, so this aligns to the file, as the format requires
        public void Align4()
        {
            var pad = (4 - Position % 4) % 4;
            Require(pad);
            Position += pad;
        }

        public string Utf16z()
        {
            var start = Position;
            while (true)
            {
                Require(2);
                if (data[Position] == 0 && data[Position + 1] == 0) break;
                Position += 2;
            }
            var s = Encoding.Unicode.GetString(data, start, Position - start);
            Position += 2;
            return s;
        }
    }
    #endregion
}
