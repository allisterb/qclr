// SAFETY MODULE: TensorFlow Lite's C API for QClr.TFLite (task 0030): the P/Invokes into QNX's tflite-runtime 2.21.0-r1
// (tensorflow/lite/core/c/c_api.h), the error-reporter callback, the native objects' owners and the tensor copies.
// Preconditions: libtensorflow-lite.so and its closure on the loader's path (the target's /usr/lib, or LD_LIBRARY_PATH);
// models and interpreters are reached only through their SafeHandles (ModelHandle, InterpreterHandle), which the
// P/Invokes take directly, so the runtime holds a reference for each call. Tensor pointers never leave this file: each
// tensor operation (Acquire) takes a reference on the interpreter's handle, fetches the pointer by index, uses it and
// releases the handle, because TFLite may move every tensor when it adds tensors, which Invoke can do on models with
// dynamic tensors (c_api.h 436-438: tensor pointers are invalidated by AddTensors).
// Invariants: a copy passes TFLite the exact byte length of the span it pins, and TFLite copies only when that equals
// the tensor's byte size, so neither side reads or writes past its buffer; a model made from bytes owns a native copy
// of them, freed in ModelHandle.ReleaseHandle after TfLiteModelDelete, and that release runs only once every
// interpreter made from the model has released its reference (c_api.h: the buffer must outlive them); an interpreter's
// release deletes it, then its XNNPACK delegate, then releases the model; the GCHandle given to TFLite as a
// reporter's user data is freed only after the object holding it is deleted; the reporter formats with vsnprintf into
// a fixed stack buffer with its size bound, and never lets an exception out of the callback.
// Tests: tests/QClr.Debug.Tests/TFLiteTests.cs:XnnPackOptions_IsA64ByteBlobWithThreadsFirst,
// tests/QClr.Debug.Tests/TFLiteTests.cs:CheckCopy_RejectsAWrongByteCount,
// tests/QClr.Debug.Tests/TFLiteTests.cs:CheckCopy_RejectsAWrongElementType,
// tests/QClr.Debug.Tests/TFLiteTests.cs:ErrorLog_KeepsTheFirstMessagesAndTheLast,
// tests/QClr.Debug.Tests/TFLiteTests.cs:ErrorLog_IsSafeAcrossThreads,
// tests/QClr.Debug.Tests/TFLiteTests.cs:ModelHandle_IsReleasedAfterItsLastInterpreter,
// tests/QClr.Debug.Tests/TFLiteTests.cs:ModelHandle_WithTwoInterpreters_IsReleasedAfterBoth,
// tests/QClr.Debug.Tests/TFLiteTests.cs:Handles_DisposeTwiceIsANoOp,
// tests/QClr.Debug.Tests/TFLiteTests.cs:FromBytes_WithoutTheLibrary_SaysHowToInstall,
// tests/QClr.Debug.Tests/TFLiteTests.cs:Bind_WithoutTheLibrary_ThrowsDllNotFound;
// on QNX (x86_64 and aarch64): tools/qclr_tflite_test.py:dynamic_outputs, tools/qclr_tflite_test.py:no_allocations,
// tools/qclr_tflite_test.py:model_lifetime, tools/qclr_tflite_test.py:after_dispose,
// tools/qclr_tflite_test.py:bad_shape, tools/qclr_tflite_test.py:corrupt_file,
// tools/qclr_tflite_test.py:missing_library, tools/qclr_tflite_test.py:missing_dependency
// Mitigations: the XNNPACK options are an opaque 64-byte blob (the 2.21 struct is 56 bytes) with only the thread count
// set, and the delegate's own copy is read back to confirm the layout before it is used; every TFLite import is bound
// at the first call (Bind, through TFLiteRuntime.Call), so a missing library or function is reported then, with the
// install message, never partway through a run; the error log keeps at most 32 messages.
using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace QClr.TFLite
{
    /// <summary>TensorFlow Lite's C API, and the native halves of <see cref="Model"/>, <see cref="Interpreter"/> and
    /// <see cref="Tensor"/>.</summary>
    // SAFETY: function pointers, pinned spans and native memory, within the invariants in the module header.
    internal static unsafe class Native
    {
        #region Methods

        /// <summary>Binds every TensorFlow Lite import here, once: a missing library or function then shows at the first
        /// TFLite call (through TFLiteRuntime's messages), never partway through a run. Call before any other member.
        /// (Marshal.PrelinkAll would see public methods only; libc's vsnprintf is left to bind when first used.)</summary>
        internal static void Bind()
        {
            if (bound)
            {
                return;
            }
            foreach (var method in typeof(Native).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttribute<DllImportAttribute>()?.Value == Lib)
                {
                    // SAFETY: resolves the import (loading the library) without calling it.
                    Marshal.Prelink(method);
                }
            }
            bound = true;
        }

        internal static string Version()
        {
            // SAFETY: TfLiteVersion returns a static NUL-terminated string.
            return Marshal.PtrToStringUTF8(TfLiteVersion()) ?? "";
        }

        /// <summary>A model from a file (TFLite maps it); TFLite's own messages go to log.</summary>
        internal static ModelHandle CreateModel(string path, ErrorLog log)
        {
            var model = new ModelHandle();
            try
            {
                model.log = GCHandle.Alloc(log);
                var created = TfLiteModelCreateFromFileWithErrorReporter(path, &Report, GCHandle.ToIntPtr(model.log));
                if (created == IntPtr.Zero)
                {
                    throw new TFLiteException("ModelCreateFromFile", TFLiteException.Error, log.Take(), $"could not load the model '{path}'");
                }
                model.SetModel(created);
                return model;
            }
            catch
            {
                model.Dispose();
                throw;
            }
        }

        /// <summary>A model from a native copy of data, which the model owns.</summary>
        internal static ModelHandle CreateModel(ReadOnlySpan<byte> data, ErrorLog log)
        {
            var model = new ModelHandle();
            try
            {
                model.log = GCHandle.Alloc(log);
                // SAFETY: a native buffer of exactly data.Length bytes, owned by model and freed in its ReleaseHandle.
                model.buffer = (IntPtr)NativeMemory.Alloc((nuint)data.Length);
                data.CopyTo(new Span<byte>((void*)model.buffer, data.Length));
                var created = TfLiteModelCreateWithErrorReporter(model.buffer, (nuint)data.Length, &Report, GCHandle.ToIntPtr(model.log));
                if (created == IntPtr.Zero)
                {
                    throw new TFLiteException("ModelCreate", TFLiteException.Error, log.Take(), "could not load the model from its bytes");
                }
                model.SetModel(created);
                return model;
            }
            catch
            {
                model.Dispose();
                throw;
            }
        }

        /// <summary>An interpreter for model with threads threads; xnnThreads above 0 adds the XNNPACK delegate with that
        /// many. The native options are freed before this returns; everything else made is owned by the result.</summary>
        internal static InterpreterHandle CreateInterpreter(ModelHandle model, int threads, int xnnThreads, ErrorLog log)
        {
            var interpreter = new InterpreterHandle();
            var options = IntPtr.Zero;
            try
            {
                interpreter.HoldModel(model);
                interpreter.log = GCHandle.Alloc(log);
                options = TfLiteInterpreterOptionsCreate();
                if (options == IntPtr.Zero)
                {
                    throw new TFLiteException("InterpreterOptionsCreate", TFLiteException.Error, log.Take());
                }
                TfLiteInterpreterOptionsSetNumThreads(options, threads);
                TfLiteInterpreterOptionsSetErrorReporter(options, &Report, GCHandle.ToIntPtr(interpreter.log));
                if (xnnThreads > 0)
                {
                    var xnn = TfLiteXNNPackDelegateOptionsDefault();
                    xnn.NumThreads = xnnThreads;
                    interpreter.xnn = TfLiteXNNPackDelegateCreate(ref xnn);
                    if (interpreter.xnn == IntPtr.Zero)
                    {
                        throw new TFLiteException("XNNPackDelegateCreate", TFLiteException.Error, log.Take());
                    }
                    var live = TfLiteXNNPackDelegateGetOptions(interpreter.xnn);
                    // SAFETY: live is the delegate's own options struct (56 bytes in 2.21), read while the delegate
                    // exists; num_threads is its first int32.
                    var took = live == IntPtr.Zero ? -1 : Marshal.ReadInt32(live);
                    if (took != xnnThreads)
                    {
                        throw new TFLiteException("XNNPackDelegateCreate", TFLiteException.Error, log.Take(),
                            $"this libtensorflow-lite's XNNPACK options don't have the expected layout (num_threads reads {took}, not {xnnThreads}): use QNX's tflite-runtime 2.21");
                    }
                    TfLiteInterpreterOptionsAddDelegate(options, interpreter.xnn);
                }
                var created = TfLiteInterpreterCreate(model, options);
                if (created == IntPtr.Zero)
                {
                    throw new TFLiteException("InterpreterCreate", TFLiteException.Error, log.Take());
                }
                interpreter.SetInterpreter(created);
                return interpreter;
            }
            catch
            {
                interpreter.Dispose();
                throw;
            }
            finally
            {
                if (options != IntPtr.Zero)
                {
                    TfLiteInterpreterOptionsDelete(options);
                }
            }
        }

        internal static int AllocateTensors(InterpreterHandle interpreter) => TfLiteInterpreterAllocateTensors(interpreter);

        internal static int Invoke(InterpreterHandle interpreter) => TfLiteInterpreterInvoke(interpreter);

        internal static int InputCount(InterpreterHandle interpreter) => TfLiteInterpreterGetInputTensorCount(interpreter);

        internal static int OutputCount(InterpreterHandle interpreter) => TfLiteInterpreterGetOutputTensorCount(interpreter);

        internal static int ResizeInput(InterpreterHandle interpreter, int index, ReadOnlySpan<int> shape)
        {
            // SAFETY: shape is pinned for the call and its length passed; TFLite copies the dims.
            fixed (int* dims = shape)
            {
                return TfLiteInterpreterResizeInputTensor(interpreter, index, dims, shape.Length);
            }
        }

        /// <summary>The tensor's name (read once: names don't change).</summary>
        internal static string Name(InterpreterHandle interpreter, bool input, int index)
        {
            var tensor = Acquire(interpreter, input, index);
            try
            {
                // SAFETY: a NUL-terminated string owned by the tensor, copied while the handle is held.
                return Marshal.PtrToStringUTF8(TfLiteTensorName(tensor)) ?? "";
            }
            finally
            {
                interpreter.DangerousRelease();
            }
        }

        /// <summary>The tensor's type, byte size and quantization, and its shape into shape (a new array only when the
        /// rank changed).</summary>
        internal static TensorInfo Read(InterpreterHandle interpreter, bool input, int index, ref int[] shape)
        {
            var tensor = Acquire(interpreter, input, index);
            try
            {
                var rank = Math.Max(0, TfLiteTensorNumDims(tensor));
                if (shape.Length != rank)
                {
                    shape = new int[rank];
                }
                for (var i = 0; i < rank; i++)
                {
                    shape[i] = TfLiteTensorDim(tensor, i);
                }
                var q = TfLiteTensorQuantizationParams(tensor);
                return new TensorInfo((TensorType)TfLiteTensorType(tensor), (long)TfLiteTensorByteSize(tensor), new Quantization(q.Scale, q.ZeroPoint));
            }
            finally
            {
                interpreter.DangerousRelease();
            }
        }

        internal static int SizeOf<T>() where T : unmanaged => sizeof(T);

        /// <summary>Copies data into the tensor; TFLite refuses unless its byte length is the tensor's byte size.</summary>
        internal static int CopyFrom<T>(InterpreterHandle interpreter, bool input, int index, ReadOnlySpan<T> data) where T : unmanaged
        {
            var tensor = Acquire(interpreter, input, index);
            try
            {
                // SAFETY: data is pinned for the call and its exact byte length passed (see the module invariants); the
                // tensor was fetched under the reference held until the finally.
                fixed (T* p = data)
                {
                    return TfLiteTensorCopyFromBuffer(tensor, p, (nuint)((long)data.Length * sizeof(T)));
                }
            }
            finally
            {
                interpreter.DangerousRelease();
            }
        }

        /// <summary>Copies the tensor into data; TFLite refuses unless its byte length is the tensor's byte size.</summary>
        internal static int CopyTo<T>(InterpreterHandle interpreter, bool input, int index, Span<T> data) where T : unmanaged
        {
            var tensor = Acquire(interpreter, input, index);
            try
            {
                // SAFETY: as CopyFrom, writing.
                fixed (T* p = data)
                {
                    return TfLiteTensorCopyToBuffer(tensor, p, (nuint)((long)data.Length * sizeof(T)));
                }
            }
            finally
            {
                interpreter.DangerousRelease();
            }
        }

        /// <summary>Takes a reference on interpreter (the caller releases it) and fetches its tensor; on failure, releases
        /// it and throws.</summary>
        private static IntPtr Acquire(InterpreterHandle interpreter, bool input, int index)
        {
            var added = false;
            interpreter.DangerousAddRef(ref added); // ObjectDisposedException once disposed, with nothing taken
            IntPtr tensor;
            try
            {
                var raw = interpreter.DangerousGetHandle();
                tensor = input ? TfLiteInterpreterGetInputTensor(raw, index) : TfLiteInterpreterGetOutputTensor(raw, index);
            }
            catch
            {
                interpreter.DangerousRelease(); // e.g. EntryPointNotFoundException from a different TFLite build
                throw;
            }
            if (tensor == IntPtr.Zero)
            {
                interpreter.DangerousRelease();
                throw new TFLiteException(input ? "InterpreterGetInputTensor" : "InterpreterGetOutputTensor", TFLiteException.Error,
                    Array.Empty<string>(), $"no {(input ? "input" : "output")} tensor {index}");
            }
            return tensor;
        }

        /// <summary>TFLite's error reporter: formats the message and adds it to the ErrorLog behind user.</summary>
        [UnmanagedCallersOnly]
        private static void Report(IntPtr user, IntPtr format, IntPtr args)
        {
            try
            {
                var buffer = stackalloc byte[MessageBytes];
                // SAFETY: format and args are TFLite's printf-style message and its va_list (a pointer to it on both
                // aarch64 and x86_64, step 0); vsnprintf writes at most MessageBytes bytes, NUL included.
                var length = vsnprintf(buffer, MessageBytes, (byte*)format, args);
                if (length < 0 || GCHandle.FromIntPtr(user).Target is not ErrorLog log)
                {
                    return;
                }
                // SAFETY: length is clamped to the bytes vsnprintf wrote, short of the NUL.
                log.Add(Marshal.PtrToStringUTF8((IntPtr)buffer, Math.Min(length, MessageBytes - 1)));
            }
            catch
            {
                // an exception mustn't unwind into TFLite; the message is lost
            }
        }

        #endregion

        #region Fields

        private const string Lib = "tensorflow-lite"; // Mono probes libtensorflow-lite.so
        private const int MessageBytes = 1024;
        private static volatile bool bound;

        #endregion

        #region Native

        // SAFETY: a static string.
        [DllImport(Lib)] private static extern IntPtr TfLiteVersion();
        // SAFETY: a NUL-terminated UTF-8 path in (marshalled), an owned model (or null) out; the reporter and its user
        // data are kept by the model until TfLiteModelDelete.
        [DllImport(Lib)] private static extern IntPtr TfLiteModelCreateFromFileWithErrorReporter([MarshalAs(UnmanagedType.LPUTF8Str)] string path, delegate* unmanaged<IntPtr, IntPtr, IntPtr, void> reporter, IntPtr user);
        // SAFETY: data must outlive the model and its interpreters: it is the model's own native buffer (see CreateModel).
        [DllImport(Lib)] private static extern IntPtr TfLiteModelCreateWithErrorReporter(IntPtr data, nuint size, delegate* unmanaged<IntPtr, IntPtr, IntPtr, void> reporter, IntPtr user);
        // SAFETY: frees a model once, from ModelHandle.ReleaseHandle.
        [DllImport(Lib)] internal static extern void TfLiteModelDelete(IntPtr model);
        // SAFETY: an owned options object, freed in CreateInterpreter's finally.
        [DllImport(Lib)] private static extern IntPtr TfLiteInterpreterOptionsCreate();
        // SAFETY: frees an options object once.
        [DllImport(Lib)] private static extern void TfLiteInterpreterOptionsDelete(IntPtr options);
        // SAFETY: a scalar setter on live options.
        [DllImport(Lib)] private static extern void TfLiteInterpreterOptionsSetNumThreads(IntPtr options, int threads);
        // SAFETY: the interpreter copies the reporter; its user data (a GCHandle) is freed after the interpreter.
        [DllImport(Lib)] private static extern void TfLiteInterpreterOptionsSetErrorReporter(IntPtr options, delegate* unmanaged<IntPtr, IntPtr, IntPtr, void> reporter, IntPtr user);
        // SAFETY: the options borrow the delegate, which is deleted after the interpreter.
        [DllImport(Lib)] private static extern void TfLiteInterpreterOptionsAddDelegate(IntPtr options, IntPtr xnnDelegate);
        // SAFETY: the 2.21 options struct (56 bytes) is returned indirectly into the 64-byte blob.
        [DllImport(Lib)] private static extern XnnPackOptions TfLiteXNNPackDelegateOptionsDefault();
        // SAFETY: the options are read during the call; an owned delegate (or null) out.
        [DllImport(Lib)] private static extern IntPtr TfLiteXNNPackDelegateCreate(ref XnnPackOptions options);
        // SAFETY: the live delegate's own options, read once in CreateInterpreter.
        [DllImport(Lib)] private static extern IntPtr TfLiteXNNPackDelegateGetOptions(IntPtr xnnDelegate);
        // SAFETY: frees a delegate once, after its interpreter (InterpreterHandle.ReleaseHandle).
        [DllImport(Lib)] internal static extern void TfLiteXNNPackDelegateDelete(IntPtr xnnDelegate);
        // SAFETY: the model's handle is held for the call; the interpreter keeps its own reference (DangerousAddRef).
        [DllImport(Lib)] private static extern IntPtr TfLiteInterpreterCreate(ModelHandle model, IntPtr options);
        // SAFETY: frees an interpreter once, from InterpreterHandle.ReleaseHandle; its tensors die with it.
        [DllImport(Lib)] internal static extern void TfLiteInterpreterDelete(IntPtr interpreter);
        // SAFETY: status returns on a live interpreter (the handle is held for the call).
        [DllImport(Lib)] private static extern int TfLiteInterpreterAllocateTensors(InterpreterHandle interpreter);
        // SAFETY: as above.
        [DllImport(Lib)] private static extern int TfLiteInterpreterInvoke(InterpreterHandle interpreter);
        // SAFETY: as above.
        [DllImport(Lib)] private static extern int TfLiteInterpreterGetInputTensorCount(InterpreterHandle interpreter);
        // SAFETY: as above.
        [DllImport(Lib)] private static extern int TfLiteInterpreterGetOutputTensorCount(InterpreterHandle interpreter);
        // SAFETY: a borrowed tensor (null for a bad index), fetched by Acquire with the interpreter's handle held and used
        // only until that is released; TFLite may move tensors at any AddTensors.
        [DllImport(Lib)] private static extern IntPtr TfLiteInterpreterGetInputTensor(IntPtr interpreter, int index);
        // SAFETY: as above (outputs are const in the C API; only read and copied out of).
        [DllImport(Lib)] private static extern IntPtr TfLiteInterpreterGetOutputTensor(IntPtr interpreter, int index);
        // SAFETY: dims pinned by ResizeInput, count its length; TFLite copies them.
        [DllImport(Lib)] private static extern int TfLiteInterpreterResizeInputTensor(InterpreterHandle interpreter, int index, int* dims, int count);
        // SAFETY: reads of a borrowed, live tensor.
        [DllImport(Lib)] private static extern int TfLiteTensorType(IntPtr tensor);
        // SAFETY: as above.
        [DllImport(Lib)] private static extern int TfLiteTensorNumDims(IntPtr tensor);
        // SAFETY: as above; index < NumDims.
        [DllImport(Lib)] private static extern int TfLiteTensorDim(IntPtr tensor, int index);
        // SAFETY: as above.
        [DllImport(Lib)] private static extern nuint TfLiteTensorByteSize(IntPtr tensor);
        // SAFETY: as above; a string the interpreter owns.
        [DllImport(Lib)] private static extern IntPtr TfLiteTensorName(IntPtr tensor);
        // SAFETY: as above; an 8-byte struct by value.
        [DllImport(Lib)] private static extern QuantizationParams TfLiteTensorQuantizationParams(IntPtr tensor);
        // SAFETY: size bytes from data; TFLite refuses any size but the tensor's byte size.
        [DllImport(Lib)] private static extern int TfLiteTensorCopyFromBuffer(IntPtr tensor, void* data, nuint size);
        // SAFETY: size bytes into data, as above.
        [DllImport(Lib)] private static extern int TfLiteTensorCopyToBuffer(IntPtr tensor, void* data, nuint size);
        // SAFETY: writes at most size bytes, NUL included, to buffer.
        [DllImport("libc")] private static extern int vsnprintf(byte* buffer, nuint size, byte* format, IntPtr args);

        #endregion

        #region Types

        /// <summary>TfLiteQuantizationParams (filled by the marshaller, hence CS0649 off).</summary>
#pragma warning disable CS0649
        private struct QuantizationParams
        {
            public float Scale;
            public int ZeroPoint;
        }
#pragma warning restore CS0649

        #endregion
    }

    /// <summary>TfLiteXNNPackDelegateOptions as an opaque 64-byte blob (the 2.21 struct is 56) with num_threads at offset
    /// 0; QNX's package has no header for it.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct XnnPackOptions
    {
        [FieldOffset(0)] public int NumThreads;
    }

    /// <summary>Owns a native model, the native copy of its bytes (if made from bytes) and its reporter's GCHandle. Each
    /// interpreter made from it holds a reference, so the release runs after the last of them.</summary>
    internal sealed class ModelHandle : SafeHandle
    {
        #region Constructors

        internal ModelHandle() : base(IntPtr.Zero, true) { }

        #endregion

        #region Properties

        /// <summary>Never invalid: the release frees whichever parts were made, so a half-made model is freed too.</summary>
        public override bool IsInvalid => false;

        #endregion

        #region Methods

        internal void SetModel(IntPtr model) => SetHandle(model);

        protected override bool ReleaseHandle()
        {
            if (handle != IntPtr.Zero)
            {
                Native.TfLiteModelDelete(handle);
            }
            if (buffer != IntPtr.Zero)
            {
                NativeFree(buffer);
            }
            if (log.IsAllocated)
            {
                log.Free();
            }
            return true;
        }

        // SAFETY: p is the buffer from CreateModel, freed once (ReleaseHandle runs once), after TfLiteModelDelete.
        private static unsafe void NativeFree(IntPtr p)
        {
            // SAFETY: as the declaration.
            NativeMemory.Free((void*)p);
        }

        #endregion

        #region Fields

        internal IntPtr buffer;
        internal GCHandle log;

        #endregion
    }

    /// <summary>Owns a native interpreter, its XNNPACK delegate, its reference on the model and its reporter's GCHandle;
    /// released in that order.</summary>
    internal sealed class InterpreterHandle : SafeHandle
    {
        #region Constructors

        internal InterpreterHandle() : base(IntPtr.Zero, true) { }

        #endregion

        #region Properties

        /// <summary>Never invalid, as <see cref="ModelHandle"/>.</summary>
        public override bool IsInvalid => false;

        #endregion

        #region Methods

        internal void SetInterpreter(IntPtr interpreter) => SetHandle(interpreter);

        /// <summary>Takes a reference on model, released after the interpreter is deleted.</summary>
        /// <exception cref="ObjectDisposedException">model is disposed.</exception>
        internal void HoldModel(ModelHandle model)
        {
            var added = false;
            model.DangerousAddRef(ref added);
            if (added)
            {
                this.model = model;
            }
        }

        protected override bool ReleaseHandle()
        {
            if (handle != IntPtr.Zero)
            {
                Native.TfLiteInterpreterDelete(handle);
            }
            if (xnn != IntPtr.Zero)
            {
                Native.TfLiteXNNPackDelegateDelete(xnn);
            }
            model?.DangerousRelease();
            if (log.IsAllocated)
            {
                log.Free();
            }
            return true;
        }

        #endregion

        #region Fields

        internal IntPtr xnn;
        internal ModelHandle? model;
        internal GCHandle log;

        #endregion
    }
}
