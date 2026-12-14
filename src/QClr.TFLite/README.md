# QClr.TFLite

Runs TensorFlow Lite models from C# programs on [QCLR](https://github.com/allisterb/qclr)'s Mono runtime (`net10.0`
projects on `QClr.Sdk`), through QNX's own TensorFlow Lite build (`libtensorflow-lite.so`, the `tflite-runtime` 2.21
package) with the XNNPACK delegate. On a Raspberry Pi 4, MobileNet v2 runs in about 40 ms (float) or 22 ms (uint8) per
image on 4 threads.

```csharp
using QClr.TFLite;

using var model = Model.FromFile("/data/models/mobilenet_v2.tflite");
using var interpreter = new Interpreter(model, new InterpreterOptions { Threads = 4 });
Tensor input = interpreter.Inputs[0], output = interpreter.Outputs[0];   // [1,224,224,3] and [1,1001] floats

var pixels = new float[input.ByteSize / sizeof(float)];
var scores = new float[output.ByteSize / sizeof(float)];
// ... fill pixels with the image, 0..1 ...
input.CopyFrom<float>(pixels);
interpreter.Invoke();
output.CopyTo<float>(scores);
```

- `Model.FromFile` or `Model.FromBytes` (which copies the bytes) loads a `.tflite` model. Interpreters keep their model
  alive, so it may be disposed first.
- `Interpreter` runs it. `InterpreterOptions` sets `Threads` (default 1) and `XnnPack` (default on, as Python's
  `tflite_runtime` does: it more than halves MobileNet's time on the Pi).
- `Inputs` and `Outputs` are `Tensor`s with `Name`, `Type`, `Shape`, `ByteSize` and `Quantization` (scale and zero
  point; `ToReal` dequantizes). `CopyFrom<T>` and `CopyTo<T>` check that `T` is the tensor's element type (`float`
  for `Float32`, `byte` for `UInt8`, `sbyte` for `Int8`, …) and that the span is exactly its size.
- `ResizeInput` gives an input a new shape; call `AllocateTensors` before copying or invoking again.
- Once tensors are allocated, `CopyFrom`, `Invoke` and `CopyTo` allocate nothing, so a steady loop runs without the
  garbage collector. Index `Inputs` and `Outputs` there: a `foreach` over them allocates an enumerator.
- One thread at a time per interpreter, as TensorFlow Lite itself. Failures are `TFLiteException`s carrying
  TensorFlow Lite's own messages.

## TensorFlow Lite on the target

This package holds no native code: the target provides TensorFlow Lite.

- **QNX's `tflite-runtime` package installed** (for example as a dependency of `python3-tflite-runtime`): its libraries
  are in `/usr/lib`, where the loader looks. Nothing else to do.
- **Not installed** (an image without a package manager): stage it with the QCLR repository's
  `tools/tflite_qnx_stage.py`. It fetches the package and its dependencies (about 100 packages, 12–13 MB unpacked
  on the target) from QNX's signed repositories, checks them against QNX's key and copies them to the target, by default to `/data/qclr-tflite`:

  ```
  python -I tools/tflite_qnx_stage.py --arch aarch64 --host <target> --known-hosts <file> --sdp <QNX SDP folder>
  ```

  Then point your program at it in its project:

  ```xml
  <ItemGroup>
    <QClrRunEnvironment Include="LD_LIBRARY_PATH" Value="/data/qclr-tflite/usr/lib" />
  </ItemGroup>
  ```

  On a `/data` short of inodes (the Pi's has 3,072), add `--image-mb 96` to stage onto a volume of its own; after a
  reboot, `--mount-only` mounts it again.

Tested with `tflite-runtime` 2.21.0-r1 on QNX 8 (x86_64 in QEMU, and a Raspberry Pi 4).

## Troubleshooting

- **`DllNotFoundException` "libtensorflow-lite.so, or one of the libraries it needs, wasn't found"**: TensorFlow Lite
  isn't installed, or its folder isn't on `LD_LIBRARY_PATH` (the message shows the path the program had).
- **The program ends at its first TensorFlow Lite call with `ldd:FATAL: Could not clean up dynamic TLS memory`** (exit
  1): `libtensorflow-lite.so` was found but a library it needs wasn't. QNX's loader ends the process before .NET can
  report it. Stage the whole set again, or add the missing folder to `LD_LIBRARY_PATH`.
- **`TFLiteException` from `Invoke`: "XNNPack delegate failed to reshape runtime"**: the model changes a tensor's
  shape while it runs, which the XNNPACK delegate can't follow. Set `XnnPack = false` for that model.
- **`TFLiteRuntime.Version` says 2.19.0**: that is what QNX's 2.21.0 build reports about itself.
- **`InvalidOperationException` "the tensors aren't allocated"**: `ResizeInput` (or a failed `AllocateTensors`) needs an
  `AllocateTensors` before the next copy or `Invoke`.

## Licences

QClr.TFLite is MIT. What `tools/tflite_qnx_stage.py` installs carries its own licences, as QNX's index lists them:
TensorFlow Lite, abseil, libc++ and libunwind (Apache-2.0), XNNPACK (BSD-3-Clause), cpuinfo and pthreadpool
(BSD-2-Clause), and on aarch64 kleidiai (Apache-2.0 and BSD-3-Clause). The script prints them for what it staged.
With `--sdp` it also copies libraries the target lacks (`libcatalog.so.1`) from your QNX SDP, under QNX's licence.
