# QCLR Toolkit

Build, run and debug C# programs on [QNX](https://blackberry.qnx.com/) 8 targets from VS Code, with
[QCLR](https://github.com/allisterb/qclr). Press F5: your project is built, deployed to the target over SSH and started
under a debugger, with breakpoints, stepping, locals and watches in your C# source.

QCLR runs C# on QNX in three tiers, and this extension debugs all three:

| Tier | Target framework | Runs on | Debugged by |
|---|---|---|---|
| **Tier 0** | `netrt1.0` | Native code (NativeAOT), no garbage collector: for realtime loops | QNX's own [QNX Toolkit](https://marketplace.visualstudio.com/items?itemName=qnx.qnx-vscode), which this extension hands the session to |
| **Tier 1** | `netnano1.0` | nanoCLR, a small interpreter with a realtime-friendly garbage collector | this extension |
| **Tier 2** | `net10.0` | Mono: .NET 10's libraries and NuGet packages | this extension |

This is a **preview**: QCLR is new, and has been tested on a QEMU x86_64 guest and a Raspberry Pi 4 running QNX 8.

## Getting started

### 1. What you need

- **VS Code** on Windows or Linux (x64), with Microsoft's C# extension for editing.
- **The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**, with `dotnet` on `PATH`. It also runs this
  extension's debugger.
- **A QNX 8 target** you can reach over SSH as a user with a key: a QEMU or VMware guest, or a board such as a
  Raspberry Pi 4. Its `sshd` must allow TCP forwarding (`AllowTcpForwarding yes`, the default), which the debugger uses.
- **For Tier 0 only:** a licensed [QNX SDP 8.0](https://www.qnx.com/products/everywhere/) on your machine, and QNX's
  QNX Toolkit extension (see [Tier 0](#tier-0-netrt10)).

### 2. Create a project

A QCLR project is an ordinary SDK-style `.csproj` that uses the `QClr.Sdk` package from nuget.org. For Mono (Tier 2):

```xml
<Project Sdk="QClr.Sdk/0.1.0-preview.1">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
```

Use `netnano1.0` for nanoCLR (Tier 1), or `netrt1.0` for Tier 0. The SDK downloads the matching QNX runtime from
nuget.org when you build. <!-- task 0024 step 3R: QClr.Runtime.Mono.Qnx and QClr.Runtime.NanoClr.Qnx -->

### 3. Add your target

Build your project once (`dotnet build`), so `QClr.Sdk` is in your NuGet cache. Then run **"QCLR: Add Target"** from
the command palette (Ctrl+Shift+P). It asks for:
- a name for the target;
- its host name or IP address;
- the user to log in as (`root` by default);
- the SSH private key that logs in, without a passphrase.

The first time, it shows the target's host key fingerprint. Compare it with the one the target's own console prints
(`ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub`) before trusting it; the key then goes into your
`~/.ssh/known_hosts`. The first target you add becomes the default; **"QCLR: Set Default Target"** changes it, and a
launch configuration's `target` picks another one.

QCLR keeps its targets in a file of its own (`%APPDATA%\QClr\targets.json` on Windows, `~/.config/qclr/targets.json`
on Linux). From a terminal, the same tool is `qclr-run` in the `QClr.Sdk` package
(`dotnet nuget locals global-packages -l` prints the cache's folder):

```powershell
dotnet exec "<global-packages>/qclr.sdk/0.1.0-preview.1/Sdk/tools/QClr.Run/qclr-run.dll" target add mypi --host 192.0.2.10 --user root --identity ~/.ssh/id_ed25519
```

There, an unknown host key stops the command with its fingerprint: check it, then run the command again with
`--host-key SHA256:…` added. `target list` and `target default NAME` manage the list.

### 4. Press F5

If Microsoft's C# extension asks to add "required assets to build and debug", answer **Not Now**: those are for
running on your own machine, not on QNX.

Open the project's folder and run **"QCLR: Debug on QNX"** from the command palette (or press F5 and choose "QCLR (C#
on QNX)" when VS Code asks which debugger: Microsoft's C# extension offers its own first). With no `launch.json`, the
extension finds the workspace's program (a `QClr.Sdk` project with `<OutputType>Exe</OutputType>`), or asks which one
when there are several. Run and Debug's list
also offers one "QCLR: debug <project> on QNX" entry per project.

## Debugging Mono and nanoCLR

The build, the deployment and the program's output appear in the Debug Console. Breakpoints, stepping, locals, watch
and hover expressions, threads, exceptions (with the "All exceptions" filter) and pause all work. Stop ends the
program on the target.

To keep settings, add a configuration to `.vscode/launch.json` ("Add Configuration…" writes one per project):

```json
{
    "type": "qclr",
    "request": "launch",
    "name": "QCLR: debug App on QNX",
    "project": "${workspaceFolder}/App.csproj",
    "args": []
}
```

| Property | Meaning |
|---|---|
| `project` | the `.csproj`; if it is left out, the workspace's project, or the one you pick. A relative path is taken from the workspace folder |
| `target` | the target's name (default: the project's `QClrTarget`, then the `QCLR_TARGET` variable, then the default target) |
| `framework` | only for a multi-targeted project: the leg to debug (`net10.0`, `netnano1.0` or `netrt1.0`) |
| `qnxTarget`, `arch` | `netrt1.0` only: see [Tier 0](#tier-0-netrt10) |
| `configuration` | default `Debug` |
| `args` | the program's arguments (nanoCLR takes none) |
| `noBuild` | don't build first |
| `justMyCode` | default `true`: steps stay in your own code, and "All exceptions" skips exceptions none of your frames sees. Breakpoints are never filtered |

### What differs on nanoCLR

- Evaluate (watch, hover, Debug Console) takes names only: locals, arguments, `this`, fields, auto-properties and array
  elements, as in `point.X` or `items[2].Name`, and `Length` of a string or an array.
- Conditional breakpoints are shown unverified, and the target takes 26 breakpoints in all.
- Set Next Statement and editing values aren't supported.
- Every throw pauses the program briefly while the debugger is attached, so a program that throws in a loop runs
  slowly under the debugger.
- The program's exit code is the runner's, 0.

## Tier 0 (netrt1.0)

A Tier 0 program is a native QNX executable with debug information for its C# source, so it's debugged by the QNX
SDP's own GDB. Press F5 on a `netrt1.0` project and this extension builds it and hands the session to QNX's QNX
Toolkit, which uploads the program and runs it under GDB through the target's `qconn`.

You need:
- **A licensed QNX SDP 8.0.** The build finds it from the QNX Toolkit's SDP path (`qnx.sdpPath`), from `QNX_HOST`
  and `QNX_TARGET` (the SDP's `qnxsdp-env` script sets them), or from the project's `QClrQnxSdp` property.
- **[QNX Toolkit](https://marketplace.visualstudio.com/items?itemName=qnx.qnx-vscode)**, pointed at your SDP. If it
  isn't installed, F5 offers to show it.
- **`qconn` running on the target** (QNX development images run it on port 8000). It accepts anyone on the network as
  root, so use it only on development targets.
- **The .NET ahead-of-time compiler for your host:** the `runtime.win-x64.Microsoft.DotNet.ILCompiler` or
  `runtime.linux-x64.Microsoft.DotNet.ILCompiler` package, version 10.0.15, in your NuGet cache. If the build stops
  with QCLR1060, add `<PackageDownload Include="runtime.linux-x64.Microsoft.DotNet.ILCompiler" Version="[10.0.15]" />`
  (or `win-x64`) to an `<ItemGroup>` in your project and build again. <!-- task 0024 D6: the SDK adds this itself -->

The first F5 asks for two things, saved for that project in this workspace:
1. **The target:** a name from the QNX Toolkit's QNX Targets view, or `host:8000`.
2. **Its CPU:** `x86_64` or `aarch64`. The QNX Toolkit doesn't check it, and a program built for the other CPU fails
   with "Exec format error".

"QCLR: Forget the Tier 0 Debug Target" asks again on the next F5. A `launch.json` configuration can set `qnxTarget`
and `arch` instead. The extension builds the project first (the Debug configuration, which has the debug information
GDB needs; `noBuild` skips it), so you don't need a `tasks.json`. The same build is offered as "qclr: build
<project>" in Run Task. A `qclr` configuration's `args`, `preLaunchTask` and `postDebugTask` carry over to the QNX
Toolkit's session; its `configuration` and `justMyCode` don't apply.

Tier 0 programs are written in a subset of C# without heap allocation. The SDK's analyzer flags what's outside it as
you type.

## Attach

To attach to a program you started yourself with `dotnet run -p:QClrDebugPort=0`, use the "QCLR: attach to Mono on
QNX" configuration, with the port from its `[qclr-run] debugger: 127.0.0.1:N` line.

For nanoCLR, start it with a token file as well: the debugger's password, 1 to 64 bytes. Keep it private, and out of
the project's folder, where it's easy to commit by mistake. In PowerShell:

```powershell
[guid]::NewGuid().ToString('N') | Set-Content -NoNewline $env:TEMP\qclr-token.txt
```

```powershell
dotnet run -p:QClrDebugPort=0 -p:QClrDebugTokenFile=$env:TEMP\qclr-token.txt
```

Then use "QCLR: attach to nanoCLR on QNX", with `port` from its `[qclr-run] debugger: 127.0.0.1:N nanoclr` line and
`symbols` from its `[qclr-run] symbols:` lines:

```json
{
    "type": "qclr",
    "request": "attach",
    "name": "QCLR: attach to nanoCLR on QNX",
    "runtime": "nanoclr",
    "port": 55555,
    "tokenFile": "${env:TEMP}/qclr-token.txt",
    "symbols": ["${workspaceFolder}/bin/Debug/netnano1.0"]
}
```

Disconnect leaves the program running.

## Not supported

Hot reload, set-variable, and function or data breakpoints; on nanoCLR, also what
[What differs on nanoCLR](#what-differs-on-nanoclr) lists. macOS and Linux arm64 hosts are untested.

If you installed an earlier QCLR extension from a `.vsix` (`qclr.qclr-debug`), uninstall it first: both register the
`qclr` debugger.

## Licence

MIT. The debugger bundles debugger-libs, Roslyn, Mono.Cecil and Newtonsoft.Json; see `THIRD-PARTY-NOTICES.txt`. The
extension's own code is plain JavaScript with no packages. QNX and QNX Toolkit are QNX's; this extension isn't made or
endorsed by QNX.
