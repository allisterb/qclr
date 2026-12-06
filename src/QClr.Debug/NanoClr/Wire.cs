namespace QClr.Debug.NanoClr;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// nanoCLR's wire protocol as our posix runner speaks it (task 0014; ext/nf-interpreter's WireProtocol.h and
/// nanoCLR_Debugging.h): packets of a 32-byte header (<c>NFPKTV1</c>, two CRCs, command, sequence, reply-to, flags,
/// size) and a little-endian payload. The posix runner offers no CRCs, so both are 0.
/// </summary>
public static class Wire
{
    #region Methods
    /// <summary>A whole packet: header, then payload.</summary>
    public static byte[] Encode(uint command, ushort seq, ushort seqReply, uint flags, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[HeaderSize + payload.Length];
        Marker.CopyTo(packet);
        var h = packet.AsSpan(8);
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], command);
        BinaryPrimitives.WriteUInt16LittleEndian(h[12..], seq);
        BinaryPrimitives.WriteUInt16LittleEndian(h[14..], seqReply);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(h[20..], (uint)payload.Length);
        payload.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    /// <summary>
    /// A header's fields; <see cref="InvalidDataException"/> for a wrong marker or a payload over
    /// <see cref="MaxIncomingPayload"/>. (The target caps what it receives at <see cref="MaxPayload"/>, not what it sends: a
    /// deep stack's Thread_Stack reply is larger.)
    /// </summary>
    public static Header DecodeHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize || !header[..8].SequenceEqual(Marker) && !header[..8].SequenceEqual(OldMarker))
            throw new InvalidDataException("not a nanoFramework wire-protocol packet");
        var h = header[8..];
        var size = BinaryPrimitives.ReadUInt32LittleEndian(h[20..]);
        return size > MaxIncomingPayload ? throw new InvalidDataException($"a wire-protocol payload of {size} bytes")
             : new(BinaryPrimitives.ReadUInt32LittleEndian(h[8..]), BinaryPrimitives.ReadUInt16LittleEndian(h[12..]),
                   BinaryPrimitives.ReadUInt16LittleEndian(h[14..]), BinaryPrimitives.ReadUInt32LittleEndian(h[16..]), (int)size);
    }

    /// <summary>Little-endian 32-bit words.</summary>
    public static byte[] Words(params uint[] words)
    {
        var b = new byte[words.Length * 4];
        for (var i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(i * 4), words[i]);
        return b;
    }

    /// <summary>The little-endian word at <paramref name="offset"/>, or null past the end.</summary>
    public static uint? Word(ReadOnlySpan<byte> data, int offset) =>
        offset >= 0 && data.Length >= offset + 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]) : null;

    /// <summary>A NUL-terminated (or field-filling) string.</summary>
    public static string CString(ReadOnlySpan<byte> data)
    {
        var end = data.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? data : data[..end]);
    }

    /// <summary>The Debugging_Value records of a value reply (references come as the slot, then the object).</summary>
    public static IReadOnlyList<WireValue> Values(ReadOnlySpan<byte> payload)
    {
        var values = new List<WireValue>(payload.Length / WireValue.ByteCount);
        for (var at = 0; at + WireValue.ByteCount <= payload.Length; at += WireValue.ByteCount)
            values.Add(WireValue.Decode(payload.Slice(at, WireValue.ByteCount)));
        return values;
    }

    /// <summary>The assembly part of a method, type or field index (<c>CLR_RT_*_Index</c>: assembly in the top byte).</summary>
    public static int AssemblyOf(uint index) => (int)(index >> 24);

    /// <summary>The row part of such an index.</summary>
    public static int RowOf(uint index) => (int)(index & 0xFFFF);

    /// <summary>An index from an assembly index and a row.</summary>
    public static uint Index(int assembly, int row) => ((uint)assembly << 24) | (uint)row;
    #endregion

    #region Fields
    public const int HeaderSize = 32;

    /// <summary>The largest payload the posix runner receives (WP_PACKET_SIZE): what a request may carry.</summary>
    public const int MaxPayload = 1024;

    /// <summary>A sanity bound on what the target sends, which it doesn't cap: a framing error past it ends the connection.</summary>
    public const int MaxIncomingPayload = 1024 * 1024;

    public static ReadOnlySpan<byte> Marker => "NFPKTV1\0"u8;

    // what the runner also accepts as a marker (WireProtocol_Message.c)
    private static ReadOnlySpan<byte> OldMarker => "NFDBGV1\0"u8;

    // header flags
    public const uint FlagNonCritical = 0x0001, FlagReply = 0x0002, FlagBadHeader = 0x0004, FlagBadPayload = 0x0008,
                      FlagNack = 0x4000, FlagAck = 0x8000;

    // commands
    public const uint Ping = 0x00, Message = 0x01, ReadMemory = 0x02, Reboot = 0x07, Authenticate = 0x14, TargetInfo = 0x20;
    public const uint ChangeConditions = 0x20001, Breakpoints = 0x20005, BreakpointHit = 0x20006, BreakpointStatus = 0x20007;
    public const uint ThreadList = 0x20011, ThreadStack = 0x20012, ThreadSuspend = 0x20014, ThreadResume = 0x20015,
                      ThreadGetException = 0x20016, ThreadGet = 0x21000, StackInfo = 0x20020;
    public const uint ValueGetStack = 0x20031, ValueGetField = 0x20032, ValueGetArray = 0x20033, ValueGetBlock = 0x20034;
    public const uint Assemblies = 0x20040, ResolveAssembly = 0x20050, ResolveType = 0x20051, ResolveField = 0x20052,
                      ResolveMethod = 0x20053, SetJmc = 0x200C0;

    // Ping
    public const uint PingSourceHost = 0x00010002, PingSourceClr = 0x00010000, PingStop = 0x1;

    // Monitor_Authenticate results
    public const uint AuthOk = 0, AuthFailed = 1, AuthDropped = 2;

    // Execution conditions (CLR_RT_ExecutionEngine::c_fDebugger_*)
    public const uint ConditionStopped = 0x80000000, ConditionSourceLevelDebugging = 0x10000000;

    // Monitor_Reboot flags
    public const uint RebootClrOnly = 0x2, RebootWaitForDebugger = 0x4;

    // Monitor_ReadMemory's error code: access granted
    public const uint MemoryOk = 0x1;

    // Value_GetStack kinds
    public const uint StackLocal = 0, StackArgument = 1, StackEval = 2;

    // Info_SetJMC kinds (CLR_ReflectionType)
    public const uint ReflectionAssembly = 0x01, ReflectionType = 0x02, ReflectionMethod = 0x05;
    #endregion
}

/// <summary>A packet header's fields (the CRCs aside).</summary>
public readonly record struct Header(uint Command, ushort Seq, ushort SeqReply, uint Flags, int Size)
{
    public bool IsReply => (Flags & Wire.FlagReply) != 0;

    public bool IsAck => (Flags & Wire.FlagAck) != 0 && (Flags & Wire.FlagNack) == 0;
}

/// <summary>
/// <c>Debugging_Execution_BreakpointDef</c> (36 bytes): a breakpoint to install, or a hit. <see cref="Md"/>,
/// <see cref="Td"/>: <see cref="Wire.Index"/> form.
/// </summary>
public readonly record struct BreakpointDef(ushort Id, ushort Flags, int Pid, uint Depth, uint IPStart, uint IPEnd, uint Md, uint IP,
                                           uint Td, uint DepthExceptionHandler)
{
    #region Methods
    public void Encode(Span<byte> b)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(b, Id);
        BinaryPrimitives.WriteUInt16LittleEndian(b[2..], Flags);
        BinaryPrimitives.WriteInt32LittleEndian(b[4..], Pid);
        BinaryPrimitives.WriteUInt32LittleEndian(b[8..], Depth);
        BinaryPrimitives.WriteUInt32LittleEndian(b[12..], IPStart);
        BinaryPrimitives.WriteUInt32LittleEndian(b[16..], IPEnd);
        BinaryPrimitives.WriteUInt32LittleEndian(b[20..], Md);
        BinaryPrimitives.WriteUInt32LittleEndian(b[24..], IP);
        BinaryPrimitives.WriteUInt32LittleEndian(b[28..], Td);
        BinaryPrimitives.WriteUInt32LittleEndian(b[32..], DepthExceptionHandler);
    }

    public static BreakpointDef Decode(ReadOnlySpan<byte> b) =>
        b.Length < ByteCount ? throw new InvalidDataException($"a breakpoint of {b.Length} bytes")
        : new(BinaryPrimitives.ReadUInt16LittleEndian(b), BinaryPrimitives.ReadUInt16LittleEndian(b[2..]), BinaryPrimitives.ReadInt32LittleEndian(b[4..]),
              BinaryPrimitives.ReadUInt32LittleEndian(b[8..]), BinaryPrimitives.ReadUInt32LittleEndian(b[12..]), BinaryPrimitives.ReadUInt32LittleEndian(b[16..]),
              BinaryPrimitives.ReadUInt32LittleEndian(b[20..]), BinaryPrimitives.ReadUInt32LittleEndian(b[24..]), BinaryPrimitives.ReadUInt32LittleEndian(b[28..]),
              BinaryPrimitives.ReadUInt32LittleEndian(b[32..]));

    /// <summary>A hard breakpoint at a method's nanoCLR IL offset, for any thread.</summary>
    public static BreakpointDef Hard(ushort id, uint md, uint ip) => new(id, FlagHard, PidAny, 0, 0, 0, md, ip, 0, 0);

    /// <summary>A breakpoint on <paramref name="flags"/> events (assemblies loaded, exceptions) for any thread.</summary>
    public static BreakpointDef Event(ushort id, ushort flags) => new(id, flags, PidAny, 0, 0, 0, 0, 0, 0, 0);
    #endregion

    #region Fields
    public const int ByteCount = 36;

    public const int PidAny = 0x7FFFFFFF;

    public const ushort FlagStepIn = 0x0001, FlagStepOver = 0x0002, FlagStepOut = 0x0004, FlagHard = 0x0008,
                        FlagExceptionThrown = 0x0010, FlagExceptionCaught = 0x0020, FlagThreadTerminated = 0x0080,
                        FlagThreadCreated = 0x0100, FlagAssembliesLoaded = 0x0200, FlagLast = 0x0400, FlagStepJmc = 0x0800,
                        FlagBreak = 0x1000;

    public const uint DepthExceptionFirstChance = 0, DepthExceptionHandlerFound = 2, DepthStepReturn = 0x20,
                      DepthStepCall = 0x30, DepthStepExceptionHandler = 0x50, DepthUncaught = 0xFFFFFFFF;
    #endregion
}

/// <summary>
/// <c>Debugging_Value</c> (180 bytes). <see cref="Reference"/> is a handle valid for the stop that issued it;
/// <see cref="Builtin"/> holds a primitive's bytes or a string's preview (cut past 127 bytes, then read whole through
/// the <see cref="CharsInString"/> window).
/// </summary>
public sealed record WireValue(uint Reference, uint DataType, uint Flags, uint Size, byte[] Builtin, uint BytesInString, uint CharsInString,
                               uint Td, uint Ts, uint ArrayLength, uint ArrayDepth, uint ArrayTd, uint ArrayRef, uint ArrayIndex)
{
    #region Methods
    public static WireValue Decode(ReadOnlySpan<byte> b) =>
        b.Length < ByteCount ? throw new InvalidDataException($"a value of {b.Length} bytes")
        : new(W(b, 0), W(b, 4), W(b, 8), W(b, 12), b.Slice(16, 128).ToArray(), W(b, 144), W(b, 148), W(b, 152), W(b, 156), W(b, 160),
              W(b, 164), W(b, 168), W(b, 172), W(b, 176));

    private static uint W(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b[offset..]);
    #endregion

    #region Fields
    public const int ByteCount = 180;

    // CLR_DataType (nanoCLR_Types.h)
    public const uint Void = 0, Boolean = 1, I1 = 2, U1 = 3, Char = 4, I2 = 5, U2 = 6, I4 = 7, U4 = 8, R4 = 9, I8 = 10, U8 = 11,
                      R8 = 12, DateTime = 13, TimeSpan = 14, String = 15, Object = 16, Class = 17, ValueType = 18, SzArray = 19,
                      ByRef = 20;
    #endregion
}

/// <summary>A frame of <c>Debugging_Thread_Stack</c>: method index and IP.</summary>
public readonly record struct WireFrame(uint Md, uint IP);
