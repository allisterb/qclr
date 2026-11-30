using System;

namespace QFlat.Qnx
{
    /// <summary>A QNX kernel or library call failed.</summary>
    public class QnxException : Exception
    {
        #region Constructors

        public QnxException(string operation, int errno)
            : base(operation + " failed: errno " + errno.ToString())
        {
            Errno = errno;
        }

        #endregion

        #region Properties

        /// <summary>The QNX errno value (&lt;errno.h&gt;).</summary>
        public int Errno { get; }

        #endregion
    }
}
