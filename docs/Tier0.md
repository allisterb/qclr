# Tier 0: C# compiled to native QNX code, with no garbage collector

QCLR's Tier 0 (`netrt1.0`) compiles C# ahead of time into a native QNX executable, for x86_64 and aarch64. It uses
Microsoft's own ILCompiler (the NativeAOT compiler) and QNX SDP 8.0's `qcc`. Tier 0 has:
- **no garbage collector, no heap, no exceptions, no runtime threads and no signals sent by the runtime;**
- a small runtime of its own, **QClr.Rt**, written for QNX;
- direct access to QNX's scheduling, timers, pulses and shared memory.

It's meant for a system's highest-priority work: polling hardware, fixed-rate control loops and camera capture.
Everything else runs at lower priority, in the managed tiers ([Tier 1](Tier1.md), nanoCLR; [Tier 2](Tier2.md), Mono)
or in C, and talks to Tier 0 through QNX primitives.

This document covers:
- how Tier 0 came about;
- how a custom system module works with the stock compiler;
- what QClr.Rt provides;
- the measurements;
- the static analysis that makes the subset safe to write;
- debugging;
- the drivers and demos built on it;
- what it can't do yet.

**In short:**
- **Timing:** a 1 kHz `SCHED_FIFO` loop written in C# wakes a **median of 3 µs and at most 7.1 µs late** on a
  Raspberry Pi 4, with no missed periods in 5,000.
- **Size:** hello world is a **27 KB** executable. QClr.Rt is about 2,000 lines of C#, plus about 640 lines of C and
  assembly.
- **Compiler:** the toolchain is stock: Microsoft's `runtime.*.Microsoft.DotNet.ILCompiler` 10.0.15 from nuget.org,
  with no compiler fork.
- **Safety:** bounds, null, overflow and divide-by-zero checks stay on and fail fast. Anything that would need a heap
  fails at link time, and a Roslyn analyzer reports it **at the source line, while you type**. The analyzer's rules
  can't be switched off by the project.
- **Demos:** Tier 0 drives a USB webcam over QNX's USB stack (libusbdi), an ultrasonic sensor, a camera module's I2C
  bus, and the vision demo's capture process. That process hands frames to a Mono classifier through shared memory
  and pulses, and keeps its frame age p99 at 0.16 ms on its own, or about 0.45–0.63 ms while the Mono process is
  forced to collect garbage constantly using its `--gcstress` flag.
- **How to get it:** QClr.Sdk builds any `netrt1.0` project. It downloads ILCompiler itself, and needs the QNX SDP for
  `qcc`.

## Contents

1. [Why a tier with no GC](#why-a-tier-with-no-gc)
2. [How it started: the stock compiler on QNX](#how-it-started-the-stock-compiler-on-qnx)
3. [QClr.Rt: a system module written for QNX](#qclrrt-a-system-module-written-for-qnx)
4. [The language subset](#the-language-subset)
5. [The QNX API](#the-qnx-api)
6. [Timing results](#timing-results)
7. [The build: `netrt1.0` in QClr.Sdk](#the-build-netrt10-in-qclrsdk)
8. [Static analysis and the trusted base](#static-analysis-and-the-trusted-base)
9. [Debugging](#debugging)
10. [Built on Tier 0](#built-on-tier-0)
11. [Tier rules](#tier-rules)
12. [Testing](#testing)
13. [Known gaps](#known-gaps)
14. [What's next](#whats-next)
15. [References](#references)

## Why a tier with no GC

Mixed-criticality QNX systems already split work by process and priority. The highest-priority process usually does
one narrow job and hands everything else on, so it doesn't need a class library. What it needs is:
1. **a language subset that never pauses;**
2. **direct access to QNX's realtime primitives:** scheduling policy, CPU pinning, high-resolution timers, pulses and
   shared memory;
3. **plain data shared with the other tiers** without copying or translation: blittable C# structs.

Modern C# already covers the first. `Span<T>`, `ref struct`, `scoped`, `stackalloc`, `[InlineArray]`, generic math on
value types, function pointers and `[UnmanagedCallersOnly]` express zero-allocation code with bounds checks. The
ahead-of-time compiler specializes generics for value types, so none of it needs a runtime. Unity's Burst compiler,
a restricted C# subset with its own backend, shows the model works at scale.

Realtime Java reached the same place:
- **Safety-Critical Java (JSR-302)** allows allocation during a mission's initialization phase, and not in mission
  mode.
- **PERC Pico** runs hard-realtime Java with no GC at all, checked by a static verifier.
- **Its users' complaints** were hard-to-diagnose verifier errors and manual memory sizing.

QCLR's analyzer is our answer to the first complaint: it names the source line. Having no runtime machinery also
avoids every porting hazard that full .NET has on QNX: there's no GC suspension, no signal hijacking, no `SA_RESTART`
(QNX doesn't support it), no lazy static-constructor locks, and no executable-memory ability.


## QClr.Rt: a system module written for QNX

[`src/QClr.Rt`](../src/QClr.Rt) is the program's system module: the assembly ILCompiler treats as `System.Private.CoreLib`.

**The C# side** (about 2,000 lines):
- **Base types:** `Object`, the primitives, `String` (literals only), fixed-size arrays (from static data),
  `Span<T>`/`ReadOnlySpan<T>`, `Unsafe`, `MemoryMarshal`, `RuntimeHelpers`, and the attributes the compiler needs.
- **Start-up:**
  - walk the `__modules` section to the ReadyToRun header;
  - allocate each GC static base from a start-up arena, and copy its pre-initialized data in;
  - run the `EagerCctor` table;
  - build `Main`'s `string[]`.
- **Helpers ILCompiler roots by name:**
  - the type-cast family;
  - `Buffer.BulkMoveWithWriteBarrier`;
  - managed `SpanHelpers.Memmove`/`Fill`/`ClearWithoutReferences`;
  - all of `ThrowHelpers`, as fail-fast;
  - `IDynamicInterfaceCastable.GetDynamicInterfaceImplementation`;
  - `Math`'s checked conversions;
  - `RhBox`/`RhUnbox` and `Delegate.Initialize*`, as fail-fast. Without them ILCompiler itself aborts, even on a box
    the JIT would remove.

**The native side** ([`src/QClr.Rt/native`](../src/QClr.Rt/native)), 537 lines of C and 105 of assembly:
- **C:**
  - `main` → `__managed__Main`;
  - fail-fast to stderr, then `_exit(reason)`;
  - `__security_cookie` and the stack-guard failure path;
  - the no-op P/Invoke transition stubs (there's no GC to tell);
  - the QNX helpers below.
- **Assembly:** the reference-store barriers and the stack probe. On x64 the barriers are a plain `mov`. On arm64 they
  must be a store-release `stlr`, in the fixed registers x14/x15 the JIT uses; a plain `str` would be wrong.

**The compiler contract, learned by building it** (each was checked against ILCompiler 10's sources and on the
target):
- **Pass `-O`,** so static data is pre-initialized at compile time.
- **Leave out `ClassConstructorRunner`.** ILCompiler then makes every static constructor it can't pre-initialize
  *eager*, and the runtime runs them at start-up, before `Main`. No lazy, locked first-use path can stall a loop.
  Pre-initialization is all or nothing per type, so runtime-initialized statics belong in their own type.
- **Start-up runs from `StartupCodeHelpers.InitializeCommandLineArgs`.** An `[UnmanagedCallersOnly(EntryPoint)]`
  isn't exported from an executable, so it can't be the hook.
- **Some things are required by name:**
  - String's `_stringLength` and `_firstChar` (the pre-initializer finds them by name);
  - an empty `System.RuntimeType`, which the JIT asks for even with no reflection;
  - `LdTokenHelpers`, for span and `stackalloc` initializers;
  - `ReadOnlySpan<T>`'s implicit conversion from `T[]`, for Roslyn's span-initializer optimization.
- **The JIT relies on hardware traps** for null checks (both architectures) and for integer divide-by-zero (x64).
  So `qclr_rt.c` installs SIGSEGV, SIGBUS and SIGFPE handlers on a 64 KB alternate stack.
  - Each one fails fast with a reason code: 65 null, 75 other memory faults such as a stack overflow, 67 divide.
  - These are the program's own synchronous faults; the runtime never signals a thread.
- **.NET 10's JIT allocates non-escaping objects on the stack.** So `new` of a small class that never escapes works
  with no allocator. Only an escaping `new` reaches `RhpNewFast`, which doesn't exist, and fails at link time.

**Fail fast instead of exceptions.** Bounds, null, overflow and divide checks stay on, because they're the
memory-safety story. When one fails, the thread doesn't unwind; the process stops with a reason code:
- 64 index, 65 null, 66 overflow, 67 divide;
- `Runtime.Fail(reason, message)` for the program's own reasons.

A QNX supervisor restarts the process, or the system's fault handling takes over. This is Midori's "abandonment"
model, and the honest choice for a hard-deadline loop: an unexpected state shouldn't be caught and continued.

## The language subset

| Works | Rejected | Where |
|---|---|---|
| Structs, enums, primitives, generics over value types, constrained interface calls | `new` of a class that escapes, runtime arrays, closures, boxing | Analyzer at the source line (QCLR2001–2004); link error as the backstop |
| `Span<T>`, `stackalloc`, `[InlineArray]`, `ref struct`, `scoped`, `fixed` | Delegates, lambdas, events | Analyzer (QCLR2004) |
| `static readonly` data, string literals (frozen into the image) | String concatenation and formatting at run time, `==` on strings | Analyzer (QCLR2007) |
| `Runtime.Fail`; implicit bounds, null and overflow checks | `throw`, `catch` | Analyzer (QCLR2005–2006). `catch` compiles and links, but would never run |
| `try`/`finally` | `lock`, `async`/`await`, `typeof` | Analyzer (QCLR2008) |
| Function pointers, `[UnmanagedCallersOnly]`, direct P/Invoke into QNX libc or the program's own C | Other P/Invoke modules, which ILCompiler can't bind directly | Analyzer (QCLR2009) |
| | Reflection, LINQ, collections, `Console` | Not in QClr.Rt, so the C# compiler reports them |

## The QNX API

`QClr.Rt.Qnx` ([`src/QClr.Rt/Qnx`](../src/QClr.Rt/Qnx)) exposes QNX directly. Errors come back as `errno` values,
never exceptions.

| Type | What it does | QNX underneath |
|---|---|---|
| `Scheduling` | `Set` (FIFO, RR, OTHER), `SetSporadic` (budget, period, low priority), `Pin` (CPU run mask), `CurrentPriority` | `SchedSet`, `ThreadCtl(_NTO_TCTL_RUNMASK)` |
| `Clock` | Monotonic nanoseconds, `Cycles`/`CyclesPerSecond`, `SleepUntil` (absolute), `SetTimerTolerance` | `ClockCycles`, syspage, `TimerTimeout(TIMER_TOLERANCE)` + nanosleep |
| `PeriodicTimer` | Absolute deadlines; skips and counts missed periods | the above |
| `Pulses` | Channel (fixed priority by default, optional pulse pool), connect, `name_open`, send with an explicit priority, receive with a deadline, sender's pid | `ChannelCreate`, `ConnectAttach`, `MsgSendPulse`, `MsgReceivePulse`, `TimerTimeout`, `ConnectClientInfo` |
| `SharedMemory` | Create, seal, open, barriered 32-bit accessors | `shm_open`, `shm_ctl(SHMCTL_SEAL)`, `ftruncate` |
| `StopSignals` | Hold SIGINT, SIGTERM, SIGHUP, SIGQUIT and SIGPIPE, so a loop can stop cleanly and restore the hardware | `sigprocmask`, `sigpending` |
| `FileWriter` | Write a file from spans (the webcam writes a PPM frame) | `open`, `write` |
| `Trace` | User events in QNX's kernel trace | `trace_logi` |
| `Libc` | Raw libc imports, used by drivers | libc |

**Allocation is a declared effect.** Anything that allocates or frees memory or a kernel resource is marked
`[Allocates]`: memory maps, shared memory, channels, connections, timers, USB transfer buffers. The analyzer then
checks that no code without the attribute, such as a control loop, can reach it (QCLR2010). This is the JSF AV C++
rule 206 model, "allocate during initialization only", made checkable.

**QNX facts found while building it:**
- **Wake-ups snap to the 1 ms tick without a sub-tick tolerance,** so a naive 1 kHz loop wakes about 0.98 ms late.
  `clock_nanosleep` ignores the process default (`procmgr_timer_tolerance`). The tolerance has to be set with
  `TimerTimeout(TIMER_TOLERANCE)` right before each sleep, which needs `PROCMGR_AID_HIGH_RESOLUTION_TIMER`.
  - Without the ability, the kernel refuses sub-tick sleeps. `PeriodicTimer` then fails fast (reason 76), rather than
    spinning at FIFO priority and reporting zero lateness, which is what review found it doing.
- **A thread switched to `SCHED_SPORADIC` starts at its low priority,** and gets its first budget one period later.
- **`ChannelCreatePulsePool` kills the owning process with SIGKILL when the pool runs out,** unless the channel uses a
  custom `SIGEV_NONE` event. With the custom event, a full pool gives the sender `EAGAIN`.
- **A sealed shared-memory object refuses `ftruncate` with EPERM, even to its creator,** so the reader can trust its
  size.

## Timing results

`tests/tier0/Loop` runs a 1 kHz loop at `SCHED_FIFO` priority 50, pinned to CPU 0. It records each wake-up's lateness
into a 1 µs-bucket histogram on the stack. 5,000 samples, idle system:

| Target | Median | p99 | Max | Missed periods |
|---|---|---|---|---|
| **Raspberry Pi 4** (aarch64, Cortex-A72) | **3 µs** | **4 µs** | **7.1 µs** | **0** |
| QEMU/KVM guest (x86_64) | 133 µs | 141 µs | 208 µs | 0 |

The QEMU figure is the hypervisor's timer delivery, not the program.

For comparison, on the same Pi:
- nanoCLR's best (paced incremental GC) has a worst wake-up of 107–117 µs;
- Mono's best collector has a worst wake-up of 18.7 ms.

Other measurements on the Pi:
- **Ultrasonic sensor:** the poll loop samples the echo pin every 129–277 ns, at FIFO 50, against
  `ClockCycles` (54 MHz).
- **USB webcam** (320×240 at 15 fps): 100 of 100 frames, frame age 0.1 ms.

## The build: `netrt1.0` in QClr.Sdk

A Tier 0 project looks like any other:

```xml
<Project Sdk="QClr.Sdk/0.2.2-preview">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>netrt1.0</TargetFramework>
  </PropertyGroup>
</Project>
```

Or create one with `dotnet new qclr-rt`.

- **The pipeline:**
  1. Roslyn, with `NoStdLib`, against QClr.Rt.
  2. The analyzer.
  3. ILCompiler, once per architecture (`-O --targetos:linux --targetarch:x64|arm64 --systemmodule:QClr.Rt
     --directpinvoke:libc --map`).
  4. `qcc` links each one against `qclr_rt.c`.
  5. `dotnet run` deploys and runs the result over SSH.

  Both architectures build in about 2.4 s.
- **ILCompiler comes from nuget.org at exactly the vetted version.** Restore downloads
  `runtime.win-x64.Microsoft.DotNet.ILCompiler` or `runtime.linux-x64.Microsoft.DotNet.ILCompiler` 10.0.15 for the
  build host. Both were vetted: signatures, catalog hash, licence and advisories.
- **`netrt1.0` is its own target framework** (`netrt,Version=v1.0`), so a Tier 0 project can't accidentally reference
  a `net10.0` library.
  - Restore reports NU1201/NU1202, and a raw DLL reference is caught as QCLR1065.
  - Package assets are skipped. Tier 0 libraries ship their DLL and C shim in a `tier0/` folder that their build
    targets add, as `QClr.Usb` does.
- **Native C in the program:** `QClrNativeSource` items compile C with `qcc` into the executable, imported as
  `DllImport("name")`. QClr.Usb's libusbdi shim is linked this way.
- **Link errors become build errors with names.** An allocation that slips past the analyzer fails to link on
  `RhpNewFast`. The SDK turns that into QCLR1063, naming the method through ILCompiler's map file.
- **No SDP, no build:** QCLR1061 explains how to point the build at the SDP (`QClrQnxSdp`, `QNX_HOST`/`QNX_TARGET`,
  or `qnxsdp-env.sh`).

## Static analysis and the trusted base

The full write-up is [`StaticAnalysis.md`](StaticAnalysis.md). In brief:

**The claim is "reduce, not eliminate".** Native compilation isn't what threatens memory safety: ILCompiler's output
keeps C#'s bounds, type and null checks and `ref`-safety rules. What matters is which code is checked, which is
checked at run time, and which is trusted:

| | What | By |
|---|---|---|
| Checked at compile time | No pointers when `AllowUnsafeBlocks=false` | the C# compiler (CS0227) |
| | Span and `ref` lifetimes | C#'s ref-safety rules |
| | No heap, so no use-after-free or double free | QCLR2001–2004 |
| | No allocation reachable from code not marked `[Allocates]` | QCLR2010 |
| | Every piece of unchecked code carries a written justification | QCLR2011 |
| Checked at run time | Bounds, null, casts, overflow: fail fast | ILCompiler's output, QClr.Rt |
| Trusted | QClr.Rt's unsafe internals, the C shims, libc, libusbdi, the QNX kernel | review, tests, the inventory |

**The analyzer** ([`src/QClr.Analyzers`](../src/QClr.Analyzers)) is one Roslyn analyzer built against Roslyn 4.8, so
it loads in Visual Studio 2022, VS Code and the .NET 10 SDK. QClr.Sdk adds it to every `netrt1.0` project.
- Violations show as squiggles while typing, and fail the build before ILCompiler runs.
- Some violations (string concatenation, `lock`, `async`) fail only in Roslyn's emit phase, which the editor never
  runs, so without the analyzer they'd be invisible until build.

**The rules can't be silenced by the project.** In the spirit of Ferrocene's Safety Manual:
- QCLR2001–2011 are `NotConfigurable`, so `#pragma`, `<NoWarn>`, `.editorconfig` and suppressors are ignored.
- `[SuppressMessage]` still hides a result in Roslyn, so the SDK reads the compiler's SARIF log and turns each one
  into error QCLR1078.
- Turning the analyzer off is possible, but warns (QCLR1077) on every build.

**Unsafe code follows Ferrocene's Safety Manual, section 9 (draft),** with automated review in place of the second
senior engineer. That applies to QCLR's trusted libraries: QClr.Rt, QClr.Qnx.Mono and QClr.PiHw.Framebuffer.Mono.
- **Each file with unchecked code starts with a `SAFETY MODULE:` header** naming its one task, preconditions, tests
  and mitigations. [`tools/qclr_tcb.py --check`](../tools/qclr_tcb.py) enforces the headers and that the named tests
  exist.
- **Every `unsafe` site and native import carries a `SAFETY:` comment** (QCLR2011, an error in these libraries).
- **Writing those comments found real bugs:**
  - an unbounded GPIO pin number in a driver;
  - a negative histogram index;
  - a `memcpy` on spans that could overlap;
  - `Span(void*)` accepting a reference type;
  - `SharedMemory` trusting its size before the seal.

**The inventory today** (`qclr_tcb.py`):

| Project | C# lines | Unchecked C# | `unsafe` sites (with SAFETY) | Native imports | `[Allocates]` | C/asm lines |
|---|---|---|---|---|---|---|
| QClr.Rt | 2,067 | 966 | 37 (37) | 55 | 27 | 453 |
| QClr.Usb | 1,306 | 288 | 6 (6) | 14 | 14 | 616 |
| Webcam example | 200 | 0 | 0 | 0 | 2 | 0 |
| CameraFeed example (vision demo) | 682 | 0 | 0 | 0 | 3 | 0 |

The two applications contain **no unsafe code at all**: they set `AllowUnsafeBlocks=false`, so the compiler would
reject any. Every pointer they depend on is in QClr.Rt or QClr.Usb, where it's documented and tested.

## Debugging

ILCompiler's `-g` emits DWARF with C# line numbers and locals, so QNX's own GDB debugs Tier 0 C# at source level.
- **VS Code:** the QCLR extension hands `netrt1.0` launches to QNX's **QNX Toolkit** extension (`qnx.qnx-vscode`,
  debug type `qnx-gdb`). It uploads the program through the target's `qconn` and debugs with the SDP's
  `ntoaarch64-gdb`/`ntox86_64-gdb`.
  - Verified on QEMU and the Pi: breakpoints in `Program.cs` and in a library, the C# call stack and locals, and a
    normal exit.
- **Visual Studio 2022:** F5 runs Visual Studio's own MIEngine through **qclr-gdb**
  ([`src/QClr.Gdb`](../src/QClr.Gdb)), a small MI relay that fixes two incompatibilities:
  - QNX's GDB reports its thread group twice, which made MIEngine show an error dialog. The relay drops the
    duplicate.
  - QNX's synchronous target ignores `-exec-interrupt` while running. The relay answers it itself and sends Ctrl+Break
    to GDB's process group instead, so Break All works.

  Verified on QEMU and the Pi: breakpoints in C# and in `qclr_rt.c`, Break All, Continue and Stop.

## Built on Tier 0

- **USB video, `QClr.Usb`** ([`src/QClr.Usb`](../src/QClr.Usb)). QNX's Sensor Framework detected our webcam, but
  streaming needs a Screen server that our Pi image doesn't have. So we wrote UVC streaming directly over **libusbdi**.
  - **Isochronous transfers are always asynchronous,** so a small C shim (`qclr_usbdi.c`) owns the callback, the DMA
    pool and the URBs.
  - **The C# side** (UVC negotiation, frame reassembly, parsing) hands out frames as `ReadOnlySpan<byte>` in caller
    storage. There are no pointers in the public API, and no allocation after `Open`.
  - **libusbdi facts we measured:**
    - two URBs in flight work, four give bogus instant timeouts, and one leaves 70 ms gaps;
    - `usbd_free` after `usbd_disconnect` faults;
    - a callback that resubmits after instant failures loops on libusbdi's high-priority event thread and starves
      the system. The shim stops after 16 bad URBs in a row.
  - Published on nuget.org.
- **Webcam** (`ext/qclr-examples/usb/Webcam`): streams 320×240 at 15 fps and writes the last frame as a PPM.
- **Ultrasonic sensor** (`ext/qclr-examples/sensors/Ultrasonic`): maps the BCM2711's GPIO registers, then times the
  echo pulse against `ClockCycles` at FIFO 50. It agreed with a rough tape measurement to within about a centimetre
  (49.3 cm read for 50 cm).
- **OV5647 camera module driver** (`ext/qclr-examples/drivers/Ov5647`): powers the camera through the firmware
  mailbox, sets up the pins and the I2C bus, resets the sensor and reads its chip ID, then restores everything. A
  shell probe found the sensor first, but a damaged ribbon cable then stopped the camera answering, so the C# driver's
  chip-ID run awaits working hardware.
- **The vision demo's capture process, CameraFeed** (`ext/qclr-examples/vision`,
  [`docs/VisionExample.md`](VisionExample.md)):
  1. Streams the webcam at `SCHED_FIFO`.
  2. Publishes 224×224 RGB frames into a sealed shared-memory ring with a per-slot seqlock. Tier 0 never reads what
     the other side writes.
  3. Rings a pulse with one credit.
  4. Accepts results from Mono's classifier as pulses, matched to the client by the pid QNX reports, never by a pulse
     value.
  5. Optionally steers the PiCar-X's pan-tilt head toward red objects over I2C ("Bull Fight").

  Connecting and detaching happen in `[Allocates]` `Main`; the loop itself is allocation-free, checked by QCLR2010.
  A fuzzer in the classifier sends malformed and flooding pulses, and CameraFeed rejects them.

  **Measured on the Pi** (`tools/qclr_vision_test.py`):
  - **Frame age p99:** 160 µs alone, and 450–630 µs while Mono is forced to collect garbage constantly
    (`--gc-stress`).
  - **Why priority matters:** the same process at the default priority 10 instead of FIFO 14 had p99 1.5–1.8 ms and
    maxima of 16–33 ms.

## Tier rules

From ADR 0001, enforced by the API's defaults:
- **Tier 0 never blocks on a lower tier.** It sends pulses, or writes shared memory and pulses. Both managed tiers
  create channels that hold a sender until the reply, so a `MsgSend` from Tier 0 to Mono could wait out a GC. Tier 0
  doesn't do that.
- **Pulses go out at the receiver's priority, not Tier 0's.** Otherwise the receiving runtime and its GC would run at
  Tier 0's priority. `Pulses.Send` takes the priority explicitly.
- **Channels are fixed-priority by default,** so a low-priority client can't drag a Tier 0 thread down through QNX's
  priority inheritance.
- **`name_open` waits for the server, so it's for start-up only.**
- **Shared memory from another process is untrusted:** Tier 0 validates what it reads, and seals what it publishes.
- **A crashed or stalled lower tier can't affect Tier 0:** they're separate processes.

## Testing

| What | Tool | Result |
|---|---|---|
| Runtime: start-up, spans, statics, fail-fast reasons, link errors for allocation and boxing, generics, function pointers, P/Invoke | [`tools/qclr_tier0_test.py`](../tools/qclr_tier0_test.py) | 42/42 on QEMU and the Pi |
| QNX API: errno paths, pulses, deadlines, overrun skip, refused sleeps, stop signals | same | included above |
| Analyzer | `tests/QClr.Analyzers.Tests` | 217 test methods, plus SDK checks that a violation fails the build at the right line |
| SDK build and deploy | [`tools/qclr_sdk_test.py`](../tools/qclr_sdk_test.py) | Tier 0 build, deploy, analyzer and debug-option checks |
| USB video | [`tools/qclr_uvc_test.py`](../tools/qclr_uvc_test.py) | 9/9 on the Pi and QEMU |
| Vision pipeline | [`tools/qclr_vision_test.py`](../tools/qclr_vision_test.py) | 11/11 for the Tier 0 side; the Tier 2 cases are as above |
| Templates | [`tools/qclr_templates_test.py`](../tools/qclr_templates_test.py) | `qclr-rt` builds with no warnings and prints on the Pi |

## Known gaps

- **No measured comparison against the same loop in C** yet. The plan (task 0017 step 4) is lateness histograms for
  C and C# side by side, idle and under a managed-tier GC load, with a System Profiler trace. Until then, the claim is
  the numbers above, not "the same as C".
- **No interrupt threads or device-memory API** (`InterruptAttachThread`, `mmap_device_memory`) in QClr.Rt yet.
  Drivers use the raw libc imports.
- **No threads.** A Tier 0 program is one thread. Threads it creates through libc need their own alternate signal
  stack for a stack overflow to be reported.
- **No message server.** Tier 0 sends and receives pulses, but doesn't yet serve `MsgSend` from managed clients.
  The design (task 0025) is reviewed and waiting.
- **Custom system modules are undocumented** in .NET, so an ILCompiler upgrade could change the contract. The version
  is pinned, and the test matrix is the canary.
- **x64 and arm64 report `int.MinValue / -1` differently** (exit 67 against 66), because x64 traps it as divide.

## What's next

- The C-versus-C# timing comparison.
- **Message passing as a server** (task 0025), and the loop-lateness trace (task 0028): per-period lateness recorded
  into shared memory and drawn in VS Code next to the managed tiers' GC pauses, so a judge can see that a GC pause
  never moves a Tier 0 deadline.
- **Interrupt threads, device memory, a CPU-time watchdog, and an init-time arena with `Seal()`.**
- **ADR 0001's same-process variant:** `[RealTime]` methods compiled by ILCompiler into nanoCLR, on their own QNX
  thread.

## References

### Papers and standards

- Henties, T. et al. (2009). Java for safety-critical applications. Safety-Critical Java (JSR-302): missions with an
  initialization phase that may allocate, and a mission mode that may not.
- *PERC Pico* in avionics (JTRES 2009): hard-realtime Java with no GC, checked by a static verifier, and its users'
  complaints about undiagnosable verifier errors.
- Lockheed Martin. *Joint Strike Fighter Air Vehicle C++ Coding Standards* (2005), rule 206: no allocation after
  initialization.
- MISRA C:2012, rule 21.3: no standard-library heap.
- Ferrocene. *Safety Manual*, section 9, "Handling Unsafety" (draft), and constraint `RUSTC_CSTR_0100_UNSAFETY`.
- Duffy, J. (2016). *The Error Model* (Midori). The "abandonment" model of failing fast.

### Code and other sources

- dotnet/runtime `release/10.0` (MIT): `src/coreclr/nativeaot` (`StartupCodeHelpers.cs`, `Test.CoreLib`,
  `Runtime.Base`) and `src/coreclr/tools/aot/ILCompiler*` (`ILScanner.cs`, `JitHelper.cs`,
  `PreinitializationManager.cs`). These are the record of what ILCompiler expects of a system module. The stack probe
  follows `MiscStubs.S`.
- `runtime.win-x64.Microsoft.DotNet.ILCompiler` and `runtime.linux-x64.Microsoft.DotNet.ILCompiler` 10.0.15
  (nuget.org, MIT).
- bflat (`bflattened/bflat`, AGPL source): read to learn what ILCompiler needs. No bflat or zerolib code is in QCLR.
- QNX SDP 8.0 documentation: `TimerTimeout`, `TIMER_TOLERANCE`, `procmgr_ability`, `SchedSet`, `SCHED_SPORADIC`,
  `ChannelCreate`, `ChannelCreatePulsePool`, `MsgSendPulse`, `MsgReceivePulse`, `ConnectClientInfo`, `shm_ctl`,
  `trace_logi`, and libusbdi (`usbd_connect`, `usbd_io`, isochronous transfers).
- QCLR's own records, all in `docs/internal/agent/`:
  - ADR 0001 (tiers and their rules) and ADR 0006 (unsafe code);
  - task specs 0017 (the runtime), 0018–0019 (debugging), 0020 (the analyzer), 0022 (USB video), 0023 (the hybrid
    vision demo), 0025 (messages and unsafe code) and 0031 (stop signals).
