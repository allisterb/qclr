# Tier 2: .NET 10 on QNX with Mono

QCLR's Tier 2 (`net10.0`) runs ordinary .NET 10 programs and NuGet packages on QNX OS 8.0, on x86_64 and aarch64. It
uses Mono, from dotnet/runtime v10.0.15, ported to QNX. This document covers:
- why we chose Mono;
- what the port changed;
- where QNX differs from Linux in ways that mattered;
- how Mono's two garbage collectors behave on QNX, measured against QCLR's realtime nanoCLR tier;
- how the port was tested;
- what a C# program can do with it today.

**In short:**
- **What it runs:** .NET 10 console programs with Mono's JIT or interpreter. Sockets, pipes, processes, threads,
  file I/O, compression and OpenSSL-backed cryptography all work.
- **How small the fork is:** 15 commits on top of `v10.0.15`, 42 files, +1,260/−90 lines
  ([allisterb/runtime](https://github.com/allisterb/runtime), branch `qclr`). The largest single piece is a QNX socket
  event engine.
- **How it was tested:** 32 library test suites, about 248,000 tests per cell (each suite × GC × JIT/interpreter
  combination), run on QEMU and on a real Raspberry Pi 4. Every failure is one that also happens on Microsoft's
  CoreCLR, or one of a short list of known QNX gaps.
- **What it's for:** compatibility and throughput, not latency. Mono's collectors stop the world for milliseconds:
  18.7 ms at best on the Pi, in our worst-case probe. nanoCLR's paced collector keeps the same probe under 0.12 ms.
  So QCLR puts vision, inference and data in Tier 2, and puts deadlines in Tier 0 or Tier 1, connected by QNX
  message passing.
- **How to get it:** it's published as `QClr.Runtime.Mono.Qnx` on nuget.org. QClr.Sdk downloads it for any
  `net10.0` project and `dotnet run` deploys it.

## Contents

1. [Why Mono](#why-mono)
2. [What ships](#what-ships)
3. [The port](#the-port)
4. [Where QNX differs, and what it cost](#where-qnx-differs-and-what-it-cost)
5. [Garbage collection: SGen and Boehm on QNX](#garbage-collection-sgen-and-boehm-on-qnx)
6. [Testing](#testing)
7. [QNX features from C#](#qnx-features-from-c)
8. [Native libraries and AI inference](#native-libraries-and-ai-inference)
9. [Tooling: deploy, debug, trace](#tooling-deploy-debug-trace)
10. [Known gaps](#known-gaps)
11. [What's next](#whats-next)
12. [References](#references)

## Why Mono

We looked at four ways to run full .NET on QNX (ADR 0001, "Related work", November 2026):

| Option | Estimate (one engineer) | Why it was or wasn't chosen |
|---|---|---|
| CoreCLR with its JIT | 10–16 weeks | The 2020 attempt (dotnet/runtime#33374) never reached hello world. The PAL, libunwind and the GC's OS layer all need QNX work |
| NativeAOT runtime and class library | 4–8 weeks | The best long-term option, but too big for the hackathon. It would also bring CoreCLR's stop-the-world GC, so it doesn't replace QCLR's realtime tiers |
| Classic Mono 6.14 (now maintained for Wine) | 1–2 weeks to hello world | Stops at .NET Framework 4.x and .NET Standard 2.1, and nothing else reuses the work |
| **`src/mono` from dotnet/runtime, pinned to .NET 10** | 1.5–2.5 weeks to hello world (estimate) | Runs the full .NET 10 class library. Its `System.Native` work is also what a later NativeAOT port needs |

Two precedents made the Mono estimate believable:
- **MonoBerry** ported Mono 3.2.4 to QNX 6 for BlackBerry 10 in 7 commits and 248 added lines. It ran on Boehm,
  because "SGen still crashed".
- **Wilderness Labs' Meadow** runs a fork of `src/mono` on NuttX. About half of its 43 commits add things QNX already
  has: mmap, dlopen, nested signals and an alternate signal stack.

**The catch:** Mono is being removed from dotnet/runtime for .NET 12 (dotnet/runtime#134397). QCLR therefore owns a
frozen fork, supported as long as .NET 10 is (an LTS release, to about November 2028). We accepted that for a
compatibility tier, and plan NativeAOT as the long-term path ([What's next](#whats-next)).

**The result:** hello world came in far below the estimate. A `net10.0` console program ran on the QEMU guest within
about half a day of starting. It used console output, 112 SGen collections over 438 MiB allocated, a second thread,
generics, LINQ and file I/O, under both the JIT and the interpreter. QNX is close enough to Linux and the BSDs that
the gaps were small and local. The real cost was breadth: behaviour under load, sockets, crypto, aarch64, and running
the test suites.

## What ships

`QClr.Runtime.Mono.Qnx` on nuget.org holds, for each of x86_64 and aarch64:
- **`mono-sgen`**, built from the fork with the SDP's GCC (Release, SGen).
- **The managed side,** from Microsoft's signed 10.0.15 runtime packs. We vetted each pack's signatures, its catalog
  hash and its licence:
  - Mono's `System.Private.CoreLib` from `Microsoft.NETCore.App.Runtime.Mono.android-x64`/`-arm64`. Microsoft stopped
    publishing Mono Linux packs after 9.0 preview 7, so the Android build is the closest one.
  - The class libraries from `Microsoft.NETCore.App.Runtime.linux-x64`. They are runtime-neutral IL, and Mono ignores
    their ReadyToRun code, so the same files serve aarch64.
- **QNX builds of the native shims:** `libSystem.Native`, `libSystem.IO.Compression.Native` and
  `libSystem.Security.Cryptography.Native.OpenSsl`. The OpenSSL shim links the target's OpenSSL 3.

The package contains no QNX libraries. Its packer, [`tools/qclr_runtime_pack.py`](../tools/qclr_runtime_pack.py):
- builds only from committed sources;
- refuses any file whose name or content matches a file in the SDP's `target/` tree;
- builds with `-ffile-prefix-map`, so no local path is compiled in;
- codepoint-scans everything it packs.

A program never references the package directly. QClr.Sdk picks the version that matches the SDK, and `dotnet run`
uploads it to the target once (about 55 MB).

## The port

Build tooling: [`tools/mono_qnx_build.py`](../tools/mono_qnx_build.py) drives dotnet/runtime's CMake with the SDP's
`ntox86_64-gcc` or `ntoaarch64-gcc`. We didn't use `qcc`, because CMake reports it as compiler `QCC`, which
dotnet/runtime's CMake doesn't treat as GCC. `--gc boehm` builds the Boehm variant, and `--component native` builds
the native shims.

| Area | Files | What changed |
|---|---|---|
| Build plumbing | `eng/native/configureplatform.cmake`, `src/mono/CMakeLists.txt`, `config.h.in`, `src/native/libs/configure.cmake` | A `qnx` host and target; `_QNX_SOURCE`; `HOST_QNX`/`TARGET_QNX`; QNX in the POSIX source lists; `libsocket`; answers for two configure checks that can't run when cross-compiling; and presets for functions QNX keeps in `libsocket` rather than libc (`getaddrinfo`, `gethostbyname`), which the debugger agent needs |
| Threads and signals | `mono-threads-qnx.c` (new, 38 lines), `mono-sigcontext.h`, `mono-context.c`, `minipal/thread.h` | Stack bounds from `__tls()->__stackaddr`/`__stacksize`, since QNX has no `pthread_getattr_np`. Register access through QNX's `uc_mcontext.cpu`: x86_64 `gpr`, and on aarch64 `gpr[0..30]`, SP in `gpr[31]`, PC in `elr`, `q0..q31` in `fpu.reg`. The thread id |
| Suspend | build flags | `GC_SUSPEND=coop` with `SA_RESTART=0` (see below) |
| Waits | `mono-time.h`, `w32handle.c`, `os-event-unix.c`, `monitor.c`, `mono-threads.c`, `lifo-semaphore.c`, `pal_threading.c` | Deadline-based re-waits after spurious wakeups (see below) |
| Sockets and pipes | `pal_networking.c` (+593 lines), `pal_io_common.h` | A QNX socket event engine over `ionotify` and pulses (see below) |
| Thread priorities | `threads.c` | `ThreadPriority` mapped around the process's priority |
| Boehm GC | `boehm-gc.c` (+207), `bdwgc-qnx.c`, `gc.c`, `object.c`, `metadata/CMakeLists.txt` | Builds Unity's bdwgc into Mono, adds an incremental mode, and fixes gaps in Mono's Boehm glue (see below) |
| libc differences | `mono-dl.c`, `mono-error.c`, `pal_error_common.h`, `pal_memory.c`, `pal_io.c`, `pal_mount.c` | See the list below |
| JIT | `method-to-ir.c` | A crash in generic code with a missing field, found by Mono's IL tests |
| Crypto | `System.Security.Cryptography.Native/CMakeLists.txt` | Links the SDP's OpenSSL 3 directly, with no RPATH |

Some differences are in QNX's libc, each found by a failing test:
- **`[DllImport("libc")]` failed.** Mono maps `libc` to `libc.so`, but QNX 8 has only `libc.so.6` (`mono-dl.c`).
- **QNX's `printf` crashes on a NULL `%s`,** where glibc prints `(null)` (`mono-error.c`).
- **`strerror_r` leaves the buffer unwritten on `EINVAL`.**
- **Once a process's heap is populated, `malloc(SIZE_MAX)` returns a real pointer.** A fresh process gets `ENOMEM`,
  so this only shows up in a long-running process; we confirmed it with an `LD_PRELOAD` logger. Interop's tests for
  huge allocations caught it (`pal_memory.c`).
- **The target libc exports only plain names** (`stat`, `mmap`), not the `*64` variants. `makedev` takes three
  arguments, and `limits.h` undefines `IOV_MAX`.
- **The main thread's stack is 512 KB by default.** Deep recursion tests crashed, so `mono-sgen` carries an
  8 MB stack size in its ELF notes (`QNT_STACK`).

## Where QNX differs, and what it cost

These are the behaviours that took the most work. Each was measured with a small C test on the target before we
changed anything.

### No `SA_RESTART`, so cooperative suspend

Mono's signal-based thread suspension installs its handlers with `SA_RESTART`. QNX doesn't support the flag, so any
system call a suspend signal interrupts fails with `EINTR`. Mono's **cooperative suspend** sends no suspend signals:
threads stop themselves at safe points. It's mature (it's the default on watchOS, and what Meadow uses), so the port
builds with `GC_SUSPEND=coop`. SGen uses it. Boehm still stops threads with signals, which led to the next problem.

### Timed waits that return "success" on a signal

QNX's `pthread_cond_timedwait` returns `EOK` when a signal interrupts it. The QNX 8 libc reference says "Success, or
the call was interrupted by a signal". Under Boehm, every collection therefore woke every timed wait in the process.
Loops that then re-checked elapsed time in whole milliseconds (`mono_msec_ticks`, managed `Environment.TickCount`)
could decide the timeout had passed up to 1 ms early.

[`tools/mono_eintr.py`](../tools/mono_eintr.py) measured it. In 20 s on Boehm, `Thread.Sleep`, `WaitHandle.WaitOne`
and `Monitor.Wait` each returned early 4–5 times, by up to 0.71 ms. We fixed it in two places:
- **`pal_threading.c`:** the low-level monitor behind `Thread.Sleep` and `WaitOne` keeps a signal count, and waits
  again for the same absolute deadline after a wakeup that no signal caused. Managed CoreLib is Microsoft's and
  unchanged.
- **Mono's own wait loops** use new `mono_wait_deadline`/`mono_wait_remaining_ms` helpers. That covers
  `Monitor.Wait`, `Thread.Join`, contended `Monitor.TryEnter`, interruptible sleep, and the thread pool's idle wait.
  The idle wait used to restart its full timeout after every wakeup.

Review caught one trap: `monitor.c` recomputed the deadline on every retry, so a busy lock could postpone a
`TryEnter` timeout forever.

After the fix, a 60 s run had about 14,000 timeouts per wait type, 5,289 contended `TryEnter` timeouts and 5,068
collections, with none early and none stuck. Boehm's minimum wake-up lateness went from about −0.9 ms to +31–72 µs.

### Sockets: an event engine on `ionotify`

.NET's socket engine needs an epoll- or kqueue-style port. QNX gives applications neither (the SDP's `sys/event.h`
belongs to the network stack's kernel side), so the first `Socket` aborted in `SocketAsyncEngine`. `PipeStream`,
which reads through the same engine, failed too.

The port (`pal_networking.c`, `#elif defined(__QNXNTO__)`) arms each socket or pipe with
`ionotify(_NOTIFY_ACTION_EDGEARM)`. Each arm uses a secure pulse event (`MsgRegisterEvent` against the fd itself, so
only that fd's resource manager can deliver it), sent to a private `_NTO_CHF_FIXED_PRIORITY` channel. The engine
thread blocks in `MsgReceivePulse`.

`ionotify`'s exact semantics aren't fully documented, so we measured them on io-sock and the pipe manager, and each
rule below cost a failure first:
- **EDGEARM reports conditions that changed since the previous EDGEARM, and arms only the unmet ones.** So arming
  loops until it reports none.
- **A `poll()` on the fd cancels the arm,** though the next EDGEARM still reports what changed meanwhile. .NET's
  `TryCompleteConnect` polls, so registered fds are re-armed after every poll.
- **`_NOTIFY_ACTION_POLL` consumes the change,** so it must never touch a registered fd. A "level check" with it made
  every connect stall.
- **An `ionotify`, `listen()` or `setsockopt()` interrupted by a signal can lose its effect.** Arming and socket set-up
  run with signals blocked. `connect` runs non-blocking with signals blocked, and waits in `poll`.
- **Managed code never unregisters a socket; it closes it.** A stale registration consumed the next socket's connect
  edge on the reused fd. So `SystemNative_Close` drops the registration first, and pulse values carry a generation, so
  stale pulses are dropped.
- **`SIGEV_PULSE_PRIO_INHERIT` drops the receiving thread to the process's initial priority,** hence the
  fixed-priority channel.
- **All sockets share one inode in `fstat`.**

`mono_eintr.py` exercises it with 13 checks running together for 60 s: sync and async sockets and pipes, ping-pong,
process exit and all the waits, under GC churn. All passed on SGen and Boehm, with about 30,000 socket round trips
per run. One open issue remains: one Boehm run in ten saw a 5 s async pipe-read stall under full load.

### Thread priorities that starved the network stack

Mono spreads `ThreadPriority` linearly over the scheduling policy's priority range. On Linux's `SCHED_OTHER` that
range is 0..0, so the levels do nothing. On QNX it's 1..255, so `Normal` became about 128 and `Highest` 255, above
io-sock (21) and the pipe manager (10). One busy `Normal` thread caused 5 s connect stalls.

Now `Normal` is the priority of the thread that started the runtime, and the other levels are −2, −1, +1 and +2 from
it, as on Windows. With QNX's default of 10, that gives 8–12. Programs that need a realtime priority set it
explicitly with `QClr.Qnx.Scheduling` ([QNX features from C#](#qnx-features-from-c)).

## Garbage collection: SGen and Boehm on QNX

### The collectors

- **SGen**, Mono's default, is generational: a copying nursery (4 MB by default) and a mark-sweep old generation,
  optionally concurrent. Every nursery collection copies the survivors with the world stopped. The published runtime
  uses SGen.
- **Boehm.** dotnet/runtime keeps only Mono's glue for it (`boehm-gc.c`). The collector itself (bdwgc) is no longer in
  the tree, so there was no way to build it. We used **Unity's fork of bdwgc**
  ([allisterb/bdwgc](https://github.com/allisterb/bdwgc), from `Unity-Technologies/bdwgc`):
  - It already supports QNX x86_64 and arm64, and it's the collector behind Unity's incremental GC.
  - It's built into Mono with compiler atomics, so the GPL parts of `libatomic_ops` aren't used.
  - It needed one QNX hook that Unity's port declares but doesn't define: the stack bottom (`bdwgc-qnx.c`).
  - We added an incremental mode, `MONO_GC_PARAMS=incremental[=<slice µs>]`, written from bdwgc's public API rather
    than copied from Unity's Mono: write barriers call `GC_dirty_inner` after each store. The JIT emits no barriers
    for a non-moving GC, so incremental mode requires the interpreter, and the runtime refuses other combinations.

**Gaps in Mono's Boehm glue,** found and fixed:
- **Interpreter frames were never scanned,** so `--interpreter` with Boehm could free live objects.
- **Fixed allocations (`mono_gc_alloc_fixed`)** would have been missed by incremental mode. They're now `malloc`ed and
  registered as roots.
- **Roots are pushed eagerly** (`GC_push_all_eager`). A queued range could overflow bdwgc's mark stack, which aborts,
  or be read after it was freed. Under the library tests, this showed up as "Unexpected mark stack overflow".
- **Other threads' handle stacks and interpreter frames** are walked only with the world stopped.
- **The finalizer table** was used before `mono_gc_init` created it. Every Boehm run printed an assertion.
- **`WaitForPendingFinalizers`** returned before the finalizers had run.
- **Strings weren't zeroed.** `mono_gc_alloc_string` used `GC_MALLOC_ATOMIC`, which doesn't clear memory, so string
  hashing and `SearchValues` failed on Boehm.
- **`GC.GetTotalAllocatedBytes` and `GCMemoryInfo`** are now filled in from bdwgc.

Every probe run below ends with an **integrity check**. Every cache entry must sit in its own key's slot, carry its
key's tag at both ends of its value, and agree with the list and the live count. So a freed-and-reused object fails
the run. Every run passed.

### Method

[`tools/mono_gcbench.py`](../tools/mono_gcbench.py) runs [`tests/monogc/MonoGcStress.cs`](../tests/monogc/MonoGcStress.cs),
a .NET port of the probe used for nanoCLR:
- **The workload:** a linked cache of 140,000 entries ("probe40", about 40 MiB live). Each entry lives for about
  140,000 operations, so most of each nursery survives. This is the worst case for a generational collector.
- **What's measured:** a high-priority timer thread sleeps 1 ms at a time and records how late it wakes. SGen's GC
  log, or our Boehm glue's `GC_BOEHM_STW` lines, gives each stop-the-world pause from suspend to restart.
- **Settings:** Release builds (`-O3`) and single 30 s runs. Tails vary by up to about 40% between runs, so treat
  single figures as indicative.
- **Floor:** Mono's `Thread.Sleep` uses QNX's tick-based timers, so the median lateness floor is the 1 ms tick.

### Results on QEMU (x86_64, 2 vCPUs)

These are after the priority fix. Lateness is the timer thread's.

| Setting | Lateness median / p99 / max (ms) | Stop-the-world pauses (ms) | Throughput (ops) |
|---|---|---|---|
| SGen default (concurrent) | 4.3 / 14.8 / 15.6 | minor 8.0 median, major 17.5 | 92M |
| SGen `major=marksweep` (serial) | 1.9 / 13.0 / 15.2 | minor 5.2, major 13.9 | 119M |
| SGen `mode=balanced` | 7.6 / 29.2 / 30.7 | minor 19.6, major 28.5 | 126M |
| SGen `mode=pause:5` | 2.0 / 5.1 / 8.1 | minor 3.1, major 9.6 | 42M |
| Boehm stop-the-world, JIT | 2.9 / 6.7 / 7.0 | 6.2 median, 12.8 max | 214M |
| Boehm stop-the-world, interpreter | 1.0 / 4.4 / 7.1 | 5.9 median, 12.3 max | 132M |
| Boehm incremental (500 µs slices), interpreter | 1.0 / 10.5 / 11.2 | slices 0.55, final pauses to 14.4 | 47M |
| *nanoCLR, paced incremental (Tier 1), same probe* | *0.04 / 0.09–0.10 / 0.16–0.47* | *short incremental slices; its stop-the-world collector pauses about 24 ms* | *about 20M* |

### Results on the Raspberry Pi 4 (aarch64, 4 × Cortex-A72)

| Setting | Lateness median / p99 / max | Longest pauses | Ops |
|---|---|---|---|
| SGen default, JIT | 1.0 / 31.1 / 31.5 ms | minor median 23.6, p99 60.7 ms | 22.1M |
| SGen `major=marksweep` | 1.0 / 23.1 / 24.2 ms | minor 23.7, p99 52.7 ms | 22.5M |
| SGen `mode=pause:5` | 3.2 / 16.0 / 19.4 ms | minor 8.0, p99 18.3 ms | 12.6M |
| Boehm stop-the-world, JIT | 7.2 / 18.4 / 18.7 ms | median 18.9, max 24.0 ms | 42.2M |
| Boehm stop-the-world, interpreter | 1.0 / 20.0 / 20.2 ms | median 19.1, max 22.4 ms | 31.2M |
| Boehm incremental (500 µs), interpreter | 1.0 / 31.9 / 34.7 ms | final rescans to 45.6 ms | 15.1M |
| *nanoCLR stop-the-world* | *51 µs / 64–66 / 66–73 ms* | *65 ms median* | *6.2M* |
| ***nanoCLR paced incremental*** | ***51 µs / 102–111 / 107–117 µs*** | ***11 µs; slices ≤ 0.74 ms*** | ***5.5M*** |

### What the numbers show

1. **SGen's pauses are nursery copies.** In this probe almost all of each 4 MB nursery survives, so every minor
   collection copies about 4 MB with the world stopped, and the pause scales with the nursery: 3.1 ms at
   `pause:5`'s smaller size, 8 ms at the default, 33 ms at 64 MB. Concurrent marking only shortens major collections,
   and its final pause is still 12–17 ms. At default settings the world was stopped for about 19 of the 30 seconds.
2. **Plain stop-the-world Boehm matched SGen's best tail at 3–4.5× its throughput.** Boehm copies nothing: it marks
   the live set and sweeps lazily.
3. **Incremental Boehm, Unity's model, was worse here at every budget.** The slices honoured their budget, but every
   cycle ended with a stop-the-world rescan of all dirty pages, 11–15 ms on QEMU, because this workload dirties
   nearly all of them. That's the classic weakness of incremental-update collectors. nanoCLR's snapshot-at-the-beginning
   (Yuasa) barrier avoids it, because a snapshot collector never rescans the heap at the end of a cycle.
4. **Even Mono's best case doesn't reach nanoCLR.** With objects that die young (a 1.4 MB live set), SGen's minor
   pauses fall under 2 ms and its worst wake-up is about 3 ms. nanoCLR's paced collector stays under 0.5 ms on QEMU,
   and 0.12 ms on the Pi, with objects that don't die young. On the Pi that's about 160× below Mono's best maximum.
5. **Throughput is Mono's advantage.** It does 4–11× nanoCLR's operations on the same probe. Even Mono's interpreter
   is much faster than nanoCLR's.
6. **On the Pi every pause is 2.5–3× longer than on QEMU,** and throughput 3.5–5× lower. The tier split holds on the
   hardware the demo uses.

**Prior work** points the same way. Goh, Lee, Kaakani and Rachlin (ISORC 2006) made Mono 0.25's Boehm collector
schedulable: Yuasa snapshot barriers on `stind.ref`, `stfld`, `stsfld` and `stelem.ref`, with every phase
incremental. That cut worst-case pauses from 3.7–10 ms to about 1 ms. Their design needs barriers the JIT doesn't
emit today, and a Mono fork that upstream is removing. So QCLR put that design into nanoCLR instead (Tier 1), and
kept Mono for compatibility.

**What this means for Tier 2 users:**
- **Allocation-free loops don't pay.** A loop that doesn't allocate never triggers a collection
  ([`docs/Determinism.md`](Determinism.md) measured 0 collections over a 300-frame inference loop).
- **Code with a soft deadline of about 5–10 ms** suits Tier 2, preferably allocation-free.
- **Anything tighter** belongs in Tier 0 or Tier 1, connected to Tier 2 by message passing.
- **SGen settings to document:** `major=marksweep`, a small nursery, or `mode=pause:N` when the tail matters more
  than throughput.

## Testing

Mono's own tests were written for Mono's old C# compiler and class libraries. So every QNX result is compared against
the same test assemblies run under Microsoft's **CoreCLR** on Windows. A failure counts against the port only if
CoreCLR passes the same test.

| Layer | Tool | Scope | Result on QNX |
|---|---|---|---|
| JIT and interpreter regression tests (`src/mono/mono/mini/*.cs`) | [`tools/mono_regression.py`](../tools/mono_regression.py) | 16–19 files; JIT under every optimisation set, interpreter under every option set, and each file as a program | Every remaining failure also fails on CoreCLR, except one JIT-only `OverflowException` (`objects`, `test_0_regress_11058`) not yet checked on Linux Mono. SGen and Boehm identical in every cell |
| IL tests | the same tool, with Microsoft's ilasm 10.0.15 | `generics` 79/79, `iltests` 131/131 plus 1,040 interpreter runs, `unaligned` 9/9 | All pass on both GCs. `generics` covers generic sharing, variance and generic virtual methods |
| Legacy runtime tests (`mono/tests`) | [`tools/mono_tests.py`](../tools/mono_tests.py) | 91 curated files | 64 pass, 27 fail on CoreCLR too, 0 QNX-only, in all four GC × JIT/interpreter cells |
| .NET library tests (xunit) | [`tools/mono_libtests.py`](../tools/mono_libtests.py) | 32 suites, including Linq, Collections.Immutable, Channels, Vectors, Threading, Tasks, Timers, PLINQ, Reflection, Runtime.Loader, Console, Regex, Compression, Brotli, ZipFile, Tar and InteropServices: about 248,000 tests per cell | **0 unexplained QNX-only failures.** On the Pi, 92 of 128 cells pass cleanly, 24 fail only tests that also fail on CoreCLR, and 12 fail only known QNX gaps |
| Waits, sockets, pipes and processes under GC load | [`tools/mono_eintr.py`](../tools/mono_eintr.py) | 13 checks, 60 s | Pass on SGen and Boehm |
| Debugger | [`tools/mono_debug_test.py`](../tools/mono_debug_test.py) | Breakpoints, stack, locals, stepping, a second thread's breakpoint, exit code | 8/8: SGen/Boehm × JIT/interpreter, on the Pi and on QEMU |

**aarch64 and real hardware.** The aarch64 build adds only a QNX branch in the arm64 sections of `mono-sigcontext.h`
and `mono-context.c`. A C probe checked the register mapping: in a SIGSEGV handler, the registers and the full 128-bit
SIMD registers held the values at the fault. The JIT's user-mode cache maintenance (`dc civac`/`ic ivau`) works on
QNX, so generated code needs no `msync` fallback.

On the Pi 4:
- All 76 regression rows were identical to the emulated aarch64 baseline.
- The library tests (about 6 hours) matched QEMU's in every cell: result, failure count and test count.

**Test data:** the Compression and Tar suites' test data packages failed QCLR's NuGet signature policy, so
`mono_libtests.py` fetches the same files from the dotnet/runtime-assets source at a pinned commit, and serves them
from a RAM disk on the guest.

## QNX features from C#

Tier 2 programs reach QNX's own features through **`QClr.Qnx`**, the same library nanoCLR uses (Mono build:
`src/QClr.Qnx.Mono`, published on nuget.org):
- **Message passing:**
  - `Channel.Create`/`Start` (`name_attach` plus a receive thread);
  - `Connection.Open`/`Attach`/`Send`/`SendPulse`;
  - reply and error.

  The Mono build calls the kernel through `DllImport("libc")` directly. The channel's managed thread is the receive
  thread, so a handler runs at exactly the sender's priority: QNX's priority inheritance carries through into C#.

  On the Pi, a pulse reaches a C# handler in about 8 µs, and a C → C# → C message round trip takes about 13 µs. That's
  3–4× faster than the same calls on nanoCLR. A round trip between a Mono program and a nanoCLR program takes about
  44 µs.
- **Scheduling** (`Scheduling.Set`, `SetSporadic`, `Pin`): `SCHED_FIFO`, `SCHED_RR` and `SCHED_SPORADIC` with a
  budget and replenishment period, and CPU pinning via `ThreadCtl(_NTO_TCTL_RUNMASK)`.
- **Devices:** `I2cDevice` (QNX's I2C resource manager, through `devctl`) and `GpioPin`. These drive the PiCar-X's
  Robot HAT from C# (`QClr.PiHw.RobotHat`).
- **The display:** `QClr.PiHw.Framebuffer` maps the Pi's firmware framebuffer through QNX typed memory
  (`posix_typed_mem_open`). The vision demo's Classifier draws its results on the Pi's screen this way.

**The vision demo** ([`ext/qclr-examples/vision`](https://github.com/allisterb/qclr-examples/tree/master/vision), [`docs/VisionExample.md`](VisionExample.md))
shows the intended architecture:
- **CameraFeed** is a Tier 0 process at `SCHED_FIFO`. It streams a USB webcam over libusbdi into a shared-memory ring,
  and announces each frame with a pulse.
- **Classifier** is this tier. It opens the ring with `shm_open`, runs MobileNet v2 on each frame through ONNX Runtime
  (Microsoft's managed binding over QNX's own ORT build), and answers with a result pulse.

If the Mono process stalls in a collection, the realtime process's loop is unaffected. `--gc-stress` makes Classifier
allocate on purpose, to show exactly that.

## Native libraries and AI inference

NuGet's runtime-identifier graph has no QNX, and Linux `.so` files don't load on QNX. So a package's native assets
can't come from NuGet. QCLR's answer has two parts:
- **`QClrNativeLibrary` items** in the project select a library by target architecture. qclr-run checks each file's
  ELF type and machine, warns about Linux builds (`ld-linux` or `GLIBC_*` dependencies) and absolute `DT_RPATH`s,
  names each file by its `DT_SONAME`, and uploads it to `<app>/native`. That folder goes first on `LD_LIBRARY_PATH`.
- **Or the target provides the library**, from QNX's own package repository (`repo.oss.qnx.com`), and the project
  points at it with a `QClrRunEnvironment` item.

We measured QNX's loader first:
- `$ORIGIN` isn't expanded.
- Neither a library's own folder nor the current folder is searched.
- `DT_RPATH` comes before `LD_LIBRARY_PATH`, and `DT_RUNPATH` after it.
- When a `dlopen`ed library's dependencies are missing, the loader can kill the process ("Could not clean up dynamic
  TLS memory") rather than return an error.

Mono's `DllImport("x")` never tries versioned names, so a library whose soname is `libx.so.1` needs
`TargetName="libx.so"`.

**ONNX Runtime.** Microsoft's managed binding (`Microsoft.ML.OnnxRuntime.Managed` 1.24.3), over QNX's own ORT 1.24.4
build, runs MobileNet v2 on the Pi:
- the output matches the model zoo's reference within 8e-6;
- a run takes 117.9 / 71.2 / 54.7 ms median on 1 / 2 / 4 threads.

ORT pulls in 93 libraries (about 30 MB) from QNX's repository, each verified against QNX's signing key by
[`tools/ort_qnx_stage.py`](../tools/ort_qnx_stage.py).

**TensorFlow Lite: `QClr.TFLite`.** A C# library over QNX's `tflite-runtime` C API, with the XNNPACK delegate. It
manages models and interpreters with `SafeHandle`s, routes TFLite's error reporter through `vsnprintf`, and keeps its
copy and invoke paths allocation-free: 0 bytes over 1,000 iterations under SGen. It's published on nuget.org, with
[`tools/tflite_qnx_stage.py`](../tools/tflite_qnx_stage.py) as an optional installer.

**C# against Python.** [`docs/Determinism.md`](Determinism.md) compares C# on this tier with Python, on the same Pi,
through the same TFLite library, following QNX's MobileNet codelab and the method of QNX and Hailo's white paper:
- **Average speed:** Python is slightly faster on average (51.8 against 59.2 ms per frame), because Pillow's resize
  beats ours. Inference itself costs the same.
- **Consistency:** C#'s frame times are **1.6–2.3× more consistent** (frame σ 75 against 160 µs), provided its loop
  doesn't allocate.
- **Start-up:** C# gets its first result **1.7–1.8× sooner**.
- **The cost of allocating:** an allocating C# loop is about 5× less consistent than Python's, because about one
  frame in 12 takes a GC pause. That's the property QCLR's static analysis can enforce.

## Tooling: deploy, debug, trace

- **Deploy and run.** `dotnet run` builds the program and then:
  - uploads the runtime once, and the program each time, over SSH ([`src/QClr.Run`](../src/QClr.Run), qclr-run, using
    SSH.NET with pinned host keys);
  - starts `mono-sgen` on the target and streams its output back.
  - A per-target lock stops two runs from colliding.
- **Debugging.**
  - Mono's soft debugger agent needed one fix to work on QNX: it aborted at start-up, because `config.h` lacked
    `HAVE_GETADDRINFO`. QNX keeps it in `libsocket`, and the configure check links only libc.
  - QCLR's own DAP adapter ([`src/QClr.Debug`](../src/QClr.Debug), over Mono.Debugging.Soft from a fork of
    debugger-libs) talks to the agent through an SSH tunnel. The agent listens only on the target's loopback.
  - The QCLR VS Code extension gives F5 debugging with breakpoints, stepping, locals and exceptions.
- **GC traces.** Mono has no `GcPolicy` like nanoCLR's, so Tier 2 gets a trace instead. With `"trace": true` in
  launch.json, or `-p:QClrTrace=true`:
  - Mono's EventPipe writes its GC events to a file on the target, in file mode, so no diagnostic port is opened.
  - qclr-run copies it back and converts it with its own NetTrace reader ([`src/QClr.Run/NetTrace.cs`](../src/QClr.Run/NetTrace.cs)).
  - VS Code shows every stop-the-world pause in a GC pauses panel.

  Mono reports real collections only through its `Microsoft-DotNETRuntimeMonoProfiler` provider (event 38: a phase
  and a generation), not through .NET's standard GC events. For example, TfliteBench with `--alloc 1` showed 26
  pauses in pairs about 1.2 s apart (about 0.55 ms then about 2.3 ms). That's 36.6 ms paused in 17.8 s, and it
  matches the frames that went late.

## Known gaps

- **CoreLib is Microsoft's Android build,** so `RuntimeInformation.OSDescription` says Android, and tests see an
  Android OS.
  - There's no `PosixSignalRegistration`, so `Console.CancelKeyPress` throws `PlatformNotSupportedException`.
  - `DateTime.Now` needs `DOTNET_SYSTEM_TIMEZONE_INVARIANT=1`: the Android CoreLib asks `System.Native` for the
    default time zone, which isn't implemented for QNX.
  - Building a QNX CoreLib would fix all of this.
- **Globalization runs in invariant mode** (no ICU).
- **Cryptography needs both `libcrypto.so.3` and `libssl.so.3` on the target.** Many QNX images have only the
  first. There's no CA store on our images yet.
- **No alternate signal stack** (`ENABLE_SIGALTSTACK` is off upstream). A native crash or stack overflow ends with
  SIGDOOM and no crash report.
- **`Thread.Sleep` resolution is QNX's 1 ms tick.** nanoCLR already uses high-resolution kernel timers
  (`TIMER_TOLERANCE`); Mono doesn't yet.
- **Rare, unexplained:** a 5 s async pipe stall in one Boehm run in ten under full load, and up to 1.6 s outliers in
  Boehm socket round trips under the same load.
- **Visual Studio 2022** F5 for Mono is designed (ADR 0004) but not built. VS Code works today.

## What's next

- **A QNX CoreLib.** Build Mono's CoreLib for QNX instead of using Android's, to fix the time-zone, signal and
  `OSDescription` gaps.
- **High-resolution sleeps.** Give Mono's `Thread.Sleep` the same sub-tick kernel timers nanoCLR uses.
- **Live GC pauses** in the VS Code panel while the program runs, and GC pause markers in QNX's kernel trace, so
  Mono's pauses show in System Profiler alongside nanoCLR's.
- **NativeAOT for full .NET on QNX.** It's the long-term replacement for this tier once Mono leaves dotnet/runtime.
  The `System.Native` work done here (sockets, waits, libc differences) carries over directly.

## References

### Papers

- Boehm, H.-J. and Weiser, M. (1988). Garbage collection in an uncooperative environment. *Software: Practice and
  Experience* 18(9). The conservative collector that bdwgc, and so Tier 2's Boehm option, descends from.
- Boehm, H.-J., Demers, A. J. and Shenker, S. (1991). Mostly parallel garbage collection. *PLDI '91*. The dirty-page
  incremental marking behind bdwgc's incremental mode, and the final rescan measured above.
- Yuasa, T. (1990). Real-time garbage collection on general-purpose machines. *Journal of Systems and Software*
  11(3). The snapshot-at-the-beginning barrier that nanoCLR uses and Mono's collectors don't.
- Goh, O., Lee, Y.-H., Kaakani, Z. and Rachlin, E. (2006). Integrated scheduling with garbage collection for
  real-time embedded applications in CLI. *ISORC 2006*. A schedulable incremental GC in Mono's Boehm collector: the
  closest prior work to a realtime Mono.
- Robertz, S. G. and Henriksson, R. (2003). Time-triggered garbage collection. *LCTES '03*. GC scheduling by deadline
  and idle time, and its feasibility condition; used in nanoCLR's pacing design, which this tier is compared against.
- Cheng, P. and Blelloch, G. E. (2001). A parallel, real-time garbage collector. *PLDI '01*. Minimum mutator
  utilization (MMU), the measure QCLR reports for nanoCLR.
- Bacon, D. F., Cheng, P. and Rajan, V. T. (2003). A real-time garbage collector with low overhead and consistent
  utilization. *POPL '03*. The Metronome: time-based GC scheduling.
- QNX and Hailo. *QNX for Deterministic Physical AI Workloads* (white paper). The frame-consistency method used in
  [`docs/Determinism.md`](Determinism.md).

### Code and other sources

- dotnet/runtime `v10.0.15`, `src/mono` and `src/native/libs` (MIT). Our fork:
  [allisterb/runtime](https://github.com/allisterb/runtime), branch `qclr`.
- Unity-Technologies/bdwgc, branch `unity-master` (Boehm licence, MIT-style). Our fork:
  [allisterb/bdwgc](https://github.com/allisterb/bdwgc).
- mono/debugger-libs (MIT). Our fork: [allisterb/debugger-libs](https://github.com/allisterb/debugger-libs).
- dotnet/runtime#134397, "Remove .NET 12 Mono runtime and cross-AOT packs", and #33374 (the 2020 CoreCLR-on-QNX
  attempt).
- MonoBerry: the `roblillack/mono` branch `qnx-3.2.4` (MIT, archived), compared against `mono-3.2.4`.
- Wilderness Labs' `WildernessLabs/runtime`, branch `meadow-3.0` (MIT), compared against dotnet/runtime.
- QNX SDP 8.0 documentation and headers: `pthread_cond_timedwait`, `ionotify`, `MsgRegisterEvent`, `signal.h`,
  `ucontext.h`, `sys/storage.h`, and `{x86_64,aarch64}/context.h`.
- QNX's MobileNet TFLite codelab: https://qnx.github.io/codelabs/mobilenet-tflite-qnx/
- QCLR's internal records, with every run's raw figures and run ids: ADR 0001 ("Related work: Mono on QNX" through
  "Real Raspberry Pi 4"), and task specs 0006 (QClr.Qnx on Mono), 0008 (ONNX Runtime), 0012 (native libraries),
  0013 (debugging), 0027 (GC traces), 0030 (QClr.TFLite) and 0031 (scheduling), in `docs/internal/agent/`.

No code was copied from MonoBerry, Meadow or Unity's Mono. bdwgc is used as a library, and the incremental glue was
written from its public API.
