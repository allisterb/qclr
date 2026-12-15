# Tier 1: nanoCLR on QNX, with a realtime garbage collector

QCLR's Tier 1 (`netnano1.0`) runs C# on **nanoCLR**, the .NET runtime of the
[.NET nanoFramework](https://www.nanoframework.net/) project, ported to QNX OS 8.0 on x86_64 and aarch64. nanoCLR is a
small IL interpreter, about 1 MB on the target, built for microcontrollers. Upstream, it collects garbage with a full
stop-the-world mark-and-sweep, and it schedules threads in 20 ms quanta.

For QCLR, we replaced the parts that decide latency:
- **a new incremental, paced, non-moving collector** with a snapshot-at-the-beginning write barrier;
- **a new allocator index;**
- **QNX kernel timers and pulses** in place of polling and a thread per quantum;
- **a scheduler that wakes due threads before doing GC work;**
- **a C# API for GC profiles, no-GC regions, statistics, minimum mutator utilization and a feasibility check.**

Then we gave it QNX message passing, device access and a debugger.

This document covers:
- why nanoCLR;
- getting it onto QNX;
- what we measured before changing anything;
- how the collector was designed, verified and tuned;
- the timing work;
- the results on QEMU and a Raspberry Pi 4;
- what a C# program can use today.

**In short:**
- **Worst-case wake-up on the Pi:** with the default incremental collector, a high-priority C# thread wakes at most
  **117 µs late** on the Pi 4, under a workload that keeps 40 MiB of linked objects churning. The same workload under
  stop-the-world collection waits up to 73 ms. Mono's best collector on the same board waits 18.7 ms. On QEMU the
  median is **43 µs**, the same as between collections.
- **What it costs:** throughput is **88% of stop-the-world** on the Pi (89% on QEMU), with **0 aborted cycles** in 168.
- **Correctness:** a verify mode checked every incremental mark against a full stop-the-world mark: **0 misses** over
  more than 12,000 collections under GC stress. All **3,545** nanoFramework CoreLibrary tests pass on QEMU and on the
  Pi.
- **The fork:** [allisterb/nf-interpreter](https://github.com/allisterb/nf-interpreter), branch `qclr`. Against
  upstream `develop` (`559a4d92a`) it changes 72 files, +12,359/−31 lines. The collector alone,
  `GarbageCollector_Incremental.cpp`, is 3,221 lines. Every change is behind a CMake option, and with the options off
  the build preprocesses identically to upstream.
- **How to get it:** the runtime is published as `QClr.Runtime.NanoClr.Qnx` on nuget.org. QClr.Sdk downloads it for
  any `netnano1.0` project, and `dotnet run` deploys it.

## Contents

1. [Why nanoCLR](#why-nanoclr)
2. [Getting it onto QNX](#getting-it-onto-qnx)
3. [What we measured first](#what-we-measured-first)
4. [The incremental collector](#the-incremental-collector)
5. [Making the pauses small](#making-the-pauses-small)
6. [Pacing](#pacing)
7. [Timing: from 20 ms quanta to QNX kernel timers](#timing-from-20-ms-quanta-to-qnx-kernel-timers)
8. [Results](#results)
9. [The C# API: profiles, no-GC regions, statistics, MMU](#the-c-api-profiles-no-gc-regions-statistics-mmu)
10. [QNX features from C#](#qnx-features-from-c)
11. [Debugging](#debugging)
12. [Testing](#testing)
13. [Known gaps](#known-gaps)
14. [What's next](#whats-next)
15. [References](#references)

## Why nanoCLR

QCLR's Tier 0 compiles C# to native code with no heap at all, which is the right model for the innermost loop. But
most embedded programs need more of .NET than that: generic collections, strings, exceptions and a garbage
collector. We needed a runtime that has those, whose collector we could make predictable.

- **nanoFramework is maintained and MIT-licensed.** It descends from Microsoft's .NET Micro Framework (NETMF, archived
  in 2018).
- **Its 2.0 preview has generics.** `List<T>`, `Dictionary<K,V>`, `Span<T>` and `Nullable<T>` are on the
  `develop` branch, with the `netnano1.0` target framework. The stable 1.x line has no generic collections.
- **It already had a POSIX host.** `targets/posix` builds nanoCLR as a Linux or macOS program. Its platform layer uses
  only the C and C++ standard libraries plus a few POSIX calls, so QNX was a short step.
- **Its architecture suits an incremental collector.** Every managed thread runs inside one interpreter thread, on
  nanoCLR's own scheduler, and native methods run to completion. So GC work can run in **bounded slices at quantum
  boundaries**, at a safe point that already exists. The mutator and the collector never run at the same time. That
  removes most of what makes concurrent collectors hard, and leaves the classic incremental problem: the object graph
  changes between slices.

The catch is that each library with native code is compiled into the interpreter, and its checksum must match the
library's `.pe` file. So the interpreter branch decides which class libraries load. QCLR tracks `develop` and builds
its own `mscorlib` to match.

## Getting it onto QNX

- **The build.** We added QNX toolchain files (`targets/posix/toolchain-{x86_64,aarch64}-qnx.cmake`) for `qcc`
  (`gcc_ntox86_64`, `gcc_ntoaarch64le`). [`tools/nf_qnx_build.py`](../tools/nf_qnx_build.py) builds with CMake and
  Ninja.
  - QNX's runtime linker doesn't expand `$ORIGIN`, so the runner is linked without a build RPATH.
  - The POSIX host's networking stays off on QNX.
- **From C# to `.pe`.** nanoCLR runs `.pe` files, which nanoFramework's MetadataProcessor makes from ordinary
  compiled assemblies. MetadataProcessor targets .NET Framework 4.7.2, so we ported it to .NET 10
  ([allisterb/metadata-processor](https://github.com/allisterb/metadata-processor)) without modifying an upstream
  file.
  - **Proof it's equivalent:** the port turns nanoFramework's `mscorlib.dll` into an `mscorlib.pe` and `.pdbx`
    byte-identical to the ones nanoFramework ships.
  - **One trap:** upstream orders its tables with culture-sensitive comparisons, so its output depends on the build
    machine's culture. The port pins the invariant culture.
- **The SDK.** QClr.Sdk runs Roslyn, then the MetadataProcessor port, for every `netnano1.0` project.
  - It checks every `.pe` it deploys against the interpreter's `native_assemblies.json`, so a library compiled for
    another interpreter fails at build time (QCLR1035) rather than at run time.
  - It references nanoFramework's CoreLibrary package implicitly, at a version we vetted, whose `mscorlib.pe` matches
    the interpreter's native contract.
- **A QNX libc bug.** One CoreLibrary test, `ParseDouble`, failed by one unit in the last place. The cause was QNX 8's
  `strtod`.
  - On a 47,000-string corpus it misrounded about 54% of strings, including plain 17-digit representations.
  - On aarch64 it returned infinity for `DBL_MAX`'s own string.
  - The fork now corrects `strtold`'s estimate with exact big-integer midpoint comparisons
    (`src/CLR/Include/nanoCLR_StrToDouble.h`), with a bisection fallback.
  - [`tools/nf_strtod_test.py`](../tools/nf_strtod_test.py) checks about 60,000 strings per seed on both
    architectures, with 0 wrong.
  - We reported the bug on the QNX Discord, with a C reproduction.

## What we measured first

Before changing the collector, we measured it on a QNX 8.0 VM (ADR 0001, "GC measurements"). Upstream's collector is
a full stop-the-world mark, weak pass and sweep of the whole heap; it is not generational, incremental or concurrent.
Compaction is a separate pass. The heap is fixed at 10 MiB; the fork made it configurable with `NANOCLR_HEAP_SIZE`.

| Case (median pause) | 10 MiB heap | 40 MiB heap | 160 MiB heap |
|---|---|---|---|
| Explicit GC, 6 MiB of small live objects | 2.1 ms | 2.0 ms | 2.0 ms |
| GC on allocation failure, heap full of garbage | 1.3 ms | 4.9 ms | 20 ms |
| Compaction, 1 / 16 / 64 MiB of small objects | 6.6 ms / – / – | 5.0 ms / 960 ms / – | 6.0 ms / 1.1 s / 28.6 s |
| GC on allocation failure, 6 MiB linked chain | 612 ms | 2.0 s | 3.0 s |

What the measurements showed:
1. **A GC triggered by allocation has a floor set by heap size,** about 0.12 ms per MiB, because the sweep walks
   every dead block.
2. **Compaction is superlinear in object count.** Every `GC.Collect()` pays it: 29 s at 64 MiB of small objects.
3. **There was a mark-stack cliff.** The mark stack was 128 entries and could grow only into free managed heap, and
   a GC triggered by allocation failure finds none. So a deep linked structure forced repeated full-heap rescans:
   2–4 ms became 0.1–5 s.
   - **Fixed first:** `NANO_POSIX_GC_HOST_MARK_STACK` takes mark-stack chunks from host memory, which brought those
     collections down to 2–13 ms.
4. **There was a 10–20 ms latency floor with no GC at all.** An idle runtime woke sleepers on 10 ms event-poll
   slices, and a busy one switched threads every 20 ms.

We also found that **VirtualBox on a Hyper-V host can't measure latency.** Any CPU-bound guest thread stopped timer
expiries for the whole guest, for minutes. Latency work therefore moved to VMware, then to QEMU/KVM, then to the Pi.

To measure what a thread actually sees, not just GC phases, we ported PTC's **GCStress** probe to C#:
- a top-priority Timer thread sleeps and records how late it wakes;
- a normal-priority Hammer thread churns a cache of random keys to 0–255-byte arrays, flat or in a doubly linked
  list.

"probe40" is the linked version in a 40 MiB heap: about 140,000 entries that each live long enough to defeat
generational collection. Upstream nanoCLR's worst wake-up on it was 318 ms, with p99 133 ms.

## The incremental collector

The design is in ADR 0002, "Incremental paced collector"; the spike and every result after it are in task spec 0002.

**Shape.**
- **A non-moving incremental mark-sweep.** Compaction happens only on a fragmentation out-of-memory.
- **A snapshot-at-the-beginning (Yuasa) deletion barrier.** While marking is active, a reference overwrite shades the
  old value. Objects allocated during the cycle are allocated already marked ("black").
- **An initial pause that snapshots the roots.** That covers frames, statics, GC-protected registrations, threads
  and finalizers. The audit found this was required: with a pure deletion barrier, rescanning stacks only at the end
  misses an object that moves from a stack slot into an already-scanned object. With the snapshot, writes to locals,
  arguments, the evaluation stack and statics need no barrier.
- **Weak reads get a keep-alive shade:** `WeakReference.Target`, event back-pointers and weak delegate lists.
- **A final pause** runs the weak, finalizer and event passes, then hands off to the sweep.
- **Fallback is always safe.** If the heap runs out mid-cycle, the cycle is abandoned and a normal stop-the-world
  collection runs, as Perc's mutator gives its timeslices to the collector.

**This shape has been done for .NET before.** Goh, Lee, Kaakani and Rachlin (ISORC 2006) put Yuasa barriers on
`stind.ref`, `stfld`, `stsfld` and `stelem.ref` in Mono 0.25's Boehm collector, with every phase incremental, and
cut worst-case pauses from 3.7–10 ms to about 1 ms. In an interpreter, the barrier is one check in the paths that
store references.

**The barrier audit.** A missing barrier corrupts memory silently, so before writing the collector we audited every
source file compiled into the QNX nanoCLR, networking included.
- Five parallel auditors used a shared rubric (`docs/internal/agent/tasks/0002-audit/`).
- The reference model was cross-checked against compaction's relocation table, which is an independent list of
  where pointers live. No type holds pointers that neither marking nor the weak passes account for.
- Every store site was coverable by a barrier helper. We had a fallback ready from Sasada's work on CRuby (2019):
  flag objects whose native code isn't audited as "write-barrier-unprotected" and rescan them in the final pause.
  It wasn't needed.

**Verification.** We built two tools before trusting a single slice:
- **Verify mode** (`NANOCLR_GC_VERIFY=1`) checks each incremental mark against a second, full stop-the-world mark,
  and reports any object live in the second but unmarked in the first, by managed type. That turns a missing barrier
  into a precise report instead of a later crash.
  - To test the detector itself, `NANOCLR_GC_VERIFY_INJECT=N` drops every Nth marked object. Across 4,013
    collections, every dropped object was accounted for.
- **GC-stress mode** (`NANOCLR_GC_INCREMENTAL_STRESS=N`) starts a cycle or runs a slice every N allocations, so the
  test suites exercise the barrier everywhere.

**The go/no-go** (11 November, five days early):

| Criterion | Result |
|---|---|
| Verify reports zero misses across the test baseline under GC stress | **Met:** 0 misses over 12,252 collections and 1,616 completed cycles |
| No new test failures | **Met.** One semantic change: a collection requested mid-cycle discards the cycle and runs a full mark, because finishing it left floating garbage that made three tests fail |
| Barrier cost under about 10% with marking inactive | **Met:** +2% on the GC benchmark, +1% on a store benchmark |
| Final pause under about 2 ms on the probe's heap | **Met for marking; not for the whole pause:** 7.8 ms median, almost all of it the O(heap) transfer and sweep |

The spike also found that **quantum pacing loses to a busy allocator**: 55 of 57 cycles were overtaken by allocation
failure. Allocation pacing finished every cycle by slices, and cut the probe's worst wake-up from 109 ms to 18 ms.
That set the next two jobs: take the O(heap) work out of the pause, and pace by allocation.

**One optimizer trap.** In verify mode two suites hung, but only in optimized builds. nanoCLR's doubly linked list
uses head and tail pseudo-nodes that overlap the list object. GCC assumes a store through the pseudo-node can't
change the list's own `m_first`, so an `ExtractFirstNode()` loop kept a stale head in a register and never ended.
Upstream's loops are safe only because their bodies make out-of-line calls. The fork moves nodes with the same
iteration macro upstream's `Mark()` uses.

## Making the pauses small

On 40 MiB (median final pause), each step was measured A/B:

| Change | Final pause |
|---|---|
| Upstream stop-the-world | about 20 ms |
| First incremental build | 8.6 ms |
| Mark transfer fused into the sweep | 6.0 ms |
| Free bytes counted by the sweep, not by walking every free list afterwards | 4.3 ms |
| **Bitmap-only sweep** (Siebert, JamaicaVM 3.0): free lists rebuilt from start, end and live bitmaps, writing only free-run headers | 2.6 ms |
| **Incremental sweep**, one heap cluster per step, after the final pause | **2–3 µs** (max 69 µs); 3–4 µs at 400 MiB, down from 5.5–6 ms |

The incremental sweep needed a few invariants:
- **The cursor only moves forward,** so every cluster is swept exactly once.
- **An allocation into an unswept cluster sets its own live bit,** so it survives that cluster's sweep.
- **A cluster that fails its self-check falls back to the classic sweep, on its own.**

With that, **both incremental pauses are a few microseconds and proportional to the roots, not the heap.**

**The allocator.** At a 400 MiB heap, a profile line (`[ALC]`) showed the first-fit free-list search taking 85–90% of
interpreter time: 600–1,100 nodes per allocation, with a tail of 20–31 ms. Per-cluster fit hints fixed it:
- the first block that could fit each size class;
- an upper bound on the largest free block.

Throughput rose 4–10× (probe40: 4.1× stop-the-world, 4.8× paced; 400 MiB: 5.7× and 10×), with pauses unchanged.

## Pacing

A collector that starts too late runs out of memory mid-cycle; one that works too slowly falls behind the allocator.
We used three ideas from the realtime literature:

- **Allocation-proportional pacing.** This is Siebert's P(F) rule from JamaicaVM: each allocation pays for marking
  in proportion to the work left and the memory left.
  - At cycle start, the budget is P% of free memory F.
  - The marker must stay at or above W·a/B: the work estimate W, times the bytes allocated so far a, over the
    budget B.
  - W is re-estimated upward if it's exceeded with work left.
  - The default trigger is 1% of the heap.

  **The lesson:** a snapshot collector keeps everything allocated mid-cycle until the next cycle. A late trigger
  (25%) left the next cycle too little free memory, and alternate cycles aborted. Early triggers fixed that.
- **Idle-time GC work** (Henriksson's semi-concurrent scheduling, and Nilsen's pacing agent).
  - When no thread is ready, the scheduler runs GC shares until the next deadline is within 500 µs, 1 ms has
    passed, or a thread becomes ready.
  - With the probe idle about half the time, paced mark steps fell from 852 to 62 per cycle, and the sweep span
    from 46 ms to 1 ms.
  - The cost is that with a 1% trigger, idle GC took about 30% of wall time from lower-priority QNX processes. So
    the trigger is a per-profile setting.
- **A feasibility check** (Robertz and Henriksson, LCTES 2003, Theorem 1). With maximum live memory L and floating
  garbage, at most (H − L) / 2 can be allocated per cycle. The runtime computes the condition from measured cycles,
  and reports whether the configuration is feasible and what heap would make it so.
  - The bound is sufficient, not necessary. probe40 runs clean at 50 MiB, but the guarantee needs about 80 MiB, about
    3.5× its live set.

## Timing: from 20 ms quanta to QNX kernel timers

The collector's pauses fell to microseconds, but the probe's median lateness didn't. Timing the scheduler showed why.
A sleeper became ready only when the running thread's 20 ms quantum ended, so lateness was the rest of that
quantum. Medians even phase-locked to the quantum length. **Lateness medians can't rank GC settings until the
scheduler is fixed.** Three changes fixed it:

1. **Deadline-bounded quanta** (`NANO_POSIX_DEADLINE_QUANTUM`): each quantum ends at the next timer deadline. On
   QEMU, probe40's stop-the-world median fell from 6 ms to 1.9 ms. What remained was QNX's 1 ms clock tick.
2. **QNX kernel timers and pulses** (`NANO_POSIX_QNX_TIMER`,
   [`QnxTimer.cpp`](https://github.com/allisterb/nf-interpreter/blob/qclr/targets/posix/nanoCLR/QnxTimer.cpp)).
   - Two `timer_create` timers, for the quantum and for HAL completions, deliver `SIGEV_PULSE` events to a private
     channel. Their receiver thread runs at the interpreter's priority + 1.
   - The idle wait is `MsgReceivePulse` with an absolute `TimerTimeout`.
   - QNX fires ordinary timers on the 1 ms tick. A sub-tick `TIMER_TOLERANCE` makes them high-resolution, which
     needs the `PROCMGR_AID_HIGH_RESOLUTION_TIMER` ability.
   - **Results:** idle lateness went from 1.98 ms to 0.21 ms, and stop-the-world between collections from 1.99 ms
     to 43 µs, with throughput unchanged.
3. **GC work deferred at deadline boundaries.** A quantum boundary that a deadline ended used to run its GC slice
   before waking the due thread. Now it defers that work to the next boundary, which does both shares.
   - Paced lateness went from a 0.40 ms median to **43 µs**, and p99 from 0.45 ms to about 0.1 ms, at both 40 and
     400 MiB. That's the same as stop-the-world between collections.
   - **A trap:** the first version dropped the deferred share instead. It passed two benchmarks, then tipped a 40 MiB
     heap into aborting alternate cycles. Any change that moves GC work later gets three or more A/B repetitions,
     and is judged on cycles, sweep span and aborts, not just lateness.

## Results

**QEMU/KVM (x86_64, 2 vCPUs), probe40:**
- **Paced incremental collector (the runtime defaults):** lateness median 42–44 µs, p99 88–99 µs, max 163–471 µs.
  About 20M operations in 30 s, 89% of stop-the-world.
- **Stop-the-world:** pauses about 24 ms.
- **400 MiB heap:** 0 aborts in 86 cycles, GC pause max 19 µs, at 80% of stop-the-world throughput.

**Raspberry Pi 4 (aarch64, 4 × Cortex-A72 at 1.5 GHz), probe40, 3 alternating repetitions:**

| Configuration | Cycles (aborted) | Longest pause | Slice median / max | Wake-up median / p99 / max | Ops |
|---|---|---|---|---|---|
| Stop-the-world | 47–48 | 71–73 ms (median 65) | – | 51 µs / 64–66 ms / 66–73 ms | 6.21–6.33M |
| Incremental, fixed 128K-slot slices | 63 (0) | 12 µs | 11.4 / 13.4 ms | 50–52 µs / 4.0–4.8 ms / 6.3–7.7 ms | 5.63–5.68M |
| **Incremental, allocation-paced (defaults)** | **56 (0)** | **11 µs** | **0.44 / 0.74 ms** | **50–52 / 102–111 / 107–117 µs** | **5.49–5.53M** |
| *Mono, best collector (Boehm, stop-the-world, JIT)* | | *24.0 ms* | | *7.2 ms / 18.4 / 18.7 ms* | *42.2M* |

What the numbers show:
1. **The default configuration holds on hardware.** 0 aborts in 168 cycles, a worst wake-up of 117 µs, and 88% of
   stop-the-world throughput.
2. **Fixed-size slices don't scale to slower cores:** 128K slots cost 4.2 ms on QEMU but 11.5 ms on the Pi. That's
   why allocation pacing's small steps are the default.
3. **The gap to Mono is about 160×** in worst-case wake-up on the same board. Mono's operations count is higher
   (different runtimes, different ports of the probe, so not comparable), which is why QCLR keeps both:
   [Tier 2](Tier2.md) for throughput and compatibility, Tier 1 for anything with a timing budget.

**GC profiles at startup** (QEMU, 40 MiB): `batch` (stop-the-world) paused about 24 ms per collection, with sleeper
p99 17–21 ms. Both incremental profiles kept p99 under 0.2 ms.

## The C# API: profiles, no-GC regions, statistics, MMU

nanoCLR upstream has none of .NET's latency controls: no `GCSettings.LatencyMode`, no no-GC regions, no GC
statistics. The fork adds them, as natives in `ext/nf-interpreter/src/QClr.Device` and a C# API
(`QClr.Device.GcPolicy`, [`src/QClr.Device`](../src/QClr.Device)).

- **Profiles**, modelled on `GCSettings.LatencyMode`. Pick one at start-up with
  `<QClrRunEnvironment Include="NANOCLR_GC_PROFILE" Value="lowlatency" />` or the runner's `--gc-profile`, or at run
  time with `GcPolicy.Profile`.

  | Profile | Collector | Trigger | For |
  |---|---|---|---|
  | `batch` | stop-the-world | allocation failure | throughput |
  | `interactive` | incremental | 15% of the heap | apps with idle time: fewer cycles, less idle CPU |
  | `lowlatency` | incremental | paced from 1% | allocation-bound loops with little idle time |

  Without a profile, the runtime collects stop-the-world, as upstream does. `interactive` aborted cycles on a busy
  400 MiB heap in one of two runs, so `lowlatency` is the choice for allocation-bound programs.
- **No-GC regions:** `TryStartNoGcRegion(bytes)`, `EndNoGcRegion()` and `InNoGcRegion`.
  - It collects with compaction and runs finalizers first, then suspends all GC work on every managed thread until
    the region ends.
  - Inside a region, a full heap throws an `OutOfMemoryException` that can be caught. Upstream's OOM ended the
    program, because building `Exception.Message` allocated. Inside a region it's a preallocated exception with a
    preset message.
- **Statistics:** `GetStats()` returns collections, incremental steps, completed and aborted cycles, last, maximum
  and total pause, and heap, free and allocated bytes. `ResetPauseStats()` lets a program measure one phase, such as
  its control loop, on its own.
  - A pause is timed per point where a thread actually waits (quantum boundary, idle share, allocation), not per GC
    function.
- **Minimum mutator utilization:** `GetMinimumMutatorUtilization(windowµs)`. MMU is the standard measure for realtime
  collectors (Cheng and Blelloch, 2001): the smallest share of any window left to the program.
  - The runtime keeps a log of the last 32,768 pauses.
  - With `NANOCLR_GC_MMU=1`, it tracks windows from 1 ms to 1 s over the whole run.
- **Feasibility:** `GcStats.IsFeasible`, `FeasibilityHeadroomBytes` and `RecommendedHeapBytes`, from the
  Robertz–Henriksson condition above.
- **Kernel trace markers:** with `NANOCLR_GC_TRACE=1`, every pause is written to QNX's kernel trace as user events
  960 and 961. So GC pauses appear in Momentics System Profiler beside thread states and interrupts, which shows
  which pause made which thread late. It needs no special privileges.

The native support ships in the runtime package. The C# `GcPolicy` assembly is in the repository and not yet on
NuGet.

## QNX features from C#

The fork adds **`QClr.Qnx`** natives (`ext/nf-interpreter/src/QClr.Qnx`, option `NANO_POSIX_QNX_IPC`):
- **Message passing:**
  - `Channel.Create`/`Start` (`name_attach` and `MsgReceive`);
  - `Connection.Open`/`Attach`/`Send`/`SendPulse` (`name_open`, `ConnectAttach`, `MsgSend`, `MsgSendPulse`);
  - reply and error (`MsgReply`, `MsgError`).

  A native receive thread parks the managed handler in an interpreter event. `NANOCLR_QNX_IPC_PREEMPT` (on by
  default) ends the running quantum when a message arrives, so a busy interpreter doesn't hold it for 20 ms.

  **On the Pi:**
  - A C pulse reaches a C# handler in 28 µs.
  - A C → C# → C round trip takes 33 µs, against 5 µs for C → C.
  - Under load, with preemption, medians are 11–45 µs and maxima under 0.6 ms.
- **Devices:** `I2cDevice` (QNX's I2C resource manager, through `devctl`) and `GpioPin`. The same C# API runs on
  Tier 2.

**Traps we hit:**
- `dispatch_destroy` also closes the channel you gave it, so a second `ChannelDestroy` can kill a newer channel that
  reused the id. That showed up as `name_attach` failing about one run in eight.
- `name_attach` is documented as not thread-safe.
- To read a pulse's inherited priority on a receive thread, use `sched_curpriority`, not `sched_priority`.

## Debugging

Upstream's POSIX host compiles the debugger as stubs. The fork brings it up (`NANO_POSIX_ENABLE_DEBUGGER`):
- **nanoFramework's wire protocol** over a Unix socket or TCP, with its authentication token. A reader thread frames
  packets, and the interpreter thread dispatches them, so no handler runs on another thread while the incremental
  collector runs.
- **A RAM deployment region,** so the stock Visual Studio deploy flow works.
- **Fixes found while testing:**
  - no IL inlining under source-level debugging, because stepping out of an inlined method reported the wrong frame;
  - an upstream count bug in "Just My Code" type marking;
  - a crash when a "Just My Code" step reached a `catch` in `Main`.

**Two IDEs:**
- **Visual Studio 2022**, with nanoFramework's own extension: Device Explorer lists the QNX target, and F5 hits
  breakpoints with Autos, Call Stack, Threads and `Debug.WriteLine` working.
- **VS Code**, with QCLR's extension. Its DAP adapter ([`src/QClr.Debug`](../src/QClr.Debug)) has its own nanoCLR
  wire client (`NanoClr/`), so it needs no fork of nanoFramework's debugger library. It provides breakpoints,
  stepping, locals, hovers and exception stops, over an SSH tunnel with a per-run token.

[`tools/nf_debug_test.py`](../tools/nf_debug_test.py) runs 141 checks on QEMU and the Pi.

## Testing

| What | Tool | Result |
|---|---|---|
| nanoFramework CoreLibrary unit tests (27 suites) | [`tools/nf_tests.py`](../tools/nf_tests.py) | **3,545 passed, 0 failed** on QEMU and the Pi |
| The same, under GC stress with verify mode | `nf_tests.py` with `NANOCLR_GC_INCREMENTAL_STRESS` and `NANOCLR_GC_VERIFY` | No new failures; 0 misses over 12,252 collections |
| No-GC regions, profiles, statistics, MMU | [`tools/nf_nogc_test.py`](../tools/nf_nogc_test.py) | 19/19 `lowlatency` and `interactive`, 17/17 `batch` |
| QNX messaging | [`tools/nf_qnx_ipc_test.py`](../tools/nf_qnx_ipc_test.py) | 66 checks against a nanoCLR server, with Mono and C peers |
| `strtod` replacement | [`tools/nf_strtod_test.py`](../tools/nf_strtod_test.py) | 0 wrong in about 60,000 strings per seed, both architectures |
| Debugger | [`tools/nf_debug_test.py`](../tools/nf_debug_test.py) | 141/141 on QEMU and the Pi |
| GC latency and throughput | `tools/nf_gcbench.py` (probe40, large400, burst) | The tables above |

Every collector change was also checked with:
- **the OFF build,** which must preprocess identically to upstream;
- **barrier stress,** which keeps the barrier on between cycles;
- **a shadow check** of the bitmap sweep against the classic one.

Each step went through at least two code-review rounds.

## Known gaps

- **Compaction** is still upstream's, and still superlinear. The incremental collector compacts only on a
  fragmentation out-of-memory. Bounded compaction (one cluster per cycle, after Perc and Nilsen) is designed, not
  built.
- **A collection requested mid-cycle** (`GC.Collect`, `GetTotalMemory`) discards the cycle and pays a full
  stop-the-world mark.
- **probe40 sits at the abort edge.** About 35 of its 42 MB are in use after each cycle, so abort counts swing between
  runs.
- **MMU at 10 ms windows stays low** (2.5–15%) even when the configuration is feasible, because pace steps bunch. A
  high-priority sleeper still wakes in about 0.1 ms.
- **Weak delegate targets** survive while cycles keep running.
- **nanoCLR is an interpreter:** about 4–11× fewer operations than Mono on the same probe. Generics are still a
  preview upstream.
- **Uncaught exceptions print nothing** without source-level debugging, so test programs catch at the top of `Main`.

## What's next

- **GC traces in VS Code, like Tier 2's** (task 0029): export the pause log and cycle records through shared memory,
  and draw the MMU curve and the feasibility result in the GC pauses panel.
- **Bounded compaction,** one heap cluster per cycle.
- **Mission mode** (from Safety-Critical Java): one compacting collection at the end of start-up, then incremental
  collection only.
- **Per-thread root scanning** (Goh et al.) if the initial pause ever grows with many threads.
- **Offering the QNX host and the collector upstream to nanoFramework.** Everything is behind CMake options, with
  upstream behaviour when they're off.

## References

### Papers

- Yuasa, T. (1990). Real-time garbage collection on general-purpose machines. *Journal of Systems and Software*
  11(3). The snapshot-at-the-beginning deletion barrier.
- Goh, O., Lee, Y.-H., Kaakani, Z. and Rachlin, E. (2006). Integrated scheduling with garbage collection for
  real-time embedded applications in CLI. *ISORC 2006*. The same barrier design for Mono's CLI, and the case for
  triggering by free memory rather than by period.
- Robertz, S. G. and Henriksson, R. (2003). Time-triggered garbage collection. *LCTES '03*. GC deadlines from free
  memory and allocation rate, and the feasibility condition used by `GcStats`.
- Magnusson, B. and Henriksson, R. (1995). Garbage collection for hard real-time systems. *International Workshop on
  Object Orientation in Operating Systems*. Semi-concurrent scheduling: no GC work while high-priority threads run.
- Siebert, F. (2007). Realtime garbage collection in the JamaicaVM 3.0. *JTRES '07*. The bitmap-only sweep and P(F)
  pacing.
- Nilsen, K. (2007). *JTRES '07*. PERC Ultra's pacing agent: finish each cycle before the free pool runs out, within
  a CPU budget.
- PTC. *Perc* white paper (rev. 1.2, 2025). Bounded compaction, a preemptible collector, and the GCStress probe this
  work ports.
- Stumpf, M. and Werner, M. (2013). A conservative real-time garbage collector for C/C++ running on top of RTEMS.
  *ISORC 2013*. Size-class partitions and bitmap sweeping in a non-moving realtime collector.
- Henties, T. et al. (2009). Java for safety-critical applications. Mission mode, and allocation only during
  initialization.
- Sasada, K. (2019). Gradual write-barrier insertion into a Ruby interpreter. *ISMM 2019*. Write-barrier-unprotected
  objects, our fallback for unaudited natives.
- Cheng, P. and Blelloch, G. E. (2001). A parallel, real-time garbage collector. *PLDI '01*. Minimum mutator
  utilization.
- Bacon, D. F., Cheng, P. and Rajan, V. T. (2003). A real-time garbage collector with low overhead and consistent
  utilization. *POPL '03*. The Metronome; time-based against work-based GC scheduling.

### Code and other sources

- nanoframework/nf-interpreter (MIT), `develop`. Our fork: [allisterb/nf-interpreter](https://github.com/allisterb/nf-interpreter),
  branch `qclr`. Its `targets/posix/README.md` documents every option and environment variable used here.
- nanoframework/metadata-processor (MIT). Our .NET 10 port: [allisterb/metadata-processor](https://github.com/allisterb/metadata-processor).
- nanoframework/CoreLibrary (MIT), and its test suites. `nanoFramework.CoreLibrary` 2.0.0-preview.125 on nuget.org.
- NETMF/netmf-interpreter (Apache-2.0, archived), for history.
- QNX SDP 8.0 documentation: `timer_create`, `TIMER_TOLERANCE`, `TimerTimeout`, `MsgReceivePulse`, `name_attach`,
  `dispatch_destroy`, `sched_curpriority`, `procmgr_ability`, `trace_logf`.
- QCLR's internal records, with every run's raw figures and run ids:
  - ADR 0001 ("How nanoCLR's GC works", "GC measurements", "Latency measurements", "GC ideas");
  - ADR 0002 ("Incremental paced collector");
  - task specs 0001 (test suites), 0002 (the collector, from the spike to the Pi), 0004 (statistics and profiles),
    0005 (messaging), 0010 and 0014 (debugging), 0016 (MMU and feasibility) and 0029 (GC traces).

  All are in `docs/internal/agent/`.
