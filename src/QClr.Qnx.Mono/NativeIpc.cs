// SAFETY MODULE: QNX message passing for the Mono tier over libc P/Invokes: channels (with name_attach), connections,
// MsgReceive into a native buffer, MsgReply/MsgError/MsgRead, MsgSend and pulses.
// Preconditions: struct layouts (_msg_info, _pulse, sched_param, timespec) and constants match QNX 8, pinned by
// _Static_assert in tools/qnx-ipc/qnx_ipc_client.c on each architecture the test runs on; lengths passed in are
// validated by src/QClr.Qnx's Connection and ReceivedMessage before they get here.
// Tests (with --server mono): tools/nf_qnx_ipc_test.py:msg_error, tools/nf_qnx_ipc_test.py:oversize, tools/nf_qnx_ipc_test.py:largest,
// tools/nf_qnx_ipc_test.py:close_pending, tools/nf_qnx_ipc_test.py:unblock
// Mitigations: a message over 64 KiB is refused with EMSGSIZE before it is read; the receive buffer is freed only by
// the receiving thread, or when none is receiving (Receiving, under the channel's lock); the channel is destroyed
// exactly once (dispatch_destroy or ChannelDestroy), so a reused chid is never hit.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace QClr.Qnx
{
    /// <summary>
    /// The Mono tier's natives: the nanoCLR natives' surface (src/QClr.Qnx/NativeIpc.cs) over libc P/Invokes.
    /// Handles are positive; errors come back as QNX errno values, negated where the result is otherwise a handle.
    /// A channel's managed thread is its receive thread: <see cref="Receive"/> calls MsgReceive on it, so the kernel's
    /// priority inheritance applies to the handlers. Struct offsets are checked by tools/qnx-ipc/qnx_ipc_client.c.
    /// </summary>
    // SAFETY: MsgReceive writes at most MaxMessage bytes into the channel's MaxMessage-byte buffer, and the buffer is read
    // (as a _pulse, or a message's type) only by the receiving thread while Receiving keeps Teardown from freeing it;
    // MsgSend, MsgReply and MsgRead get pinned managed arrays with lengths no larger than the arrays (checked by the
    // callers in src/QClr.Qnx); MsgInfo, NativePulse and SchedParam are at least as large as the kernel's structs.
    internal static class NativeIpc
    {
        #region Methods

        /// <summary>Handle, or -errno. Fills ids with the process id and the channel id.</summary>
        // SAFETY: the MaxMessage-byte receive buffer is allocated once here and freed exactly once: here if the channel
        // can't be made, else by Teardown, after which no thread receives into it (ChannelState.Buffer is cleared).
        internal static int ChannelCreate(string name, int options, int[] ids)
        {
            uint flags = ChfUnblock | ChfDisconnect | ((options & OptionFixedPriority) != 0 ? ChfFixedPriority : 0u);
            // Allocated first: an OutOfMemoryException must not leak a kernel channel.
            IntPtr buffer = Marshal.AllocHGlobal(MaxMessage);
            int chid = Libc.ChannelCreate(flags);
            if (chid == -1)
            {
                int failed = Errno();
                Marshal.FreeHGlobal(buffer);
                return -failed;
            }

            ChannelState channel = new ChannelState(chid) { Buffer = buffer };
            int error = 0;
            if (name != null)
            {
                // name_attach is not thread-safe (QNX docs); dispatch_destroy also destroys the channel.
                lock (nameLock)
                {
                    channel.Dispatch = Libc.dispatch_create_channel(chid, 0);
                    error = channel.Dispatch == IntPtr.Zero ? Errno() : 0;
                    if (error == 0)
                    {
                        channel.Attach = Libc.name_attach(channel.Dispatch, name, 0);
                        error = channel.Attach == IntPtr.Zero ? Errno() : 0;
                    }
                }
            }

            if (error == 0)
            {
                channel.SelfCoid = Libc.ConnectAttach(0, 0, chid, SideChannel, 0);
                error = channel.SelfCoid == -1 ? Errno() : 0;
            }

            if (error != 0)
            {
                Destroy(channel);
                Marshal.FreeHGlobal(buffer);
                return -error;
            }

            lock (tables)
            {
                channel.Handle = nextHandle++;
                channels[channel.Handle] = channel;
            }

            ids[0] = Libc.getpid();
            ids[1] = chid;
            return channel.Handle;
        }

        /// <summary>The receiving thread, or this one when none is in <see cref="Receive"/>, destroys the channel.</summary>
        internal static void ChannelClose(int channel)
        {
            ChannelState state = Find(channel);
            if (state == null)
            {
                return;
            }

            lock (state)
            {
                if (state.Closing)
                {
                    return;
                }

                state.Closing = true;
                if (!state.Receiving)
                {
                    Teardown(state);
                }
                else if (Libc.MsgSendPulse(state.SelfCoid, CurrentPriority(false), CodeStop, 0) == -1)
                {
                    int error = Errno();
                    Console.Error.WriteLine("[IPC] cannot stop channel " + state.Chid + ": errno " + error);
                }
            }
        }

        /// <summary>
        /// Makes the thread in <see cref="Receive"/> return <see cref="KindWake"/> (Channel.Start, for the items it
        /// holds from before Start).
        /// </summary>
        internal static void Wake(int channel)
        {
            ChannelState state = Find(channel);
            if (state == null)
            {
                return;
            }

            lock (state)
            {
                if (state.Closing || state.WakePending)
                {
                    return;
                }

                state.WakePending = true;
                if (Libc.MsgSendPulse(state.SelfCoid, CurrentPriority(false), CodeStop, WakeValue) == -1)
                {
                    // The held items then go out with the next item received.
                    int error = Errno();
                    state.WakePending = false;
                    Console.Error.WriteLine("[IPC] cannot wake channel " + state.Chid + ": errno " + error);
                }
            }
        }

        /// <summary>
        /// Blocks the calling thread in MsgReceive until a pulse or message arrives or the channel closes. Kernel pulses
        /// and system messages are handled here and not returned.
        /// </summary>
        // SAFETY: MsgReceive writes at most MaxMessage bytes into the channel's MaxMessage-byte buffer and one _msg_info
        // into the local; the buffer is read (as a _pulse or a message's type) only while Receiving keeps Teardown from
        // freeing it, and a message's type is read only when at least 2 bytes arrived.
        internal static unsafe int Receive(int channel, long[] header)
        {
            ChannelState state = Find(channel);
            if (state == null)
            {
                return KindClosed;
            }

            MsgInfo info;
            for (;;)
            {
                // Receiving stays set until this returns: until then the buffer is in use, so ChannelClose only wakes
                // this thread, which tears down here.
                lock (state)
                {
                    if (state.Closed)
                    {
                        return KindClosed;
                    }

                    if (state.Closing)
                    {
                        Teardown(state);
                        return KindClosed;
                    }

                    state.Receiving = true;
                }

                long rcvid = Libc.MsgReceive(state.Chid, state.Buffer, MaxMessage, &info);
                int error = rcvid == -1 ? Errno() : 0;
                long now = NowNanoseconds();
                lock (state)
                {
                    if (state.Closing || (rcvid == -1 && error != EINTR))
                    {
                        if (!state.Closing)
                        {
                            Console.Error.WriteLine("[IPC] receive on channel " + state.Chid + " stopped: errno " + error);
                            state.Closing = true;
                        }

                        if (rcvid > 0)
                        {
                            Libc.MsgError(rcvid, EBADF);
                        }

                        Teardown(state);
                        return KindClosed;
                    }
                }

                if (rcvid == -1)
                {
                    continue;
                }

                if (rcvid == 0)
                {
                    NativePulse* pulse = (NativePulse*)state.Buffer;
                    if (pulse->Code == PulseCodeDisconnect)
                    {
                        Libc.ConnectDetach(pulse->Scoid);
                    }
                    else if (pulse->Code == PulseCodeUnblock)
                    {
                        Unblock(state, pulse->Value);
                    }
                    else if (pulse->Code >= 0)
                    {
                        // Wake's pulse; a user pulse with the same code and value still counts as Wake's while one is
                        // pending, and the other then arrives as a user pulse.
                        bool wake = pulse->Code == CodeStop && pulse->Value == WakeValue;
                        // A pulse fills no _msg_info; this thread now runs at the pulse's priority.
                        Fill(header, pulse->Code, (int)pulse->Value, 0, 0, now, CurrentPriority(true));
                        lock (state)
                        {
                            if (state.Closing)
                            {
                                Teardown(state);
                                return KindClosed;
                            }

                            state.Receiving = false;
                            if (wake && state.WakePending)
                            {
                                state.WakePending = false;
                                return KindWake;
                            }
                        }

                        Interlocked.Increment(ref posted);
                        Interlocked.Increment(ref delivered);
                        return KindPulse;
                    }

                    continue;
                }

                if (info.SourceLength > MaxMessage)
                {
                    Libc.MsgError(rcvid, EMSGSIZE);
                    continue;
                }

                // System messages (types 0.._IO_MAX) are not the application's: accept a connect, refuse the rest.
                if (info.Length >= 2)
                {
                    int type = *(ushort*)state.Buffer;
                    if (type <= IoMax)
                    {
                        if (type == IoConnect)
                        {
                            Libc.MsgReply(rcvid, 0, null, 0);
                        }
                        else
                        {
                            Libc.MsgError(rcvid, ENOSYS);
                        }

                        continue;
                    }
                }

                int id;
                lock (state)
                {
                    // Closed meanwhile (ChannelClose saw Receiving and only sent the stop pulse): do not deliver.
                    if (state.Closing)
                    {
                        Libc.MsgError(rcvid, EBADF);
                        Teardown(state);
                        return KindClosed;
                    }

                    id = state.NextId;
                    state.NextId = state.NextId == int.MaxValue ? 1 : state.NextId + 1;
                    state.Pending[id] = rcvid;
                    state.Receiving = false;
                }

                Fill(header, id, info.Length, info.Pid, info.Tid, now, info.Priority);
                Interlocked.Increment(ref posted);
                Interlocked.Increment(ref delivered);
                Interlocked.Increment(ref messages);
                return KindMessage;
            }
        }

        /// <summary>Copies the message's bytes from the sender (MsgRead). Errno.</summary>
        // SAFETY: MsgRead writes at most buffer.Length bytes into the pinned array.
        internal static unsafe int ReadMessage(int channel, int message, byte[] buffer)
        {
            ChannelState state = Find(channel);
            if (state == null)
            {
                return EBADF;
            }

            lock (state)
            {
                if (state.Closing || !state.Pending.TryGetValue(message, out long rcvid))
                {
                    return state.Closing ? EBADF : ESRCH;
                }

                fixed (byte* data = buffer)
                {
                    return Libc.MsgRead(rcvid, data, (nuint)buffer.Length, 0) == -1 ? Errno() : 0;
                }
            }
        }

        // SAFETY: the pinned array with a length ReceivedMessage.Reply checked against it (0 <= length <= data.Length).
        internal static unsafe int Reply(int channel, int message, int status, byte[] data, int length)
        {
            fixed (byte* bytes = data)
            {
                return Complete(channel, message, status, bytes, length, -1);
            }
        }

        // SAFETY: passes no data (a null pointer, length 0); MsgError reads none.
        internal static unsafe int Error(int channel, int message, int error) =>
            Complete(channel, message, 0, null, 0, error < 0 ? EINVAL : error);

        /// <summary>Handle, or -errno.</summary>
        internal static int ConnectName(string name)
        {
            int coid = Libc.name_open(name, 0);
            return coid == -1 ? -Errno() : AddConnection(coid, true);
        }

        /// <summary>Handle, or -errno.</summary>
        internal static int ConnectChannel(int processId, int channelId)
        {
            int coid = Libc.ConnectAttach(0, processId, channelId, SideChannel, 0);
            return coid == -1 ? -Errno() : AddConnection(coid, false);
        }

        /// <summary>Closes the connection now, or after the last send in progress on it.</summary>
        internal static void Disconnect(int connection)
        {
            ConnectionState state;
            lock (tables)
            {
                if (!connections.TryGetValue(connection, out state))
                {
                    return;
                }

                connections.Remove(connection);
            }

            lock (state)
            {
                state.Closing = true;
                if (state.InUse != 0)
                {
                    return;
                }
            }

            Close(state);
        }

        /// <summary>Blocks the calling thread only, in MsgSend. Errno; status[0] gets the server's reply status.</summary>
        // SAFETY: MsgSend reads length bytes of the pinned message (Connection.Send checked 0 <= length <= its length)
        // and writes at most reply.Length bytes into the pinned reply.
        internal static unsafe int Send(int connection, byte[] message, int length, byte[] reply, int[] status)
        {
            ConnectionState state = BeginUse(connection);
            if (state == null)
            {
                return EBADF;
            }

            int error = 0;
            fixed (byte* send = message)
            fixed (byte* receive = reply)
            {
                long result = Libc.MsgSend(state.Coid, send, (nuint)length, receive, (nuint)(reply == null ? 0 : reply.Length));
                if (result == -1)
                {
                    error = Errno();
                }
                else
                {
                    status[0] = (int)result;
                }
            }

            EndUse(state);
            return error;
        }

        /// <summary>Errno. priority &lt; 0: the calling thread's current priority.</summary>
        internal static int SendPulse(int connection, int priority, int code, int value)
        {
            ConnectionState state = BeginUse(connection);
            if (state == null)
            {
                return EBADF;
            }

            int error = Libc.MsgSendPulse(state.Coid, priority < 0 ? CurrentPriority(true) : priority, code, value) == -1
                ? Errno()
                : 0;
            EndUse(state);
            return error;
        }

        // SAFETY: clock_gettime writes one timespec into the local.
        internal static unsafe long NowNanoseconds()
        {
            TimeSpec now;
            Libc.clock_gettime(ClockMonotonic, &now);
            return now.Seconds * 1000000000L + now.Nanoseconds;
        }

        /// <summary>The counters, and the calling thread's current and assigned priority (IpcStats order).</summary>
        internal static void GetStats(long[] values)
        {
            long[] all = { Interlocked.Read(ref posted), Interlocked.Read(ref delivered), Interlocked.Read(ref dropped),
                Interlocked.Read(ref messages), 0, CurrentPriority(true), CurrentPriority(false) };
            Array.Copy(all, values, Math.Min(all.Length, values.Length));
        }

        /// <summary>A pulse Channel dropped from those it holds before Start: delivered no longer, dropped instead.</summary>
        internal static void CountDropped()
        {
            Interlocked.Increment(ref dropped);
            Interlocked.Decrement(ref delivered);
        }

        /// <summary>The nanoCLR natives' pulse queue does not exist on Mono.</summary>
        internal static int TestPost(int channel, int code, int count, int intervalMicroseconds) => ENOSYS;

        private static int Errno() => Marshal.GetLastPInvokeError();

        private static ChannelState Find(int handle)
        {
            lock (tables)
            {
                return channels.TryGetValue(handle, out ChannelState state) ? state : null;
            }
        }

        private static void Fill(long[] header, long id, long value, int pid, int tid, long received, int priority)
        {
            header[0] = id;
            header[1] = value;
            header[2] = pid;
            header[3] = tid;
            header[4] = received;
            header[5] = priority;
        }

        // Reply (error < 0) or Error.
        // SAFETY: data and length come from Reply's pinned, checked array (null and 0 for Error); MsgReply reads only them.
        private static unsafe int Complete(int channel, int message, int status, byte* data, int length, int error)
        {
            ChannelState state = Find(channel);
            if (state == null)
            {
                return EBADF;
            }

            lock (state)
            {
                if (state.Closing)
                {
                    // Teardown fails it with EBADF.
                    return EBADF;
                }

                if (!state.Pending.Remove(message, out long rcvid))
                {
                    return ESRCH;
                }

                return (error < 0 ? Libc.MsgReply(rcvid, status, data, (nuint)length) : Libc.MsgError(rcvid, error)) == -1
                    ? Errno()
                    : 0;
            }
        }

        // The sender gave up (a signal or timeout): fail it with EINTR, and later replies with ESRCH.
        private static void Unblock(ChannelState state, long rcvid)
        {
            lock (state)
            {
                foreach (KeyValuePair<int, long> entry in state.Pending)
                {
                    if (entry.Value == rcvid)
                    {
                        Libc.MsgError(rcvid, EINTR);
                        state.Pending.Remove(entry.Key);
                        return;
                    }
                }
            }
        }

        // Under the channel's lock, once: fails the messages received but not replied to with EBADF, destroys the
        // channel and frees the handle. Senders not yet received get the kernel's error for a destroyed channel.
        // SAFETY: runs once per channel (Closed and Closing gate every caller, under the lock), and only when no thread is
        // in MsgReceive on the buffer, so FreeHGlobal frees it exactly once and nothing uses it afterwards.
        private static void Teardown(ChannelState state)
        {
            state.Closed = true;
            foreach (long rcvid in state.Pending.Values)
            {
                Libc.MsgError(rcvid, EBADF);
            }

            state.Pending.Clear();
            Destroy(state);
            Marshal.FreeHGlobal(state.Buffer);
            state.Buffer = IntPtr.Zero;
            lock (tables)
            {
                channels.Remove(state.Handle);
            }
        }

        // Destroys the channel exactly once: dispatch_destroy closes a channel given to dispatch_create_channel too, and
        // a second ChannelDestroy could hit the same chid reused by a newer channel. The self connection goes first.
        private static void Destroy(ChannelState state)
        {
            if (state.SelfCoid != -1)
            {
                Libc.ConnectDetach(state.SelfCoid);
            }

            if (state.Dispatch == IntPtr.Zero)
            {
                Libc.ChannelDestroy(state.Chid);
                return;
            }

            lock (nameLock)
            {
                if (state.Attach != IntPtr.Zero)
                {
                    Libc.name_detach(state.Attach, NameFlagDetachSavedpp);
                }

                Libc.dispatch_destroy(state.Dispatch);
            }
        }

        private static int AddConnection(int coid, bool named)
        {
            lock (tables)
            {
                int handle = nextHandle++;
                connections[handle] = new ConnectionState(coid, named);
                return handle;
            }
        }

        // The open connection, counted as in use (Disconnect closes it after the last use), or null.
        private static ConnectionState BeginUse(int handle)
        {
            ConnectionState state;
            lock (tables)
            {
                connections.TryGetValue(handle, out state);
            }

            if (state == null)
            {
                return null;
            }

            lock (state)
            {
                if (state.Closing)
                {
                    return null;
                }

                state.InUse++;
                return state;
            }
        }

        private static void EndUse(ConnectionState state)
        {
            bool close;
            lock (state)
            {
                close = --state.InUse == 0 && state.Closing;
            }

            if (close)
            {
                Close(state);
            }
        }

        // name_close waits for the server's reply to _IO_CLOSE: never under a lock.
        private static void Close(ConnectionState state)
        {
            if (state.Named)
            {
                Libc.name_close(state.Coid);
            }
            else
            {
                Libc.ConnectDetach(state.Coid);
            }
        }

        // The calling thread's priority now, including what it inherited, or its assigned priority.
        // SAFETY: SchedGet writes one sched_param (48 bytes on QNX 8) into the 64-byte local.
        private static unsafe int CurrentPriority(bool running)
        {
            SchedParam param;
            return Libc.SchedGet(0, 0, &param) == -1 ? 10 : running ? param.CurrentPriority : param.Priority;
        }

        #endregion

        #region Fields

        internal const int KindClosed = 0;
        internal const int KindPulse = 1;
        internal const int KindMessage = 2;

        // Mono only: Receive returned for Wake, with nothing received.
        internal const int KindWake = 3;

        // Receive's header: id (pulse code or message id), value (pulse value or message length), pid, tid,
        // received (CLOCK_MONOTONIC ns), priority.
        internal const int HeaderLength = 6;

        internal const int ESRCH = 3;
        internal const int EINTR = 4;
        internal const int EIO = 5;
        internal const int EBADF = 9;
        internal const int ENOMEM = 12;
        internal const int EINVAL = 22;
        internal const int ENOSYS = 89;
        internal const int EMSGSIZE = 240;

        private const int OptionFixedPriority = 1;
        private const int MaxMessage = 64 * 1024;
        private const uint ChfFixedPriority = 0x0001;
        private const uint ChfUnblock = 0x0002;
        private const uint ChfDisconnect = 0x0008;
        private const uint SideChannel = 0x40000000;
        private const uint NameFlagDetachSavedpp = 1;
        private const int PulseCodeUnblock = -32;
        private const int PulseCodeDisconnect = -33;
        // Wakes the receive thread on the self connection: to stop, acted on only once the channel is closing; for Wake,
        // with WakeValue ("QCLRWAKE"), only while a Wake is pending. Otherwise a user pulse.
        private const int CodeStop = 127;
        private const long WakeValue = 0x5143_4C52_5741_4B45;
        private const int IoConnect = 0x100;
        private const int IoMax = 0x1FF;
        private const int ClockMonotonic = 2;

        private static readonly object tables = new object();
        private static readonly object nameLock = new object();
        private static readonly Dictionary<int, ChannelState> channels = new Dictionary<int, ChannelState>();
        private static readonly Dictionary<int, ConnectionState> connections = new Dictionary<int, ConnectionState>();
        private static int nextHandle = 1;
        private static long posted;
        private static long delivered;
        private static long dropped;
        private static long messages;

        #endregion

        #region Child types

        // Locked on itself.
        private sealed class ChannelState
        {
            internal ChannelState(int chid)
            {
                Chid = chid;
            }

            internal int Chid { get; }

            internal int Handle { get; set; }

            internal int SelfCoid { get; set; } = -1;

            internal IntPtr Dispatch { get; set; }

            internal IntPtr Attach { get; set; }

            internal IntPtr Buffer { get; set; }

            internal bool Closing { get; set; }

            internal bool Closed { get; set; }

            // A thread is in MsgReceive (or about to be), so ChannelClose wakes it rather than destroying the channel.
            internal bool Receiving { get; set; }

            internal bool WakePending { get; set; }

            internal Dictionary<int, long> Pending { get; } = new Dictionary<int, long>();

            internal int NextId { get; set; } = 1;
        }

        // Locked on itself.
        private sealed class ConnectionState
        {
            internal ConnectionState(int coid, bool named)
            {
                Coid = coid;
                Named = named;
            }

            internal int Coid { get; }

            internal bool Named { get; }

            internal bool Closing { get; set; }

            internal int InUse { get; set; }
        }

        // struct _msg_info64.
        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct MsgInfo
        {
            [FieldOffset(8)] internal int Pid;
            [FieldOffset(12)] internal int Tid;
            [FieldOffset(28)] internal short Priority;
            [FieldOffset(32)] internal long Length;
            [FieldOffset(40)] internal long SourceLength;
        }

        // struct _pulse; Value is the union sigval (sival_int in its low half on these little-endian targets).
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct NativePulse
        {
            [FieldOffset(4)] internal sbyte Code;
            [FieldOffset(8)] internal long Value;
            [FieldOffset(16)] internal int Scoid;
        }

        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct SchedParam
        {
            [FieldOffset(0)] internal int Priority;
            [FieldOffset(4)] internal int CurrentPriority;
        }

        private struct TimeSpec
        {
            internal long Seconds;
            internal long Nanoseconds;
        }

        // QNX 8 has the kernel calls and the name_* and dispatch_* functions in libc.so.6 (Mono maps "libc" to it).
        // SAFETY: QNX 8's prototypes (rcvid_t and MsgSend's result 64-bit, sizes as nuint); each call reads or writes
        // only the buffers and structs passed, for the lengths passed, and keeps no pointer, except name_attach's and
        // dispatch_create_channel's own allocations, which Destroy frees exactly once. Strings are marshalled as
        // NUL-terminated UTF-8 copies.
        private static unsafe class Libc
        {
            private const string Lib = "libc";

            [DllImport(Lib, SetLastError = true)]
            internal static extern int ChannelCreate(uint flags);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int ChannelDestroy(int chid);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int ConnectAttach(uint nd, int pid, int chid, uint index, int flags);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int ConnectDetach(int coid);

            [DllImport(Lib, SetLastError = true)]
            internal static extern long MsgReceive(int chid, IntPtr msg, nuint bytes, MsgInfo* info);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int MsgReply(long rcvid, long status, byte* msg, nuint bytes);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int MsgError(long rcvid, int error);

            [DllImport(Lib, SetLastError = true)]
            internal static extern nint MsgRead(long rcvid, byte* msg, nuint bytes, nuint offset);

            [DllImport(Lib, SetLastError = true)]
            internal static extern long MsgSend(int coid, byte* smsg, nuint sbytes, byte* rmsg, nuint rbytes);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int MsgSendPulse(int coid, int priority, int code, long value);

            [DllImport(Lib, SetLastError = true)]
            internal static extern IntPtr dispatch_create_channel(int chid, uint flags);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int dispatch_destroy(IntPtr dpp);

            [DllImport(Lib, SetLastError = true)]
            internal static extern IntPtr name_attach(IntPtr dpp, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
                uint flags);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int name_detach(IntPtr attach, uint flags);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int name_open([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int name_close(int coid);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int SchedGet(int pid, int tid, SchedParam* param);

            [DllImport(Lib)]
            internal static extern int clock_gettime(int clock, TimeSpec* time);

            [DllImport(Lib)]
            internal static extern int getpid();
        }

        #endregion
    }
}
