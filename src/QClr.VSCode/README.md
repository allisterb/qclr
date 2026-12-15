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

## Commands

Run them from the command palette (Ctrl+Shift+P):

| Command | What it does |
|---|---|
| **QCLR: Debug on QNX** | Builds, deploys and debugs: the folder's `qclr` launch configuration, or the program it finds ([step 4](#4-press-f5)) |
| **QCLR: Add Target** | Adds a QNX target, or replaces the one with the same name, after checking its SSH host key ([step 3](#3-add-your-target)) |
| **QCLR: Set Default Target** | Lists the targets in the file in use and makes the one you pick the default |
| **QCLR: Edit Targets File** | Opens the targets file in use, or creates one from a commented template ([step 3](#3-add-your-target)) |
| **QCLR: Forget the Tier 0 Debug Target** | Clears the Tier 0 target and CPU saved for this workspace, so the next F5 asks again ([Tier 0](#tier-0-netrt10)) |
| **QCLR: Open Trace** | Opens a saved GC trace (`.trace.json`) in the GC pauses panel ([GC traces](#gc-traces-mono)) |

## Getting started

### 1. Requirements

- VS Code on Windows or Linux (x64), with Microsoft's [C# extension](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp) for editing.
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) with `dotnet` on `PATH`.
- A QNX 8 target you can reach over SSH as a user with a key. Its `sshd` must allow TCP forwarding (`AllowTcpForwarding yes`, the default), which the debugger uses.
- **For Tier 0 only:** a licensed [QNX SDP 8.0](https://www.qnx.com/products/everywhere/) and QNX's
  QNX Toolkit extension (see [Tier 0](#tier-0-netrt10)).

### 2. Create a project

The quickest way is a template from [QClr.Templates](https://www.nuget.org/packages/QClr.Templates):

```
dotnet new install QClr.Templates
dotnet new qclr-net10 -n MyApp     # Tier 2 (Mono); qclr-nano for Tier 1, qclr-rt for Tier 0
```

A QCLR project is an ordinary SDK-style `.csproj` that uses the `QClr.Sdk` package from nuget.org e.g. for .NET 10 projects (Tier 2):

```xml
<Project Sdk="QClr.Sdk/0.2.2-preview">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
```

For a `net10.0` (Mono) project, Microsoft's C# extension offers to add "required assets to build and debug": a
`launch.json` for running .NET on your own machine, not on QNX. A `.vscode/settings.json` in the project's folder turns
that offer off for this project only:

```json
{
  "csharp.suppressBuildAssetsNotification": true
}
```

Use `netnano1.0` for nanoCLR (Tier 1), or `netrt1.0` for Tier 0. Restoring a program downloads its QNX runtime from
nuget.org (`QClr.Runtime.Mono.Qnx` or `QClr.Runtime.NanoClr.Qnx`), and the first run uploads it to the target: about
55 MB for Mono, 1 MB for nanoCLR. `System.Security.Cryptography` on Mono needs the target's OpenSSL 3 (`libcrypto.so.3`
and `libssl.so.3`), which many QNX images lack.

### 3. Add your target

Build your project once (`dotnet build`), so `QClr.Sdk` is in your NuGet cache. Then run **"QCLR: Add Target"** from
the command palette (Ctrl+Shift+P). It asks for:
- a name for the target (letters, digits, `.`, `_` and `-`);
- its host name or IP address, with `:port` if its SSH server isn't on port 22 (`192.0.2.10:2222`);
- the user to log in as (`qnxuser` by default, the user of QNX's quick start images; it needs write access to the
  target's root folder: `/tmp/qclr` for root, `/tmp/qclr-<user>` for anyone else, since each user's folder is
  private to them);
- how to log in: with a password, or with an SSH private key without a passphrase (the private key, not its `.pub`
  file).

A password is kept in VS Code's secret storage (your OS keychain), never in the targets file, and F5 and Ctrl+F5 pass it
to `qclr-run` as `QCLR_SSH_PASSWORD`. For `qnxuser` or `root` you can leave it empty: QNX's default password (the user
name) is used, and each run prints a warning. Use a key for anything but a development board. A kept password goes
only to the target it was kept for (`QCLR_SSH_PASSWORD_FOR` names it), but the build that F5 runs sees it in its
environment, as `dotnet run` does: build only projects you trust.

`qnxuser` can deploy, run and debug Mono and nanoCLR apps. Realtime code (Tier 0's timers, raised priorities) and
hardware access need root, as for C and C++ on QNX. QNX's sshd refuses root unless the target's `sshd_config` says
`PermitRootLogin yes` (with a key, `prohibit-password` is enough). `dotnet run` and builds in a terminal
don't see a kept password: set `QCLR_SSH_PASSWORD` there, or use a key. Either way the target's host key is checked
before any password is sent.

It then connects and detects the target's CPU (`x86_64` or `aarch64`). If a target with that name exists, it asks
before replacing it: that's also how you update a target whose address changed.

The first time, it shows the target's host key fingerprint. Compare it with the one the target's own console prints
(`ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub`) before trusting it; the key then goes into your
`~/.ssh/known_hosts`. The first target you add becomes the default.

**"QCLR: Set Default Target"** lists the targets in the file in use and makes the one you pick the default: the one
`dotnet run` and F5 use when no target is named. A launch configuration's `target` picks another one for that
configuration.

QCLR keeps its targets in a file of its own (`%APPDATA%\QClr\targets.json` on Windows, `~/.config/qclr/targets.json`
on Linux). A project can have its own instead: a `qclr.targets.json` in the project's folder, or in a folder above it
(the nearest one wins, so one at a repository's root serves all its projects). When there is one, the build, F5 and the
target commands use it rather than yours. The `QCLR_TARGETS_FILE` environment variable names another file and wins
over both; so does a project's `QClrTargetsFile` property, for that project's builds and F5 (the commands in the
command palette don't read project properties). A `qclr.targets.json` holds each developer's
addresses and key paths, so it usually belongs in `.gitignore`. It can't name a `knownHosts` file (`~/.ssh/known_hosts`
is used), so a repository can't vouch for its own hosts' keys through it. That isn't a sandbox: building a repository
runs its code, so build only repositories you trust.

**"QCLR: Edit Targets File"** opens the project's `qclr.targets.json`. Without one, it offers to create it beside the
project, from a template whose comments explain each setting, or to open your per-user file (created as plain JSON if
you have none). Hovering over a property in the editor describes it, too. When a target's address changes, run "QCLR:
Add Target" with the same name rather than editing `host`: it checks the new host key and adds it to
`~/.ssh/known_hosts`. It asks for the user and login again and detects the CPU; it keeps `root` and `qconnPort`. That
command, and "Set Default Target", rewrite the file without its comments.

From a terminal, the same tool is `qclr-run` in the `QClr.Sdk` package
(`dotnet nuget locals global-packages -l` prints the cache's folder):

```powershell
dotnet exec "<global-packages>/qclr.sdk/0.2.2-preview/Sdk/tools/QClr.Run/qclr-run.dll" target add mypi --host 192.0.2.10 --identity ~/.ssh/id_ed25519
```

Without `--identity`, the target logs in with `QCLR_SSH_PASSWORD`, else, as `qnxuser` or `root`, with QNX's default
password.

There, an unknown host key stops the command with its fingerprint: check it, then run the command again with
`--host-key SHA256:…` added. `target list` and `target default NAME` manage the list.

### 4. Press F5

In a folder with a `QClr.Sdk` project, F5 runs **"QCLR: Debug on QNX"** and Ctrl+F5 runs it without the debugger,
whatever launch configuration VS Code has selected, so a desktop `launch.json` from the C# extension can't send a QCLR
app to your own machine. The `qclr.handleF5` setting turns this off. In another folder of a multi-root workspace, F5
keeps VS Code's own behaviour (the active editor's folder decides). Run > Start Debugging and the Run and Debug view's
button still use the selected launch configuration. With the terminal focused, F5 reaches the shell unless
`qclr.debugOnQnx` is in `terminal.integrated.commandsToSkipShell`. The command (also in the command palette) runs the
folder's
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
| `assemblyName` | the app's assembly name, if it differs from the project file's name |
| `qnxTarget`, `arch` | `netrt1.0` only: see [Tier 0](#tier-0-netrt10) |
| `configuration` | default `Debug` |
| `args` | the program's arguments (nanoCLR takes none) |
| `noBuild` | don't build first |
| `justMyCode` | default `true`: steps stay in your own code, and "All exceptions" skips exceptions none of your frames sees. Breakpoints are never filtered |
| `trace` | `net10.0` (Mono) only, default `false`: record every garbage-collection pause and show them when the program ends ([GC traces](#gc-traces-mono)) |

### What differs on nanoCLR

- Evaluate (watch, hover, Debug Console) takes names only: locals, arguments, `this`, fields, auto-properties and array
  elements, as in `point.X` or `items[2].Name`, and `Length` of a string or an array.
- Conditional breakpoints are shown unverified, and the target takes 26 breakpoints in all.
- Set Next Statement and editing values aren't supported.
- Every throw pauses the program briefly while the debugger is attached, so a program that throws in a loop runs
  slowly under the debugger.
- The program's exit code is the runner's, 0.

## GC traces (Mono)

How long the garbage collector stops your program is the first question about latency on a managed runtime. A GC trace
answers it for a Mono (`net10.0`) program on the target: every stop-the-world pause, when it happened and how long it
lasted. It needs `QClr.Sdk` 0.2.2-preview or later.

Turn it on in a launch configuration:

```json
{
    "type": "qclr",
    "request": "launch",
    "name": "QCLR: App with a GC trace",
    "project": "${workspaceFolder}/App.csproj",
    "trace": true
}
```

F5 and Ctrl+F5 both work. When the program ends, the Debug Console shows a line such as
`[qclr-run] trace: …\bin\Debug\net10.0\App.trace.json (174 pauses, max 2.938 ms, total 309.37 ms)`, and the **GC
pauses** panel opens beside the editor:
- **figures:** the number of pauses, p50, p90, p99 and the longest, the total time paused, and its share of the run;
- **a timeline:** each pause as a line as tall as it lasted, orange for major collections and blue for minor (nursery)
  ones; hover over one for its time and length;
- **the pauses, one per row:** when each started, how long it lasted, its generation, and whether a collection started
  or ended in it.

From a terminal, `dotnet run -p:QClrTrace=true` does the same and writes `<name>.trace.json` in the output folder;
`-p:QClrTrace=traces/run.json` names the file (relative to the project). **QCLR: Open Trace** opens a saved one,
and the setting `qclr.trace.openPanel` (default `true`) turns off opening the panel after a run.

How it works and what to know:
- The program runs with Mono's own event tracing writing its GC events to a file in `/dev/shmem` on the target. No
  diagnostic port is opened and nothing extra is installed. After the run the file is copied back, deleted on the
  target, and converted.
- A pause is measured from the moment the collector asks threads to stop to the moment it releases them, so it
  slightly overstates the stop itself. Tracing adds a little work to each pause.
- Mono's concurrent major collector stops the program twice for each major collection, once to start it and once to
  finish it, so each one shows as two pauses.
- A program you stop keeps the pauses recorded before it was stopped; the panel says the trace was cut short.
- Mono only. On a nanoCLR or Tier 0 run, and with `QClrRunLocal`, the property gives warning QCLR1056 and the run isn't
  traced.
- The panel opens only for a trace file inside the project's or the workspace's folder. With `UseArtifactsOutput` the
  file may be outside both: open it with **QCLR: Open Trace**.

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

The Tier 0 target isn't one of QCLR's SSH targets: the QNX Toolkit reaches it through `qconn`, so `qnxTarget` is a
name from the QNX Toolkit's QNX Targets view or `host:port` (qconn's port, 8000 by default), never a QCLR target's
name. The choice is saved for the project in this workspace. A QCLR target is saved by name, and its host, port and
CPU are read from the targets file on each F5, so after editing the target there (a new IP address, say) F5 just uses
it; if the target is removed or renamed, F5 asks again. A target typed in or the QNX Toolkit's is saved as given.
"QCLR: Forget the Tier 0 Debug Target" asks again on the next F5. A `launch.json` configuration can set
`qnxTarget` and `arch` instead, e.g. `"qnxTarget": "192.0.2.10:8000", "arch": "x86_64"`. The extension builds the project first (the Debug configuration, which has the debug information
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

| Property | Meaning |
|---|---|
| `runtime` | `mono` (the default) or `nanoclr` |
| `port` | the debugger's port on this PC, from the `[qclr-run] debugger: 127.0.0.1:N` line |
| `address` | where the debugger or its forward listens (default `127.0.0.1`) |
| `tokenFile` | nanoCLR only: the token file the program was started with |
| `symbols` | nanoCLR only: the folders of the `.pe` files (with their `.pdbx` and `.pdb`), from the `[qclr-run] symbols:` lines |
| `justMyCode` | default `true`, as for launch |

Disconnect leaves the program running.

## Troubleshooting

| Message | Cause and fix |
|---|---|
| `QCLR1040: no QNX target` | No targets file, or no default target in it. Run "QCLR: Add Target", or "Set Default Target" |
| `<host> has no key in …known_hosts` | The target's address changed, or it was never added. Run "QCLR: Add Target" with the target's name and its current address: it shows the host key's fingerprint to check, then records it |
| `<host> offered …, which differs from its key in <file>` | The target was reinstalled, so its host key changed. Remove the old key (`ssh-keygen -R <host> -f <file>`), then run "QCLR: Add Target" again and check the new fingerprint on the target's console |
| `cannot connect to <user>@<host>:22: Permission denied …` | The login failed: the message says which key or password was tried. Run "QCLR: Add Target" again with the right password or key |
| `cannot connect to <user>@<host>:22` | The target is off, at another address, or its SSH server isn't running. Check the address (on the target: `ifconfig`) and update it with "QCLR: Add Target" |
| `getaddrinfo ENOTFOUND <name>` (Tier 0) | The Tier 0 target was given as a name the QNX Toolkit doesn't know, such as a QCLR target's name. Run "QCLR: Forget the Tier 0 Debug Target", then press F5 and enter `host:8000` |
| "Exec format error" (Tier 0) | The program was built for the other CPU. Set `arch` (or forget the Tier 0 target and pick again) |

The Output panel's **QCLR** channel logs the commands the extension runs and their output.

## Not supported

Hot reload, set-variable, and function or data breakpoints; on nanoCLR, also what
[What differs on nanoCLR](#what-differs-on-nanoclr) lists. macOS and Linux arm64 hosts are untested.

If you installed an earlier QCLR extension from a `.vsix` (`qclr.qclr-debug`), uninstall it first: both register the
`qclr` debugger.

## Licence

MIT. The debugger bundles debugger-libs, Roslyn, Mono.Cecil and Newtonsoft.Json; see `THIRD-PARTY-NOTICES.txt`. The
extension's own code is plain JavaScript with no packages. QNX and QNX Toolkit are QNX's; this extension isn't made or
endorsed by QNX.
