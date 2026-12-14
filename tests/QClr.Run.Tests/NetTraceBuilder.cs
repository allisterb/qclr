namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// Builds NetTrace version 4 streams (the FastSerialization layout) for the reader tests, written from perfview's
/// format description independently of <see cref="NetTrace"/>. Objects are appended in call order; <see cref="ToArray"/>
/// adds the closing NullReference tag unless told not to.
/// </summary>
public sealed class NetTraceBuilder
{
    #region Constructors
    public NetTraceBuilder(string magic = "Nettrace", string serialization = "!FastSerialization.1")
    {
        stream.Write(Encoding.ASCII.GetBytes(magic));
        Int32(Encoding.ASCII.GetByteCount(serialization));
        stream.Write(Encoding.ASCII.GetBytes(serialization));
    }
    #endregion

    #region Properties
    /// <summary>The zero bytes written so far to align blocks and uncompressed rows to 4-byte file offsets.</summary>
    public int PaddingBytes { get; private set; }

    public long Length => stream.Length;
    #endregion

    #region Methods
    /// <summary>The Trace object. <paramref name="utc"/> fields are year, month, day of week, day, hour, minute, second, ms.</summary>
    public NetTraceBuilder Trace(long syncTicks = 1000, long frequency = 1_000_000, int processId = 4242,
                                 short[]? utc = null, int version = 4, int minimum = 4)
    {
        Begin("Trace", version, minimum);
        foreach (var f in utc ?? [2026, 12, 1, 14, 15, 13, 16, 223]) Int16(f);
        Int64(syncTicks);
        Int64(frequency);
        Int32(8);
        Int32(processId);
        Int32(4);
        Int32(0);
        stream.WriteByte(EndObject);
        return this;
    }

    public NetTraceBuilder MetadataBlock(bool compressed, params Meta[] metadata) =>
        Block("MetadataBlock", Rows(compressed, metadata.Select(m => new Row(0, 0, 0, 0, m.Payload())).ToArray(), 0, 0, 20));

    /// <summary>An event block; its header's min and max timestamps are the rows' unless given.</summary>
    public NetTraceBuilder EventBlock(bool compressed, Row[] rows, long? maxTicks = null, short headerSize = 20, int minimum = 2)
    {
        var max = maxTicks ?? (rows.Length == 0 ? 0 : rows.Max(r => r.Ticks));
        var min = rows.Length == 0 ? 0 : rows.Min(r => r.Ticks);
        return Block("EventBlock", Rows(compressed, rows, min, max, headerSize), minimum);
    }

    /// <summary>A StackBlock: first ID, count, then each stack as a size and that many bytes of IPs.</summary>
    public NetTraceBuilder StackBlock(params long[][] stacks)
    {
        var body = new MemoryStream();
        var w = new BinaryWriter(body);
        w.Write(1);
        w.Write(stacks.Length);
        foreach (var s in stacks)
        {
            w.Write(s.Length * 8);
            foreach (var ip in s) w.Write(ip);
        }
        return Block("StackBlock", _ => body.ToArray());
    }

    /// <summary>A sequence point: timestamp, then each thread's ID and sequence number.</summary>
    public NetTraceBuilder SequencePointBlock(long ticks, params (long Thread, int Sequence)[] threads)
    {
        var body = new MemoryStream();
        var w = new BinaryWriter(body);
        w.Write(ticks);
        w.Write(threads.Length);
        foreach (var (thread, sequence) in threads)
        {
            w.Write(thread);
            w.Write(sequence);
        }
        return Block("SPBlock", _ => body.ToArray());
    }

    /// <summary>An object of any type with an opaque payload (for unknown types).</summary>
    public NetTraceBuilder Object(string type, byte[] payload)
    {
        Begin(type, 1, 1);
        stream.Write(payload);
        stream.WriteByte(EndObject);
        return this;
    }

    public NetTraceBuilder Raw(params byte[] bytes)
    {
        stream.Write(bytes);
        return this;
    }

    public byte[] ToArray(bool endTag = true)
    {
        var bytes = stream.ToArray();
        return endTag ? [.. bytes, NullReference] : bytes;
    }

    /// <summary>MonoProfilerGCEvent's payload: the phase byte, then the generation as a 32-bit integer.</summary>
    public static byte[] GcPayload(byte phase, int generation = 1) => [phase, .. BitConverter.GetBytes(generation)];

    /// <summary>MonoProfiler's GC event (ID 38) as metadata <paramref name="id"/>.</summary>
    public static Meta GcMeta(int id = 1) => new(id, GcTrace.Provider, GcTrace.GcEventId, "MonoProfilerGCEvent", [(6, "GCEvent"), (10, "GCGeneration")]);

    // BeginPrivateObject, then the type object, then the payload follows
    private void Begin(string type, int version, int minimum)
    {
        stream.WriteByte(BeginPrivateObject);
        stream.WriteByte(BeginPrivateObject);
        stream.WriteByte(NullReference);
        Int32(version);
        Int32(minimum);
        Int32(Encoding.UTF8.GetByteCount(type));
        stream.Write(Encoding.UTF8.GetBytes(type));
        stream.WriteByte(EndObject);
    }

    // A block: its size, zero padding to a 4-byte file offset, the body (which may pad its rows by file offset), EndObject
    private NetTraceBuilder Block(string type, Func<long, byte[]> body, int minimum = 2)
    {
        Begin(type, 2, minimum);
        var sizeAt = stream.Position;
        Int32(0);
        Pad();
        var content = body(stream.Position);
        stream.Write(content);
        var end = stream.Position;
        stream.Position = sizeAt;
        Int32(content.Length);
        stream.Position = end;
        stream.WriteByte(EndObject);
        return this;
    }

    // A block's header and rows; uncompressed rows pad to file offsets, so the body needs its own start offset
    private Func<long, byte[]> Rows(bool compressed, Row[] rows, long minTicks, long maxTicks, short headerSize) => start =>
    {
        var body = new MemoryStream();
        var w = new BinaryWriter(body);
        w.Write(headerSize);
        w.Write((short)(compressed ? 1 : 0));
        w.Write(minTicks);
        w.Write(maxTicks);
        w.Write(new byte[headerSize - 20]);
        var previous = new Row(0, 0, 0, 0, []);
        foreach (var r in rows)
        {
            if (compressed) WriteCompressed(w, r, previous);
            else
            {
                const int header = 76; // every field after EventSize, up to and including PayloadSize
                var padAfter = (int)((4 - (start + body.Position + 4 + header + r.Payload.Length + r.Trailing) % 4) % 4);
                w.Write(r.RowSize ?? header + r.Payload.Length + r.Trailing + padAfter);
                w.Write(r.MetadataId | (r.Sorted ? unchecked((int)0x80000000) : 0));
                w.Write(r.Sequence);
                w.Write(r.Thread);
                w.Write(r.CaptureThread);
                w.Write(r.Processor);
                w.Write(r.Stack);
                w.Write(r.Ticks);
                w.Write(r.Activity.ToByteArray());
                w.Write(r.RelatedActivity.ToByteArray());
                w.Write(r.Payload.Length);
                w.Write(r.Payload);
                w.Write(Enumerable.Repeat((byte)0xEE, r.Trailing).ToArray());
                w.Write(new byte[padAfter]);
                PaddingBytes += padAfter;
            }
            previous = r;
        }
        return body.ToArray();
    };

    // Header compression: each group is written when it differs from the previous row (all zeros at a block's start),
    // or when Row.Force sets its bit; sequence numbers and timestamps are deltas
    private static void WriteCompressed(BinaryWriter w, Row r, Row previous)
    {
        var expected = previous.Sequence + (r.MetadataId != 0 ? 1u : 0u);
        var flags = r.Force;
        if (r.MetadataId != previous.MetadataId) flags |= 1;
        if (r.Sequence != expected || r.CaptureThread != previous.CaptureThread || r.Processor != previous.Processor) flags |= 2;
        if (r.Thread != previous.Thread) flags |= 4;
        if (r.Stack != previous.Stack) flags |= 8;
        if (r.Activity != previous.Activity) flags |= 16;
        if (r.RelatedActivity != previous.RelatedActivity) flags |= 32;
        if (r.Sorted) flags |= 64;
        if (r.Payload.Length != previous.Payload.Length) flags |= 128;
        w.Write((byte)flags);
        if ((flags & 1) != 0) VarUInt(w, (uint)r.MetadataId);
        if ((flags & 2) != 0)
        {
            // as the runtime's writer (ep-block.c): sequence - previous - 1 whenever the group is written
            VarUInt(w, unchecked(r.Sequence - previous.Sequence - 1u));
            VarUInt(w, (ulong)r.CaptureThread);
            VarUInt(w, (uint)r.Processor);
        }
        if ((flags & 4) != 0) VarUInt(w, (ulong)r.Thread);
        if ((flags & 8) != 0) VarUInt(w, (uint)r.Stack);
        VarUInt(w, (ulong)(r.Ticks - previous.Ticks));
        if ((flags & 16) != 0) w.Write(r.Activity.ToByteArray());
        if ((flags & 32) != 0) w.Write(r.RelatedActivity.ToByteArray());
        if ((flags & 128) != 0) VarUInt(w, (uint)r.Payload.Length);
        w.Write(r.Payload);
    }

    public static void VarUInt(BinaryWriter w, ulong value)
    {
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            w.Write(value != 0 ? (byte)(b | 0x80) : b);
        } while (value != 0);
    }

    private void Pad()
    {
        var pad = (int)((4 - stream.Position % 4) % 4);
        stream.Write(new byte[pad]);
        PaddingBytes += pad;
    }

    private void Int16(short v) => stream.Write(BitConverter.GetBytes(v));

    private void Int32(int v) => stream.Write(BitConverter.GetBytes(v));

    private void Int64(long v) => stream.Write(BitConverter.GetBytes(v));
    #endregion

    #region Fields
    public const byte NullReference = 1;

    public const byte BeginPrivateObject = 5;

    public const byte EndObject = 6;

    private readonly MemoryStream stream = new();
    #endregion

    #region Child types
    /// <summary>An event row. <see cref="Force"/> sets compressed header flag bits even when the field is unchanged.</summary>
    public sealed record Row(int MetadataId, uint Sequence, long CaptureThread, long Ticks, byte[] Payload)
    {
        public long Thread { get; init; }

        public int Processor { get; init; }

        public int Stack { get; init; }

        public Guid Activity { get; init; }

        public Guid RelatedActivity { get; init; }

        public bool Sorted { get; init; }

        public int Force { get; init; }

        /// <summary>Uncompressed only: bytes after the payload inside the row (a newer writer's extra fields).</summary>
        public int Trailing { get; init; }

        /// <summary>Uncompressed only: the EventSize written instead of the true one.</summary>
        public int? RowSize { get; init; }
    }

    /// <summary>A metadata record; <paramref name="Fields"/> null writes no field list at all.</summary>
    public sealed record Meta(int Id, string Provider, int EventId, string Name, (int TypeCode, string Name)[]? Fields)
    {
        public byte[] Payload()
        {
            var body = new MemoryStream();
            var w = new BinaryWriter(body);
            w.Write(Id);
            Utf16z(w, Provider);
            w.Write(EventId);
            Utf16z(w, Name);
            w.Write(1L);
            w.Write(0);
            w.Write(5);
            if (Fields is not null)
            {
                w.Write(Fields.Length);
                foreach (var (type, name) in Fields)
                {
                    w.Write(type);
                    if (type == 1) w.Write(0); // an object's nested field list: empty
                    Utf16z(w, name);
                }
            }
            return body.ToArray();
        }

        private static void Utf16z(BinaryWriter w, string s)
        {
            w.Write(Encoding.Unicode.GetBytes(s));
            w.Write((short)0);
        }
    }
    #endregion
}
