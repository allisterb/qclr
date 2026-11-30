namespace QFlat.Qnx
{
    /// <summary>Channel creation options.</summary>
    public enum ChannelOptions
    {
        None = 0,

        /// <summary>
        /// _NTO_CHF_FIXED_PRIORITY: senders' priorities are not inherited, and (nanoCLR) pending messages do not raise
        /// the runtime thread's priority.
        /// </summary>
        FixedPriority = 1,
    }

    /// <summary>A pulse received on a channel.</summary>
    public struct Pulse
    {
        #region Constructors

        internal Pulse(int code, int value, int priority, long receivedNanoseconds)
        {
            Code = code;
            Value = value;
            Priority = priority;
            ReceivedNanoseconds = receivedNanoseconds;
        }

        #endregion

        #region Properties

        /// <summary>0-127. Kernel pulses (negative codes) are handled natively and never delivered.</summary>
        public int Code { get; }

        public int Value { get; }

        public int Priority { get; }

        /// <summary>
        /// When it was received (CLOCK_MONOTONIC, <see cref="IpcDiagnostics.NowNanoseconds"/>); on nanoCLR, by the native
        /// receive thread.
        /// </summary>
        public long ReceivedNanoseconds { get; }

        #endregion
    }

    public delegate void PulseHandler(Channel channel, Pulse pulse);

    public delegate void MessageHandler(Channel channel, ReceivedMessage message);
}
