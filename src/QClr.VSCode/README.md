# QCLR Toolkit

Debug [QCLR](https://github.com/allisterb/qclr) C# programs on [QNX 8](https://qnx.software/en/software/products-and-solutions/qnx-software-development-platform) targets from Visual Studio Code. 
QCLR C# projects are built and deployed to the QNX target over SSH and started
under the debugger. Supports F5, launch configurations, breakpoints, stepping, locals, watches etc.

QCLR runs C# on QNX in three tiers:

| Tier | Target framework | Runtime | Debugged by |
|---|---|---|---|
| Tier 0 | `netrt1.0` | Native code (NativeAOT): no garbage collector and minimal runtime. For realtime application requirements. | QNX's own [QNX Toolkit](https://marketplace.visualstudio.com/items?itemName=qnx.qnx-vscode) and GDB remote debugging.|
| Tier 1 | `netnano1.0` | nanoCLR: a small interpreter and runtime with a realtime-friendly garbage collector. | This extension connecting remotely to the runtime.|
| Tier 2 | `net10.0` | Mono: .NET 10's CLR and libraries and NuGet packages | This extension connecting remotely to the runtime. |

This is a **preview**: QCLR has been tested on a QEMU x86_64 guest and a Raspberry Pi 4 running QNX 8.

## Getting started

### 1. Requirements

- VS Code on Windows or Linux (x64), with Microsoft's [C# extension](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp) for editing.
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) with `dotnet` on `PATH`.
- A QNX 8 target you can reach over SSH as a user with a key. Its `sshd` must allow TCP forwarding (`AllowTcpForwarding yes`, the default), which the debugger uses.
- **For Tier 0 only:** a licensed [QNX SDP 8.0](https://www.qnx.com/products/everywhere/) and QNX's
  QNX Toolkit extension (see [Tier 0](#tier-0-netrt10)).

### 2. Create a project

A QCLR project is an ordinary SDK-style `.csproj` that uses the `QClr.Sdk` package from nuget.org e.g. for .NET 10 projects (Tier 2):

```xml
<Project Sdk="QClr.Sdk/0.1.0-preview">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
```

Use `netnano1.0` for nanoCLR (Tier 1), or `netrt1.0` for Tier 0. Restoring a program downloads its QNX runtime from
nuget.org (`QClr.Runtime.Mono.Qnx` or `QClr.Runtime.NanoClr.Qnx`), and the first run uploads it to the target: about
55 MB for Mono, 1 MB for nanoCLR. `System.Security.Cryptography` on Mono needs the target's OpenSSL 3 (`libcrypto.so.3`
and `libssl.so.3`), which many QNX images lack.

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
on Linux). A project can have its own instead: a `qclr.targets.json` in the project's folder, or in a folder above it
(the nearest one wins, so one at a repository's root serves all its projects). When there is one, the build, F5 and the
target commands use it rather than yours. The `QCLR_TARGETS_FILE` environment variable names another file and wins
over both; so does a project's `QClrTargetsFile` property, for that project's builds and F5 (the commands in the
command palette don't read project properties). A `qclr.targets.json` holds each developer's
addresses and key paths, so it usually belongs in `.gitignore`. It can't name a `knownHosts` file (`~/.ssh/known_hosts`
is used), so a repository can't vouch for its own hosts' keys through it. That isn't a sandbox: building a repository
runs its code, so build only repositories you trust.

From a terminal, the same tool is `qclr-run` in the `QClr.Sdk` package
(`dotnet nuget locals global-packages -l` prints the cache's folder):

```powershell
dotnet exec "<global-packages>/qclr.sdk/0.1.0-preview/Sdk/tools/QClr.Run/qclr-run.dll" target add mypi --host 192.0.2.10 --user root --identity ~/.ssh/id_ed25519
```

There, an unknown host key stops the command with its fingerprint: check it, then run the command again with
`--host-key SHA256:…` added. `target list` and `target default NAME` manage the list.

### 4. Choose Start Debugging from the Run menu or Press F5

Note: If Microsoft's C# extension asks to add "required assets to build and debug", answer **Not Now** (or **Don't
Ask Again**): these are for running .NET on your own machine, not on QNX, and F5 would use them instead.

Open the project's folder and run **"QCLR: Debug on QNX"** from the command palette (or press F5 and choose "QCLR (C#
on QNX)" when VS Code asks which debugger: Microsoft's C# extension offers its own first). The command runs the folder's
`qclr` launch configuration, asking which when there are several. With none, the extension finds the workspace's
program (a `QClr.Sdk` project with `<OutputType>Exe</OutputType>`), or asks which one when there are several. Run and
Debug's list also offers one "QCLR: debug <project> on QNX" entry per project.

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
  and `QNX_TARGET` (the SDP's `qnxsdp-env` script sets them), or from the project's `QClrQnxSdp` property, which wins
  over the other two.
- **[QNX Toolkit](https://marketplace.visualstudio.com/items?itemName=qnx.qnx-vscode)**, pointed at your SDP. If it
  isn't installed, F5 offers to show it.
- **`qconn` running on the target** (QNX development images run it on port 8000). It accepts anyone on the network as
  root, so use it only on development targets.
- Nothing else: restoring a `netrt1.0` program downloads Microsoft's .NET ahead-of-time compiler for your host
  (`runtime.win-x64.Microsoft.DotNet.ILCompiler` or `runtime.linux-x64.Microsoft.DotNet.ILCompiler`, 10.0.15) into your
  NuGet cache.

The first F5 asks for two things, saved for that project in this workspace:
1. **The target:** one of your QCLR targets (the extension passes its host and `qconn` port, 8000 unless the target
   was added with `--qconn-port`, and its CPU), the QNX Toolkit's default target, or another name from its QNX Targets
   view, or `host:8000`.
2. **Its CPU,** unless a QCLR target was picked: `x86_64` or `aarch64`. The QNX Toolkit doesn't check it, and a
   program built for the other CPU fails with "Exec format error".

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
