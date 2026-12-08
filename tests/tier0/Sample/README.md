# Tier 0 sample (netrt10)

A Tier 0 program and a Tier 0 library (task 0017), for trying the `netrt10` target framework in Visual Studio and VS
Code. `App` runs a 1 kHz loop at `SCHED_FIFO` priority 50, pinned to CPU 0, and prints its wake-up lateness, using
`LatencyHistogram` from `Lib`. Both import QClr.Sdk by path from `src/QClr.Sdk`.

- `Tier0Sample.sln`: App, Lib, and QClr.Rt (the system module) in a QCLR solution folder.
- Builds need the QNX SDP: `App.csproj` uses `D:\qnx800` unless `QNX_HOST` is set or you pass `-p:QClrQnxSdp=…`.
- ILCompiler comes from the NuGet cache: `dotnet restore tests/tier0/Ilc.csproj` once.

## Build and run

```powershell
dotnet build tests/tier0/Sample/Tier0Sample.sln
```

The executables are `App/bin/Debug/netrt10/qnx/x86_64/App` and `…/aarch64/App`.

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
            "program": "${workspaceFolder}/App/bin/Debug/netrt10/qnx/x86_64/App",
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
- **Not yet:** F5 through QCLR's own adapter (VS 2022, or VS Code without the QNX Toolkit) is later work.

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

## Things to try

| Try | Expect |
|---|---|
| Open `Tier0Sample.sln` in VS 2022, or the `Sample` folder in VS Code | Loads; IntelliSense knows `QClr.Rt.Qnx` and `LatencyHistogram`. What does the IDE show for the unknown framework? |
| Build in the IDE | Both executables built; a list of static constructors only if a type can't be pre-initialized |
| Manage NuGet Packages on App, or uncomment the `PackageReference` in `App.csproj` | NU1202: not compatible with netrt10 |
| Uncomment the `Reference` in `App.csproj` | QCLR1065, before compiling |
| In `Program.cs`, store a `new object()` in a static field | QCLR1063 at link time (Tier 0 has no heap) |
| `string s = "a" + samples;` | A compiler error: QClr.Rt has no `String.Concat` |
| F5 in VS 2022 (QCLR's adapter) | Fails: QCLR's own adapter doesn't debug Tier 0 yet, and qclr-run refuses `--debug` for it (QCLR1043). Run without debugging (Ctrl+F5) or `dotnet run` instead; in VS Code, use the QNX Toolkit configuration above |
