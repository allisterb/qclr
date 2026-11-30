using System;

namespace QFlat.Qnx
{
    /// <summary>
    /// A message received on a channel. Its sender stays blocked until <see cref="Reply(byte[])"/> or
    /// <see cref="Error"/>, which any managed thread may call, once.
    /// </summary>
    public sealed class ReceivedMessage
    {
        #region Constructors

        internal ReceivedMessage(Channel channel, int id, byte[] data, int senderProcessId, int senderThreadId,
            int priority, long receivedNanoseconds)
        {
            this.channel = channel;
            this.id = id;
            Data = data;
            SenderProcessId = senderProcessId;
            SenderThreadId = senderThreadId;
            Priority = priority;
            ReceivedNanoseconds = receivedNanoseconds;
        }

        #endregion

        #region Properties

        public byte[] Data { get; }

        public int SenderProcessId { get; }

        public int SenderThreadId { get; }

        /// <summary>
        /// The sender's priority. nanoCLR: the runtime thread runs at it (at least) until the reply. Mono: the channel's
        /// thread runs at it until its next receive.
        /// </summary>
        public int Priority { get; }

        /// <summary>
        /// When it was received (CLOCK_MONOTONIC, <see cref="IpcDiagnostics.NowNanoseconds"/>); on nanoCLR, by the native
        /// receive thread.
        /// </summary>
        public long ReceivedNanoseconds { get; }

        public bool IsCompleted => _completed;

        #endregion

        #region Methods

        /// <summary>Replies with status 0. False if the sender is no longer waiting (unblocked by a signal or timeout).</summary>
        public bool Reply(byte[] data) => Reply(0, data, data == null ? 0 : data.Length);

        /// <summary>
        /// Replies with <paramref name="status"/> (the sender's MsgSend result) and the first <paramref name="length"/>
        /// bytes of <paramref name="data"/>. False if the sender is no longer waiting.
        /// </summary>
        /// <exception cref="InvalidOperationException">Already replied to.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="status"/> is negative, or <paramref name="length"/>
        /// is outside <paramref name="data"/>.</exception>
        public bool Reply(int status, byte[] data, int length)
        {
            if (status < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(status));
            }

            if (length < 0 || length > (data == null ? 0 : data.Length))
            {
                throw new ArgumentOutOfRangeException(nameof(length));
            }

            Complete();
            return Check("MsgReply", NativeIpc.Reply(channel.Handle, id, status, data, length));
        }

        /// <summary>Fails the sender's MsgSend with <paramref name="errno"/>. False if the sender is no longer waiting.</summary>
        /// <exception cref="InvalidOperationException">Already replied to.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="errno"/> is not positive.</exception>
        public bool Error(int errno)
        {
            if (errno <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(errno));
            }

            Complete();
            return Check("MsgError", NativeIpc.Error(channel.Handle, id, errno));
        }

        private void Complete()
        {
            lock (sync)
            {
                if (_completed)
                {
                    throw new InvalidOperationException();
                }

                _completed = true;
            }
        }

        // ESRCH: unblocked, or already failed by the channel closing (EBADF from a closed handle).
        private static bool Check(string operation, int errno) =>
            errno == 0 || (errno != NativeIpc.ESRCH && errno != NativeIpc.EBADF
                ? throw new QnxException(operation, errno)
                : false);

        #endregion

        #region Fields

        private readonly Channel channel;
        private readonly int id;
        private readonly object sync = new object();
        private bool _completed;

        #endregion
    }
}
