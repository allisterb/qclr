# QClr.Runtime.NanoClr.Qnx

The nanoCLR interpreter for [QNX 8](https://qnx.software/en/software/products-and-solutions/qnx-software-development-platform)
that [QClr.Sdk](https://www.nuget.org/packages/QClr.Sdk) deploys for `netnano1.0` programs, for x86_64 and aarch64
targets. Don't reference it: a `netnano1.0` program built with QClr.Sdk downloads the version that matches the SDK, and
`dotnet run` uploads it to the target once.

It holds, per architecture, QCLR's posix nanoCLR build (`nanoclr/<arch>/`) and the same build with the debugger
(`nanoclr-debug/<arch>/`, deployed when debugging), each with the `native_assemblies.json` QClr.Sdk checks programs
against. Both come from QCLR's fork of .NET nanoFramework's nf-interpreter (https://github.com/allisterb/nf-interpreter).

It contains no QNX libraries.

This is a **preview**, built and tested with QClr.Sdk. See [QCLR](https://github.com/allisterb/qclr).

## Licence

MIT. `NOTICE.md` and `nf-interpreter-LICENSE.md` in the package give the details. QNX is a trademark of BlackBerry
Limited; QCLR is not affiliated with or endorsed by BlackBerry or QNX.
