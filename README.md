# QCLR

QCLR lets you write applications for the [QNX](https://blackberry.qnx.com/) real-time operating system in C#.
It is inspired by [bflat](https://github.com/bflattened/bflat). It combines .NET's Roslyn and NativeAOT compilers
with nanoFramework's interpreter, ported to QNX 8.0 and given an incremental, deadline-aware garbage collector.
An experimental port of Mono adds full .NET compatibility. QCLR is MIT-licensed. It was called qflat until
November 2026.

## Quick start

You don't need this repository to write QCLR programs: everything comes from nuget.org. With the .NET 10 SDK:

```
dotnet new install QClr.Templates
dotnet new qclr-net10 -n MyApp
```

| Template | Tier | Framework | Runs on |
|---|---|---|---|
| `qclr-rt` | 0 | `netrt1.0` | natively: C# compiled ahead of time into a QNX executable, no GC (needs the QNX SDP 8.0 to build) |
| `qclr-nano` | 1 | `netnano1.0` | nanoCLR, with an incremental, deadline-aware GC |
| `qclr-net10` | 2 | `net10.0` | Mono, with the full .NET 10 class library and NuGet packages |

`dotnet run` deploys the program to a QNX target over SSH and streams its output; add a target with the
[QCLR Toolkit](https://marketplace.visualstudio.com/items?itemName=AllisterBeharry.qclr-toolkit) for VS Code or
`qclr-run`, as [QClr.Sdk's README](https://www.nuget.org/packages/QClr.Sdk) shows. Example programs are in
[qclr-examples](https://github.com/allisterb/qclr-examples).

## Getting the source

QCLR keeps the upstream projects it builds on as git submodules under `ext/` (its own forks, plus nanoFramework's
CoreLibrary pinned as is):

| Submodule | What it is | Size |
|---|---|---|
| `ext/nf-interpreter` | nanoFramework's CLR, ported to QNX | small |
| `ext/metadata-processor` | nanoFramework's assembly converter | small |
| `ext/CoreLibrary` | nanoFramework's class library and its tests | small |
| `ext/runtime` | dotnet/runtime, for the Mono-on-QNX tier | about 2 GB in full |

`ext/runtime` is large, so clone it *blobless*: git fetches the history now and file contents only when they are
needed. That gives about 0.9 GB instead.

**Git 2.36 or later.** One command clones QCLR and every submodule blobless (`git clone -h` lists
`--also-filter-submodules` if your Git has it):

```bash
git clone --recurse-submodules --filter=blob:none --also-filter-submodules https://github.com/allisterb/qclr.git
```

To make submodules blobless by default whenever you clone with `--filter`:

```bash
git config --global clone.filterSubmodules true
```

**Older Git.** First clone QCLR and its small submodules:

```bash
git clone https://github.com/allisterb/qclr.git
cd qclr
git submodule update --init ext/nf-interpreter ext/metadata-processor ext/CoreLibrary
```

Then clone `ext/runtime` blobless yourself and let git adopt it. `submodule update` checks out the commit QCLR
records:

```bash
git submodule init ext/runtime
git clone --filter=blob:none -b qclr https://github.com/allisterb/runtime.git ext/runtime
git submodule update ext/runtime
```

If you won't build the Mono tier, leave `ext/runtime` out. Nothing else depends on it.
