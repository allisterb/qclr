using System.Runtime.CompilerServices;

namespace QFlat.Qnx
{
    /// <summary>
    /// The natives (ext/nf-interpreter/src/QFlat.Qnx). Handles are positive; errors come back as QNX errno values,
    /// negated where the result is otherwise a handle.
    /// </summary>
    internal static class NativeIpc
    {
        #region Fields

        internal const int KindClosed = 0;
        internal const int KindPulse = 1;
        internal const int KindMessage = 2;

        // Receive's header: id (pulse code or message id), value (pulse value or message length), pid, tid,
        // received (CLOCK_MONOTONIC ns), priority.
        internal const int HeaderLength = 6;

        internal const int EINTR = 4;
        internal const int EIO = 5;
        internal const int EBADF = 9;
        internal const int ENOMEM = 12;
        internal const int ESRCH = 3;
        internal const int ENOSYS = 89;

        #endregion

        #region Methods

        /// <summary>Handle, or -errno. Fills ids with the process id and the channel id.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int ChannelCreate(string name, int options, int[] ids);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void ChannelClose(int channel);

        /// <summary>Blocks the calling managed thread only, until a pulse or message is queued or the channel closes.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int Receive(int channel, long[] header);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int ReadMessage(int channel, int message, byte[] buffer);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int Reply(int channel, int message, int status, byte[] data, int length);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int Error(int channel, int message, int error);

        /// <summary>Handle, or -errno.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int ConnectName(string name);

        /// <summary>Handle, or -errno.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int ConnectChannel(int processId, int channelId);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void Disconnect(int connection);

        /// <summary>Blocks the calling managed thread only. Errno; status[0] gets the server's reply status.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int Send(int connection, byte[] message, int length, byte[] reply, int[] status);

        /// <summary>Errno. priority &lt; 0: the runtime thread's current priority.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int SendPulse(int connection, int priority, int code, int value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern long NowNanoseconds();

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void GetStats(long[] values);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int TestPost(int channel, int code, int count, int intervalMicroseconds);

        #endregion
    }
}
