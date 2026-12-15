# The hybrid vision example

The vision example is two .NET programs on a Raspberry Pi 4 running QNX 8 that work together as one application:

- **CameraFeed** streams a USB webcam, turns each frame into an image classifier's input, and, optionally, steers the
  PiCar-X camera head to follow a red object. It is the real-time part: it must never miss a frame.
- **Classifier** runs MobileNet v2 on the newest frame and sends back what it sees. It is the heavy part: a 55–60 ms
  inference on four cores, with a garbage-collected runtime underneath.

They run as separate processes, in different QCLR tiers, at different priorities. They share frames through QNX shared
memory and talk through QNX pulses. This document explains how each piece of QCLR is used to build that, and what was
measured.

The sources are in [`ext/qclr-examples/vision`](https://github.com/allisterb/qclr-examples/tree/master/vision): `CameraFeed/`, `Classifier/`, the
protocol both share in `Shared/FrameRing.cs`, and the `PanTilt/` library for the camera head. The design record, with
every review and measurement, is task 0023 (`docs/internal/agent/tasks/0023-hybrid-vision.md`).

## Contents

- [Why two processes](#why-two-processes)
- [The pieces of QCLR it uses](#the-pieces-of-qclr-it-uses)
- [Priorities](#priorities)
- [The frame path](#the-frame-path)
- [Shared memory: the frame ring](#shared-memory-the-frame-ring)
- [Message passing: pulses](#message-passing-pulses)
- [The handshake, the doorbell credit and results](#the-handshake-the-doorbell-credit-and-results)
- [When Classifier misbehaves](#when-classifier-misbehaves)
- [Allocation and memory safety](#allocation-and-memory-safety)
- [Tracking and the display](#tracking-and-the-display)
- [What was measured](#what-was-measured)
- [Running it](#running-it)
- [Limits and next steps](#limits-and-next-steps)

## Why two processes

A camera loop and a neural network want opposite things from a runtime.

- The camera loop has a deadline every 66.7 ms (15 frames a second) and small, predictable work: copy a frame, convert
  it, publish it. It wants a fixed high priority and no pauses it didn't ask for. A garbage collector that stops every
  thread for a millisecond or two, at a time of its choosing, is the wrong tool.
- The classifier allocates freely, runs ONNX Runtime through its .NET binding, and takes most of a frame period. It
  wants the full .NET runtime and every core, and it can afford to be late: a result that comes one frame later is
  still useful.

QCLR offers both in one language, as **tiers**:

| Tier | Target framework | Runtime | Used here for |
|---|---|---|---|
| Tier 0 | `netrt1.0` | NativeAOT-compiled native code, no garbage collector, no heap after start-up | CameraFeed |
| Tier 1 | `netnano1.0` | nanoCLR, an interpreter with a configurable garbage collector | (not used) |
| Tier 2 | `net10.0` | Mono, the full .NET class library | Classifier |

(ADR 0001, written earlier, numbers the native tier 1 and Mono 2; these are the names used everywhere else.)

Putting them in **separate processes** gives each its own heap, its own threads and its own failure domain. ADR 0001
sets the rules between a Tier 0 program and a managed tier, and CameraFeed follows them:

- **Tier 0 never blocks on Tier 2.** Its only sends are pulses, which never wait. Its only receives are polls with a
  deadline that has already passed.
- **Tier 0 trusts nothing Tier 2 writes** except pulse values, and it validates each of those. Tier 0 creates the
  shared memory and seals it; Tier 2 maps it read-only.
- **Tier 2's garbage collector and ONNX Runtime threads compete with Tier 0 only for CPU,** and priority settles that.

The claim is "a buggy Classifier can't corrupt or stall CameraFeed", not "a hostile one can't": on this Pi every
process runs as root.

## The pieces of QCLR it uses

| Piece | What it provides | Where |
|---|---|---|
| **QClr.Sdk** | Both projects are ordinary SDK-style `.csproj` files (`Sdk="QClr.Sdk/…"`). It compiles `netrt1.0` with ILCompiler and the QNX SDP, deploys to the target and runs through `qclr-run`. | both `.csproj` files |
| **QClr.Rt** (Tier 0's library) | `SharedMemory` (create, seal, map, 32-bit accessors, barriers); `Pulses` (channels with a pulse pool, send, poll with a deadline, the sender's pid); `Scheduling` (FIFO 14); `Clock` (`CLOCK_MONOTONIC`); `Process.Id`; `Runtime.Write` (formatted output without allocating). | CameraFeed |
| **QCLR's Roslyn analyzer** | QCLR2001–2011 for Tier 0: no heap allocation at all (QCLR2001–2003); no call from an unmarked method into one marked `[Allocates]` (memory or kernel resources, QCLR2010); a `// SAFETY:` comment on every unchecked site (QCLR2011). With `AllowUnsafeBlocks` false, the C# compiler itself refuses `unsafe` in the program (CS0227). | CameraFeed, PanTilt, at build time |
| **QClr.Usb** | UVC webcam streaming over QNX's USB stack (`UvcCamera`, `UvcStream.Next`), with frames in the program's own static storage. | CameraFeed |
| **QClr.Qnx** (Mono) | `Channel` (a receive thread raising `PulseReceived` events) and `Connection` (`Attach` to a process's channel, `SendPulse`). | Classifier |
| **ONNX Runtime** | QNX's own build (1.24.4) through Microsoft's `Microsoft.ML.OnnxRuntime.Managed` 1.24.3, its native libraries deployed as `QClrNativeLibrary` items. | Classifier |
| **QClr.PiHw.Framebuffer** | Drawing on the Pi's HDMI display through the firmware framebuffer (`--display`). | Classifier |
| **PanTilt** (example library) | The camera head's two servos through the Robot HAT over QNX's I2C driver, and `StopSignals`. | CameraFeed `--track` |
| **`FrameRing.cs`** | The protocol itself, as C#, compiled into both programs: the memory layout, the pulse codes, result packing and validation, and the image conversion. | both, linked |

`FrameRing.cs` is worth a note. It compiles for `netrt1.0` and `net10.0` alike, has no I/O, and each side reads and
writes the memory through its own accessor. So the two processes agree on offsets, codes and bit layouts because they
compile the same source, and 109 unit tests check it on the PC (`tests/vision/QClr.Vision.Tests`).

## Priorities

QNX schedules threads by priority: a ready thread at a higher priority always runs before a lower one. The example
sets them as follows:

| Thread | Priority | Why |
|---|---|---|
| CameraFeed's loop | `SCHED_FIFO` 14 | above everything Classifier runs |
| libusbdi's event thread (USB completions) | 15 | the camera's data must arrive before the loop needs it |
| Classifier's worker and ONNX Runtime's threads | 10 (the default) | they get what's left: nearly all four cores |
| QClr.Qnx's receive thread in Classifier | 12 assigned; runs each doorbell at the pulse's 10 | its channel isn't fixed-priority, so the kernel runs the receive at the sending pulse's priority |
| the test tool's kill timer | 20 | it can always stop a runaway |

Nothing new computes above 15, which keeps the rule set when the USB camera library was written (task 0022): the
USB event thread always outranks the code that consumes its frames.

Pulses carry a priority, and two choices keep the tiers apart:

- **CameraFeed sends its doorbells at priority 10,** Classifier's own. Sent at 14, they would make Classifier's
  receive, and the work it starts, compete with CameraFeed.
- **CameraFeed's result channel is fixed-priority** (`Pulses.CreateChannel(fixedPriority: true, …)`). On an ordinary
  channel the kernel runs the receiving thread at each pulse's priority, so receiving Classifier's results (sent at
  its own 10) would drop CameraFeed's FIFO 14 loop to 10 for a moment. Fixed priority stops that.

## The frame path

```mermaid
sequenceDiagram
    participant Cam as Webcam (USB)
    participant T0 as CameraFeed (Tier 0, FIFO 14)
    participant Shm as /dev/shmem/qclr-vision
    participant T2 as Classifier (Tier 2, Mono, 10)
    Cam->>T0: YUY2 frame, 320×240 (UvcStream.Next)
    T0->>Shm: crop, scale, convert to 224×224 RGB into the next slot (seqlock)
    T0->>T0: drain up to 8 pulses, validate each
    T0-->>T2: FrameReady pulse (doorbell), if the credit is free
    T2->>Shm: read the newest slot (seqlock reader)
    T2->>T2: normalize, MobileNet v2 (ONNX Runtime, 4 threads)
    T2-->>T0: Result pulse: class, score, frame number
    T0->>T0: next frame's drain: validate the result, return the credit
```

Per frame, CameraFeed's loop ([`Run`](https://github.com/allisterb/qclr-examples/blob/master/vision/CameraFeed/Program.cs)) does:

1. **Wait for a frame:** `UvcStream.Next`, with a 1 s timeout (3 s for the first). The frame is in CameraFeed's own
   static storage; the USB shim has already copied it there.
2. **Publish it:** crop the 320×240 frame to its central 240×240 square, scale it to 224×224 by nearest neighbour, and
   convert YUY2 to RGB with BT.601's integer formulas, straight into the next shared-memory slot
   ([`Publish`](https://github.com/allisterb/qclr-examples/blob/master/vision/CameraFeed/Program.cs), `FrameRing.CropScale`). This takes about 1.6 ms.
3. **Drain pulses:** handle at most 8 waiting pulses, each validated
   ([`Drain`](https://github.com/allisterb/qclr-examples/blob/master/vision/CameraFeed/Program.cs)).
4. **Ring the doorbell:** if Classifier is connected and has no doorbell outstanding
   ([`Ring`](https://github.com/allisterb/qclr-examples/blob/master/vision/CameraFeed/Program.cs)).
5. **Record timings** into fixed histograms: frame age (how long after the camera finished the frame the loop got it,
   taken right after step 1) and publish time (steps 2–4).
6. **After the timed steps:** with `--track`, steer the camera head; then print at most one result line.

Draining comes before ringing on purpose. A result that arrived during this frame frees the doorbell credit, so this
frame's doorbell can go out at once; the other order would halve the result rate.

Classifier's side ([`Main`](https://github.com/allisterb/qclr-examples/blob/master/vision/Classifier/Program.cs)) is a loop on one worker thread: wait
for a doorbell (an `AutoResetEvent` that the `Channel`'s receive thread sets), read the newest slot, normalize it
(ImageNet mean and standard deviation, NCHW floats), run the session, take the top class of the softmax, and send the
result. Its buffers are allocated once and reused.

## Shared memory: the frame ring

CameraFeed creates one shared-memory object, `/qclr-vision` (visible as `/dev/shmem/qclr-vision`). QClr.Rt's
`SharedMemory.Create` does the first two steps, CameraFeed's `WriteHeader` the third:

1. `shm_unlink` any stale object, then `shm_open(O_RDWR|O_CREAT|O_EXCL, 0644)`;
2. `ftruncate` to the full size, then **seal** it against resizing (`shm_ctl(SHMCTL_SEAL)`), check the sealed size,
   then `mmap`;
3. fill the header, a barrier, then write the `magic` field **last**, so a reader that sees the magic sees the rest.

Sealing matters because a mapping of an object that someone later shrinks faults when touched. Once sealed, even the
creator's `ftruncate` fails with EPERM, and so does another process's that opened the object read-write (both
measured on the Pi). If sealing fails, `Create` fails and removes the object.

**Layout** (little-endian, every field aligned to its size, 32-bit fields written as single stores):

| Offset | Field |
|---|---|
| 0 | `magic` `'QVF1'`, written last |
| 4 | `version` = 1 |
| 8 | `slots` = 3, `slotSize` |
| 16 | `width` = 224, `height` = 224, `format` = 1 (RGB, height × width × channel) |
| 28 | `writerPid`, `resultChid`: where Classifier sends its results |
| 36 | `latest`: the index of the slot published last |
| 40 | `nonce` (u64): `CLOCK_MONOTONIC` at creation, identifying this CameraFeed instance |
| 64 + i × slotSize | slot `i`: `seq`, `frameSeq`, `completedNs` (u64), `length`, then the 150,528-byte tensor at +32 |

Three slots let CameraFeed write the next frame while Classifier still reads the previous one.

**A seqlock per slot.** CameraFeed is the only writer and Classifier the only reader, and neither may block the other.
A seqlock gives that without any lock:

- **Writer** (CameraFeed, `Publish`): make `seq` odd; barrier; write the frame number, completion time, length and
  tensor; barrier; make `seq` even; barrier; set `latest`.
- **Reader** (Classifier, [`FrameReader.TryRead`](https://github.com/allisterb/qclr-examples/blob/master/vision/Classifier/FrameReader.cs)): read
  `latest` (checked against the slot count); load `seq` with acquire ordering (`Volatile.Read`), skip the slot if it's
  odd; copy the fields and the tensor; a full barrier (`Interlocked.MemoryBarrier`); load `seq` again; accept the copy
  only if both loads match. Otherwise the copy was **torn** (the writer came round during it), and it is counted and
  retried.

On the Pi's arm64 cores the ordering is real: Mono's JIT compiles `Volatile.Read` to `ldar` (an acquire load) and
`Interlocked.MemoryBarrier` to `dmb ish`, which was checked before the design relied on it. In practice no torn read
was ever counted, in any test run or demo: with three slots at 15 fps, a slot is rewritten only every 200 ms.

Classifier maps the object **read-only** (`shm_open(O_RDONLY)`, `mmap(PROT_READ)`) through its own P/Invokes in
`FrameReader`. It can't write CameraFeed's memory even by mistake. It doesn't use .NET's `MemoryMappedFile`, whose
accessor has no acquire load.

**Lifetime.** CameraFeed never unmaps the object while running and unlinks it at exit. Classifier treats a missing
object, a short one, or a wrong magic or version as "not yet", and retries every 200 ms. A different `nonce` means
CameraFeed restarted, and Classifier maps the new object.

## Message passing: pulses

QNX's native IPC is message passing: a client `MsgSend`s to a server's channel and blocks until the server replies.
That blocking is exactly what Tier 0 must never do towards Tier 2. So the example uses **pulses** instead: small
messages (an 8-bit code and a 32-bit value) that the sender never waits on. Pulses carry everything except the frames:

| Direction | Code | Value |
|---|---|---|
| CameraFeed → Classifier | 1 `FrameReady` (the doorbell) | the frame number (diagnostic: Classifier always reads `latest`) |
| Classifier → CameraFeed | 2 `Hello` | Classifier's channel id |
| Classifier → CameraFeed | 4 `Result` | class (bits 0–9), score in thousandths (bits 10–19), the frame number's low 12 bits (bits 20–31) |

**Tier 0's side (QClr.Rt `Pulses`):**

- `Pulses.CreateChannel(fixedPriority: true, pulsePool: 16)` creates CameraFeed's result channel with a **private pool
  of 16 pulses**. QNX's default is to take pulses from system memory, so a flood from a buggy Classifier could exhaust
  it. With a pool, excess sends fail with EAGAIN at the sender. The pool is created with `_NTO_CHO_CUSTOM_EVENT` and a
  `SIGEV_NONE` event; without them, QNX kills the channel's owner when its pool runs out.
- `Pulses.ReceiveAnyUntil(channel, deadline: 0, …)` returns one waiting pulse, or ETIMEDOUT at once. A deadline that
  has already passed makes it a poll: CameraFeed never sleeps in a receive. It returns every pulse, the kernel's own
  (negative codes) included, so each pulse costs one unit of the per-frame budget of 8, whatever it is.
- `Pulses.Send(coid, code, value, priority)` sends the doorbell. If Classifier has died, the send fails with EBADF or
  ENXIO, and CameraFeed detaches.
- `Pulses.SenderPid(scoid)` asks the kernel which process sent a hello. The sender's identity comes from the kernel, never
  from the pulse's value.

**Tier 2's side (QClr.Qnx):**

- `Channel.Create()` makes Classifier's own channel, with a receive thread that raises `PulseReceived` for each pulse;
  Classifier's handler sets an `AutoResetEvent` on a doorbell.
- `Connection.Attach(pid, chid)` connects to CameraFeed's channel (the ids come from the shared memory's header), and
  `SendPulse(code, value)` sends hellos and results, all on that one connection.

## The handshake, the doorbell credit and results

**Hello.** Classifier reads `writerPid` and `resultChid` from the header, attaches, and sends `Hello` with its own
channel id ([`Hello`](https://github.com/allisterb/qclr-examples/blob/master/vision/Classifier/Program.cs)). CameraFeed accepts it only if:

- the sender's pid, from the kernel, isn't CameraFeed's own or 0;
- the last accepted hello was more than 1 s ago (at most one attach per second).

Connecting back is the one thing in the loop that allocates, so the loop doesn't do it. It returns `Reconnect` to
`Main`, which is marked `[Allocates]`; `Main` connects to the sender's channel, swaps the connection (a failure keeps
the old one: one bad pulse never stops CameraFeed), and re-enters the loop. The camera keeps streaming into the USB
shim's buffers meanwhile; the pause is measured.

**Sender identity is the connection.** Every pulse arrives with a `scoid`, the kernel's id for the connection it came
on. CameraFeed records the accepted hello's `scoid`; a result counts only if it came on the same connection. That
needs no per-pulse lookup, and a stray sender can't return the credit.

**One doorbell credit.** CameraFeed rings only when no doorbell is outstanding, and records which frame it rang for.
A valid result for that frame or a newer one returns the credit. An unanswered credit is taken back after 1 s
(counted), so a hung Classifier gets at most one doorbell a second. Classifier never builds a queue of frames it can't
keep up with: it always reads the newest.

**Validating a result** ([`FrameRing.CheckResult`](https://github.com/allisterb/qclr-examples/blob/master/vision/Shared/FrameRing.cs)). CameraFeed keeps a
table of the last 4,096 frame numbers it published. A result carries only the low 12 bits of its frame number, so
CameraFeed reconstructs the full one as the newest published frame with those low bits; because frame numbers are
CameraFeed's own gap-free counter, that is exact, even across 32-bit wrap. Then, in order, the first failure being the
reason:

1. the code (`kernel` for negative codes, `code` for unknown ones, `flood` for the fuzzer's reserved code);
2. `sender`: not the accepted hello's connection;
3. `window`: the frame wasn't published or is more than 30 frames (2 s) old (a frame number from the future
   reconstructs to an old one, so it fails here too);
4. `range`: class 1,000 or more, or a score above 1,000.

Each reason has its own counter. An accepted result prints its class, score and latency.

**Latency.** Both programs use `CLOCK_MONOTONIC`, and the slot carries the frame's completion time, so Classifier can
report the true camera-to-result time when it sends (`e2e_ms`): a median of 66.5 ms in the 14 December demo runs (see
[What was measured](#what-was-measured)). CameraFeed's own figure is an upper bound: it drains pulses only once per
frame.

## When Classifier misbehaves

The example was built to show that the managed tier can fail in any of these ways and cost the real-time tier nothing
but results:

| What happens to Classifier | What CameraFeed sees | What happens next |
|---|---|---|
| **Killed** (SIGKILL) | its next doorbell send fails with EBADF or ENXIO | CameraFeed detaches and keeps streaming; a restarted Classifier says hello and is accepted |
| **Stopped** (SIGSTOP for 5 s) | no results; the credit times out each second | after SIGCONT, results resume; no frame is lost |
| **Garbage-collecting hard** (`--gc-stress`: 50 MB dropped and `GC.Collect()` per inference) | no lost frames: the pauses stop only Classifier's threads | frame age rises slightly (see [What was measured](#what-was-measured)) |
| **Sending garbage** (`--fuzz`: out-of-range classes and scores, stale and future frame numbers, an unknown code, a kernel code, hellos too fast, a hello naming a channel that doesn't exist, then 10,000 pulses as fast as it can) | each bad pulse rejected for its expected reason and counted; at most 8 pulses handled per frame | the flood is cut off by the 16-pulse pool: the sender gets EAGAIN |
| **Started before CameraFeed** | | Classifier waits for the shared memory, then says hello |

Classifier recovers on its own too ([`Rehello`](https://github.com/allisterb/qclr-examples/blob/master/vision/Classifier/Program.cs)): no doorbell for
3 s, or a send failing because CameraFeed is gone, makes it re-read the header; a changed nonce or a missing object
makes it map again; then it says hello again.

## Allocation and memory safety

**CameraFeed's frame loop allocates nothing, and the build proves it for its C#.** Tier 0 programs have no garbage
collector and no heap allocation at all; what remains is acquiring memory or kernel resources (a mapping, a channel, a
connection) through functions marked `[Allocates]`. QCLR's analyzer rule QCLR2010 reports any path through C# from an
unmarked method to one of them (native code is trusted, and calls through function pointers aren't followed). The
frame loop, `Run`, is unmarked, and it reaches none. The things that must allocate (opening the camera, creating the channel and
the shared memory, connecting to Classifier) live in `Main` and `Reconnect`, which are marked `[Allocates]`, and the
loop returns to them when a connection must change. Everything the loop needs is static storage: two frames as an
`[InlineArray]`, the 4,096-entry frame table, the histograms, and a fixed line buffer for output, built with
`Runtime.Write` rather than string formatting.

**CameraFeed has no `unsafe` code** (`AllowUnsafeBlocks` false). Its unchecked operations (the shared memory's
pointer, the USB buffers, the I2C bus, the libc calls) are inside QClr.Rt, QClr.Usb and PanTilt, with a `// SAFETY:`
comment on every unchecked site (QCLR2011); QClr.Rt's are also documented `SAFETY MODULE`s with named tests, under
ADR 0006. `SharedMemory`'s accessors check every offset and alignment and fail fast on a bad one.

**Classifier is trusted, ordinary .NET**, with one small unsafe module: `FrameReader`, which maps the object and reads
it through a pointer. It maps it read-only, so even a bug in it can't reach CameraFeed's memory.

See [StaticAnalysis.md](StaticAnalysis.md) for the analyzer's rules and [Determinism.md](Determinism.md) for what the
garbage collectors cost.

## Tracking and the display

**`CameraFeed --track`** follows a red object with the PiCar-X camera head, like SunFounder's Bull Fight demo, in
Tier 0:

- After each frame's timed steps, `RedFinder` finds the red pixels' centre by colour alone (no model).
- The head steps towards it through the Robot HAT: the `PanTilt` library writes the HAT's microcontroller registers over
  QNX's I2C driver (`/dev/i2c1`, devctl calls). Steps are capped at 3° a frame, after an earlier 8° cap browned out
  the Pi once.
- Tier 0 may block on a trusted native resource manager, bounded by its timeout: after 15 failed servo moves in a row
  (each can block for the driver's timeout, so at least a second), tracking stops and the frames go on.
- `StopSignals` holds SIGHUP, SIGINT, SIGQUIT, SIGPIPE and SIGTERM, so Ctrl+C or a stop ends the run at the next
  frame, and CameraFeed centres and releases the servos before exiting.

**`Classifier --display`** shows each result on the Pi's HDMI screen through QClr.PiHw.Framebuffer: the frame it
classified at 2×, the label, the score, and the inference and end-to-end times. It draws after sending the result, so
the display only delays Classifier's next inference, never CameraFeed.

## What was measured

All on the Pi 4, Release builds. The test-tool runs are 900 frames (60 s) each with `tools/qclr_vision_test.py`; the
demo runs at the end were 1,800 frames, started by hand. "Frame age" is how long after the camera finished a frame
CameraFeed got it; "publish" is CameraFeed's work per frame (steps 2–4 above).

**Priority keeps CameraFeed on time while Classifier uses every core** (two runs, 13 December):

| Case | Frame age p99 / max | Publish p99 | Results |
|---|---|---|---|
| `alone` (no Classifier) | 156–160 / 156–223 µs | 1.63–1.65 ms | |
| `inference` (Classifier at full speed, 4 ONNX Runtime threads) | 230–250 / 387–690 µs | 1.71 ms | 839–849 accepted, 0 rejected; inference median 58.9 ms |
| `control`: the same, but CameraFeed at Classifier's priority 10 | **1,460–1,830 / 15,601–33,443 µs** | | |

At FIFO 14, CameraFeed's worst frame under full load was under 0.7 ms late. At Classifier's priority, it was up to
33 ms late, half a frame period. Same code, same load: the difference is priority.

**Failures cost CameraFeed nothing but results:** in `kill-restart`, `stop-cont`, `gc-stress`, `fuzz` and
`tier2-first`, every frame arrived (900/900). In `fuzz`, every bad pulse was rejected for its expected reason, counted
exactly, and the flood of 10,000 pulses was cut to 16 by the pool (9,984 refused with EAGAIN at the sender).

**What the numbers don't show as clean, reported as is:**

- `gc-stress`'s frame-age p99 (450–630 µs) exceeded the test's strict rule (1.5 × `alone`'s p99 + 0.2 ms, about
  440 µs) in the 13 December runs, though every frame was on time (max under 0.9 ms). A 14 December run passed every
  case, 13/13 (`inference` p99 240 µs, `gc-stress` 400 µs against 430): the margin varies from run to run. Leaving a
  core free (`--threads 3`) didn't help: `inference` rose to 680 µs and `gc-stress` was 630 µs, so the rise under load
  looks like contention for the Pi 4's shared L2 cache and memory rather than a lack of CPU.
- One `stop-cont` run had a single 13.5 ms hold-up of CameraFeed, recovered by the USB shim without losing a frame;
  the cause wasn't traced.

**End to end, with tracking and the display** (14 December, three runs of 1,800 frames): every frame arrived, none
dropped (frame age p99 430–470 µs, max under 0.7 ms; publish p99 1.8–2.5 ms, higher than in the tool runs, which have
neither tracking nor the display); 1,178–1,183 results accepted by CameraFeed (about 10 a second); no garbage collections in
Classifier; inference median 60 ms; **camera to result median 66.5 ms, p99 80 ms, max 103–106 ms**.

## Running it

**Prerequisites:**
- a Raspberry Pi 4 on QNX 8 with a UVC webcam (tested with a Logitech C270), reachable over SSH as root;
- the QNX SDP on the PC (Tier 0 compiles with its toolchain), and the target in your QCLR targets file;
- for Classifier: QNX's ONNX Runtime libraries unpacked on the PC (`QClrOrtStage`) and the SDP for `libcatalog.so.1`
  (`QClrQnxSdp`); the MobileNet v2 model on the target (`--model`, default `/data/qclr-ort/model/mobilenetv2-12`);
- for `--track`: a PiCar-X Robot HAT and QNX's I2C driver running (`i2c-bcm2711`, started by hand after each boot);
- for `--display`: a boot without QNX Screen's `drm-rpi5`.

**The test tool** builds, deploys and runs every case, and checks the numbers:

```
python -I tools/qclr_vision_test.py --host-aarch64 <pi> --known-hosts-aarch64 <file> --qnx-sdp <SDP folder> [--identity <key>]
```

It logs in as root with an SSH key (`--identity`, default `~/.ssh/qflat_qnx_vm`).

It copies CameraFeed to `/tmp/qclr-vision` and deploys Classifier with `QClrDeploy` to `/tmp/qclr-vision-t2`. To run
the demo by hand from there, start CameraFeed first (it stays in the foreground), then Classifier in a second SSH
session:

```
cd /tmp/qclr-vision && ./CameraFeed 1800 --track
/tmp/qclr-vision-t2/run.sh --exit-after-writer --display
```

CameraFeed's arguments are `[frames] [--priority n] [--track] [--red n]`; Classifier's are listed at the top of its
`Program.cs` (`--model`, `--threads`, `--labels`, `--count`, `--gc-stress`, `--fuzz`, `--exit-after-writer`,
`--display`).

## Limits and next steps

- **Buggy, not hostile.** Every process on the Pi runs as root, so a malicious Classifier could do anything; the design
  protects against bugs. Between Classifier's death and CameraFeed's next failed doorbell (about a second), another
  client could reuse the dead connection's id; `_NTO_CHF_DISCONNECT` would close that window.
- **One reader.** The ring has one writer and one reader; a second classifier would need its own credit.
- **The model.** Classifier uses ONNX Runtime, QNX's own 1.24.4 build and the first ML runtime QCLR used. TensorFlow
  Lite with XNNPACK is faster on QNX (MobileNet v2 invokes in about 40 ms on the Pi, against 54–60 ms with ONNX
  Runtime, though the two model files differ) and now has a library, QClr.TFLite; moving Classifier onto it is a
  natural next step.
- **Loop lateness on the same timeline.** Task 0028 plans to record each period's lateness in shared memory and draw it
  under the GC pauses in VS Code; this example's loop is a candidate.
