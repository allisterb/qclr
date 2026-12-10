# Tier 0 sample (netrt1.0)

A Tier 0 program and a Tier 0 library (task 0017), for trying the `netrt1.0` target framework in Visual Studio and VS
Code. `App` runs a 1 kHz loop at `SCHED_FIFO` priority 50, pinned to CPU 0, and prints its wake-up lateness, using
`LatencyHistogram` from `Lib`. Both import QClr.Sdk by path from `src/QClr.Sdk`.

- `Tier0Sample.sln`: App, Lib, and QClr.Rt (the system module) in a QCLR solution folder.
- Builds need the QNX SDP: `App.csproj` uses `D:\qnx800` unless `QNX_HOST` is set or you pass `-p:QClrQnxSdp=…`.
- ILCompiler comes from the NuGet cache: `dotnet restore tests/tier0/Ilc.csproj` once.

## Build and run

```powershell
dotnet build tests/tier0/Sample/Tier0Sample.sln
```

The executables are `App/bin/Debug/netrt1.0/qnx/x86_64/App` and `…/aarch64/App`.

`dotnet run` needs a qclr-run target. If you have none yet, add the QEMU guest (or the Pi, `192.168.8.127`):

```powershell
dotnet src/QClr.Run/bin/Debug/net10.0/qclr-run.dll target add qemu --host 192.168.8.202 --identity $HOME\.ssh\qflat_qnx_vm --known-hosts D:\qflat-dap\step1\known_hosts --root /tmp/qclr
```

```powershell
dotnet run --project tests/tier0/Sample/App -- 2000
```

On the QEMU guest the median lateness is about 130 µs (the hypervisor's timer delivery); on the Pi 4, about 3 µs.

## Debugging in VS Code with the QNX Toolkit

A Debug build carries DWARF debug info (`QClrNativeDebug`, on by default for Debug; Release is unchanged). So QNX's
own VS Code extension (the QNX Toolkit, debug type `qnx-gdb`) can debug the program at the C# source level, through
the SDP's GDB and the target's `qconn` (task 0018, route A).

**Prerequisites:**
- The QNX Toolkit installed and pointed at your SDP (`qnx.sdpPath`, or *QNX: Select SDP*).
- Your SDP licence active: the Toolkit checks it out before every debug session.
- The target running `qconn`, as QNX development images do (port 8000). qconn accepts anyone on the network as
  root, so use it only on development targets.

**Setup:** open this folder in VS Code and add `.vscode/launch.json`. The repository ignores `.vscode`, so here is its
content:

```json
{
    "version": "0.2.0",
    "configurations": [
        {
            "name": "Tier 0 App on QNX (x86_64, QNX Toolkit)",
            "type": "qnx-gdb",
            "request": "launch",
            "preLaunchTask": "build Tier 0 sample",
            "program": "${workspaceFolder}/App/bin/Debug/netrt1.0/qnx/x86_64/App",
            "upload": true,
            "remotePath": "/tmp/qclr-tier0-App",
            "args": ["2000"],
            "qnxtarget": "192.168.8.202:8000"
        }
    ]
}
```

- **`qnxtarget`:** your target's `host:8000`, or the name of a Target Navigator target. The first launch with a
  `host:port` adds it to the Toolkit's Target Navigator.
- **An aarch64 target** (the Pi): `program` is `…/qnx/aarch64/App`. The Toolkit picks the SDP's `nto<cpu>-gdb` from
  the target's CPU, so no `gdb` path is needed.
- **`upload`:** must be given. The Toolkit's schema says it defaults to true, but VS Code doesn't apply schema
  defaults to launch configurations, and without it the program is never copied ("No such file or directory").
- **`remotePath`:** a name of its own. Before a launch, the Toolkit offers to stop any target process with the same
  file name, and it replaces the file at that path.
- **The build task:** `preLaunchTask` names a `.vscode/tasks.json` task running
  `dotnet build Tier0Sample.sln -c Debug`; leave it out to build by hand.
- **The Toolkit's project prompt:** the Toolkit discovers C/C++ sources (here QClr.Rt's `qclr_rt.c`, which the Tier
  0 build copies into `obj/` to link) and offers to generate a QNX project ("Select type of project template to
  generate"). This project is built by dotnet, so turn that off in `.vscode/settings.json`:
  `{ "qnx.projects.autoConfigure": "no" }`.
- **Trust the folder:** in VS Code's Restricted Mode, tasks and debugging are off.
- **Locals:** some show `<optimized out>`, since Tier 0 is always compiled with ILCompiler's `-O`.
- **Not yet:** VS Code without the QNX Toolkit. Visual Studio has its own route (below).

**Measured:** in VS Code with the QNX Toolkit, on the QEMU x86_64 guest and on a Raspberry Pi 4 (aarch64):
- the upload and launch;
- breakpoints in `Program.cs` and in `Lib/LatencyHistogram.cs`, with the call stack through the library and `Main`
  down to `qclr_rt.c`, and locals;
- the program running on to a normal exit.

Time spent stopped at a breakpoint shows up as missed periods in the program's output: the 1 kHz schedule keeps
running while the program is paused.

**Known limit:** the QNX GDB target can't be interrupted through GDB's MI interface while the program runs, so Pause
and adding a breakpoint mid-run may not work; set breakpoints before starting. QNX lists a similar Windows issue for
the Toolkit. Measured in Visual Studio (task 0019); not checked with the Toolkit itself.

## Debugging in Visual Studio 2022

With the QCLR extension (`src/QClr.Vsix`), F5 on `App` debugs it on the target (task 0019). The extension:
1. builds with `-t:QClrWriteNativeDebugOptions`, with the output going to the **QCLR** pane of the Output window;
2. starts Visual Studio's own native MI debugger (MIEngine) with the options that writes;
3. removes the uploaded program from the target when the session ends.

MIEngine runs the extension's `qclr-gdb`, which runs the SDP's GDB against the target's `qconn`.

**Prerequisites:**
- **A qclr-run target** (above). Its `qconnPort` defaults to 8000; set another with `target add --qconn-port`.
- **The target running `qconn`.** It's an open, unauthenticated root port, so use it only on development targets.
- **A Debug build.** Release has no debug info and is refused (QCLR1069).
- **MIEngine**, which comes with Visual Studio's .NET or C++ debugging.

**A launch profile** in `App/Properties/launchSettings.json` sets the target and the program's arguments:

```json
{ "profiles": { "QNX": { "commandName": "QClr", "target": "qemu", "args": [ "30000" ] } } }
```

**What works:**
- breakpoints in `Program.cs`, in `Lib`, and in QClr.Rt's `qclr_rt.c` (the build compiles a copy in `obj\`, and the
  options map it back);
- stepping, the call stack and locals;
- Break All and Stop while the program runs, and breakpoints added while it runs.

A fail-fast (`Runtime.Fail`, a checked overflow) stops at `qclr_rt_fail` as an exception. On x86_64, a divide by zero
or a null dereference stops first at the C# line as SIGFPE or SIGSEGV.

**Limits:**
- The program gets qconn's environment, so `QClrRunEnvironment` isn't passed (QCLR1070 says so); `dotnet run` passes it.
- The local path must be ASCII: the SDP's GDB can't open others as MIEngine sends them.
- The upload is a file in the target's `/tmp`. If VS closes mid-session it stays there:
  `qclr-run gdb-clean /tmp/qclr-debug-…` removes it.

**By hand:** `dotnet build App -c Debug -t:QClrWriteNativeDebugOptions -tl:off` prints a
`Debug.MIDebugLaunch /Executable:… /OptionsFile:…` line for VS's Command Window.

## Tier 0's subset, checked as you type

Tier 0 compiles a subset of C#: no heap, no exceptions, no string operations. The Tier 0 analyzer (task 0020) marks
what falls outside it while you edit, in Visual Studio, VS Code and `dotnet build`, before ILCompiler runs. The link-time
check (QCLR1063) stays the final word.

| Rule | Reports | Instead |
|---|---|---|
| QCLR2001 | `new` of a class, anonymous types, `new T()` | a struct; `stackalloc`; an object created once in a `static readonly` field |
| QCLR2002 | arrays created at run time (`new int[n]`, `[1, 2]`, `params`), multi-dimensional arrays | `Span<T>` over `stackalloc`; a `static readonly` array of constant numbers (see below) |
| QCLR2003 | boxing: a struct as `object` or an interface, `Equals`/`GetHashCode` a struct doesn't override, `is IThing` on a struct | generics constrained to the interface |
| QCLR2004 | lambdas, method groups converted to delegates, events | function pointers (`delegate*`, `&Method`) |
| QCLR2005 | `throw` | `Runtime.Fail(reason, message)` |
| QCLR2006 | `catch` (it never runs) | `try`/`finally` still works |
| QCLR2007 | string `+`, `+=`, interpolation, `==`, string `switch` | `Runtime.Write` each part; compare `"x"u8` spans |
| QCLR2008 | `lock`, `async`/`await`, `typeof` | a periodic loop; a libc mutex |
| QCLR2009 | a `DllImport` other than exactly `"libc"`, `"libc.so"` or `"*"` | link the function in and import it from `libc` |

**Static initialization** (static field initializers and static constructors), where ILCompiler can freeze objects
into the executable at compile time:
- A constant array of numbers, enums or structs without references, at most 8192 elements, stored as is in the type's
  own static field, is static data: no diagnostic. So is an empty array.
- Other `new` of a class or array there is a warning: it links only if ILCompiler freezes it, and otherwise fails with
  QCLR1063. `TreatWarningsAsErrors` makes these errors too.
- Arrays ILCompiler can't freeze (of strings or objects, or longer than 8192) are errors, as are multi-dimensional
  arrays anywhere, anonymous types and `new T()`.

**Turning it off:** `<QClrTier0Analyzer>false</QClrTier0Analyzer>` in the project, or one rule in `.editorconfig`
(`dotnet_diagnostic.QCLR2001.severity = none`) or with `#pragma warning disable QCLR2001`.

**Requirements:**
- For squiggles: Visual Studio 2022 17.8 or later (the analyzer is built against Roslyn 4.8), or VS Code's C#
  extension. Builds report the rules with any .NET 10 SDK, older VS 2022 included, since they use the SDK's compiler.
- In this repository, the build makes `src/QClr.Analyzers` (Release) first. Visual Studio caches analyzer DLLs, so
  restart it after the analyzer changes.

## Things to try

| Try | Expect |
|---|---|
| Open `Tier0Sample.sln` in VS 2022, or the `Sample` folder in VS Code | Loads; IntelliSense knows `QClr.Rt.Qnx` and `LatencyHistogram`. What does the IDE show for the unknown framework? |
| Build in the IDE | Both executables built; a list of static constructors only if a type can't be pre-initialized |
| Manage NuGet Packages on App, or uncomment the `PackageReference` in `App.csproj` | NU1202: not compatible with netrt1.0 |
| Uncomment the `Reference` in `App.csproj` | QCLR1065, before compiling |
| In `Main`, `object o = samples;` | A QCLR2003 squiggle while you type; the build stops there |
| `string s = "a" + samples;` | QCLR2007: QClr.Rt has no `String.Concat` |
| `throw new System.Exception();` | QCLR2005, pointing at `Runtime.Fail` |
| With `<QClrTier0Analyzer>false</QClrTier0Analyzer>`, in `Main` store a `new object()` in a static field | Reaches the link: QCLR1063 (Tier 0 has no heap) |
| F5 in VS 2022 with the QCLR extension | Builds (QCLR pane), uploads, stops at your breakpoint; see "Debugging in Visual Studio 2022" |
| F5 in the Release configuration | Refused: QCLR1069, "needs a Debug build" |
