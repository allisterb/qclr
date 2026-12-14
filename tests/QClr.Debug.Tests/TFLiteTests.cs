namespace QClr.Debug.Tests;

using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using QClr.TFLite;
using Xunit;

/// <summary>
/// QClr.TFLite's managed code that never calls into libtensorflow-lite.so (task 0030): the XNNPACK options blob's layout,
/// tensor copy checks, the element-type table, the error log, interpreter options, exception text, the missing-library
/// message, quantization, the argument checks that run before any P/Invoke, and the SafeHandles' release order (with
/// handle values of 0, which skip the native deletes). The library isn't on the host, so nothing here may reach native
/// code except FromBytes_WithoutTheLibrary_SaysHowToInstall and Bind_WithoutTheLibrary_ThrowsDllNotFound, which rely
/// on it being missing;
/// on-target behaviour is checked on the Pi and QEMU.
/// </summary>
public sealed class TFLiteTests
{
    // ---- XnnPackOptions ----

    [Fact]
    public void XnnPackOptions_IsA64ByteBlobWithThreadsFirst()
    {
        Assert.Equal(64, Marshal.SizeOf<XnnPackOptions>());
        Assert.Equal(IntPtr.Zero, Marshal.OffsetOf<XnnPackOptions>(nameof(XnnPackOptions.NumThreads)));
    }

    // ---- Tensor.CheckCopy ----

    [Fact]
    public void CheckCopy_RejectsAWrongByteCount()
    {
        // exact counts pass
        Tensor.CheckCopy<float>("input", TensorType.Float32, 4 * 10, 10);
        Tensor.CheckCopy<byte>("input", TensorType.UInt8, 224 * 224 * 3, 224 * 224 * 3);
        Tensor.CheckCopy<Complex>("c", TensorType.Complex128, 16 * 3, 3);
        Tensor.CheckCopy<float>("empty", TensorType.Float32, 0, 0);

        // one too few, one too many, a byte count rather than an element count
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<float>("input", TensorType.Float32, 40, 9));
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<float>("input", TensorType.Float32, 40, 11));
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<float>("input", TensorType.Float32, 40, 40));
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<byte>("input", TensorType.UInt8, 10, 0));
    }

    [Fact]
    public void CheckCopy_ComputesTheByteCountWithoutOverflow()
    {
        // int.MaxValue floats are 8 GiB - 4 bytes; an int product would wrap to -4
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<float>("big", TensorType.Float32, 16, int.MaxValue));
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<float>("big", TensorType.Float32, -4, int.MaxValue));
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<long>("big", TensorType.Int64, 8, int.MaxValue));
        // and the true product is accepted
        Tensor.CheckCopy<float>("big", TensorType.Float32, 4L * int.MaxValue, int.MaxValue);
        Tensor.CheckCopy<Complex>("big", TensorType.Complex128, 16L * int.MaxValue, int.MaxValue);
    }

    [Fact]
    public void CheckCopy_ByteCountMessage_NamesTheTensorAndBothSizes()
    {
        var e = Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<float>("logits", TensorType.Float32, 4004, 1000));
        Assert.Contains("logits", e.Message);
        Assert.Contains("4004", e.Message);
        Assert.Contains("4000", e.Message);
    }

    [Fact]
    public void CheckCopy_RejectsAWrongElementType()
    {
        // the byte count would match, so only the type is wrong
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<int>("input", TensorType.Float32, 40, 10));
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<sbyte>("input", TensorType.UInt8, 10, 10));
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<byte>("input", TensorType.Int8, 10, 10));
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<byte>("text", TensorType.String, 10, 10));
        Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<long>("c", TensorType.Complex64, 80, 10));
        var e = Assert.Throws<ArgumentException>(() => Tensor.CheckCopy<double>("scores", TensorType.Float32, 80, 20));
        Assert.Contains("scores", e.Message);
        Assert.Contains("Float32", e.Message);
        Assert.Contains("Double", e.Message);
    }

    // ---- TensorTypes.Matches ----

    [Theory]
    [InlineData(TensorType.Float32)]
    [InlineData(TensorType.Float64)]
    [InlineData(TensorType.Float16)]
    [InlineData(TensorType.BFloat16)]
    [InlineData(TensorType.Int8)]
    [InlineData(TensorType.UInt8)]
    [InlineData(TensorType.Int4)]
    [InlineData(TensorType.UInt4)]
    [InlineData(TensorType.Int2)]
    [InlineData(TensorType.Int16)]
    [InlineData(TensorType.UInt16)]
    [InlineData(TensorType.Int32)]
    [InlineData(TensorType.UInt32)]
    [InlineData(TensorType.Int64)]
    [InlineData(TensorType.UInt64)]
    [InlineData(TensorType.Bool)]
    [InlineData(TensorType.Complex128)]
    [InlineData(TensorType.String)]
    [InlineData(TensorType.Resource)]
    [InlineData(TensorType.Variant)]
    [InlineData(TensorType.Complex64)]
    [InlineData(TensorType.NoType)]
    public void Matches_FollowsTheElementTypeTable(TensorType type)
    {
        // the spec's table: which C# element types each tensor type copies to and from
        var expected = type switch
        {
            TensorType.Float32 => new[] { typeof(float) },
            TensorType.Float64 => new[] { typeof(double) },
            TensorType.Float16 => new[] { typeof(Half) },
            TensorType.BFloat16 => new[] { typeof(ushort) },
            TensorType.UInt16 => new[] { typeof(ushort) },
            TensorType.Int8 => new[] { typeof(sbyte) },
            TensorType.UInt8 => new[] { typeof(byte) },
            TensorType.Int4 or TensorType.UInt4 or TensorType.Int2 => new[] { typeof(byte) }, // packed sub-byte types
            TensorType.Bool => new[] { typeof(bool), typeof(byte) },
            TensorType.Int16 => new[] { typeof(short) },
            TensorType.Int32 => new[] { typeof(int) },
            TensorType.UInt32 => new[] { typeof(uint) },
            TensorType.Int64 => new[] { typeof(long) },
            TensorType.UInt64 => new[] { typeof(ulong) },
            TensorType.Complex128 => new[] { typeof(Complex) },
            _ => Array.Empty<Type>(),
        };
        (Type Type, bool Matches)[] actual =
        [
            (typeof(float), TensorTypes.Matches<float>(type)),
            (typeof(double), TensorTypes.Matches<double>(type)),
            (typeof(Half), TensorTypes.Matches<Half>(type)),
            (typeof(ushort), TensorTypes.Matches<ushort>(type)),
            (typeof(sbyte), TensorTypes.Matches<sbyte>(type)),
            (typeof(byte), TensorTypes.Matches<byte>(type)),
            (typeof(bool), TensorTypes.Matches<bool>(type)),
            (typeof(short), TensorTypes.Matches<short>(type)),
            (typeof(int), TensorTypes.Matches<int>(type)),
            (typeof(uint), TensorTypes.Matches<uint>(type)),
            (typeof(long), TensorTypes.Matches<long>(type)),
            (typeof(ulong), TensorTypes.Matches<ulong>(type)),
            (typeof(Complex), TensorTypes.Matches<Complex>(type)),
            (typeof(char), TensorTypes.Matches<char>(type)),
            (typeof(decimal), TensorTypes.Matches<decimal>(type)),
        ];
        foreach (var (t, matches) in actual)
        {
            Assert.True(Array.IndexOf(expected, t) >= 0 == matches, $"{t.Name} vs {type}: expected {!matches}, got {matches}");
        }
    }

    [Fact]
    public void Matches_RejectsCommonMixUps()
    {
        Assert.False(TensorTypes.Matches<int>(TensorType.Float32));
        Assert.False(TensorTypes.Matches<byte>(TensorType.Int8));
        Assert.False(TensorTypes.Matches<sbyte>(TensorType.UInt8));
        Assert.False(TensorTypes.Matches<float>(TensorType.Float64));
        Assert.False(TensorTypes.Matches<short>(TensorType.Float16));
        Assert.False(TensorTypes.Matches<long>(TensorType.Complex64));
        Assert.False(TensorTypes.Matches<float>((TensorType)999));
    }

    // ---- ErrorLog ----

    [Fact]
    public void ErrorLog_KeepsTheFirstMessagesAndTheLast()
    {
        Assert.Equal(32, ErrorLog.Max);
        var log = new ErrorLog();
        Assert.Empty(log.Take());

        for (int i = 0; i < 42; i++)
        {
            log.Add($"m{i}");
        }
        var taken = log.Take();
        Assert.Equal(32, taken.Length);
        for (int i = 0; i < 31; i++)
        {
            Assert.Equal($"m{i}", taken[i]); // oldest first
        }
        Assert.Equal("m41", taken[31]); // the last slot holds the newest; m31..m40 are dropped
        Assert.Empty(log.Take());

        // exactly Max messages: all kept, none replaced
        for (int i = 0; i < ErrorLog.Max; i++)
        {
            log.Add($"n{i}");
        }
        Assert.Equal(Enumerable.Range(0, ErrorLog.Max).Select(i => $"n{i}"), log.Take());

        // one more than Max: the last slot is the newest
        for (int i = 0; i <= ErrorLog.Max; i++)
        {
            log.Add($"k{i}");
        }
        var one = log.Take();
        Assert.Equal(ErrorLog.Max, one.Length);
        Assert.Equal($"k{ErrorLog.Max - 2}", one[ErrorLog.Max - 2]);
        Assert.Equal($"k{ErrorLog.Max}", one[ErrorLog.Max - 1]);

        // emptied by Take, so it fills again
        log.Add("again");
        Assert.Equal(["again"], log.Take());
    }

    [Fact]
    public void ErrorLog_Clear_EmptiesTheLog()
    {
        var log = new ErrorLog();
        log.Clear(); // on an empty log
        Assert.Empty(log.Take());

        log.Add("a");
        log.Add("b");
        log.Clear();
        Assert.Empty(log.Take());

        for (int i = 0; i < ErrorLog.Max; i++)
        {
            log.Add("x");
        }
        log.Clear();
        log.Add("after");
        Assert.Equal(["after"], log.Take()); // room again after Clear
    }

    [Fact]
    public async Task ErrorLog_IsSafeAcrossThreads()
    {
        // adders alone: the total kept is min(adds, Max), with none lost to a race or duplicated
        foreach (var (adders, addsEach) in new[] { (4, 5), (8, 4), (8, 50) }) // 20 adds, exactly Max, 400 adds
        {
            var quiet = new ErrorLog();
            RunTogether(Enumerable.Range(0, adders).Select(t => (Action)(() =>
            {
                for (int i = 0; i < addsEach; i++)
                {
                    quiet.Add($"t{t}-{i}");
                }
            })).ToArray());
            var kept = quiet.Take();
            Assert.Equal(Math.Min(adders * addsEach, ErrorLog.Max), kept.Length);
            Assert.Equal(kept.Length, kept.Distinct().Count());
        }

        // adders racing takers and clearers: no exception, and never more than Max held
        var log = new ErrorLog();
        var maxSeen = 0;
        var stop = 0;
        var takers = Enumerable.Range(0, 2).Select(_ => (Action)(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                var taken = log.Take();
                InterlockedMax(ref maxSeen, taken.Length);
                Assert.All(taken, m => Assert.NotNull(m));
            }
        }));
        var clearers = Enumerable.Range(0, 2).Select(_ => (Action)(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                log.Clear();
            }
        }));
        var running = takers.Concat(clearers).Select(a => Task.Factory.StartNew(a, TaskCreationOptions.LongRunning)).ToArray();
        try
        {
            RunTogether(Enumerable.Range(0, 6).Select(t => (Action)(() =>
            {
                for (int i = 0; i < 20_000; i++)
                {
                    log.Add($"t{t}-{i}");
                }
            })).ToArray());
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            await Task.WhenAll(running); // rethrows anything a taker or clearer threw
        }
        Assert.InRange(maxSeen, 0, ErrorLog.Max);
        Assert.InRange(log.Take().Length, 0, ErrorLog.Max);
    }

    // ---- ModelHandle / InterpreterHandle (host-safe: a handle value of 0 skips the native delete) ----

    [Fact]
    public void ModelHandle_IsReleasedAfterItsLastInterpreter()
    {
        // model first, then the interpreter
        var (model, interpreter) = MakeModelAndInterpreter();
        model.Dispose();
        // SafeHandle sets IsClosed only when the last reference goes and ReleaseHandle runs; Dispose with a reference
        // outstanding just drops the handle's own
        Assert.False(model.IsClosed);
        Assert.True(model.log.IsAllocated); // the interpreter's reference keeps the model alive
        Assert.True(interpreter.log.IsAllocated);

        interpreter.Dispose();
        Assert.True(interpreter.IsClosed);
        Assert.False(interpreter.log.IsAllocated);
        Assert.True(model.IsClosed);
        Assert.False(model.log.IsAllocated); // released with the last reference

        // released: no new reference can be taken
        var added = false;
        Assert.Throws<ObjectDisposedException>(() => model.DangerousAddRef(ref added));
        Assert.False(added);

        // the interpreter first, then the model
        (model, interpreter) = MakeModelAndInterpreter();
        interpreter.Dispose();
        Assert.False(interpreter.log.IsAllocated);
        Assert.False(model.IsClosed);
        Assert.True(model.log.IsAllocated); // the model's own reference remains
        model.Dispose();
        Assert.True(model.IsClosed);
        Assert.False(model.log.IsAllocated);
        added = false;
        Assert.Throws<ObjectDisposedException>(() => model.DangerousAddRef(ref added));
    }

    [Fact]
    public void ModelHandle_WithTwoInterpreters_IsReleasedAfterBoth()
    {
        var (model, first) = MakeModelAndInterpreter();
        var second = MakeInterpreter(model);
        model.Dispose();
        first.Dispose();
        Assert.True(model.log.IsAllocated);
        second.Dispose();
        Assert.False(model.log.IsAllocated);
    }

    [Fact]
    public void Handles_DisposeTwiceIsANoOp()
    {
        var (model, interpreter) = MakeModelAndInterpreter();

        interpreter.Dispose();
        interpreter.Dispose(); // no second GCHandle.Free (InvalidOperationException) and no second model release
        Assert.False(interpreter.log.IsAllocated);
        Assert.False(model.IsClosed);
        Assert.True(model.log.IsAllocated); // a double release would have dropped the model's own reference

        model.Dispose();
        model.Dispose(); // no second GCHandle.Free or NativeMemory.Free
        Assert.True(model.IsClosed);
        Assert.False(model.log.IsAllocated);

        // half-made handles (nothing allocated) dispose cleanly, twice
        var bareModel = new ModelHandle();
        bareModel.Dispose();
        bareModel.Dispose();
        var bareInterpreter = new InterpreterHandle();
        bareInterpreter.Dispose();
        bareInterpreter.Dispose();
        Assert.True(bareModel.IsClosed);
        Assert.True(bareInterpreter.IsClosed);
    }

    // ---- InterpreterOptions ----

    [Fact]
    public void InterpreterOptions_Defaults()
    {
        var options = new InterpreterOptions();
        Assert.Equal(1, options.Threads);
        Assert.True(options.XnnPack);
        Assert.Null(options.XnnPackThreads);
        Assert.Equal(1, options.XnnThreads);
        Assert.Equal(64, InterpreterOptions.MaxThreads);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(InterpreterOptions.MaxThreads)]
    public void InterpreterOptions_AcceptsThreadsInRange(int threads)
    {
        var options = new InterpreterOptions { Threads = threads, XnnPackThreads = threads };
        Assert.Equal(threads, options.Threads);
        Assert.Equal(threads, options.XnnPackThreads);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(InterpreterOptions.MaxThreads + 1)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void InterpreterOptions_RejectsThreadsOutOfRange(int threads)
    {
        var options = new InterpreterOptions { Threads = 3, XnnPackThreads = 2 };
        Assert.Throws<ArgumentOutOfRangeException>(() => options.Threads = threads);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.XnnPackThreads = threads);
        // a rejected value leaves the old one
        Assert.Equal(3, options.Threads);
        Assert.Equal(2, options.XnnPackThreads);
    }

    [Fact]
    public void InterpreterOptions_XnnPackThreads_MayBeResetToNull()
    {
        var options = new InterpreterOptions { XnnPackThreads = 2 };
        options.XnnPackThreads = null;
        Assert.Null(options.XnnPackThreads);
    }

    [Fact]
    public void InterpreterOptions_XnnThreads_FollowsXnnPackAndThreads()
    {
        Assert.Equal(4, new InterpreterOptions { Threads = 4 }.XnnThreads);
        Assert.Equal(2, new InterpreterOptions { Threads = 4, XnnPackThreads = 2 }.XnnThreads);
        Assert.Equal(0, new InterpreterOptions { Threads = 4, XnnPack = false }.XnnThreads);
        Assert.Equal(0, new InterpreterOptions { Threads = 4, XnnPackThreads = 2, XnnPack = false }.XnnThreads);
    }

    // ---- TFLiteException ----

    [Fact]
    public void TFLiteException_KeepsOperationStatusAndMessages()
    {
        string[] messages = ["first", "second"];
        var e = new TFLiteException("Invoke", 1, messages, "why");
        Assert.Equal("Invoke", e.Operation);
        Assert.Equal(1, e.Status);
        Assert.Equal(messages, e.Messages);
        Assert.Equal(TFLiteException.Format("Invoke", 1, messages, "why"), e.Message);
    }

    [Theory]
    [InlineData(null, new string[0], "TFLite Invoke failed (status 1)")]
    [InlineData("why", new string[0], "TFLite Invoke failed (status 1): why")]
    [InlineData(null, new[] { "a" }, "TFLite Invoke failed (status 1): a")]
    [InlineData(null, new[] { "a", "b", "c" }, "TFLite Invoke failed (status 1): a | b | c")]
    [InlineData("why", new[] { "a", "b" }, "TFLite Invoke failed (status 1): why. TFLite says: a | b")]
    public void TFLiteException_Format(string? reason, string[] messages, string expected) =>
        Assert.Equal(expected, TFLiteException.Format("Invoke", 1, messages, reason));

    [Fact]
    public void TFLiteException_Format_IncludesOperationAndStatus() =>
        Assert.Equal("TFLite AllocateTensors failed (status 3)", TFLiteException.Format("AllocateTensors", 3, [], null));

    // ---- TFLiteRuntime.NotFoundMessage ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/data/qclr-tflite/usr/lib")]
    public void NotFoundMessage_NamesTheLibraryAndBothWaysToInstallIt(string? libraryPath)
    {
        var message = TFLiteRuntime.NotFoundMessage(libraryPath);
        Assert.Contains("libtensorflow-lite.so", message);
        Assert.Contains("one of the libraries it needs", message);
        Assert.Contains("tflite_qnx_stage.py", message);
        Assert.Contains("LD_LIBRARY_PATH", message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NotFoundMessage_SaysWhenLdLibraryPathIsUnset(string? libraryPath) =>
        Assert.EndsWith("LD_LIBRARY_PATH isn't set.", TFLiteRuntime.NotFoundMessage(libraryPath));

    [Fact]
    public void NotFoundMessage_QuotesLdLibraryPath()
    {
        var message = TFLiteRuntime.NotFoundMessage("/data/x/usr/lib:/opt/lib");
        Assert.EndsWith("LD_LIBRARY_PATH is '/data/x/usr/lib:/opt/lib'.", message);
        Assert.DoesNotContain("isn't set", message);
    }

    // ---- Quantization ----

    [Theory]
    [InlineData(0.5f, 128, 128, 0f)]
    [InlineData(0.5f, 128, 130, 1f)]
    [InlineData(0.5f, 128, 0, -64f)]
    [InlineData(0.25f, -3, 1, 1f)]
    [InlineData(1f, 0, -7, -7f)]
    [InlineData(0f, 5, 200, 0f)]
    public void Quantization_ToReal_IsScaleTimesStoredMinusZeroPoint(float scale, int zeroPoint, int stored, float expected) =>
        Assert.Equal(expected, new Quantization(scale, zeroPoint).ToReal(stored));

    // ---- argument checks before native code ----

    [Fact]
    public void FromFile_RejectsNull() =>
        Assert.Throws<ArgumentNullException>(() => Model.FromFile(null!));

    [Fact]
    public void FromFile_RejectsEmpty()
    {
        var e = Assert.Throws<ArgumentException>(() => Model.FromFile(""));
        Assert.IsNotType<ArgumentNullException>(e);
    }

    [Fact]
    public void FromFile_MissingFile_ThrowsTFLiteExceptionNamingThePath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"qclr-tflite-missing-{Guid.NewGuid():N}.tflite");
        var e = Assert.Throws<TFLiteException>(() => Model.FromFile(path));
        Assert.Equal("ModelCreateFromFile", e.Operation);
        Assert.Equal(1, e.Status);
        Assert.Empty(e.Messages);
        Assert.Contains(path, e.Message);
    }

    [Fact]
    public void FromBytes_RejectsEmpty() =>
        Assert.Throws<ArgumentException>(() => Model.FromBytes(ReadOnlySpan<byte>.Empty));

    [Fact]
    public void Interpreter_RejectsANullModel() =>
        Assert.Throws<ArgumentNullException>(() => new Interpreter(null!));

    // ---- the one test that reaches a P/Invoke: the library is missing on the host ----

    [Fact]
    public void FromBytes_WithoutTheLibrary_SaysHowToInstall()
    {
        // CreateModel allocates the native copy and the reporter's GCHandle, then the P/Invoke fails to load the
        // library; its catch disposes the half-made ModelHandle (the buffer's free isn't observable from here)
        var e = Assert.Throws<DllNotFoundException>(() => Model.FromBytes(new byte[8]));
        Assert.Equal(TFLiteRuntime.NotFoundMessage(Environment.GetEnvironmentVariable("LD_LIBRARY_PATH")), e.Message);
        Assert.Contains("libtensorflow-lite.so", e.Message);
        Assert.Contains("tflite_qnx_stage.py", e.Message);
        Assert.IsType<DllNotFoundException>(e.InnerException);
    }

    [Fact]
    public void Bind_WithoutTheLibrary_ThrowsDllNotFound()
    {
        // Call binds every TFLite import before running f, so the missing library shows before f runs; a failed Bind
        // leaves Native unbound, so the second call fails the same way
        var ran = false;
        for (int i = 0; i < 2; i++)
        {
            var e = Assert.Throws<DllNotFoundException>(() => TFLiteRuntime.Call(() =>
            {
                ran = true;
                return 0;
            }));
            Assert.Contains("libtensorflow-lite.so", e.Message);
            Assert.Contains("tflite_qnx_stage.py", e.Message);
            Assert.IsType<DllNotFoundException>(e.InnerException);
            Assert.False(ran);
        }
    }

    // ---- helpers ----

    /// <summary>A model handle with a native buffer and a GCHandle but no native model (handle 0), and an interpreter
    /// handle holding a reference on it, as CreateInterpreter makes them.</summary>
    private static (ModelHandle Model, InterpreterHandle Interpreter) MakeModelAndInterpreter()
    {
        var model = new ModelHandle { buffer = AllocNative(16), log = GCHandle.Alloc(new object()) };
        return (model, MakeInterpreter(model));
    }

    private static InterpreterHandle MakeInterpreter(ModelHandle model)
    {
        var interpreter = new InterpreterHandle();
        interpreter.HoldModel(model); // the production wiring (Native.CreateInterpreter)
        Assert.Same(model, interpreter.model);
        interpreter.log = GCHandle.Alloc(new object());
        return interpreter;
    }

    // ModelHandle.ReleaseHandle frees the buffer with NativeMemory.Free, so it must come from NativeMemory.Alloc
    private static unsafe IntPtr AllocNative(nuint bytes) => (IntPtr)NativeMemory.Alloc(bytes);

    /// <summary>Starts every action on its own thread at once and rethrows the first failure.</summary>
    private static void RunTogether(Action[] actions)
    {
        using var start = new Barrier(actions.Length);
        var tasks = actions.Select(a => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            a();
        }, TaskCreationOptions.LongRunning)).ToArray();
        Task.WaitAll(tasks);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
