## Inspiration
 Garbage-collected memory managed language runtimes like the JVM and .NET have several desirable safety properties, but have typically been excluded from embedded realtime development due to the unpredictability and latency of their automatic garbage collection and threading schemes. However ongoing work on standards like the [Real Time Specification for Java](https://www.aicas.com/rtsj-2/) and the development of vendor runtimes like [JamaicaVM](https://www.aicas.com/products/jamaicavm/) and [PTC Perc](https://www.ptc.com/en/products/developer-tools/perc) have shown that using high-level memory-managed languages like Java for realtime application development is a reality today, with all the safety and productivity benefits these languages bring. 
 
 Both [Google](https://www.chromium.org/Home/chromium-security/memory-safety/) and Microsoft [reported](https://www.zdnet.com/article/microsoft-70-percent-of-all-security-bugs-are-memory-safety-issues/2) in 2019 that 70% of security issues are memory-safety issues. With the ubiquity and threat of AI-driven exploits of C/C++ code, the need to integrate AI into embedded systems, and the worldwide popularity of .NET, a managed language runtime with a massive developer base that supports industry standard AI inference libraries like Google's TensorFlow Lite and Microsoft's ONNX Runtime, and can also support the performance and reliability and [determinism](https://github.com/allisterb/qclr/blob/master/docs/Determinism.md) needed for realtime application requirements and deadlines is an attractive proposition for increasing the reach of QNX.
 
## What it does
QCLR is a complete open-source .NET runtime and development environment for QNX 8.0 designed for memory-safe time-critical applications. QCLR's goal is to bring all the advantages of memory safety and static typing and portability and access to one of the world's top enterprise development ecosystems to QNX, while retaining the reliability and latency-sensitivity and determinism necessary for realtime applications.

![](https://imgur.com/q6hDy3q.png)
The QCLR runtimes provide multiple tiers of .NET support with different garbage collection and latency and resource usage and compatibility characteristics suitable for different embedded realtime requirements, while providing access to native QNX features like IPC message passing, pulses, shared memory, and signals.

**QCLR Tier 0** compiles single-threaded C# code to native `aarch64` or `x86_64` code without a managed runtime and dynamic memory allocation, using Microsoft's [AOT compiler](https://www.nuget.org/packages/Microsoft.DotNet.ILCompiler#readme-body-tab). AOT compilation to native code does not inherently break C#’s memory safety as native code emitted by ILCompiler still enforces array bounds checks, type checks, null checks, and `ref`-safety escape and scoped lifetime rules. What can compromise memory safety is crossing the FFI/hardware boundary and calling native QNX C API functions like `usbd_alloc`, which return raw memory pointers with manual lifetimes and concurrent hardware mutations. No language that targets QNX including [Ferrocene Rust](https://ferrocene.dev/) can fully solve this at a language level. 

QCLR use static analysis via Roslyn Analyzers and runtime safeguards to mitigate these memory safety issues. QCLR's handling of unsafe code in QClr.Rt and QClr.Qnx.Mono is modelled on [Ferrocene's Safety Manual](https://public-docs.ferrocene.dev/main/safety-manual/rustc/unsafety.html) section 9, with automated agentic review in place of the second senior engineer.


**QCLR Tier 1** is a port of the [nanoCLR .NET runtime](https://github.com/allisterb/nf-interpreter/tree/qclr) to QNX together with an incremental garbage collector based on principles from the Perc and JamaicaVM JVM garbage collectors. nanoCLR is the .NET runtime provided by the [nanoFramework](https://nanoframework.net/) project that supports a subset of the standard .NET runtime library and is designed for resource-constrained embedded devices and .NET programs that require runtime library support like .NET generic collections but need lower resource usage and better latency than the standard .NET runtime gives. 

**QCLR Tier 2** supports managed code and NuGet packages that target the full .NET 10 framework on QNX. Tier 2 support is based on a port of the [Mono .NET runtime](https://github.com/allisterb/runtime/tree/qclr/src/mono) to QNX. 

This tiered support allows .NET developers to write and port code that takes optimal advantage of QNX's unique architecture and features, and supports hybrid architectures for embedded solutions where .NET programs can run standard priority tasks like computer vision or voice recognition or data management, and communicate with higher-priority realtime threads in programs written in C# or C/C++ that interface with hardware. Development teams can reuse their existing .NET knowledge and skills and code and reduce the time and engineering effort required for developing realtime QNX solutions. 
![](https://imgur.com/IxUwY4Z.png)
The QCLR development tools allow developers to easily target QNX from their existing IDEs like Visual Studio and Visual Studio Code and JetBrains Rider, while re-using their existing .NET IDE knowledge and projects and code and package dependencies. Developers work with standard .csproj projects using a [custom QCLR MSBuild SDK](https://www.nuget.org/packages/QClr.Sdk/0.2.2-preview) with all usual IDE features and conveniences, and can build for QNX targets and deploy and run over a network right from their IDE without installing any custom extensions. 
![](https://imgur.com/kzYBXop.png)
The dedicated [QCLR extension](https://marketplace.visualstudio.com/items?itemName=AllisterBeharry.qclr-toolkit) also allow developers to debug .NET applications on a QNX device from Visual Studio Code on its supported platforms. 
![](https://imgur.com/1JauLFT.png)

Developers can also trace and view information on garbage collection for .NET processes on QNX from inside the IDE:
![](https://imgur.com/UMe3Z7Z.png)

For Tier 0 code the SDK also includes a dedicated Roslyn Analyzer that only allows the subset of C# supported for native compilation and shows IDE errors when a developer writes C# that dynamically allocates memory or is otherwise not supported for native compilation, or that violates memory safety practices. Detected memory-safety errors surface at design time in the editor rather than at compile time.
![](https://imgur.com/6U4izff.png)
Using QCLR teams can:

* **Rely on a high-level language that also supports performance-intensive and realtime tasks** Unlike Python, QCLR C# code is statically-typed and supports high-performance features like multithreading, async execution, and JIT compilation using its standard runtime, and also using AOT compilation to native code with a minimal runtime for realtime application requirements. C# code also supports advanced [static analysis](https://github.com/allisterb/qclr/blob/master/docs/StaticAnalysis.md) allowing additional safety guidelines to be enforced in the IDE at design-time.


* **Reuse existing .NET skills and knowledge for QNX embedded development**. Develop QNX apps on one of the world's top ecosystems of developers, libraries, tools, and APIs. Reduce training and hiring effort for embedded development and increase the value of existing knowledge and code and libraries.
* **Reduce software defects and engineering effort for secure systems** Use a statically-typed, memory-safe language to eliminate large classes of manual memory-management and dynamic typing errors. Spend less engineering time on type mismatches, memory management and corruption, and related debugging and testing and reduce the cost and risk of software defects.
* **Cut embedded development time** Reuse .NET skills, applications, libraries, and standardized APIs instead of building and maintaining separate software stacks. Reduce development efforts, shorten time-to-market, and make existing engineering expertise productive on QNX targets.

## How it works

QCLR provides both a .NET runtime environment and a .NET development environment for QNX.

### .NET Runtime Environment
.NET support in QCLR is divided into tiers each represented by a framework moniker in a .NET project's MSBuild project file. You reference the QClr.Sdk package as your project's SDK and then use the target framework moniker to identify which runtime you are targetting which tells the QClr SDK how the project must be built.

### Tier 0
Framework moniker: `netrt1.0`

`netrt1.0` is designed for realtime deterministic QNX processes. C# code is compiled to native `aarch64` or `x86_64` code by Microsoft's [ILCompiler](https://www.nuget.org/packages/Microsoft.DotNet.ILCompiler/10.0.15#readme-body-tab). No dynamic memory allocation and only a [minimal runtime](https://github.com/allisterb/qclr/tree/master/src/QClr.Rt) is supported for `netrt1.0` applications consisting of C# language support and bindings to QNX native libraries for operations like message passing. A Roslyn static analyzer enforces rules on allowed C# code and memory safety.

The following rules for Tier 0 messaging are enforced by API defaults:
 - Tier 0 never blocks on a lower tier. It sends pulses, or writes shared memory and pulses. Both managed tiers
  create channels that hold a sender until the reply, so a `MsgSend` from Tier 0 to Tier 2 could wait out a GC. Tier 0 doesn't do that.
- Pulses go out at the receiver's priority, not Tier 0's. Otherwise the receiving runtime and its GC would run at
  Tier 0's priority. `Pulses.Send` takes the priority explicitly.
- Channels are fixed-priority by default, so a low-priority client can't drag a Tier 0 thread down through QNX's
  priority inheritance.
- `name_open` waits for the server, so it's for start-up only.
- Shared memory from another process is untrusted: Tier 0 validates what it reads, and seals what it publishes.
- A crashed or stalled lower tier can't affect Tier 0: they're separate processes.


You can read a full writeup of the QCLR Tier 0 implementation [here](https://github.com/allisterb/qclr/blob/master/docs/Tier0.md) and the static analyzer [here](https://github.com/allisterb/qclr/blob/master/docs/StaticAnalysis.md).
#### Tier 1

Framework moniker: `netnano1.0`

`netnano1.0` runs on nanoCLR, the .NET runtime of the [.NET nanoFramework](https://www.nanoframework.net/) project, ported to QNX 8.0. nanoCLR is a small interpreter, about 1 MB on the target, built for resource-constrained devices. It runs nanoFramework's class library, which includes generics and generic collections. It suits programs that need more of .NET than Tier 0 allows, but more predictable latency and lower resource use than the full .NET runtime.

The QCLR [fork](https://github.com/allisterb/nf-interpreter/tree/branch/qclr) replaces nanoCLR's timing and garbage collection for realtime use on QNX:

- QNX kernel timers instead of a polling tick. Thread scheduling and `Thread.Sleep` run on QNX kernel timers that deliver pulses, at sub-tick resolution (`TIMER_TOLERANCE`). On QEMU, sleeper lateness fell from 2 ms to about 0.2 ms.
- An incremental, paced garbage collector. nanoCLR's original collector stops the world: on a 40 MiB heap, a collection paused for about 24 ms. QCLR adds an incremental mark-sweep collector, based on ideas from the Perc and JamaicaVM realtime JVMs, On QEMU with this collector, sleeper p99 lateness stayed under 0.2 ms on a 40 MiB heap, against 17–21 ms stop-the-world. 

You can read a full writeup of the QCLR Tier 1 implementation [here](https://github.com/allisterb/qclr/blob/master/docs/Tier1.md).

#### Tier 2

Framework moniker: `net10.0`

`net10.0` runs on the Mono runtime v10.0.15 [ported](https://github.com/allisterb/runtime/tree/qclr) to QNX 8.0. It runs ordinary .NET 10 code and NuGet packages, with Mono's JIT and the standard .NET 10 class library.

Porting meant fixing places where QNX behaves differently from Linux:
- Sockets: .NET's socket event loop uses an event port built on QNX's `ionotify`.
- Condition waits: on QNX they return early when a signal arrives. Mono now re-checks its deadlines, so GC signals don't cut sleeps short.
- Thread priorities: they map onto QNX priorities.

Mono's library test suites run on QNX with no unexplained QNX-only failures.

Packages with native dependencies, such as TensorFlow Lite or ONNX Runtime, use QNX's own builds of those libraries from QNX's package repository. The application's project file says where the native libraries are for NuGet packages, e.g.:

```xml
<QClrRunEnvironment Include="LD_LIBRARY_PATH" Value="/data/qclr-py/usr/lib" />
```

Tier 2 uses Mono's standard garbage collector which is generational and stops the world for each collection. Its pauses are short when a program allocates little, but they can't be bounded. In our TFLite benchmark, an allocating loop paused for about 0.5–2.3 ms per collection, while an allocation-free loop never collected. We also ported Unity's fork of the [Boehm](https://github.com/allisterb/bdwgc/) collector to QNX as a build option, and measured it:
- stop-the-world pauses of about 6 ms;
- final pauses of 11–15 ms in incremental mode.

Neither collector is bounded enough for hard realtime work, which is why QCLR splits work across tiers. Tier 2 handles vision, inference and data, and talks over message passing to Tier 0 or Tier 1 processes that hold the deadlines.

Mono's GC pauses can be traced from VS Code: Add `"trace": true` in launch.json, or pass `-p:QClrTrace=true` to `dotnet run`. The trace records every stop-the-world pause and the VS Code extension shows them in a GC pauses panel.

You can read a full writeup of the QCLR Tier 2 implementation [here](https://github.com/allisterb/qclr/blob/master/docs/Tier2.md).

---
QCLR tiers are design to support hybrid architectures with multiple processes running with different priority threads communicating via message passing. Processes that interface with hardware will typically run on Tier 0 while processes that run high-latency tasks like computer vision or data management run on Tier 2 where they can take advantage of the full .NET framework runtime libraries and package support. All QCLR runtimes support QNX message passing from C#: `Channel`, `Connection.Send`/`SendPulse`, and reply/error. Implemented with `name_attach`, `MsgReceive`, `MsgReply`, `MsgSend` and `MsgSendPulse`.




All QCLR packages are [published](https://www.nuget.org/packages?q=qclr) on NuGet and can be installed and used using standard .NET package management and development tools.

```
# Install the template package
dotnet new install QClr.Templates::0.2.2-preview

# Create a new Tier 2 projeect
dotnet new qclr-net10 -n hello`
cd hello

### Add a qclr.targets.json file to your project dir with your remote QNX targets
...

# Deploy and run the project on QNX
dotnet run
```
### .NET Development Environment

#### .NET Project SDK
[QClr.Sdk](https://www.nuget.org/packages/QClr.Sdk/0.2.2-preview) is a custom [MSBuild project SDK](https://learn.microsoft.com/en-us/visualstudio/msbuild/how-to-use-project-sdk?view=visualstudio) that allows .NET developers to develop for QNX and deploy their projects to remote targets without having to install any additional libraries or tools and from any IDE. When a .NET developer sets their project's SDK to `QClr.Sdk` e.g.
```xml
<Project Sdk="QClr.Sdk/0.2.2-preview">
```
MSBuild automatically downloads all the required packages and tools without any further steps required by the developer. Building the project will automatically use the [QCLR runtime](https://www.nuget.org/packages/QClr.Runtime.NanoClr.Qnx/) library packages, and for Tier 0 `netrt1.0` projects the [AOT compiler](https://www.nuget.org/packages/Microsoft.DotNet.ILCompiler) library packages and the QNX SDP tools from the `QNX_HOST` env var location. If the developer adds a `qclr.targets.json` file to their project directory then they can also invoke the MSBuild deploy and run tasks from their IDE or command-line to deploy their code over SSH, run it and view the console output from their IDE or command-line without requiring an extension to be installed.
![](https://imgur.com/ZcPCmR2.png)

#### .NET Debugging
.NET code for all QCLR tiers can be [debugged](https://github.com/allisterb/qclr/tree/master/src/QClr.Debug) by the QCLR [Visual Studio Code extension](https://marketplace.visualstudio.com/items?itemName=AllisterBeharry.qclr-toolkit). 
![](https://imgur.com/mkyidqU.png)

Tier 0 debugging on Visual Studio Code relies on the QNX Toolkit's own GDB remote native code debugging tools to debug C# code compiled to native code on a QNX target. 
![](https://imgur.com/9F4ceBE.png)
Tiers 1 and 2 rely on a DAP adapter connecting to the nanoCLR and Mono runtimes on QNX targets.
![](https://imgur.com/6HmOhbO.png)

## Static analysis and automated review in QCLR

QCLR's Tier 0 compiles C# to a native QNX executable with no heap and no garbage collector. A large part of what makes that usable, and what makes its safety claims
checkable, is a [Roslyn analyzer](https://learn.microsoft.com/en-us/visualstudio/code-quality/roslyn-analyzers-overview?view=visualstudio) that runs in the editor and in every build. QCLR uses C#'s compiler and its own analyzer to **reduce, not eliminate**, memory-safety bugs. Native compilation
itself isn't the problem as Rust compiles natively also but neither language can check code in QNX's native libraries that perform allocations and return pointers. What matters is which code is **checked**, which is **checked at run time**, and
which is **trusted**:

| | What | By |
|---|---|---|
| Checked at compile time | No pointers in a program with `AllowUnsafeBlocks=false` | the C# compiler (CS0227) |
| | Span and `ref` lifetimes: a span can't outlive what it points at | C#'s ref-safety rules |
| | No heap, so no use-after-free or double free of managed memory | QCLR2001–QCLR2004 rules|
| | No allocation reachable from code not marked `[Allocates]` | QCLR2010 rule|
| | Every piece of unchecked code carries a written justification | QCLR2011 rule|
| Checked at run time | Array and span bounds, null, casts: they fail fast | ILCompiler's output, QClr.Rt |
| Trusted | QClr.Rt's own unsafe internals, native shims (`qclr_rt.c`, `qclr_usbdi.c`), libc, libusbdi, the QNX kernel; `Unsafe`/`MemoryMarshal`; calls through function pointers | review, tests, the inventory below |

As with Rust's `unsafe`, the goal is a small trusted base that people can review, not one of zero size.

### Roslyn static analysis for memory safety

[QClr.Analyzers](https://github.com/allisterb/qclr/tree/master/src/QClr.Analyzers) is the Roslyn static analyzer library QCLR uses for Tier 0 memory safety. `QClr.Sdk` adds it as an `Analyzer` item to every `netrt1.0` project and it runs in every IDE and from the command-line at compile time before the ILCompiler runs. Detected errors display in the developer's IDE during editing.
![](https://imgur.com/PQkC7RP.png)

 The analyzer's C# [rules](https://github.com/allisterb/qclr/blob/master/docs/StaticAnalysis.md#the-rules) fall roughly into the following categories:

* Tier 0 C# code cannot allocate memoryl QCLR2001–QCLR2004

* Tier 0 has no exceptions: QCLR2005–QCLR2006

* Tier 0 does not provide certain language features: QCLR2007–QCLR2009

* Tier 0 has allocation as a declared effect: QCLR2010 

* Unchecked code needs a justification: QCLR2011

Static typing and the lack of a standard .NET runtime means missing types (`List<T>`, `Console`, LINQ, etc.) need no rule: the QClr.Rt runtime library doesn't define them, so the C# compiler already
reports them as not available in the editor.
#### Allocation as a declared effect

Tier 0 has no managed heap, but it still has to allocate: memory maps, shared memory, QNX channels and connections,
timers, USB transfer buffers. Most of these are unavoidable at start-up. In a control loop, though, they cost latency
and can fail. The JSF AV C++ coding standard (rule 206) allows allocation during initialization only, never in the
steady state, and MISRA C:2012 (rule 21.3) bans the standard library's heap altogether. QCLR2010
makes that rule checkable by static analysis:

- `[Allocates]` on a method, constructor or property declares that it may allocate or free memory or kernel resources. e.g.
```c#
    [Allocates]
    static int Main()
    {
        int count = 900, priority = DefaultPriority, red = DefaultRed;
        bool tracking = false;
```
- Only a function that is `[Allocates]` itself may reach one.  A function without the attribute, such as a
  control loop, is thereby checked not to reach allocation through C#.
  ![](https://imgur.com/PQkC7RP.png)
- Known allocating native functions that use the heap must be marked. A `DllImport` of the `malloc` family, `mmap`/`munmap` and the
  device and typed-memory forms, `shm_open`, channels, connections, `name_attach`/`name_open`, `pthread_create`,
  timers or interrupt attaches is an error without `[Allocates]`. 

The analyzer checks one method at a time across assemblies.  The rule is an effect annotation that the caller must also carry, the way Java's checked
exceptions or `async` coloring work. Each method is checked
alone, so results are local, fast enough for the editor, and stable when unrelated code changes.

#### Unchecked code needs a justification 

The C# compiler and QCLR analyzer do not check `unsafe` code (pointers, `fixed`, `stackalloc` into a pointer), what a native function
does, or calls into the APIs that bypass checks without needing an `unsafe` context. QCLR2011 makes each of these
carry a reviewer's reasoning beside it, as Rust's `// SAFETY:` comments do.

- **What needs a comment:** each `unsafe` modifier and block; each native import; each call into
  `System.Runtime.CompilerServices.Unsafe`, `MemoryMarshal`, `CollectionsMarshal`, `NativeMemory`, and `Marshal`.
- **Where:** a comment containing `SAFETY:` before the declaration with the `unsafe` modifier, the `unsafe` block or
  the import. An import may share one on its containing type. A call's comment goes on its statement, an enclosing
  statement or member, or (outside strict mode) its type.
- **Severity:** a warning in user projects. Because the rule is `NotConfigurable`, `TreatWarningsAsErrors` can't raise
  it either. Setting the build property `QClrSafetyCommentsAsErrors=true` reports it as an error, in strict mode.
  QCLR's own trusted libraries set this property.

### Automated review for memory safety
Static analysis alone cannot remedy memory safety issues. QCLR uses automated review by a agent of code the static analyzer cannot check. QCLR's handling of unsafe code is modelled on Ferrocene's Safety Manual section 9, with automated review in place of the second senior engineer.
#### Ferrocene's Safety Manual, section 9

[Ferrocene](https://ferrocene.dev/) is a qualified Rust toolchain (ISO 26262, IEC 61508, IEC 62304) and its rules for unsafe code are in its Safety Manual, section 9,
["Handling Unsafety"](https://public-docs.ferrocene.dev/main/safety-manual/rustc/unsafety.html). Constraint
`RUSTC_CSTR_0100_UNSAFETY` makes section 9 mandatory for its users. 

C# has the same split as Rust: the compiler checks safe code, but not `unsafe` code or native imports. So QCLR's
trusted libraries, QClr.Rt (Tier 0's core library), QClr.Qnx.Mono (the Mono tier's QNX natives) and
QClr.PiHw.Framebuffer.Mono, follow section 9
as the rules below). The build enforces the parts a tool
can check and an agent follows the manual's rules and provided tools when reviewing the unchecked code.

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
#### C# undefined-behaviour checklist
Item 1 is the C# undefined-behaviour checklist which an agent uses to flag unsafe code:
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


## What we learned
I learned a huge amount about QNX, porting .NET to different platforms, realtime systems, and what it takes to for software to control robots in the real world. 

## What's next for QCLR
* Publish Tier 1 latency controls work:  profiles, no-GC regions, statistics, MMU on NuGet
* Implement static analysis for Mono e.g a new attribute `[NoAllocation]`, goes on the methods that make up a real-time loop and the analyzer flags allocations that will trigger garbage collection.
* Runtime loop lateness profiling and visualization in Visual Studio Code
