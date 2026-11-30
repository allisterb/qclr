# QCLR

QCLR lets you write applications for the [QNX](https://blackberry.qnx.com/) real-time operating system in C#.
It is inspired by [bflat](https://github.com/bflattened/bflat). It combines .NET's Roslyn and NativeAOT compilers
with nanoFramework's interpreter, ported to QNX 8.0 and given an incremental, deadline-aware garbage collector.
An experimental port of Mono adds full .NET compatibility. QCLR is MIT-licensed. It was called qflat until
November 2026.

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
