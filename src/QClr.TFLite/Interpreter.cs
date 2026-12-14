using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace QClr.TFLite
{
    /// <summary>Runs a <see cref="Model"/>. Made ready to use (its tensors allocated, if the model's own shapes allow);
    /// after <see cref="ResizeInput"/>, call <see cref="AllocateTensors"/> before copying or invoking again. One thread
    /// at a time, as TFLite itself. Once tensors are allocated, copying in, <see cref="Invoke"/> and copying out allocate
    /// nothing (index <see cref="Inputs"/> and <see cref="Outputs"/>: a foreach over them allocates an enumerator).</summary>
    public sealed class Interpreter : IDisposable
    {
        #region Constructors

        /// <summary>An interpreter for model; options default to one thread with XNNPACK. If its tensors can't be
        /// allocated as the model stands (input shapes it can't take as they are, or an operation that fails to prepare),
        /// <see cref="IsAllocated"/> is false: <see cref="AllocateTensors"/> then throws with TFLite's reason, and the
        /// inputs' names, types and shapes are there to resize them.</summary>
        /// <exception cref="TFLiteException">TFLite couldn't make it.</exception>
        /// <exception cref="DllNotFoundException">TFLite isn't installed on the target (see the README).</exception>
        /// <exception cref="ObjectDisposedException">model was disposed.</exception>
        public Interpreter(Model model, InterpreterOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(model);
            ObjectDisposedException.ThrowIf(model.Handle.IsClosed, model);
            options ??= new InterpreterOptions();
            Handle = TFLiteRuntime.Call(() => Native.CreateInterpreter(model.Handle, options.Threads, options.XnnThreads, Log));
            try
            {
                inputs = MakeTensors(Native.InputCount(Handle), true);
                outputs = MakeTensors(Native.OutputCount(Handle), false);
                Inputs = Array.AsReadOnly(inputs);
                Outputs = Array.AsReadOnly(outputs);
                IsAllocated = Native.AllocateTensors(Handle) == 0;
                Log.Clear(); // a failure's messages come again from the caller's AllocateTensors
                Refresh(inputs); // valid before allocation: TFLite sets the dims when it makes the interpreter
                Refresh(outputs);
            }
            catch (EntryPointNotFoundException e)
            {
                Handle.Dispose();
                throw TFLiteRuntime.EntryPointMissing(e);
            }
            catch
            {
                Handle.Dispose();
                throw;
            }
        }

        #endregion

        #region Properties

        /// <summary>The model's inputs, the same objects for the interpreter's life.</summary>
        public IReadOnlyList<Tensor> Inputs { get; }

        /// <summary>The model's outputs, the same objects for the interpreter's life.</summary>
        public IReadOnlyList<Tensor> Outputs { get; }

        /// <summary>Whether tensors are allocated (false after <see cref="ResizeInput"/> until <see cref="AllocateTensors"/>).</summary>
        public bool IsAllocated { get; private set; }

        internal InterpreterHandle Handle { get; }

        internal ErrorLog Log { get; } = new();

        #endregion

        #region Methods

        /// <summary>Allocates the tensors for the current input shapes, and refreshes every tensor's shape and size.</summary>
        /// <exception cref="TFLiteException">The shapes don't fit the model; the message has TFLite's reason.</exception>
        public void AllocateTensors()
        {
            CheckOpen();
            IsAllocated = false;
            Check(Native.AllocateTensors(Handle), "AllocateTensors");
            Refresh(inputs);
            Refresh(outputs);
            IsAllocated = true;
        }

        /// <summary>Gives input index a new shape; call <see cref="AllocateTensors"/> before copying or invoking.</summary>
        /// <exception cref="ArgumentException">No such input, or a shape with no dimensions, more than 16, or a negative one.</exception>
        /// <exception cref="TFLiteException">TFLite refused the shape.</exception>
        public void ResizeInput(int index, ReadOnlySpan<int> shape)
        {
            CheckOpen();
            if ((uint)index >= (uint)inputs.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index), index, $"the model has {inputs.Length} input(s)");
            }
            if (shape.IsEmpty || shape.Length > MaxDims)
            {
                throw new ArgumentException($"a shape has 1 to {MaxDims} dimensions, not {shape.Length}", nameof(shape));
            }
            foreach (var d in shape)
            {
                if (d < 0)
                {
                    throw new ArgumentException($"dimension {d} is negative", nameof(shape));
                }
            }
            IsAllocated = false;
            Check(Native.ResizeInput(Handle, index, shape), "ResizeInputTensor");
        }

        /// <summary>Runs the model on the inputs copied in, and refreshes the outputs' shapes (dynamic outputs).</summary>
        /// <exception cref="TFLiteException">TFLite failed; the message has its reason.</exception>
        public void Invoke()
        {
            CheckReady();
            Check(Native.Invoke(Handle), "Invoke");
            Refresh(outputs);
        }

        /// <summary>Frees the interpreter (its tensors go with it) and releases its reference on the model.</summary>
        public void Dispose() => Handle.Dispose();

        /// <summary>Throws unless the interpreter is open and its tensors allocated.</summary>
        internal void CheckReady()
        {
            CheckOpen();
            if (!IsAllocated)
            {
                throw new InvalidOperationException("the tensors aren't allocated: call AllocateTensors after ResizeInput (or after a failed AllocateTensors)");
            }
        }

        /// <summary>Throws a TFLiteException with the reporter's messages unless status is kTfLiteOk; empties the log.</summary>
        internal void Check(int status, string operation)
        {
            if (status != 0)
            {
                throw new TFLiteException(operation, status, Log.Take());
            }
            Log.Clear();
        }

        private void CheckOpen() => ObjectDisposedException.ThrowIf(Handle.IsClosed, this);

        private static void Refresh(Tensor[] tensors)
        {
            foreach (var t in tensors)
            {
                t.Refresh();
            }
        }

        private Tensor[] MakeTensors(int count, bool input)
        {
            if (count < 0)
            {
                throw new TFLiteException(input ? "GetInputTensorCount" : "GetOutputTensorCount", TFLiteException.Error, Log.Take());
            }
            var tensors = new Tensor[count];
            for (var i = 0; i < count; i++)
            {
                tensors[i] = new Tensor(this, i, input);
            }
            return tensors;
        }

        #endregion

        #region Fields

        /// <summary>The most dimensions <see cref="ResizeInput"/> takes.</summary>
        public const int MaxDims = 16;
        private readonly Tensor[] inputs, outputs;

        #endregion
    }
}
