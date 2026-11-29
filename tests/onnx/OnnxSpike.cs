// ONNX Runtime on the Mono tier (task 0008). Runs a model zoo folder (<name>.onnx plus test_data_set_0/input_0.pb and
// output_0.pb) through Microsoft.ML.OnnxRuntime over QNX's libonnxruntime.so, checks the result against the reference
// output, then times runs. Usage: OnnxSpike.dll <model dir> [runs=20] [threads=1,4]. Prints:
//   [ORT] info <key>=<value> ...
//   [ORT] check name=<name> pass=<0|1> <details>
//   [ORT] measure name=<name> threads=<n> n=<n> min_ms=<x> median_ms=<x> mean_ms=<x> max_ms=<x>
//   [ORT] summary pass=<n> fail=<n>
// Exit code 0 only if every check passed.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace QFlatOnnxSpike
{
    public static class Program
    {
        private const float Tolerance = 1e-3f;
        private const int TopK = 5;

        private static int _pass;
        private static int _fail;

        public static int Main(string[] args)
        {
            if (args.Length < 1)
            {
                Console.WriteLine("usage: OnnxSpike.dll <model dir> [runs] [threads,...]");
                return 2;
            }

            string dir = args[0];
            int runs = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 20;
            int[] threads = (args.Length > 2 ? args[2] : "1,4").Split(',').Select(t => int.Parse(t, CultureInfo.InvariantCulture)).ToArray();
            if (runs < 1 || threads.Any(t => t < 1))
            {
                Console.WriteLine("runs and thread counts must be at least 1");
                return 2;
            }

            try
            {
                Run(dir, runs, threads);
            }
            catch (Exception e)
            {
                Check("uncaught", false, $"{e.GetType().Name}: {e.Message}");
                Console.WriteLine(e);
            }

            Console.WriteLine($"[ORT] summary pass={_pass} fail={_fail}");
            return _fail == 0 && _pass > 0 ? 0 : 1;
        }

        private static void Run(string dir, int runs, int[] threads)
        {
            OrtEnv env = OrtEnv.Instance();
            Console.WriteLine($"[ORT] info version={env.GetVersionString()} providers={string.Join(",", env.GetAvailableProviders())} "
                + $"os={Environment.OSVersion.Platform} arch={RuntimeInformation.ProcessArchitecture} "
                + $"cpus={Environment.ProcessorCount}");

            string model = Directory.GetFiles(dir, "*.onnx").Single();
            string data = Path.Combine(dir, "test_data_set_0");
            Tensor input = Tensor.Read(Path.Combine(data, "input_0.pb"));
            Tensor expected = Tensor.Read(Path.Combine(data, "output_0.pb"));
            Console.WriteLine($"[ORT] info model={Path.GetFileName(model)} input={input.Name}[{string.Join("x", input.Dims)}] "
                + $"expected={expected.Name}[{string.Join("x", expected.Dims)}]");

            foreach (int t in threads)
            {
                var load = Stopwatch.StartNew();
                using var options = new SessionOptions
                {
                    IntraOpNumThreads = t,
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                };
                using var session = new InferenceSession(model, options);
                load.Stop();
                string inName = session.InputNames.Single();
                string outName = session.OutputNames.Single();
                NodeMetadata meta = session.InputMetadata[inName];
                Console.WriteLine($"[ORT] info threads={t} session_ms={Ms(load.Elapsed)} input={inName}:{meta.ElementType.Name}"
                    + $"[{string.Join("x", meta.Dimensions)}] output={outName}");

                using var value = OrtValue.CreateTensorValueFromMemory(input.Data, input.Dims);
                using var runOptions = new RunOptions();
                string[] inNames = { inName };
                string[] outNames = { outName };
                OrtValue[] inValues = { value };

                float[] first;
                var warm = Stopwatch.StartNew();
                using (var outputs = session.Run(runOptions, inNames, inValues, outNames))
                {
                    first = outputs[0].GetTensorDataAsSpan<float>().ToArray();
                }

                warm.Stop();
                Compare($"reference_t{t}", first, expected.Data);
                Console.WriteLine($"[ORT] info threads={t} first_run_ms={Ms(warm.Elapsed)}");

                var times = new double[runs];
                bool stable = true;
                for (int i = 0; i < runs; i++)
                {
                    var sw = Stopwatch.StartNew();
                    using var outputs = session.Run(runOptions, inNames, inValues, outNames);
                    sw.Stop();
                    times[i] = sw.Elapsed.TotalMilliseconds;
                    stable &= MemoryMarshal.AsBytes(outputs[0].GetTensorDataAsSpan<float>()).SequenceEqual(MemoryMarshal.AsBytes(first.AsSpan()));
                }

                Check($"repeatable_t{t}", stable, $"runs={runs} bitwise");
                Array.Sort(times);
                double median = runs % 2 == 1 ? times[runs / 2] : (times[runs / 2 - 1] + times[runs / 2]) / 2;
                Console.WriteLine($"[ORT] measure name=run threads={t} n={runs} min_ms={F(times[0])} "
                    + $"median_ms={F(median)} mean_ms={F(times.Average())} max_ms={F(times[runs - 1])}");
            }
        }

        private static void Compare(string name, float[] actual, float[] expected)
        {
            if (actual.Length != expected.Length)
            {
                Check(name, false, $"length={actual.Length} expected={expected.Length}");
                return;
            }

            // NaN never compares <= Tolerance, so a NaN anywhere fails the check.
            float maxDiff = actual.Zip(expected, (x, y) => Math.Abs(x - y)).Aggregate(0f, (m, d) => float.IsNaN(d) || d > m ? d : m);
            int[] top = Top(actual);
            int[] want = Top(expected);
            Check(name, maxDiff <= Tolerance && top[0] == want[0], $"max_abs_diff={maxDiff.ToString("G4", CultureInfo.InvariantCulture)} "
                + $"top{TopK}={string.Join(",", top)} expected_top{TopK}={string.Join(",", want)} "
                + $"top1_prob={F(Softmax(actual)[top[0]])}");
        }

        private static int[] Top(float[] scores) =>
            Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]).Take(TopK).ToArray();

        private static double[] Softmax(float[] scores)
        {
            float max = scores.Max();
            double[] e = scores.Select(s => Math.Exp(s - max)).ToArray();
            double sum = e.Sum();
            return e.Select(x => x / sum).ToArray();
        }

        private static void Check(string name, bool pass, string details)
        {
            if (pass)
            {
                _pass++;
            }
            else
            {
                _fail++;
            }

            Console.WriteLine($"[ORT] check name={name} pass={(pass ? 1 : 0)} {details}");
        }

        private static string Ms(TimeSpan t) => F(t.TotalMilliseconds);

        private static string F(double x) => x.ToString("0.###", CultureInfo.InvariantCulture);

        /// <summary>A float TensorProto from an ONNX test-data .pb file (dims, data_type, name, raw_data or float_data).</summary>
        private sealed class Tensor
        {
            private const int FloatType = 1;

            public string Name { get; private set; } = "";

            public long[] Dims { get; private set; } = Array.Empty<long>();

            public float[] Data { get; private set; } = Array.Empty<float>();

            public static Tensor Read(string path)
            {
                byte[] b = File.ReadAllBytes(path);
                var t = new Tensor();
                var dims = new List<long>();
                var floats = new List<float>();
                int type = 0;
                byte[]? raw = null;
                int pos = 0;
                while (pos < b.Length)
                {
                    ulong key = Varint(b, ref pos);
                    int field = (int)(key >> 3);
                    int wire = (int)(key & 7);
                    switch (wire)
                    {
                        case 0:
                            ulong v = Varint(b, ref pos);
                            if (field == 1)
                            {
                                dims.Add((long)v);
                            }
                            else if (field == 2)
                            {
                                type = (int)v;
                            }

                            break;
                        case 2:
                            ulong n = Varint(b, ref pos);
                            if (n > (ulong)(b.Length - pos))
                            {
                                throw new InvalidDataException($"{path}: field {field} runs past the end");
                            }

                            int len = (int)n;
                            if (field == 1)
                            {
                                for (int p = pos; p < pos + len;)
                                {
                                    dims.Add((long)Varint(b, ref p, pos + len));
                                }
                            }
                            else if (field == 4)
                            {
                                if (len % 4 != 0)
                                {
                                    throw new InvalidDataException($"{path}: packed float_data of {len} bytes");
                                }

                                floats.AddRange(MemoryMarshal.Cast<byte, float>(b.AsSpan(pos, len)).ToArray());
                            }
                            else if (field == 8)
                            {
                                t.Name = System.Text.Encoding.UTF8.GetString(b, pos, len);
                            }
                            else if (field == 9)
                            {
                                raw = b.AsSpan(pos, len).ToArray();
                            }

                            pos += len;
                            break;
                        case 1:
                        case 5:
                            int size = wire == 1 ? 8 : 4;
                            if (size > b.Length - pos)
                            {
                                throw new InvalidDataException($"{path}: field {field} runs past the end");
                            }

                            if (field == 4 && wire == 5)
                            {
                                floats.Add(BitConverter.ToSingle(b, pos));
                            }

                            pos += size;
                            break;
                        default:
                            throw new InvalidDataException($"{path}: wire type {wire}");
                    }
                }

                if (type != FloatType)
                {
                    throw new InvalidDataException($"{path}: data_type {type}, expected FLOAT");
                }

                t.Dims = dims.ToArray();
                if (raw != null && raw.Length % 4 != 0)
                {
                    throw new InvalidDataException($"{path}: raw_data of {raw.Length} bytes");
                }

                t.Data = raw != null ? MemoryMarshal.Cast<byte, float>(raw).ToArray() : floats.ToArray();
                long count = t.Dims.Aggregate(1L, (a, d) => a * d);
                if (t.Data.Length != count)
                {
                    throw new InvalidDataException($"{path}: {t.Data.Length} values for dims {string.Join("x", t.Dims)}");
                }

                return t;
            }

            private static ulong Varint(byte[] b, ref int pos) => Varint(b, ref pos, b.Length);

            /// <summary>A varint that must end before <paramref name="end"/>.</summary>
            private static ulong Varint(byte[] b, ref int pos, int end)
            {
                ulong v = 0;
                for (int shift = 0; shift < 64; shift += 7)
                {
                    if (pos >= end)
                    {
                        throw new InvalidDataException("truncated varint");
                    }

                    byte x = b[pos++];
                    v |= (ulong)(x & 0x7F) << shift;
                    if ((x & 0x80) == 0)
                    {
                        return v;
                    }
                }

                throw new InvalidDataException("varint too long");
            }
        }
    }
}
