# QClr.Templates

`dotnet new` templates for [QCLR](https://github.com/allisterb/qclr): C# on QNX 8.

```
dotnet new install QClr.Templates::0.2.2-preview
dotnet new qclr-rt -n MyApp
```

| Template | Tier | Framework | Runs on |
|---|---|---|---|
| `qclr-rt` | 0 | `netrt1.0` | natively, with no runtime: C# compiled ahead of time into a QNX executable, no GC |
| `qclr-nano` | 1 | `netnano1.0` | nanoCLR, an interpreter with an incremental GC and a subset of the class library |
| `qclr-net10` | 2 | `net10.0` | Mono, with the full .NET 10 class library and NuGet packages |

The projects use [QClr.Sdk](https://www.nuget.org/packages/QClr.Sdk) of the same version, which comes from nuget.org
at the first build. A Tier 0 build also needs the QNX SDP 8.0: set `QClrQnxSdp` to its folder, or `QNX_HOST` and
`QNX_TARGET` (its `qnxsdp-env` script).

`dotnet run` deploys the program to a QNX target over SSH and streams its output. Add a target first with the
[QCLR Toolkit](https://marketplace.visualstudio.com/items?itemName=AllisterBeharry.qclr-toolkit) for VS Code
("QCLR: Add Target"), or with `qclr-run` as QClr.Sdk's README shows.
