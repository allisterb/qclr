using System;
using System.Collections.Generic;

namespace QClr.TFLite
{
    /// <summary>The messages TFLite's error reporter gave since they were last taken: at most <see cref="Max"/>, so a
    /// chatty model can't grow it; past that, the first Max − 1 and the newest (often the most useful, e.g. "Node number
    /// N failed to prepare").</summary>
    internal sealed class ErrorLog
    {
        #region Methods

        internal void Add(string message)
        {
            lock (messages)
            {
                if (messages.Count < Max)
                {
                    messages.Add(message);
                }
                else
                {
                    messages[Max - 1] = message;
                }
            }
        }

        /// <summary>The messages, oldest first, and empties the log.</summary>
        internal string[] Take()
        {
            lock (messages)
            {
                if (messages.Count == 0)
                {
                    return Array.Empty<string>();
                }
                var taken = messages.ToArray();
                messages.Clear();
                return taken;
            }
        }

        /// <summary>Empties the log without allocating (the inference path calls it after every successful call).</summary>
        internal void Clear()
        {
            lock (messages)
            {
                if (messages.Count != 0)
                {
                    messages.Clear();
                }
            }
        }

        #endregion

        #region Fields

        internal const int Max = 32;
        private readonly List<string> messages = new();

        #endregion
    }
}
