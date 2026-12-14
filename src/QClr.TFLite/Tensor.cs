using System;

namespace QClr.TFLite
{
    /// <summary>One of an <see cref="Interpreter"/>'s inputs or outputs. Its shape and size are those of the last
    /// <see cref="Interpreter.AllocateTensors"/> (and, for outputs, the last <see cref="Interpreter.Invoke"/>).</summary>
    public sealed class Tensor
    {
        #region Constructors

        internal Tensor(Interpreter owner, int index, bool isInput)
        {
            this.owner = owner;
            Index = index;
            IsInput = isInput;
        }

        #endregion

        #region Properties

        /// <summary>Its index among the interpreter's inputs or outputs.</summary>
        public int Index { get; }

        /// <summary>Whether it is an input (else an output).</summary>
        public bool IsInput { get; }

        /// <summary>Its name in the model.</summary>
        public string Name { get; private set; } = "";

        /// <summary>Its element type.</summary>
        public TensorType Type { get; private set; }

        /// <summary>Its dimensions.</summary>
        public ReadOnlySpan<int> Shape => _shape;

        /// <summary>Its size in bytes (meaningful once the interpreter <see cref="Interpreter.IsAllocated"/>; outputs'
        /// shapes too).</summary>
        public long ByteSize { get; private set; }

        /// <summary>Its per-tensor scale and zero point (scale 0 if not quantized).</summary>
        public Quantization Quantization { get; private set; }

        #endregion

        #region Methods

        /// <summary>Copies data into this input. T must be its element type (float for Float32, byte for UInt8, …) and
        /// data exactly its size. Allocates nothing.</summary>
        /// <exception cref="ArgumentException">Wrong element type or size.</exception>
        /// <exception cref="InvalidOperationException">An output, or tensors not allocated.</exception>
        public void CopyFrom<T>(ReadOnlySpan<T> data) where T : unmanaged
        {
            if (!IsInput)
            {
                throw new InvalidOperationException($"'{Name}' is an output: copy into an input");
            }
            owner.CheckReady();
            CheckCopy<T>(Name, Type, ByteSize, data.Length);
            owner.Check(Native.CopyFrom(owner.Handle, IsInput, Index, data), "TensorCopyFromBuffer");
        }

        /// <summary>Copies this tensor into data, under the same rules as <see cref="CopyFrom{T}"/>. Allocates nothing.</summary>
        /// <exception cref="ArgumentException">Wrong element type or size.</exception>
        /// <exception cref="InvalidOperationException">Tensors not allocated.</exception>
        public void CopyTo<T>(Span<T> data) where T : unmanaged
        {
            owner.CheckReady();
            CheckCopy<T>(Name, Type, ByteSize, data.Length);
            owner.Check(Native.CopyTo(owner.Handle, IsInput, Index, data), "TensorCopyToBuffer");
        }

        public override string ToString() => $"{Name} {Type} [{string.Join(",", _shape)}]";

        /// <summary>Throws unless T is a tensor's element type and length elements of it are its byte size.</summary>
        internal static void CheckCopy<T>(string name, TensorType type, long byteSize, int length) where T : unmanaged
        {
            if (!TensorTypes.Matches<T>(type))
            {
                throw new ArgumentException($"'{name}' holds {type}, which doesn't copy to or from {typeof(T).Name}");
            }
            var bytes = (long)length * Native.SizeOf<T>();
            if (bytes != byteSize)
            {
                throw new ArgumentException($"'{name}' is {byteSize} bytes, but {length} {typeof(T).Name} are {bytes}");
            }
        }

        /// <summary>Reads the type, size, quantization and shape again (the shape array is reused while the rank holds).</summary>
        internal void Refresh()
        {
            if (!named)
            {
                Name = Native.Name(owner.Handle, IsInput, Index);
                named = true;
            }
            var info = Native.Read(owner.Handle, IsInput, Index, ref _shape);
            Type = info.Type;
            ByteSize = info.ByteSize;
            Quantization = info.Quantization;
        }

        #endregion

        #region Fields

        private readonly Interpreter owner;
        private int[] _shape = Array.Empty<int>();
        private bool named;

        #endregion
    }
}
