using System;

namespace QFlat.Qnx
{
    /// <summary>
    /// A connection to a channel, in this or another process. <see cref="Send(byte[], byte[])"/> blocks only the
    /// calling managed thread.
    /// <para>nanoCLR: a native worker thread, at the runtime thread's priority, does the MsgSend, and sends on one
    /// connection run one at a time. <see cref="Open"/>, and <see cref="Dispose"/> of a connection that never sent,
    /// wait for the server (name_open, name_close) on the runtime thread, stopping all managed threads meanwhile.</para>
    /// <para>Mono: the calling thread does the MsgSend, so the server inherits its priority; sends may overlap. On
    /// Boehm builds, whose collections signal every thread, a collection during a Send can fail it with EINTR (the
    /// server's handler then finds the sender gone), and Open and Dispose of a named connection likewise. SGen builds,
    /// the default, are not affected.</para>
    /// </summary>
    public sealed class Connection : IDisposable
    {
        #region Constructors

        private Connection(int handle)
        {
            this.handle = handle;
        }

        #endregion

        #region Methods

        /// <summary>Connects to the channel registered under /dev/name/local/<paramref name="name"/> (name_open).</summary>
        /// <exception cref="QnxException">name_open failed (ENOENT: no such name).</exception>
        public static Connection Open(string name)
        {
            if (name == null)
            {
                throw new ArgumentNullException(nameof(name));
            }

            int result = NativeIpc.ConnectName(name);
            return result < 0 ? throw new QnxException("name_open", -result) : new Connection(result);
        }

        /// <summary>Connects to channel <paramref name="channelId"/> of process <paramref name="processId"/> (ConnectAttach).</summary>
        /// <exception cref="QnxException">ConnectAttach failed.</exception>
        public static Connection Attach(int processId, int channelId)
        {
            int result = NativeIpc.ConnectChannel(processId, channelId);
            return result < 0 ? throw new QnxException("ConnectAttach", -result) : new Connection(result);
        }

        /// <summary>Sends <paramref name="message"/> and returns the reply status; the reply's bytes fill <paramref name="reply"/>.</summary>
        public int Send(byte[] message, byte[] reply) => Send(message, message == null ? 0 : message.Length, reply);

        /// <summary>
        /// Sends the first <paramref name="length"/> bytes of <paramref name="message"/> and returns the reply status;
        /// the reply's bytes fill <paramref name="reply"/> (null: none expected).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is outside <paramref name="message"/>.</exception>
        /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
        /// <exception cref="QnxException">MsgSend failed, or the server replied with MsgError.</exception>
        public int Send(byte[] message, int length, byte[] reply)
        {
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (length < 0 || length > message.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(length));
            }

            CheckOpen();
            int[] status = new int[1];
            int errno = NativeIpc.Send(handle, message, length, reply, status);
            return errno != 0 ? throw new QnxException("MsgSend", errno) : status[0];
        }

        /// <summary>Sends a pulse at the runtime thread's (Mono: the calling thread's) priority; it does not block.</summary>
        public void SendPulse(int code, int value) => SendPulse(code, value, -1);

        /// <summary>
        /// Sends a pulse at <paramref name="priority"/> (-1: the runtime thread's, Mono: the calling thread's, priority);
        /// it does not block.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="code"/> is outside 0-127, or <paramref name="priority"/>
        /// outside -1-255.</exception>
        /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
        /// <exception cref="QnxException">MsgSendPulse failed.</exception>
        public void SendPulse(int code, int value, int priority)
        {
            if (code < 0 || code > 127)
            {
                throw new ArgumentOutOfRangeException(nameof(code));
            }

            if (priority < -1 || priority > 255)
            {
                throw new ArgumentOutOfRangeException(nameof(priority));
            }

            CheckOpen();
            int errno = NativeIpc.SendPulse(handle, priority, code, value);
            if (errno != 0)
            {
                throw new QnxException("MsgSendPulse", errno);
            }
        }

        /// <summary>Closes the connection, after any sends already in progress.</summary>
        public void Dispose()
        {
            lock (sync)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
            }

            NativeIpc.Disconnect(handle);
        }

        private void CheckOpen()
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(Connection));
            }
        }

        #endregion

        #region Fields

        private readonly int handle;
        private readonly object sync = new object();
        private bool disposed;

        #endregion
    }
}
