using System;
using System.Threading;

namespace QFlat.Qnx
{
    /// <summary>
    /// A QNX channel that receives pulses and messages. A native thread receives them as soon as the channel exists;
    /// after <see cref="Start"/>, a managed thread (priority Highest) raises <see cref="PulseReceived"/> and
    /// <see cref="MessageReceived"/>, in arrival order. A message with no handler fails with ENOSYS; one whose handler
    /// throws before replying fails with EIO. Messages whose first two bytes are a system type (0-511) are handled
    /// natively. While messages are pending, the runtime thread runs at the highest sender's priority, unless
    /// <see cref="ChannelOptions.FixedPriority"/>; that includes messages queued on a channel not yet started.
    /// </summary>
    public sealed class Channel : IDisposable
    {
        #region Constructors

        private Channel(int handle, string name, ChannelOptions options, int processId, int channelId)
        {
            _handle = handle;
            Name = name;
            Options = options;
            ProcessId = processId;
            ChannelId = channelId;
        }

        #endregion

        #region Events

        public event PulseHandler PulseReceived;

        public event MessageHandler MessageReceived;

        #endregion

        #region Properties

        /// <summary>The name under /dev/name/local/, or null.</summary>
        public string Name { get; }

        public ChannelOptions Options { get; }

        public int ProcessId { get; }

        public int ChannelId { get; }

        internal int Handle => _handle;

        #endregion

        #region Methods

        /// <summary>Creates a channel, registered under /dev/name/local/<paramref name="name"/> unless null.</summary>
        /// <exception cref="QnxException">ChannelCreate or name_attach failed (EEXIST: the name is taken).</exception>
        public static Channel Create(string name = null, ChannelOptions options = ChannelOptions.None)
        {
            if (name != null && (name.Length == 0 || name[0] == '/'))
            {
                throw new ArgumentException(nameof(name));
            }

            int[] ids = new int[2];
            int result = NativeIpc.ChannelCreate(name, (int)options, ids);
            if (result < 0)
            {
                throw new QnxException(name == null ? "ChannelCreate" : "name_attach", -result);
            }

            return new Channel(result, name, options, ids[0], ids[1]);
        }

        /// <summary>Starts raising the events.</summary>
        /// <exception cref="InvalidOperationException">Already started, or disposed.</exception>
        public void Start()
        {
            lock (sync)
            {
                if (thread != null || disposed)
                {
                    throw new InvalidOperationException();
                }

                thread = new Thread(Run);
                thread.Priority = ThreadPriority.Highest;
                thread.Start();
            }
        }

        /// <summary>Closes the channel: pending and later messages fail with EBADF, and the managed thread ends.</summary>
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

            NativeIpc.ChannelClose(_handle);
        }

        private void Run()
        {
            long[] header = new long[NativeIpc.HeaderLength];
            for (;;)
            {
                int kind = NativeIpc.Receive(_handle, header);
                if (kind == NativeIpc.KindClosed)
                {
                    return;
                }

                if (kind == NativeIpc.KindPulse)
                {
                    PulseHandler handler = PulseReceived;
                    if (handler != null)
                    {
                        try
                        {
                            handler(this, new Pulse((int)header[0], (int)header[1], (int)header[5], header[4]));
                        }
                        catch (Exception)
                        {
                            // A handler's exception must not end the channel's thread.
                        }
                    }
                }
                else
                {
                    Deliver(header);
                }
            }
        }

        private void Deliver(long[] header)
        {
            int id = (int)header[0];
            byte[] data;
            try
            {
                data = new byte[(int)header[1]];
            }
            catch (OutOfMemoryException)
            {
                NativeIpc.Error(_handle, id, NativeIpc.ENOMEM);
                return;
            }

            if (NativeIpc.ReadMessage(_handle, id, data) != 0)
            {
                // The sender was unblocked meanwhile.
                return;
            }

            ReceivedMessage message = new ReceivedMessage(this, id, data, (int)header[2], (int)header[3],
                (int)header[5], header[4]);
            MessageHandler handler = MessageReceived;
            if (handler == null)
            {
                message.Error(NativeIpc.ENOSYS);
                return;
            }

            try
            {
                handler(this, message);
            }
            catch (Exception)
            {
                if (!message.IsCompleted)
                {
                    message.Error(NativeIpc.EIO);
                }
            }
        }

        #endregion

        #region Fields

        private readonly int _handle;
        private readonly object sync = new object();
        private Thread thread;
        private bool disposed;

        #endregion
    }
}
