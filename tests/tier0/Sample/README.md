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

## Things to try

| Try | Expect |
|---|---|
| Open `Tier0Sample.sln` in VS 2022, or the `Sample` folder in VS Code | Loads; IntelliSense knows `QClr.Rt.Qnx` and `LatencyHistogram`. What does the IDE show for the unknown framework? |
| Build in the IDE | Both executables built; a list of static constructors only if a type can't be pre-initialized |
| Manage NuGet Packages on App, or uncomment the `PackageReference` in `App.csproj` | NU1202: not compatible with netrt10 |
| Uncomment the `Reference` in `App.csproj` | QCLR1065, before compiling |
| In `Program.cs`, store a `new object()` in a static field | QCLR1063 at link time (Tier 0 has no heap) |
| `string s = "a" + samples;` | A compiler error: QClr.Rt has no `String.Concat` |
| F5 | Fails: a Tier 0 program has no debugger, and qclr-run refuses `--debug` for it (QCLR1043). Run without debugging (Ctrl+F5) or `dotnet run` instead |
