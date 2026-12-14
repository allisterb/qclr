using System;
using System.Collections.Generic;

namespace QClr.TFLite
{
    /// <summary>A TensorFlow Lite call failed: its operation, status and the messages TFLite reported.</summary>
    public sealed class TFLiteException : Exception
    {
        #region Constructors

        internal TFLiteException(string operation, int status, IReadOnlyList<string> messages, string? reason = null)
            : base(Format(operation, status, messages, reason))
        {
            Operation = operation;
            Status = status;
            Messages = messages;
        }

        #endregion

        #region Properties

        /// <summary>The C API call, without its TfLite prefix (e.g. "Invoke").</summary>
        public string Operation { get; }

        /// <summary>The TfLiteStatus (1, kTfLiteError, for a call that returned no object).</summary>
        public int Status { get; }

        /// <summary>What TFLite's error reporter said during the call, oldest first.</summary>
        public IReadOnlyList<string> Messages { get; }

        #endregion

        #region Methods

        internal static string Format(string operation, int status, IReadOnlyList<string> messages, string? reason)
        {
            var text = $"TFLite {operation} failed (status {status})";
            if (reason != null)
            {
                text += ": " + reason;
            }
            return messages.Count == 0 ? text : text + (reason == null ? ": " : ". TFLite says: ") + string.Join(" | ", messages);
        }

        #endregion

        #region Fields

        internal const int Error = 1; // kTfLiteError

        #endregion
    }
}
