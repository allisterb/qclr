using System;

namespace QClr.TFLite
{
    /// <summary>How an <see cref="Interpreter"/> runs a model. Read once, when the interpreter is made.</summary>
    public sealed class InterpreterOptions
    {
        #region Properties

        /// <summary>TFLite's own threads, 1 to <see cref="MaxThreads"/> (default 1; 4 on a Pi 4).</summary>
        public int Threads
        {
            get => _threads;
            set => _threads = CheckThreads(value);
        }

        /// <summary>Run supported operations with the XNNPACK delegate, as Python's tflite_runtime does (default true): on
        /// the Pi 4 it more than halves MobileNet v2's time.</summary>
        public bool XnnPack { get; set; } = true;

        /// <summary>XNNPACK's threads, 1 to <see cref="MaxThreads"/>; null (the default) uses <see cref="Threads"/>.</summary>
        public int? XnnPackThreads
        {
            get => _xnnPackThreads;
            set => _xnnPackThreads = value is int n ? CheckThreads(n) : null;
        }

        /// <summary>The XNNPACK delegate's thread count, or 0 for no delegate.</summary>
        internal int XnnThreads => XnnPack ? XnnPackThreads ?? Threads : 0;

        #endregion

        #region Methods

        private static int CheckThreads(int value) => value is >= 1 and <= MaxThreads
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, $"threads must be 1 to {MaxThreads}");

        #endregion

        #region Fields

        /// <summary>The most threads either may have.</summary>
        public const int MaxThreads = 64;
        private int _threads = 1;
        private int? _xnnPackThreads;

        #endregion
    }
}
