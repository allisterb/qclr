using System;
using System.Threading;

namespace QFlat.Qnx
{
    /// <summary>
    /// A QNX channel that receives pulses and messages. After <see cref="Start"/>, a managed thread (priority Highest)
    /// raises <see cref="PulseReceived"/> and <see cref="MessageReceived"/>, in arrival order. A message with no
    /// handler fails with ENOSYS; one whose handler throws before replying fails with EIO. Messages whose first two
    /// bytes are a system type (0-511) are handled natively, from creation on (so name_open works before Start).
    /// <para>nanoCLR: a native thread receives as soon as the channel exists. While messages are pending, the runtime
    /// thread runs at the highest sender's priority, unless <see cref="ChannelOptions.FixedPriority"/>; that includes
    /// messages queued on a channel not yet started.</para>
    /// <para>Mono: the managed thread is the receive thread, started at creation (a background thread); before Start
    /// it holds pulses (up to 1024, then the oldest are dropped) and messages, delivered in order after Start at the
    /// priority of the receive that follows it. The kernel runs it at each sender's priority until its next receive,
    /// unless FixedPriority. While a handler runs, nothing else on the channel is received:
    /// system messages, senders' unblocks (timeouts) and later items wait for it, so a handler must not open or
    /// dispose a named connection to its own channel. On Boehm builds, see <see cref="Connection"/>.</para>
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

            Channel channel = new Channel(result, name, options, ids[0], ids[1]);
#if QFLAT_MONO
            channel.thread = new Thread(channel.Run) { IsBackground = true, Priority = ThreadPriority.Highest };
            channel.thread.Start();
#endif
            return channel;
        }

        /// <summary>Starts raising the events.</summary>
        /// <exception cref="InvalidOperationException">Already started, or disposed.</exception>
        public void Start()
        {
            lock (sync)
            {
#if QFLAT_MONO
                if (started || disposed)
                {
                    throw new InvalidOperationException();
                }

                started = true;
#else
                if (thread != null || disposed)
                {
                    throw new InvalidOperationException();
                }

                thread = new Thread(Run);
                thread.Priority = ThreadPriority.Highest;
                thread.Start();
#endif
            }
#if QFLAT_MONO

            // The receive thread delivers what it holds once it returns from its current receive.
            NativeIpc.Wake(_handle);
#endif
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
#if QFLAT_MONO

                // Before Start, keep receiving (system messages, unblocks) and hold the application's items; after it,
                // deliver the held ones first. Dispose fails held messages with EBADF.
                if (!started)
                {
                    Hold(kind, header);
                    continue;
                }

                while (held != null && held.Count > 0)
                {
                    long[] item = held.Dequeue();
                    Dispatch((int)item[NativeIpc.HeaderLength], item);
                }

                if (kind == NativeIpc.KindWake)
                {
                    continue;
                }
#endif

                Dispatch(kind, header);
            }
        }

        private void Dispatch(int kind, long[] header)
        {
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

#if QFLAT_MONO
        // A copy of the header, with the kind after it. Beyond MaxHeldPulses, the oldest held pulse is dropped and
        // counted, as nanoCLR's native queue does.
        private void Hold(int kind, long[] header)
        {
            if (kind == NativeIpc.KindWake)
            {
                return;
            }

            held = held ?? new System.Collections.Generic.Queue<long[]>();
            if (kind == NativeIpc.KindPulse && heldPulses >= MaxHeldPulses)
            {
                System.Collections.Generic.Queue<long[]> kept = new System.Collections.Generic.Queue<long[]>(held.Count);
                bool dropped = false;
                foreach (long[] old in held)
                {
                    if (!dropped && old[NativeIpc.HeaderLength] == NativeIpc.KindPulse)
                    {
                        dropped = true;
                        continue;
                    }

                    kept.Enqueue(old);
                }

                held = kept;
                heldPulses--;
                NativeIpc.CountDropped();
            }

            long[] item = new long[NativeIpc.HeaderLength + 1];
            Array.Copy(header, item, NativeIpc.HeaderLength);
            item[NativeIpc.HeaderLength] = kind;
            held.Enqueue(item);
            heldPulses += kind == NativeIpc.KindPulse ? 1 : 0;
        }

#endif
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
#if QFLAT_MONO
        // nanoCLR's field layout is part of its native contract hash: Mono-only fields go last, under QFLAT_MONO.
        private const int MaxHeldPulses = 1024;
        private volatile bool started;

        // Receive thread only.
        private System.Collections.Generic.Queue<long[]> held;
        private int heldPulses;
#endif

        #endregion
    }
}
