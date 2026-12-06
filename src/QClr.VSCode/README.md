# QCLR Debugger (QNX)

Debug C# apps that run on Mono on a QNX target, from VS Code on Windows. Press F5: the app is built, deployed and
started on the target with `dotnet run`, under Mono's soft debugger, which is reached through an SSH port forward.

Part of [QCLR](https://github.com/allisterb/qclr), C# for QNX.

## What you need

- The .NET 10 SDK, with `dotnet` on PATH (it also runs the debug adapter). Tested on Windows.
- A QNX 8 target you can reach over SSH, added with `qclr-run target add`.
- An SDK-style project that uses `QClr.Sdk`, with a `net10.0` (Mono) target and `QClrMonoRuntime` set.

## Debugging

Open the app's folder and press F5, choosing "QCLR (Mono on QNX)" if VS Code asks. With no `launch.json`, the
extension finds the workspace's `QClr.Sdk` project, or asks which one when there are several. Run and Debug's list
also offers one "QCLR: debug <project> on QNX" entry per project.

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
| `target` | the target's name (default: `QClrTarget`, then `QCLR_TARGET`, then the default target) |
| `framework` | `dotnet run -f`, only for a multi-targeted project (its `net10.0` leg) |
| `configuration` | default `Debug` |
| `args` | the program's arguments |
| `noBuild` | `dotnet run --no-build` |
| `justMyCode` | default `true`, also for attach: steps stay in the app's own assemblies (those outside the Mono runtime's folder, package assemblies included), so a step never stops in framework code with no source; an exception is skipped only when none of the app's frames is on the stack; breakpoints are never filtered |

Breakpoints, stepping, locals, watch and hover expressions, threads, exceptions (with the "All exceptions" filter)
and pause all work. The build, deploy and program output appear in the Debug Console. Stop ends the program on the
target.

To attach to an app you started yourself with `dotnet run -p:QClrDebugPort=0`, use the "QCLR: attach to Mono on QNX"
configuration with the port from its `[qclr-run] debugger: 127.0.0.1:N` line.

## Not supported

nanoCLR (`netnano1.0`) apps, hot reload, set-variable, and function or data breakpoints. macOS and Linux hosts are
untested.

## Licence

MIT. The adapter bundles debugger-libs, Roslyn, Mono.Cecil and Newtonsoft.Json; see `THIRD-PARTY-NOTICES.txt`. The
extension's own code (`extension.js`) is plain JavaScript with no packages.
