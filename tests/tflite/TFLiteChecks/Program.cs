// On-target checks for QClr.TFLite (task 0030, step 2), run by tools/qclr_tflite_test.py.
//
//   TFLiteChecks MODELS all|CHECK...   run the checks, one "PASS name: detail" or "FAIL name: detail" line each;
//                                      exit 1 on any failure
//   TFLiteChecks MODELS version        print TFLite's version (the tool runs it without the library, to see the message)
//   TFLiteChecks describe MODEL        print a model's inputs and outputs
//
// MODELS holds mobilenet_v2.tflite (float) and mobilenet_v2_quant.tflite (uint8) MobileNet v2, labels.txt, frame.rgb
// (640x480 RGB), and TFLite's own test models dynamic_shapes.tflite (its output's middle dimension is input z's value,
// so TFLite reallocates the output during Invoke) and add.tflite (resizable). Files the checks write go to the current
// folder.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using QClr.TFLite;

namespace QClr.Tests.TFLiteChecks
{
    internal static class Program
    {
        #region Methods

        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "describe")
            {
                using var model = Model.FromFile(args[1]);
                using var interpreter = new Interpreter(model);
                Console.WriteLine($"allocated={interpreter.IsAllocated}");
                foreach (var t in interpreter.Inputs.Concat(interpreter.Outputs))
                {
                    Console.WriteLine($"{(t.IsInput ? "input" : "output")} {t.Index}: {t} bytes={t.ByteSize} {t.Quantization}");
                }
                return 0;
            }
            if (args.Length < 2)
            {
                Console.Error.WriteLine("usage: TFLiteChecks MODELS all|version|CHECK... | describe MODEL");
                return 2;
            }
            models = args[0];
            if (args[1] == "version")
            {
                Console.WriteLine($"TFLite {TFLiteRuntime.Version}");
                return 0;
            }
            Console.WriteLine($"TFLite {TFLiteRuntime.Version}, {Environment.ProcessorCount} CPUs");
            var names = args[1] == "all" ? Checks.Keys.ToArray() : args[1..];
            var failures = 0;
            foreach (var name in names)
            {
                if (!Checks.TryGetValue(name, out var check))
                {
                    Console.WriteLine($"FAIL {name}: no such check");
                    failures++;
                    continue;
                }
                string detail;
                bool ok;
                try
                {
                    (ok, detail) = check();
                }
                catch (Exception e)
                {
                    (ok, detail) = (false, $"{e.GetType().Name}: {e.Message}");
                }
                Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {detail}");
                failures += ok ? 0 : 1;
            }
            Console.WriteLine($"summary pass={names.Length - failures} fail={failures}");
            return failures == 0 ? 0 : 1;
        }

        // ---- measurement 1 and 3: the models classify the frame ----

        private static (bool, string) FloatModel()
        {
            using var model = Model.FromFile(Path.Combine(models, "mobilenet_v2.tflite"));
            using var interpreter = new Interpreter(model, new InterpreterOptions { Threads = 4 });
            var (label, score) = Classify(interpreter, Frame(1f / 255f));
            return (label == "sweatshirt" && interpreter.Outputs[0].Shape.SequenceEqual(new[] { 1, 1001 }),
                    $"{label} {score:0.000}, output {interpreter.Outputs[0]}");
        }

        private static (bool, string) QuantModel()
        {
            using var model = Model.FromFile(Path.Combine(models, "mobilenet_v2_quant.tflite"));
            using var interpreter = new Interpreter(model, new InterpreterOptions { Threads = 4 });
            Tensor input = interpreter.Inputs[0], output = interpreter.Outputs[0];
            var rgb = Frame(1f).Select(v => (byte)v).ToArray();
            input.CopyFrom<byte>(rgb);
            interpreter.Invoke();
            var scores = new byte[output.ByteSize];
            output.CopyTo<byte>(scores);
            var best = Array.IndexOf(scores, scores.Max());
            var label = Labels()[best];
            var ok = label == "sweatshirt" && input.Type == TensorType.UInt8 && output.Type == TensorType.UInt8
                     && input.Quantization == new Quantization(0.0078125f, 128) && output.Quantization.ZeroPoint == 58
                     && Math.Abs(output.Quantization.Scale - 0.0989f) < 0.0001f;
            return (ok, $"{label} {output.Quantization.ToReal(scores[best]):0.000}, input {input} {input.Quantization}, " +
                        $"output {output.Quantization}");
        }

        // ---- measurement 2: no allocations once tensors are allocated ----

        private static (bool, string) NoAllocations()
        {
            using var model = Model.FromFile(Path.Combine(models, "mobilenet_v2.tflite"));
            using var interpreter = new Interpreter(model, new InterpreterOptions { Threads = 4 });
            Tensor input = interpreter.Inputs[0], output = interpreter.Outputs[0];
            var data = Frame(1f / 255f);
            var scores = new float[output.ByteSize / 4];
            input.CopyFrom<float>(data); // first calls bind the P/Invokes and JIT the paths
            interpreter.Invoke();
            output.CopyTo<float>(scores);
            var c0 = GC.GetAllocatedBytesForCurrentThread();
            var probe = new byte[100];
            var c1 = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                input.CopyFrom<float>(data);
                interpreter.Invoke();
                output.CopyTo<float>(scores);
            }
            var c2 = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(probe);
            // the probe must move the counter, or the check proves nothing (Boehm's counter is always 0)
            return (c1 - c0 >= probe.Length && c2 == c1, $"probe moved {c1 - c0} B; 1,000 copy/Invoke/copy moved {c2 - c1} B");
        }

        // ---- dynamic outputs (review round 1, C1): TFLite reallocates the output during Invoke ----

        /// <summary>Without XNNPACK, which can't reshape a delegated graph during Invoke (DynamicOutputsWithXnnPack).</summary>
        private static (bool, string) DynamicOutputs()
        {
            using var model = Model.FromFile(Path.Combine(models, "dynamic_shapes.tflite"));
            using var interpreter = new Interpreter(model, new InterpreterOptions { Threads = 2, XnnPack = false });
            Tensor x = interpreter.Inputs[0], y = interpreter.Inputs[1], z = interpreter.Inputs[2], output = interpreter.Outputs[0];
            var xs = new float[x.ByteSize / 4];
            var ys = new float[y.ByteSize / 4];
            for (var i = 0; i < xs.Length; i++) xs[i] = (i % 7) * 0.1f;
            for (var i = 0; i < ys.Length; i++) ys[i] = (i % 5) * 0.1f;
            var firstFive = Array.Empty<float>();
            var seen = new List<string>();
            foreach (var n in new[] { 1, 5, 2, 0, 3, 5 })
            {
                x.CopyFrom<float>(xs);
                y.CopyFrom<float>(ys);
                z.CopyFrom<float>(new[] { (float)n });
                interpreter.Invoke();
                if (!output.Shape.SequenceEqual(new[] { 8, n, 1024 }) || output.ByteSize != 8L * n * 1024 * 4)
                {
                    return (false, $"z={n}: output {output} {output.ByteSize} B, expected [8,{n},1024]");
                }
                var values = new float[output.ByteSize / 4];
                output.CopyTo<float>(values);
                if (values.Any(v => !float.IsFinite(v)))
                {
                    return (false, $"z={n}: a value isn't finite");
                }
                if (n == 5 && firstFive.Length == 0)
                {
                    firstFive = values;
                }
                else if (n == 5 && !values.SequenceEqual(firstFive))
                {
                    return (false, "z=5 twice gave different values");
                }
                seen.Add($"[8,{n},1024]");
            }
            return (true, $"output shapes {string.Join(" ", seen)}; z=5 twice gave the same values");
        }

        /// <summary>With XNNPACK the same model fails cleanly: a TFLiteException with the delegate's own message.</summary>
        private static (bool, string) DynamicOutputsWithXnnPack()
        {
            using var model = Model.FromFile(Path.Combine(models, "dynamic_shapes.tflite"));
            using var interpreter = new Interpreter(model, new InterpreterOptions { Threads = 2 });
            foreach (var input in interpreter.Inputs)
            {
                input.CopyFrom<float>(new float[input.ByteSize / 4]);
            }
            return Expect<TFLiteException>(() => interpreter.Invoke(), "XNNPack");
        }

        // ---- ResizeInput and the state guard ----

        private static (bool, string) ResizeInput()
        {
            using var model = Model.FromFile(Path.Combine(models, "add.tflite"));
            using var interpreter = new Interpreter(model);
            Tensor input = interpreter.Inputs[0], output = interpreter.Outputs[0];
            interpreter.ResizeInput(0, new[] { 2, 4, 4, 3 });
            var data = new float[2 * 4 * 4 * 3];
            for (var i = 0; i < data.Length; i++) data[i] = i * 0.5f;
            // the message must name the fix
            var refused = Expect<InvalidOperationException>(() => input.CopyFrom<float>(data), "AllocateTensors").Item1
                          && Expect<InvalidOperationException>(() => interpreter.Invoke(), "AllocateTensors").Item1
                          && !interpreter.IsAllocated;
            interpreter.AllocateTensors();
            input.CopyFrom<float>(data);
            interpreter.Invoke();
            var result = new float[output.ByteSize / 4];
            output.CopyTo<float>(result);
            var ratio = result[1] / data[1];
            var consistent = result.Select((v, i) => Math.Abs(v - ratio * data[i]) <= 1e-4f * Math.Max(1f, Math.Abs(v))).All(b => b);
            return (refused && output.Shape.SequenceEqual(new[] { 2, 4, 4, 3 }) && consistent,
                    $"before AllocateTensors refused={refused}; output {output}; output = {ratio} x input: {consistent}");
        }

        private static (bool, string) BadShape()
        {
            using var model = Model.FromFile(Path.Combine(models, "mobilenet_v2.tflite"));
            using var interpreter = new Interpreter(model);
            interpreter.ResizeInput(0, new[] { 1, 3 });
            try
            {
                interpreter.AllocateTensors();
                return (false, "AllocateTensors accepted [1,3]");
            }
            catch (TFLiteException e)
            {
                // the interpreter's error reporter: TFLite's own messages, formatted by vsnprintf
                return (e.Messages.Count > 0 && e.Message.Contains("failed to prepare") && !interpreter.IsAllocated, e.Message);
            }
        }

        // ---- measurement 4: errors ----

        private static (bool, string) MissingFile() =>
            Expect<TFLiteException>(() => Model.FromFile(Path.Combine(models, "no-such-model.tflite")), "no model file");

        private static (bool, string) CorruptFile()
        {
            File.WriteAllBytes("corrupt.tflite", new byte[64]);
            return Expect<TFLiteException>(() => Model.FromFile("corrupt.tflite"), "not a valid Flatbuffer");
        }

        private static (bool, string) CorruptBytes() =>
            Expect<TFLiteException>(() => Model.FromBytes(new byte[64]), "not a valid Flatbuffer");

        private static (bool, string) WrongElementType() => WithMobileNet((i, input, _) =>
            Expect<ArgumentException>(() => input.CopyFrom<byte>(new byte[input.ByteSize]), "doesn't copy"));

        private static (bool, string) WrongSize() => WithMobileNet((i, input, _) =>
            Expect<ArgumentException>(() => input.CopyFrom<float>(new float[10]), "bytes"));

        private static (bool, string) CopyIntoOutput() => WithMobileNet((i, _, output) =>
            Expect<InvalidOperationException>(() => output.CopyFrom<float>(new float[1001]), "is an output"));

        private static (bool, string) AfterDispose()
        {
            using var model = Model.FromFile(Path.Combine(models, "add.tflite"));
            var interpreter = new Interpreter(model);
            var input = interpreter.Inputs[0];
            interpreter.Dispose();
            interpreter.Dispose();
            var (a, da) = Expect<ObjectDisposedException>(() => interpreter.Invoke(), "");
            var (b, db) = Expect<ObjectDisposedException>(() => input.CopyFrom<float>(new float[192]), "");
            model.Dispose();
            var (c, dc) = Expect<ObjectDisposedException>(() => new Interpreter(model), "Model");
            return (a && b && c, $"Invoke: {da}; CopyFrom: {db}; new Interpreter: {dc}");
        }

        /// <summary>A model from bytes the caller then clears, disposed before its interpreter: still classifies.</summary>
        private static (bool, string) ModelLifetime()
        {
            var bytes = File.ReadAllBytes(Path.Combine(models, "mobilenet_v2.tflite"));
            var model = Model.FromBytes(bytes);
            Array.Clear(bytes);
            using var interpreter = new Interpreter(model, new InterpreterOptions { Threads = 4 });
            model.Dispose();
            var (label, score) = Classify(interpreter, Frame(1f / 255f));
            return (label == "sweatshirt", $"{label} {score:0.000} after the bytes were cleared and the model disposed");
        }

        // ---- helpers ----

        private static (bool, string) WithMobileNet(Func<Interpreter, Tensor, Tensor, (bool, string)> f)
        {
            using var model = Model.FromFile(Path.Combine(models, "mobilenet_v2.tflite"));
            using var interpreter = new Interpreter(model);
            return f(interpreter, interpreter.Inputs[0], interpreter.Outputs[0]);
        }

        private static (bool, string) Expect<T>(Action a, string inMessage) where T : Exception
        {
            try
            {
                a();
                return (false, $"no {typeof(T).Name}");
            }
            catch (T e)
            {
                return (e.Message.Contains(inMessage, StringComparison.Ordinal), $"{e.GetType().Name}: {e.Message.Split('\n')[0]}");
            }
        }

        /// <summary>frame.rgb (640x480) resized to 224x224 by nearest neighbour, each byte times scale.</summary>
        private static float[] Frame(float scale)
        {
            var frame = File.ReadAllBytes(Path.Combine(models, "frame.rgb"));
            var data = new float[224 * 224 * 3];
            for (var y = 0; y < 224; y++)
            {
                for (var x = 0; x < 224; x++)
                {
                    for (var c = 0; c < 3; c++)
                    {
                        data[(y * 224 + x) * 3 + c] = frame[((y * 480 / 224) * 640 + x * 640 / 224) * 3 + c] * scale;
                    }
                }
            }
            return data;
        }

        private static string[] Labels() => File.ReadAllLines(Path.Combine(models, "labels.txt"));

        private static (string, float) Classify(Interpreter interpreter, float[] data)
        {
            interpreter.Inputs[0].CopyFrom<float>(data);
            interpreter.Invoke();
            var scores = new float[interpreter.Outputs[0].ByteSize / 4];
            interpreter.Outputs[0].CopyTo<float>(scores);
            var best = Array.IndexOf(scores, scores.Max());
            return (Labels()[best], scores[best]);
        }

        #endregion

        #region Fields

        private static string models = "";

        private static readonly Dictionary<string, Func<(bool, string)>> Checks = new()
        {
            ["float_model"] = FloatModel,
            ["quant_model"] = QuantModel,
            ["no_allocations"] = NoAllocations,
            ["dynamic_outputs"] = DynamicOutputs,
            ["dynamic_outputs_xnnpack"] = DynamicOutputsWithXnnPack,
            ["resize_input"] = ResizeInput,
            ["bad_shape"] = BadShape,
            ["missing_file"] = MissingFile,
            ["corrupt_file"] = CorruptFile,
            ["corrupt_bytes"] = CorruptBytes,
            ["wrong_element_type"] = WrongElementType,
            ["wrong_size"] = WrongSize,
            ["copy_into_output"] = CopyIntoOutput,
            ["after_dispose"] = AfterDispose,
            ["model_lifetime"] = ModelLifetime,
        };

        #endregion
    }
}
