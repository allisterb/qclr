# Static analysis in QCLR

QCLR's Tier 0 (`netrt1.0`) compiles C# straight to a native QNX executable with ILCompiler, with no garbage
collector, no heap and no exceptions. A large part of what makes that usable, and what makes its safety claims
checkable, is a Roslyn analyzer that runs in the editor and in every build. This document describes:

- what the analyzer checks, rule by rule;
- how the SDK wires it in and stops it from being silenced;
- how QCLR applies section 9 of Ferrocene's Safety Manual to its unsafe code;
- what it can't check, and which of those limits Rust shares.

The source is [`src/QClr.Analyzers`](../src/QClr.Analyzers), with its tests in
[`tests/QClr.Analyzers.Tests`](../tests/QClr.Analyzers.Tests). The SDK wiring is in
[`src/QClr.Sdk/Sdk/QClr.Native.targets`](../src/QClr.Sdk/Sdk/QClr.Native.targets).

## The claim, in one paragraph

QCLR uses C#'s compiler and its own analyzer to **reduce, not eliminate**, memory-safety bugs. Native compilation
isn't the problem: Rust compiles natively too, and ILCompiler's output keeps C#'s array bounds checks, type checks,
null checks and `ref`-safety rules. What matters is which code is **checked**, which is **checked at run time**, and
which is **trusted**:

| | What | By |
|---|---|---|
| Checked at compile time | No pointers in a program with `AllowUnsafeBlocks=false` | the C# compiler (CS0227) |
| | Span and `ref` lifetimes: a span can't outlive what it points at | C#'s ref-safety rules |
| | No heap, so no use-after-free or double free of managed memory | QCLR2001–QCLR2004 |
| | No allocation reachable from code not marked `[Allocates]` | QCLR2010 |
| | Every piece of unchecked code carries a written justification | QCLR2011 |
| Checked at run time | Array and span bounds, null, casts: they fail fast | ILCompiler's output, QClr.Rt |
| Trusted | QClr.Rt's own unsafe internals, native shims (`qclr_rt.c`, `qclr_usbdi.c`), libc, libusbdi, the QNX kernel; `Unsafe`/`MemoryMarshal`; calls through function pointers | review, tests, the inventory below |

As with Rust's `unsafe`, the goal is a small trusted base that people can review, not one of zero size.

## How the analyzer is wired in

- **One analyzer, one DLL.** `QClr.Analyzers` is a `netstandard2.0` library holding one `DiagnosticAnalyzer`
  (`Tier0Analyzer`). It builds against Roslyn 4.8, so it loads in Visual Studio 2022, VS Code's C# extension and the
  .NET 10 SDK's compiler alike.
- **Added by the SDK, for Tier 0 only.** `QClr.Sdk` adds it as an `Analyzer` item to every `netrt1.0` project, from a
  target that runs before `ResolveReferences` and before Visual Studio's design-time analyzer collection. So
  violations show as squiggles while typing, not only at build time.
  - In a published package, the DLL ships inside `QClr.Sdk` (`Sdk/tools/QClr.Analyzers`).
  - In the QCLR repository, the SDK builds `src/QClr.Analyzers` first, in Release.
  - Tier 0 projects read no NuGet package assets. So the analyzer can't arrive as a package; the SDK has to add it.
- **It runs before ILCompiler.** A Tier 0 violation fails the build with `file(line,col): error QCLR2xxx` before
  ILCompiler runs. Without the analyzer, the same mistake surfaces only at link time, as a missing runtime symbol
  such as `RhpNewFast`. The SDK turns that into QCLR1063, "allocates on the heap", with the code offsets to look up in
  the linker's map file, but with no source line.
- **The link is the backstop.** Whatever the analyzer misses that really allocates still fails to link, because QClr.Rt
  has no allocator for ILCompiler to call. The analyzer moves the error earlier and to the right line. It isn't the
  only line of defence.

### Rules that can't be switched off

In the spirit of Ferrocene's Safety Manual, where a project doesn't get to downgrade the toolchain's warnings, QCLR's
rules can't be silenced by the project.

- **QCLR2001–QCLR2011 are `NotConfigurable`.** Roslyn then ignores `#pragma warning disable`, `<NoWarn>`,
  `.editorconfig` severities and diagnostic suppressors for them. (Measured before the change: `#pragma`, `<NoWarn>`,
  `.editorconfig` and `[SuppressMessage]` each silenced the rules, and the build succeeded.)
- **`[SuppressMessage]` still hides a result**, even for `NotConfigurable` rules. So the SDK has the compiler write a
  SARIF log (`obj/.../qclr-analyzers.sarif`), reads it after compiling, and turns each suppressed QCLR2xxx result into
  **QCLR1078**, an error at the same line.
- **Switching the analyzer off stays possible, but visible.** `QClrTier0Analyzer=false`, `RunAnalyzers=false` or
  `RunAnalyzersDuringBuild=false` each produce warning **QCLR1077** in every build.
- **A Tier 0 project can't select a smaller rule set.** The `QClrAnalyzerRules=safety` switch, meant for QCLR's own
  libraries, is ignored in any compilation that references QClr.Rt, which every Tier 0 program does. The SDK also
  warns (QCLR1077) if a Tier 0 project sets it.
- **`AllowUnsafeBlocks`.** Tier 0 projects default to `true`, because low-level programs often need it. A project sets
  `false` to prove it has no unsafe code: then an `unsafe` block is compiler error CS0227. The Webcam and CameraFeed
  examples do this. `net10.0` and `netnano1.0` projects keep .NET's default of `false`.

## The rules

All are errors, with two exceptions: some QCLR2001 and QCLR2002 cases in static initialization are warnings (see
below), and QCLR2011 is a warning that can be raised to an error. All are in category `QClr.Tier0`.

### Tier 0 has no heap: QCLR2001–QCLR2004

| ID | Reports | Use instead |
|---|---|---|
| QCLR2001 | `new` of a class (including records and exceptions), anonymous types, `new T()` | structs, `stackalloc`, a `static readonly` field |
| QCLR2002 | an array created at run time: `new T[n]`, `new T[] {…}`, a collection expression typed as an array, an implicit `params` array; multi-dimensional arrays anywhere | `Span<T>` over `stackalloc`; a `static readonly` array. Constant elements converted to `ReadOnlySpan<T>` of a primitive type are static data, and allowed |
| QCLR2003 | boxing: a concrete value type converted to `object`, an interface, `ValueType` or `Enum`; `object.Equals`/`GetHashCode` called on a struct that doesn't override them; an interface or `object` type pattern on a struct | generics with interface constraints: a constrained call doesn't box |
| QCLR2004 | delegates: lambdas, anonymous methods, method groups converted to delegates (static lambdas too, because they're cached on first use), event `+=`/`-=`, field-like events | function pointers (`delegate*`, `&M`), `[UnmanagedCallersOnly]` |

**Static initialization is special.** ILCompiler's pre-initializer can turn some allocations in static constructors
and static field initializers into frozen data at compile time. An array with constant size and elements, stored in a
static field or property of the type being initialized, passes if ILCompiler can freeze it: one dimension, at most
8,192 elements, of a type without references, or empty. In static initialization:
- **warnings**, with the message "links only if ILCompiler pre-initializes it": `new` of a class, and arrays ILCompiler
  could freeze that aren't stored as they are in a static of the type;
- **still errors:** arrays ILCompiler can't freeze (elements holding references, more than 8,192 elements,
  multi-dimensional), anonymous types and `new T()`, boxing, delegates and string work.

### Tier 0 has no exceptions: QCLR2005–QCLR2006

| ID | Reports | Use instead |
|---|---|---|
| QCLR2005 | `throw`, as a statement or an expression | `Runtime.Fail(reason, message)`: prints the message and exits with `reason` as the status |
| QCLR2006 | `catch` clauses, filters included: Tier 0 fails fast, so a `catch` never runs | `try`/`finally` stays allowed |

### Features QClr.Rt doesn't provide: QCLR2007–QCLR2009

| ID | Reports | Use instead |
|---|---|---|
| QCLR2007 | string work at run time: `+` or `+=` with a non-constant string, non-constant interpolation, `==`/`!=` between strings (except against `null`), `switch` on string constants | `Runtime.Write` for each part; compare UTF-8 spans (`"x"u8`). A `ref struct` interpolation handler is allowed |
| QCLR2008 | `lock`, `async`/`await`, `typeof` | QNX mutexes; a periodic loop |
| QCLR2009 | a `DllImport` that ILCompiler can't bind directly: its module must be exactly `libc`, `libc.so` or `*`, or the `Module` of one of the project's `QClrNativeSource` items (with or without its `lib` prefix and `.so` suffix) | link the C function into the program and import it as `libc` |

Missing types (`List<T>`, `Console`, LINQ) need no rule: QClr.Rt doesn't define them, so the C# compiler already
reports them in the editor.

### Allocation as a declared effect: QCLR2010

Tier 0 has no managed heap, but it still has to allocate: memory maps, shared memory, QNX channels and connections,
timers, USB transfer buffers. Most of these are unavoidable at start-up. In a control loop, though, they cost latency
and can fail. The JSF AV C++ coding standard (rule 206) allows allocation during initialization only, never in the
steady state, and MISRA C:2012 (rule 21.3) bans the standard library's heap altogether. QCLR2010
makes that rule checkable.

- **`[QClr.Rt.Allocates]`** on a method, constructor or property declares that it may allocate or free memory or kernel
  resources.
- **Only a function that is `[Allocates]` itself may reach one.** That covers calls, constructors, property accesses,
  user-defined operators and conversions, taking a method's address or making a delegate of it, a `using`'s `Dispose`,
  and a `foreach`'s `GetEnumerator`/`MoveNext`/`Current`/`Dispose`. A function without the attribute, such as a
  control loop, is thereby checked not to reach allocation through C#.
- **Checked one function at a time, and across assemblies.** The innermost enclosing function counts: a lambda or
  local function doesn't inherit its outer method's mark. Attributes travel in metadata, so the marks in QClr.Rt and
  QClr.Usb reach every program that uses them.
- **Overrides can't add the effect.** An `[Allocates]` override or interface implementation of an unmarked member is
  an error, because callers through the base type would allocate unchecked. (`IDisposable.Dispose` is the one
  exception: Tier 0 can't box to call it through the interface.)
- **Known allocating native functions must be marked.** A `DllImport` of the `malloc` family, `mmap`/`munmap` and the
  device and typed-memory forms, `shm_open`, channels, connections, `name_attach`/`name_open`, `pthread_create`,
  timers or interrupt attaches is an error without `[Allocates]`. File descriptors aren't included.

**What's marked today:** QClr.Rt's memory-mapping, typed-memory, channel and connection imports and the `Pulses` API
that wraps them; QClr.Usb's open, close, reserve, stream start and stop; `UvcCamera.Open`/`Start`/`Close`/`Dispose`.
The inventory below counts 27 marks in QClr.Rt and 14 in QClr.Usb.

**An example.** The Webcam example's `Main` is `[Allocates]`: it opens the camera and starts the stream. Its frame
loop, `Stream`, isn't. Before `Main` was marked, the build reported all six allocating uses in it: the calls that
open, start, stop and close the camera. With `Main` marked and the loop in its own unmarked method, the compiler shows
that the loop reaches no allocation through C#.

**The design choice.** The rule is an effect annotation that the caller must also carry, the way Java's checked
exceptions or `async` coloring work. It is deliberately not whole-program analysis: each function is checked
alone, so results are local, fast enough for the editor, and stable when unrelated code changes.

### Unchecked code needs a justification: QCLR2011

The C# compiler doesn't check `unsafe` code (pointers, `fixed`, `stackalloc` into a pointer), what a native function
does, or calls into the APIs that bypass checks without needing an `unsafe` context. QCLR2011 makes each of these
carry a reviewer's reasoning beside it, as Rust's `// SAFETY:` comments do.

- **What needs a comment:** each `unsafe` modifier and block; each native import; each call into
  `System.Runtime.CompilerServices.Unsafe`, `MemoryMarshal`, `CollectionsMarshal`, `NativeMemory`, and `Marshal`
  (other than its error-code members).
- **Where:** a comment containing `SAFETY:` before the declaration with the `unsafe` modifier, the `unsafe` block or
  the import. An import may share one on its containing type. A call's comment goes on its statement, an enclosing
  statement or member, or (outside strict mode) its type.
- **Severity:** a warning in user projects. Because the rule is `NotConfigurable`, `TreatWarningsAsErrors` can't raise
  it either. Setting the build property `QClrSafetyCommentsAsErrors=true` reports it as an error, in strict mode.
  QCLR's own trusted libraries set it.

**It found real bugs.** Writing the first comments, a reviewer has to state why the code is sound, and three times
that statement turned out false:
- the Ov5647 camera driver's GPIO accessors didn't bound the pin number, so a negative pin read or wrote outside the
  register mapping;
- the latency histograms in two samples clamped their index only at the top, so a negative value indexed before the
  buffer;
- `UvcReassembler.Copy` used `memcpy` on the assumption that two spans couldn't overlap, but its `Push` method was
  public. It now uses `memmove`.

## Ferrocene's Safety Manual, section 9

[Ferrocene](https://ferrocene.dev/) is the qualified Rust toolchain (ISO 26262, IEC 61508, IEC 62304). It doesn't
publish separate coding guidelines. Its rules for unsafe code are in its Safety Manual, section 9,
["Handling Unsafety"](https://public-docs.ferrocene.dev/main/safety-manual/rustc/unsafety.html). Constraint
`RUSTC_CSTR_0100_UNSAFETY` makes section 9 mandatory for its users. (When we read it on 2026-12-12 it was an unsigned
draft on the development branch. The summary below is ours.)

C# has the same split as Rust: the compiler checks safe code, but not `unsafe` code or native imports. So QCLR's
trusted libraries, QClr.Rt (Tier 0's core library), QClr.Qnx.Mono (the Mono tier's QNX natives) and
QClr.PiHw.Framebuffer.Mono, follow section 9
as the rules below ([ADR 0006](internal/agent/decisions/0006-unsafe-code.md)). The build enforces the parts a tool
can check.

| Section 9 asks | QCLR's rule | Enforced by |
|---|---|---|
| 1. Avoid known undefined behaviour | A checklist of C#'s undefined-behaviour cases (below), applied in every review of unchecked code | review |
| 2. Use the core library's unsafe API before writing new unsafe code | An order of preference: safe C#; then `Span`/`ReadOnlySpan` and QClr.Rt's checked types (`SharedMemory`, `FileWriter`); then `MemoryMarshal` on spans; then pointers. A module's comments say why it needs the level it uses | review |
| 3. Keep unsafety within one module, each doing one task | Each file with unchecked code starts with a `// SAFETY MODULE:` header naming its one task. Native C and assembly files too | `tools/qclr_tcb.py --check` |
| 4. Assertions, preconditions and invariants | Each header lists its preconditions. Each is enforced by a check that fails fast, by the type (span lengths), or is the caller's stated contract | review; fail-fast tests |
| 5. Safety comments in unsafe code and its clients | QCLR2011, as an error and in strict mode, with no suppression: `qclr_tcb.py --check` also refuses `[SuppressMessage]` and `#pragma` for it | the build |
| 6. Review by two senior engineers or a third party, of the whole module | Two independent automated code-review passes, the second not shown the first's findings, then the user's review | the task's review record |
| 7. Unit-test the unsafe code and its clients, and integration-test them | Each header names its tests as `path:check`; each must exist | `qclr_tcb.py --check` |
| 8. Plan mitigations | Each header names them: bounds checks before pointer use, fail-fast exit codes, sealed shared memory, generation-checked handles, the QNX process boundary between tiers, the watchdog | review |

The module header looks like this:

```csharp
// SAFETY MODULE: <the one task>.
// Preconditions: <what must hold, and who ensures it>
// Tests: <path>:<check>, ...
// Mitigations: <what limits the damage if a precondition fails>
```

**C#'s undefined-behaviour checklist (item 1):**
- a pointer or reference outside its object, or past a span's length;
- a span or pointer that outlives its stack frame or mapping;
- misaligned access, especially to device registers or shared memory;
- unsynchronized shared memory (use `SharedMemory`'s barriered 32-bit accessors);
- reading uninitialized `stackalloc` memory;
- type confusion through `Unsafe.As`, `MemoryMarshal.Cast`, array covariance, a span of a reference type over raw
  memory, or overlapping fields of an explicit layout;
- freeing native memory twice, or using it after it's freed;
- a native function called outside its contract (lengths, NUL termination, ownership);
- a P/Invoke signature or ABI mismatch;
- C struct layout drift: pin layouts with `_Static_assert`, as `tools/qnx-ipc/qnx_ipc_client.c` and
  `tools/qnx-i2c/fake_i2c.c` do;
- `errno` read after another call has overwritten it;
- a call that isn't async-signal-safe in a signal handler.

**The first audit (2026-12-12)** applied these rules to QClr.Rt (98 findings) and QClr.Qnx.Mono (38). It found and
fixed:
- **unchecked array covariance** in the runtime's array-store helpers. Safe code could in principle have put an
  array where a string belonged. This was unreachable at the time, since Tier 0 can't create a non-empty array of
  references, but it's now checked as defence in depth;
- **an overflow misreported** by `Math.MultiplyChecked(long)` (unreachable on QCLR's 64-bit targets, where the JIT
  checks a long multiply inline);
- **`Span(void*, int)` accepting a reference type**, which is type confusion over raw memory;
- **a race in `SharedMemory.Create`**: another process could resize the object between `ftruncate` and the seal.

Narrowing `unsafe` from whole types to the members that need it cut QClr.Rt's unchecked lines from 1,153 to 917, and
QClr.Qnx.Mono's from 1,015 to 426.

**The claim we make:** QCLR's handling of unsafe code in QClr.Rt and QClr.Qnx.Mono is modelled on Ferrocene's Safety
Manual section 9 (draft), with automated review in place of the second senior engineer. QCLR is not a qualified or
certified toolchain. The "automated" qualifier goes once a human second reviewer takes item 6.

## The trusted-base inventory

`python -I tools/qclr_tcb.py` counts, for each project, what the compiler checks and what it trusts. Run on
2026-12-14:

| Project | C# lines | unchecked C# | unsafe sites (with SAFETY) | native imports | unchecked calls | `[Allocates]` | C/asm lines | checked by |
|---|---:|---:|---:|---:|---:|---:|---:|---|
| QClr.Rt | 2015 | 917 | 36 (36) | 54 | 34 | 27 | 453 | QCLR2011 (error) |
| QClr.Usb | 1306 | 288 | 6 (6) | 14 | 0 | 14 | 616 | analyzer |
| QClr.Qnx.Mono | 1032 | 426 | 19 (19) | 35 | 5 | 0 | 0 | QCLR2011 (error) |
| QClr.PiHw.Framebuffer.Mono | 365 | 24 | 0 | 12 | 7 | 0 | 0 | QCLR2011 (error) |
| Webcam example | 199 | 0 | 0 | 0 | 0 | 2 | 616 (shim) | analyzer, no unsafe |
| CameraFeed example | 681 | 0 | 0 | 0 | 0 | 3 | 616 (shim) | analyzer, no unsafe |
| Ov5647 driver example | 673 | 331 | 4 (4) | 0 | 0 | 7 | 0 | analyzer |

All the projects the analyzer checks, including three smaller Tier 0 examples not shown here (Ultrasonic, PanTilt and
RtHello): 6,713 C# lines, of which 2,121 are unchecked, plus 1,069 lines of C and assembly in 4 files. Webcam,
CameraFeed and RtHello are applications with no unchecked C# at all: all of QCLR's own code below them is in the
inventory, and the rest is libc, libusbdi and the kernel. The tool also lists the Mono and nanoCLR examples (1,234 C#
lines, 224 unchecked) as "C# compiler only": the compiler checks their safe code, but no QCLR safety rule runs on them.
They're left out of this table.

## What it can't check

**Not followed by QCLR2010:**
- calls through function pointers;
- native code, which is trusted to be marked;
- a generic `where T : IDisposable` call to `Dispose`;
- a class's implicit constructor calling a marked base constructor;
- `foreach` element conversions and compound-assignment conversions;
- collection expressions' builders, and list patterns' `Length` and indexer;
- top-level statements, which can't carry an attribute: put allocating start-up in a marked `Main`.

**Not seen by the subset rules (QCLR2001–QCLR2009), and caught at link time instead (QCLR1063):**
- a default interface method called on a struct through a constrained generic call, which boxes;
- `base.GetHashCode()` or `base.Equals(…)` inside a struct, which boxes `this`;
- `GetHashCode`/`Equals` on a constrained `T` whose struct doesn't override them;
- a multi-dimensional array type that is only declared, never created (ILCompiler fails, QCLR1062).

**Not predicted:** whether ILCompiler's escape analysis would have put an object on the stack. The analyzer reports
every `new` of a class, even ones the compiler might have optimized away.

**Not seen by QCLR2011:** `[StructLayout(LayoutKind.Explicit)]` with overlapping fields, and `[SkipLocalsInit]` with
`stackalloc`. Neither needs an `unsafe` context. Review catches them through the checklist, and neither occurs in
QCLR's libraries today.

**Not memory-safety bugs, but still possible from safe code:**
- **closing a raw descriptor that something else owns.** `Libc.Close` and `Pulses.Disconnect` take raw integers, so
  safe code can close a descriptor a `FileWriter` holds, which then writes to whatever reuses the number;
- **logic errors in hardware access.** The analyzer can check that a register access stays inside its mapping, but
  not that the value written is the right one.

**Outside its scope:**
- **the native code itself:** the C shims, libc, libusbdi, TFLite, the QNX kernel;
- **timing.** The analyzer says nothing about worst-case execution time, priority inversion or deadlock. QNX's
  scheduler and measurement cover those (see [Determinism.md](Determinism.md));
- **the Mono and nanoCLR tiers.** The analyzer runs on Tier 0 projects, and in safety-only mode on QCLR's own trusted
  libraries. Mono application code isn't checked today. [Determinism.md](Determinism.md) describes how it could be.

## Limits QCLR shares with Rust

Rust has the strongest mainstream static safety guarantees, and Ferrocene builds its qualification on them. Many of
QCLR's limits are Rust's too, because they come from the boundary with hardware and C, not from the language.

| Limit | Rust | QCLR Tier 0 |
|---|---|---|
| **Foreign code is trusted.** The compiler can't see inside a C library | foreign functions are `unsafe` to call unless the binding's author declares them `safe` (Rust 1.82 and later); either way, correctness rests on that author | every `DllImport` needs a `SAFETY:` comment; correctness rests on the binding's author |
| **Kernel and hardware APIs hand out raw memory.** `mmap`, DMA buffers, device registers, shared memory with other processes | raw pointers in `unsafe` blocks, wrapped in safe types by hand | the same, wrapped in `SharedMemory`, `FileWriter` and QClr.Usb's caller-owned spans |
| **Hardware mutates memory concurrently.** A DMA engine or another process writes while you read | outside the borrow checker's model: `volatile` reads in `unsafe` | outside C#'s model: barriered accessors in trusted code |
| **Escape hatches in the standard library.** | `unsafe` functions, `transmute`, `from_raw_parts` | `Unsafe`, `MemoryMarshal`, `NativeMemory` (flagged by QCLR2011) |
| **Run-time checks remain.** Bounds checks fail at run time, not compile time | a panic | fail fast |
| **Leaks are safe.** Forgetting to release a resource isn't a memory-safety violation | `mem::forget` and reference cycles are safe | not releasing a channel or mapping is safe; QCLR2010 makes the place it was acquired visible |
| **Integer overflow** | wraps silently in release builds unless overflow checks are on | wraps silently in C#'s default `unchecked` context; `checked` arithmetic is opt-in |
| **Stack overflow** | detected at run time on hosted platforms (`std`), then abort | detected at run time by QClr.Rt's fault handler, which reports it from an alternate signal stack and exits (the main thread only, today) |
| **Timing, deadlock, priority inversion** | not part of Rust's guarantees | not part of the analyzer's |
| **Unsafe code must be justified by people.** The compiler can require a comment, not check that it's true | Clippy's opt-in `undocumented_unsafe_blocks` lint; Ferrocene requires review | QCLR2011; ADR 0006 requires review |

**Where Rust is stronger:**
- **Ownership and borrowing on the heap.** Rust's borrow checker prevents use-after-free and aliasing bugs for heap
  data. C# has no equivalent, and only checks lifetimes for `ref`s and `ref struct`s such as spans. Tier 0 avoids
  needing one by having no heap.
- **Data races.** Rust's `Send` and `Sync` traits rule out data races at compile time. C# has nothing like them.
  QClr.Rt provides no threads, which mostly avoids the question on Tier 0; a program that creates one through libc's
  `pthread_create` gets no data-race checking. The Mono tier is fully multi-threaded.
- **Null.** Rust has no null references. In C#, null is checked at run time, and nullable reference types give only
  warnings.
- **Tooling for undefined behaviour.** Rust has Miri, an interpreter that detects many kinds of undefined behaviour in
  `unsafe` code.
  .NET has no equivalent.

**Where QCLR adds something Rust doesn't have by default:**
- **Allocation as a checked effect.** Rust's type system doesn't track allocation. `#![no_std]` without the `alloc`
  crate removes the heap for a whole crate, the same choice Tier 0 makes for a whole program, but there's no way to say
  "this function, and everything it calls, doesn't allocate" while other functions in the same crate do. Run-time
  crates such as `assert_no_alloc` check that only by running the code. QCLR2010 checks it per function at compile
  time, and covers kernel resources, not just heap memory.
- **Rules imposed by the toolchain, not the project.** A Rust project can make its own lints unbreakable with
  `#![forbid(...)]`, but the project chooses. QCLR's rules are always on, and turning the analyzer off produces a
  warning in every build. QCLR's rules can't be silenced,
  and turning the analyzer off produces a warning in every build.
