# QClr.Runtime.Mono.Qnx

The Mono runtime for [QNX 8](https://qnx.software/en/software/products-and-solutions/qnx-software-development-platform)
that [QClr.Sdk](https://www.nuget.org/packages/QClr.Sdk) deploys for `net10.0` programs, for x86_64 and aarch64
targets. Don't reference it: a `net10.0` program built with QClr.Sdk downloads the version that matches the SDK, and
`dotnet run` uploads it to the target once.

It holds, per architecture, `mono-sgen` (built for QNX from dotnet/runtime's Mono), Mono's CoreLib and the .NET 10
class libraries (from Microsoft's runtime packs, 10.0.15), and QNX builds of `libSystem.Native`,
`libSystem.IO.Compression.Native` and `libSystem.Security.Cryptography.Native.OpenSsl`.

It contains no QNX libraries. `System.Security.Cryptography` uses the target's OpenSSL 3, so it needs both
`libcrypto.so.3` and `libssl.so.3` on the target. Many QNX images have `libcrypto.so.3` (sshd needs it) but not
`libssl.so.3`: add it to the image, or deploy your SDP's copy with the program. Everything else works without them.

This is a **preview**, built and tested with QClr.Sdk. See [QCLR](https://github.com/allisterb/qclr).

## Licence

MIT. `NOTICE.md`, `LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT` in the package give the details. QNX is a trademark of
BlackBerry Limited; QCLR is not affiliated with or endorsed by BlackBerry or QNX.
