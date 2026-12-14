using System;
using System.IO;

namespace QClr.TFLite
{
    /// <summary>A TensorFlow Lite model (a .tflite flatbuffer). Interpreters made from it keep it alive, so it may be
    /// disposed while they are still in use.</summary>
    public sealed class Model : IDisposable
    {
        #region Constructors

        private Model(ModelHandle handle) => Handle = handle;

        #endregion

        #region Properties

        internal ModelHandle Handle { get; }

        #endregion

        #region Methods

        /// <summary>Loads a model from a file (TFLite maps it).</summary>
        /// <exception cref="TFLiteException">The file is missing or isn't a valid model; the message has TFLite's
        /// reason.</exception>
        /// <exception cref="DllNotFoundException">TFLite isn't installed on the target (see the README).</exception>
        public static Model FromFile(string path)
        {
            ArgumentException.ThrowIfNullOrEmpty(path);
            if (!File.Exists(path))
            {
                throw new TFLiteException("ModelCreateFromFile", TFLiteException.Error, [], $"no model file at '{path}'");
            }
            return TFLiteRuntime.Call(() => new Model(Native.CreateModel(path, new ErrorLog())));
        }

        /// <summary>Loads a model from its bytes, which are copied: the caller may reuse the span at once.</summary>
        /// <exception cref="TFLiteException">The bytes aren't a valid model.</exception>
        /// <exception cref="DllNotFoundException">TFLite isn't installed on the target (see the README).</exception>
        public static Model FromBytes(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                throw new ArgumentException("a model can't be empty", nameof(data));
            }
            try
            {
                Native.Bind();
                return new Model(Native.CreateModel(data, new ErrorLog()));
            }
            catch (DllNotFoundException e)
            {
                throw TFLiteRuntime.NotFound(e);
            }
            catch (EntryPointNotFoundException e)
            {
                throw TFLiteRuntime.EntryPointMissing(e);
            }
        }

        /// <summary>Releases this reference; the native model is freed once no interpreter uses it.</summary>
        public void Dispose() => Handle.Dispose();

        #endregion
    }
}
