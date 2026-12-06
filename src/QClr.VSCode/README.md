# QCLR Debugger (QNX)

Debug C# apps that run on Mono or nanoCLR on a QNX target, from VS Code on Windows. Press F5: the app is built,
deployed and started on the target with `dotnet run`, under the runtime's debugger, which is reached through an SSH
port forward.

Part of [QCLR](https://github.com/allisterb/qclr), C# for QNX.

## What you need

- The .NET 10 SDK, with `dotnet` on PATH (it also runs the debug adapter). Tested on Windows.
- A QNX 8 target you can reach over SSH, added with `qclr-run target add`.
- An SDK-style project that uses `QClr.Sdk`, with either target:
  - `net10.0` (Mono), with `QClrMonoRuntime` set;
  - `netnano1.0` (nanoCLR), with `QClrInterpreterBuild` and `QClrDebugInterpreterBuild` set (see [nanoCLR](#nanoclr)).

## Debugging

Open the app's folder and press F5, choosing "QCLR (Mono or nanoCLR on QNX)" if VS Code asks. With no `launch.json`,
the extension finds the workspace's `QClr.Sdk` project, or asks which one when there are several. Run and Debug's list
also offers one "QCLR: debug <project> on QNX" entry per project. The runtime comes from the project: qclr-run says
which one it started.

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
| `framework` | `dotnet run -f`, only for a multi-targeted project (its `net10.0` or `netnano1.0` leg) |
| `configuration` | default `Debug` |
| `args` | the program's arguments (Mono only: nanoCLR takes none) |
| `noBuild` | `dotnet run --no-build` |
| `justMyCode` | default `true`, also for attach: steps stay in the app's own assemblies, so a step never stops in framework code with no source (on Mono, those outside the runtime's folder, package assemblies included; on nanoCLR, those with source lines, mscorlib aside); with the "All exceptions" filter, an exception is skipped when none of the app's frames is on the stack; breakpoints are never filtered |

Breakpoints, stepping, locals, watch and hover expressions, threads, exceptions (with the "All exceptions" filter)
and pause all work. The build, deploy and program output appear in the Debug Console. Stop ends the program on the
target.

## nanoCLR

A `netnano1.0` app runs under a nanoCLR build with the debugger (`NANO_POSIX_ENABLE_DEBUGGER=ON`), on the target's
loopback behind a token that the adapter makes for each launch and passes as `-p:QClrDebugTokenFile`.

- **The debugger build.** `QClrDebugInterpreterBuild` names it, beside `QClrInterpreterBuild` (`{arch}` works in both).
  A project that uses the QCLR repository's own `src/QClr.Sdk` gets defaults for both:
  `ext/nf-interpreter/build/posix-qnx-{arch}-ipc` and `posix-qnx-{arch}-ipc-dbgon`. With a packed `QClr.Sdk`, set both,
  for example in `Directory.Build.props`.
  - The `-ipc-dbgon` build is the `-ipc` build's CMake options plus `NANO_POSIX_ENABLE_DEBUGGER=ON`, in Release. In
    the repository, for each architecture (`x86_64` or `aarch64`), with `--sdp` your QNX SDP's folder:

    ```powershell
    python -I tools/nf_qnx_build.py x86_64 all --sdp D:\qnx800 --config Release --variant ipc-dbgon -- -DNANO_POSIX_QNX_IPC=ON -DNANO_POSIX_GC_INCREMENTAL=ON -DNANO_POSIX_QNX_TIMER=ON -DNANO_POSIX_DEADLINE_QUANTUM=ON -DNANO_POSIX_ALLOC_FIT_HINTS=ON -DNANO_POSIX_GC_NOGC_REGION=ON -DNANO_POSIX_GC_HOST_MARK_STACK=ON -DNANO_POSIX_ENABLE_SMOKE=ON -DNANO_POSIX_ENABLE_DEBUGGER=ON
    ```

    Check the options against `posix-qnx-{arch}-ipc/CMakeCache.txt`; `ext/nf-interpreter/targets/posix/README.md`
    describes them.
  - Its `native_assemblies.json` must match `QClrInterpreterBuild`'s, or qclr-run stops with QCLR1053, as it does for a
    build without the debugger.
  - A debug run of an app you deployed (`QClrDeploy`) runs from a folder of its own, `apps/<name>-nanoclr-debug`, and
    leaves the deployed one (its files, its `run.sh` and the build without the debugger) as it was. If the deployed app
    is running, the debug run stops it first; it stays stopped until you start it again or the target reboots.
- **What differs from Mono:**
  - Evaluate (watch, hover, Debug Console) takes names only: a local, an argument, `this`, fields (an auto-property by
    its name) and array elements, as in `point.X` or `items[2].Name`, and `Length` of a string or an array.
    Operators, method calls and other properties aren't evaluated.
  - Conditional breakpoints are shown unverified, and the target takes 26 breakpoints in all.
  - Set Next Statement and editing values aren't supported.
  - Every throw stops the program up to three times over SSH while the debugger is attached (the "All exceptions"
    filter only decides which of those you see), so a program that throws in a loop runs slowly under the debugger.
  - The program's exit code is the runner's, 0.
- **Symbols.** The adapter reads the `.pdbx` that `QClr.Sdk` writes beside each `.pe`, with the `.pdb` and the
  assembly, from the folders qclr-run names. An assembly without its `.pdb` (mscorlib's isn't shipped) shows frame
  names but no source.

## Attach

To attach to an app you started yourself with `dotnet run -p:QClrDebugPort=0`, use the "QCLR: attach to Mono on QNX"
configuration with the port from its `[qclr-run] debugger: 127.0.0.1:N` line.

For nanoCLR, start it with a token file too: the debugger's password, 1 to 64 bytes (one trailing line end ignored).
Keep it private and out of the project's folder, which is easy to commit. In PowerShell:

```powershell
[guid]::NewGuid().ToString('N') | Set-Content -NoNewline $env:TEMP\qclr-token.txt
```

```powershell
dotnet run -p:QClrDebugPort=0 -p:QClrDebugTokenFile=$env:TEMP\qclr-token.txt
```

(A relative `QClrDebugTokenFile` is taken from the project's folder.) Then use "QCLR: attach to nanoCLR on QNX":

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

`port` is the one in its `[qclr-run] debugger: 127.0.0.1:N nanoclr` line, and `symbols` the folders of its
`[qclr-run] symbols:` lines. Relative `tokenFile` and `symbols` paths are taken from the workspace folder. The
program's output appears in the Debug Console, and Disconnect leaves it running.

## Not supported

Hot reload, set-variable, and function or data breakpoints; on nanoCLR, also what [nanoCLR](#nanoclr) lists. macOS and
Linux hosts are untested.

## Licence

MIT. The adapter bundles debugger-libs, Roslyn, Mono.Cecil and Newtonsoft.Json; see `THIRD-PARTY-NOTICES.txt`. The
extension's own code (`extension.js`) is plain JavaScript with no packages.
