# Determinism: C# on QCLR vs Python for ML inference on QNX

QNX presents Python as one of the main ways to run machine-learning inference on QNX 8, in its
[MobileNet TFLite codelab](https://qnx.github.io/codelabs/mobilenet-tflite-qnx/index.html). This document compares
C# on QCLR's Mono runtime with Python on the same job, on the same board, through the same native inference library.
It covers three questions:

1. **Speed:** how long a frame takes, idle and under load.
2. **Consistency:** how much frame times vary, following the method of QNX and Hailo's white paper.
3. **What that consistency depends on,** and how QCLR's static analysis could guarantee it for Mono code in future.

The benchmark is [`ext/qclr-examples/vision/TfliteBench`](https://github.com/allisterb/qclr-examples/tree/master/vision/TfliteBench): `bench.py` is the
Python half, written the codelab's way, and the C# project is the other half.

## Why consistency matters

QNX and Hailo's white paper, *QNX for Deterministic Physical AI Workloads* compared QNX with
real-time Linux running the same vision model. Its main finding wasn't the small difference in average speed. It was the spread:

- **Method:** 100 runs of 10,000 frames each; synchronous, single-threaded inference; `SCHED_FIFO`, pinned to a core,
  with `mlockall`.
- **Run to run:** the standard deviation of each run's average FPS was 0.22 on QNX, against 3.06 on Linux.
- **Frame to frame:** the per-frame standard deviation was 9.21 µs on QNX, against 24.10 µs on Linux.

For a robot or a vehicle, a frame that arrives late is the failure, whatever the average. So the useful question
about a language is the same one: how predictable are its frame times?

## The setup

**Hardware and software (measured 2026-12-14):**
- Raspberry Pi 4 (4 GB), QNX 8.0, connected over Wi-Fi, nothing else running.
- Python 3.14, Pillow 12.1, numpy 2.4, `tflite-runtime` 2.21.0-r1: QNX's own packages from `repo.oss.qnx.com`, each
  checked against QNX's signing key and staged by
  [`tools/py_qnx_stage.py`](../tools/py_qnx_stage.py).
- C# on QCLR's Mono runtime (Mono 10.0.15, .NET 10), calling the same `libtensorflow-lite.so` through TFLite's C API
  with P/Invoke.

**What both halves share:**
- **The model:** the codelab's `mobilenet_v2_1.0_224.tflite` (saved on the target as `mobilenet_v2.tflite`).
- **The library:** QNX's `libtensorflow-lite.so`, with the XNNPACK delegate. Python's `tflite_runtime` adds XNNPACK on
  its own; the C API doesn't, so the C# half adds it explicitly. Without it, C# inference took 87.6 ms instead of
  39.6 ms.
- **The input:** one raw 640×480 RGB frame, like a camera frame, made from the codelab's test photo.
- **The pre-processing:** Pillow's bicubic resize, which the codelab gets from `resize()` with no filter. The C# half
  implements the same weights (`Resample.cs`, using `Vector128`).
- **The timing:** each frame is timed in four stages, the same way on both sides:

  | Stage | What happens | Runs in |
  |---|---|---|
  | pre | resize to 224×224 and scale to 0..1 | Python: Pillow and numpy (C). C#: managed code |
  | set | copy the input into the tensor | native |
  | invoke | run the model | native C++ (TFLite + XNNPACK) |
  | post | copy the 1,001 scores out and pick the best | Python: numpy. C#: managed code |

Both halves label the frame "sweatshirt", with scores of 0.218 (Python) and 0.225 (C#). The difference comes from
rounding in the resize: Pillow keeps bytes between its two passes, and C# keeps floats.

## Speed

### Idle

5 warm-up frames, then 300 timed frames, 4 TFLite threads. Times in milliseconds, p50 / p99.

| Stage | Python | C# on QCLR Mono |
|---|---|---|
| pre (bicubic resize, scale) | **12.0** / 12.1 | 19.4 / 19.5 |
| set | 0.29 / 0.41 | 0.29 / 0.36 |
| invoke | 39.4 / 40.3 | 39.6 / 40.5 |
| post | 0.136 / 0.149 | **0.019** / 0.027 |
| **whole frame** | **51.8** / 52.8 | 59.2 / 60.2 |
| first result after start | 825 | **450** |

- **Inference costs the same.** It's two thirds or more of each frame (76% of Python's, 67% of C#'s), and both
  languages run the same C++ code for it.
- **Python wins the resize.** Pillow's resize is tuned C with integer arithmetic. The C# version is managed code with
  `Vector128`, which Mono accelerates on the Pi's Cortex-A72. It takes 7 ms longer, which makes the C# frame about
  14% slower. (A bilinear version improved from 25.2 ms as plain loops, to 17.3 ms with pointers, to 13.8 ms with
  `Vector128`. Mono's JIT needs that help; CoreCLR's would probably need less, but CoreCLR doesn't run on QNX yet, so
  that's unmeasured.)
- **C# wins its own code.** Reading out the scores is 7× faster.
- **C# gets its first result sooner,** in 450 against 825 ms (1.8×). Python spends 665–715 ms importing numpy, Pillow
  and TFLite before it can load the model. The clocks aren't quite like for like: Python's starts when the script
  starts, after the interpreter has started, and C#'s when `Main` starts, after the Mono runtime has. Neither includes
  the runtime's own start-up.

### Under load

Four busy loops, one per core, at the shell's default priority. A frame "misses" if it takes over 66.7 ms (15 FPS).
On an idle board, neither half misses a frame.

| Run | frame p50 | p99 | max | invoke p99 | misses |
|---|---|---|---|---|---|
| Python, default priority | 515 | 609 | 614 | 580 | 300/300 |
| C#, default priority | 511 | 587 | 658 | 558 | 300/300 |
| Python, FIFO 20 | 114 | 165 | 167 | 138 | 300/300 |
| C#, FIFO 20 | 130 | 182 | 186 | 137 | 300/300 |

- **Priority matters, not language.** Both collapse about 10× at default priority, and both recover most of it once
  they raise themselves to `SCHED_FIFO` 20. Both call `sched_setscheduler` the same way: Python through its `os`
  module, C# through libc. TFLite's worker threads inherit the priority.
- **Most of the rest is the board.** In a control run with the busy loops at priority 1, where they never run ahead of
  the benchmark, Python's frames still slowed from 52 ms to 92 ms. So most of the remaining slowdown comes from the
  Pi 4 itself with four busy cores (clock or thermal throttling, or shared cache and memory bandwidth), not from
  scheduling. The gap between that 92 ms and the 114–130 ms at FIFO 20 isn't explained. The control was run once, in
  Python only, with the earlier bilinear build of the benchmark.

### ONNX Runtime

QNX also packages ONNX Runtime 1.24.4, built with the CPU execution provider only: asking it for XNNPACK fails with
"not supported in this build". From C#, MobileNet v2 (`mobilenetv2-12.onnx`) invokes in 54.4 ms, against 39.6 ms for
TFLite with XNNPACK, and its first result takes 1,012 ms. Python couldn't be compared: QNX's `python3-onnxruntime`
package lacks its native module (`onnxruntime_pybind11_state`), so it can't be imported.

## Consistency

This follows the white paper's method at a much smaller scale:
- **10 runs of 300 frames per language**, alternating Python and C# so both see the same thermal drift.
- **1 TFLite thread**, launched with `on -p 200f -C 2`: `SCHED_FIFO` priority 200, pinned to CPU 2. QNX 8 locks all
  process memory, which stands in for the paper's `mlockall`.
- **Run to run:** the standard deviation (σ) of each run's average FPS across the 10 runs.
- **Frame to frame:** each run's frame-time σ, averaged over the runs.

| Metric | Python | C# on QCLR Mono | |
|---|---|---|---|
| mean FPS | **10.09** | 9.39 | Python 7% faster (the resize) |
| run-to-run FPS σ | 0.032 | **0.014** | C# 2.3× tighter |
| frame σ, whole frame | 160 µs | **75 µs** | C# 2.1× tighter |
| frame σ, invoke only | 132 µs | **63 µs** | C# 2.1× tighter |
| frame σ, pre | 45 µs | **28 µs** | |
| frame σ, post | 6.2 µs | **0.33 µs** | |
| frame p99 − p50 | 0.34 ms | **0.21 ms** | |
| worst frame / mean frame | 99.8 / 99.1 ms | 107.2 / 106.5 ms | both within 1% of the mean |
| range of per-run frame σ | 83–285 µs | 65–113 µs | |
| first result after start | 811 ± 3 ms | **483 ± 9 ms** | |

**C# is 1.6–2.3× more consistent on every measure, while Python is 7% faster on average.** Both are very good: the
worst frames are within 1% of the mean in both languages, which says as much about QNX's scheduler as about either
language.

**The surprise is the invoke row.** Invoke runs the same C++ code with the same thread, priority and core in both
languages, yet its time varies twice as much under Python. The other stages differ as expected: they run different
code.


## What the numbers show

- **On average, Python is slightly faster here,** because Pillow's resize is faster than ours. Inference, two thirds of
  the frame, costs the same.
- **C#'s frame times are 1.6–2.3× more predictable,** run to run and frame to frame, as long as its loop doesn't
  allocate. That predictability is what the white paper counts as most important for physical AI.
- **C# gets its first result 1.7–1.8× sooner.**
- **Under CPU load, priority decides, not language.** Both depend on QNX's scheduler.
- **C#'s consistency depends on writing allocation-free loops.** An allocating C# loop is about 5× less consistent than
  Python's (frame σ 916 against 197 µs). This is the property static analysis can guarantee (next section).

**Caveats:**
- **The scale is small.** 10 runs of 300 frames per language, against the white paper's 100 runs of 10,000.
- **One board and one model.** A Pi 4 throttles under load. The results may differ on other hardware.
- **This is Mono, not CoreCLR.** Mono's JIT needed `Vector128` to get the resize this fast. CoreCLR's JIT optimizes
  more, but doesn't run on QNX yet, so that's unmeasured. Mono's garbage collector, SGen, stops the world for every
  collection.
- **The cause of Python's larger invoke variance is unknown.** Possible next steps: compare the delegate options
  Python's wrapper sets with ours, or trace a run with QNX's kernel tracer to see what happens during the slower
  invokes.

## Measuring it live

The benchmark measures jitter from outside, by timing each stage. QCLR's runtimes can also report their own determinism
figures while a program runs. What exists today differs a lot between the tiers.

### nanoCLR: GC figures the program reads itself

`QClr.Device.GcPolicy` (tasks 0004 and 0016):

| API | What it gives |
|---|---|
| `GetStats()` | a `GcStats` snapshot: collections, incremental steps, completed and aborted cycles, last, max and total pause (measured per point where a thread waits), heap, free and allocated bytes |
| `ResetPauseStats()` | restarts the pause figures, so a program can measure one phase, such as its control loop, on its own |
| `GetMinimumMutatorUtilization(windowMicroseconds)` | the **minimum mutator utilization (MMU)**: the worst fraction of any window of that length left to the program rather than the collector |
| `GcStats.IsFeasible`, `FeasibilityHeadroomBytes`, `RecommendedHeapBytes` | whether the heap is big enough for the incremental collector to keep up with the program's allocation rate |
| `Profile` | switches between batch, interactive and low-latency collection while the program runs |
| `TryStartNoGcRegion(bytes)`, `EndNoGcRegion()` | blocks collection during a critical section |

- **MMU is the standard measure for real-time collectors** (Cheng and Blelloch, 2001). It says more than "max pause",
  because many short pauses close together can starve a program as badly as one long one. The runtime keeps a log of
  the last 32,768 pauses and tracks windows from 1 ms to 1 s as the pauses happen.
- **The feasibility check** applies Robertz and Henriksson's bound (LCTES 2003): with live memory L in a heap of H, a
  cycle may allocate at most (H − L)/2. It's a measurement over the workload seen so far, not a proof.
- **`GetStats()` allocates** a snapshot, even inside a no-GC region, so call it outside the timed path.

Environment switches:
- **`NANOCLR_GC_MMU_REPORT=1`** prints `[MMU]` lines for the tracked windows and a `[GCF]` feasibility line when the
  program exits. This works for any program, unchanged.
- **`NANOCLR_GC_TRACE=1`** writes every GC pause into QNX's kernel trace: user event 960 at the start, and 961 at the
  end, with the pause's length. Momentics System Profiler or the SDP's `traceprinter` then shows GC pauses on the same
  timeline as thread scheduling and interrupts.
  - This is the most direct real-time view QCLR has: it shows which pause made which thread late.
  - It needs no special privileges, and costs nothing unless `tracelogger` is running. A 3-second capture of the GC
    benchmark held about 20,000 pause pairs.

### Both runtimes: the real-time configuration, checked from inside

`QClr.Qnx.RealTimeDiagnostics.Capture()` returns a `ProcessSnapshot` on both nanoCLR and Mono:
- **the process:** clock period, CPU time, private memory;
- **each thread:** name, state, current and base priority, whether its priority is inherited, scheduling policy, last
  CPU and CPU time.

It shows whether a real-time setup is what it's meant to be: the loop thread at FIFO priority, on the CPU it's pinned
to, with no unexpected priority inheritance. It reads `/proc/self` through `devctl`, which is a request to QNX's
process manager meant for debugging, not polling, and it allocates. So call it at start-up, on demand or from a
debugger's watch window, not every frame.

### Tier 0: lateness on every period, at no cost

- **`QClr.Rt.Qnx.PeriodicTimer.Wait()`** sleeps until the next period's absolute deadline and returns how late the
  thread woke, in nanoseconds. Its `Missed` property counts periods that overran. So a control loop gets its own
  per-period jitter as it runs, as part of the sleep it does anyway, with no allocation.
- **`LatencyHistogram`** (`tests/tier0/Sample/Lib`) turns those values into percentiles and a maximum, in fixed memory.
  It's a test sample today, not a library type.

### Mono: GC traces

Mono has no `GcPolicy` equivalent, no MMU and no kernel-trace GC markers (task 0016 lists Mono markers as not built).
Since 2026-12-14 it has a **GC trace** instead (task 0027, phase 1):
- **How to get one:** `dotnet run -p:QClrTrace=true` (or `"trace": true` in a VS Code launch configuration, or
  qclr-run's `--trace FILE.json`).
- **What happens:** Mono's own EventPipe writes its GC events to a file on the target, in file mode, so no diagnostic
  port is opened and no tools are needed on the PC. After the run, qclr-run copies the file back and writes every
  stop-the-world pause, with a summary, as JSON. VS Code shows it in the GC pauses panel.
- **Where the pauses come from:** Mono reports real collections only through its
  `Microsoft-DotNETRuntimeMonoProfiler` provider (event 38: a phase and a generation), not .NET's standard GC events.
  A pause runs from the request to stop the world to the moment threads are released, so it slightly overstates the
  stop itself.
- **Measured:** TfliteBench `--alloc 1` (150 frames): 26 pauses, all major collections, in pairs about 1.2 s apart
  (about 0.55 ms, then about 2.3 ms), 36.6 ms paused in 17.8 s (0.21%). The same run's pre stage p99 − p50 (about 3.4
  ms) matches a frame that takes both pauses.

Also available:
- .NET's `GC.CollectionCount`, which TfliteBench reports as `gc_gen0`;
- `tools/mono_gcbench.py`, which measures how late a sleeping thread wakes from outside the program, and reads the
  stop-the-world log lines of QCLR's Boehm collector glue (Mono's alternative to SGen).

Not verified: whether .NET's `GC.GetTotalPauseDuration()` returns real values under Mono on QNX.

**Next, after the hackathon:**
- **Live GC pauses** (task 0027, phase 2): the same panel fed while the program runs, through qclr-run and Mono's
  diagnostic port.
- **GC pause markers for Mono in the kernel trace.** A small native profiler module could write the same 960/961
  events nanoCLR writes, so both tiers' pauses show in System Profiler the same way.
- **A lateness measure for Mono and nanoCLR code.** A `PeriodicTimer`-style type in `QClr.Qnx`, returning each
  period's lateness, with `LatencyHistogram` promoted to a library type, would give every tier the same jitter
  figures, measured the same way.
- **A `--stats` summary from `qclr-run`**, or a debugger view, built on `Capture()` and the GC figures (task 0016,
  step 3's proposed design).

## Extending static analysis to Mono

QCLR already checks allocation statically, but only for Tier 0 (see [StaticAnalysis.md](StaticAnalysis.md)).
QCLR2010 works there because Tier 0's world is closed: there's no heap, QCLR2001–QCLR2004 forbid managed allocation
(apart from what ILCompiler can freeze at compile time), and QClr.Rt marks its allocating imports and APIs with
`[Allocates]`.

On Mono, the situation is different:
- **The SDK doesn't attach the analyzer.** `QClr.Native.targets` adds it to `netrt1.0` projects only. QCLR's own
  trusted libraries get it in safety-only mode, from `src/QClr.Analyzers/QClr.Safety.targets`. A `net10.0`
  application such as TfliteBench isn't checked at all.
- **The .NET class library isn't marked.** `new float[]`, `Clone()`, `ToArray()`, string interpolation, LINQ, lambdas,
  boxing and `params` arrays all allocate, and none carries `[Allocates]`. Switching QCLR2010 on for Mono as it stands
  would report nothing in TfliteBench's allocating loop.

So Mono needs the reverse rule: instead of "allocation must be declared", "**this code must not allocate**".


## Reproducing the results

**On the target**, after staging Python with `tools/py_qnx_stage.py`. After a reboot, run
`py_qnx_stage.py --mount-only` first to mount the volume again.

```sh
P=/data/qclr-py/usr; export LD_LIBRARY_PATH=$P/lib PYTHONHOME=$P
cd /data/qclr-py/bench
$P/bin/python3 bench.py --make-frame test.jpg frame.rgb
$P/bin/python3 bench.py --model mobilenet_v2.tflite --labels labels.txt --frame frame.rgb [--rt-priority 20]
```

**The C# half**, from `ext/qclr-examples/vision/TfliteBench`, against a `qclr-run` target entry for the Pi:

```sh
dotnet run -c Release -- --model /data/qclr-py/bench/mobilenet_v2.tflite --labels /data/qclr-py/bench/labels.txt --frame /data/qclr-py/bench/frame.rgb [--rt-priority 20]
```

**For the consistency runs**, launch either half under `on -p 200f -C 2` with `--threads 1`. Add `--prealloc` (Python)
or `--alloc 1` (C#) for the allocation test. Each run prints one `RESULT` line of JSON with the percentiles and `std_us`
for each stage.
