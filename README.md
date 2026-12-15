# QCLR

QCLR is a complete .NET runtime and development environment for QNX 8.0 designed for memory-safe time-critical applications.
QCLR allows you to create hybrid architecture embedded solutions in C# for .NET:
sequenceDiagram
    participant Cam as Webcam (USB)
    participant T0 as CameraFeed (Tier 0, FIFO 14)
    participant Shm as /dev/shmem/qclr-vision
    participant T2 as Classifier (Tier 2, Mono, 10)
    Cam->>T0: YUY2 frame, 320×240 (UvcStream.Next)
    T0->>Shm: crop, scale, convert to 224×224 RGB into the next slot (seqlock)
    T0->>T0: drain up to 8 pulses, validate each
    T0-->>T2: FrameReady pulse (doorbell), if the credit is free
    T2->>Shm: read the newest slot (seqlock reader)
    T2->>T2: normalize, MobileNet v2 (ONNX Runtime, 4 threads)
    T2-->>T0: Result pulse: class, score, frame number
    T0->>T0: next frame's drain: validate the result, return the credit
A detailed writeup of the project is [here](docs/devpost/QCLR.md).

## Quick start

Using the .NET 10 SDK:

```
dotnet new install QClr.Templates
dotnet new qclr-net10 -n MyApp
```

| Template | Tier | Framework | Runs on |
|---|---|---|---|
| `qclr-rt` | 0 | `netrt1.0` | natively: C# compiled ahead of time into a QNX executable, no GC (needs the QNX SDP 8.0 to build) |
| `qclr-nano` | 1 | `netnano1.0` | nanoCLR, with an incremental, deadline-aware GC |
| `qclr-net10` | 2 | `net10.0` | Mono, with the full .NET 10 class library and NuGet packages |


You can add a `qclr.targets.json` file ([example](https://github.com/allisterb/qclr-examples/blob/master/qclr.targets.example.json)) to your project to specify the QNX target to deploy too. `dotnet run` then deploys the program to a QNX target over SSH and streams its output; add a target with the
 or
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
