# QClr.Sdk

This is the MSBuild project SDK for [QCLR](https://github.com/allisterb/qclr): .NET for [QNX 8](https://qnx.software/en/software/products-and-solutions/qnx-software-development-platform).
.NET code for QNX targets is built with the .NET 10 SDK and custom runtimes and deployed and run over SSH by `dotnet run`.

This is a **preview**: QCLR is new, and has been tested on a QEMU x86_64 guest and a Raspberry Pi 4.

## Tiers

QCLR has multiple tiers for .NET execution. The .NET project's target framework picks how the program is compiled and runs on QNX:

| Framework | Runtime |
|---|---|
| `net10.0` | Mono: .NET 10's runtime, class libraries and NuGet packages. |
| `netnano1.0` | nanoCLR: a small .NET CLR and runtime library with an incremental garbage collector, for latency-sensitive applications. |
| `netrt1.0` | NativeAOT: a native executable with no garbage collector and minimal runtime, for realtime application requirements. |

## Usage

The quickest start is a template from [QClr.Templates](https://www.nuget.org/packages/QClr.Templates), one per tier:

```
dotnet new install QClr.Templates
dotnet new qclr-net10 -n MyApp     # or qclr-nano, qclr-rt
```

A template creates a project like this one:

```xml
<Project Sdk="QClr.Sdk/0.2.2-preview">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
```

A `net10.0` project uses the standard .NET reference assemblies. A `netnano1.0` project uses nanoFramework's class library, `nanoFramework.CoreLibrary`, which is referenced implicitly.
`netrt1.0` has only a minimal runtime library available.

## Building and running

- `dotnet build` builds the program: an IL assembly for `net10.0` and `netnano1.0`, which runs on either `x86_64` or `aarch64`, and for `netrt1.0` a QNX
  executable for each of `x86_64` and `aarch64`;
- `dotnet run` deploys to the default target and runs the program there, streaming its output. Restoring a program
  downloads its QNX runtime from nuget.org (`QClr.Runtime.Mono.Qnx` or `QClr.Runtime.NanoClr.Qnx`, at this SDK's
  version), and the first run uploads it to the target: about 55 MB for Mono, 1 MB for nanoCLR;
- `dotnet build -t:QClrDeploy` deploys without running.

Targets are added with `qclr-run`, which this package carries (`dotnet nuget locals global-packages -l` prints the
cache's folder):

```
dotnet exec "<global-packages>/qclr.sdk/0.2.2-preview/Sdk/tools/QClr.Run/qclr-run.dll" target add mypi --host 192.0.2.10 --identity ~/.ssh/id_ed25519
```

The user is `qnxuser` unless `--user` names another. Without `--identity`, the target logs in with a password: the
`QCLR_SSH_PASSWORD` environment variable, else, for `qnxuser` or `root`, QNX's default password (the user name), with
a warning on each run. No password is ever written to a targets file. Use a key for anything but a development board.

`qnxuser` can deploy, run and debug Mono and nanoCLR apps. Realtime code (Tier 0's timers, raised priorities) and
hardware access need root, as for C and C++ on QNX: QNX's sshd refuses root unless the target's `sshd_config` says
`PermitRootLogin yes` (with a key, `prohibit-password` is enough).

The first time, it stops with the target's host key fingerprint: check it against the target's console, then run the
command again with `--host-key SHA256:…` added.

Targets go in your per-user file (`%APPDATA%\QClr\targets.json` on Windows, `~/.config/qclr/targets.json` on Linux),
unless the project has its own: a `qclr.targets.json` in the project's folder or a folder above it (the nearest wins),
which the build and `qclr-run`'s target commands then use. Copy yours there to start one, and keep it out of source
control: it holds your addresses and key paths. It can't name a `knownHosts` file. `QCLR_TARGETS_FILE` or the
`QClrTargetsFile` property names another file and wins over both.

The [QCLR Toolkit](https://marketplace.visualstudio.com/items?itemName=AllisterBeharry.qclr-toolkit) for VS Code adds
targets from the command palette, and debugs Mono and nanoCLR programs with F5 (Tier 0 through QNX's
[QNX Toolkit](https://marketplace.visualstudio.com/items?itemName=qnx.qnx-vscode), which it hands the session to).

## Requirements

- The .NET 10 SDK, on Windows or Linux (x64).
- A QNX 8 target reachable over SSH with a key, with `sshd` allowing TCP forwarding for debugging.
- For `System.Security.Cryptography` on Mono: the target needs OpenSSL 3's `libcrypto.so.3` and `libssl.so.3` (many images
  lack `libssl.so.3`).
- For `netrt1.0` only: a licensed QNX SDP 8.0 (set `QClrQnxSdp`, or `QNX_HOST` and `QNX_TARGET`). Restoring a
  `netrt1.0` program downloads Microsoft's ILCompiler package for the build host.

## Licence

MIT. `NOTICE.md` in the package lists the third-party components it carries and their licences. QNX is a trademark of
BlackBerry Limited; QCLR is not affiliated with or endorsed by BlackBerry or QNX.
