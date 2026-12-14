using System;

namespace QClr.TFLite
{
    /// <summary>The TensorFlow Lite library on the target.</summary>
    public static class TFLiteRuntime
    {
        #region Properties

        /// <summary>TFLite's own version string, for messages: QNX's 2.21.0 build reports "2.19.0", so don't gate on it.</summary>
        /// <exception cref="DllNotFoundException">TFLite isn't installed on the target (see the README).</exception>
        public static string Version => Call(Native.Version);

        #endregion

        #region Methods

        /// <summary>Runs f, turning a missing native library into <see cref="NotFound"/>'s exception.</summary>
        internal static T Call<T>(Func<T> f)
        {
            try
            {
                Native.Bind();
                return f();
            }
            catch (DllNotFoundException e)
            {
                throw NotFound(e);
            }
            catch (EntryPointNotFoundException e)
            {
                throw EntryPointMissing(e);
            }
        }

        /// <summary>The exception for a TFLite build without a function this library calls.</summary>
        internal static EntryPointNotFoundException EntryPointMissing(EntryPointNotFoundException e) =>
            new($"QClr.TFLite: this libtensorflow-lite.so lacks a function it needs ({e.Message}); QClr.TFLite is tested with QNX's tflite-runtime 2.21.0-r1", e);

        /// <summary>The exception for a missing libtensorflow-lite.so, naming both ways to install it. A missing dependency
        /// usually ends the process in QNX 8's loader ("ldd:FATAL: Could not clean up dynamic TLS memory") before .NET
        /// can raise anything; the message still mentions dependencies in case it doesn't.</summary>
        internal static DllNotFoundException NotFound(DllNotFoundException e) => new(NotFoundMessage(Environment.GetEnvironmentVariable("LD_LIBRARY_PATH")), e);

        internal static string NotFoundMessage(string? libraryPath) =>
            "QClr.TFLite: libtensorflow-lite.so, or one of the libraries it needs, wasn't found on the target. Either install " +
            "QNX's tflite-runtime package (its libraries go to /usr/lib, which the loader searches), or stage it with the " +
            "QCLR repository's tools/tflite_qnx_stage.py (see the QClr.TFLite README) and set LD_LIBRARY_PATH to the staged " +
            "usr/lib folder, for example with " +
            "<QClrRunEnvironment Include=\"LD_LIBRARY_PATH\" Value=\"/data/qclr-tflite/usr/lib\" /> in the project. " +
            (string.IsNullOrEmpty(libraryPath) ? "LD_LIBRARY_PATH isn't set." : $"LD_LIBRARY_PATH is '{libraryPath}'.");

        #endregion
    }
}
