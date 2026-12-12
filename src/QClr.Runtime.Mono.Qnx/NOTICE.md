# Notices

QClr.Runtime.Mono.Qnx is part of QCLR (https://github.com/allisterb/qclr), MIT. Every file under `mono/` but the
`.qclr-mono-runtime` markers comes from dotnet/runtime (https://github.com/dotnet/runtime), MIT, as listed below. `LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT`
are dotnet/runtime's, from the commit the QNX files were built from.

| Files (per architecture, `mono/<arch>/`) | Source | Licence |
|---|---|---|
| `mono-sgen` | dotnet/runtime's Mono (`src/mono`), built for QNX from QCLR's fork (https://github.com/allisterb/runtime, the package's commit's `ext/runtime`) | MIT |
| `lib/libSystem.Native.so`, `lib/libSystem.IO.Compression.Native.so`, `lib/libSystem.Security.Cryptography.Native.OpenSsl.so` | dotnet/runtime's `src/native/libs`, built for QNX from the same fork. The compression library contains zlib-ng and Brotli (see `THIRD-PARTY-NOTICES.TXT`) | MIT |
| `lib/System.Private.CoreLib.dll` | Microsoft.NETCore.App.Runtime.Mono.android-x64 (x86_64) or -android-arm64 (aarch64) 10.0.15, unchanged | MIT |
| every other `lib/*.dll` | Microsoft.NETCore.App.Runtime.linux-x64 10.0.15, unchanged | MIT |
| `.qclr-mono-runtime` | QCLR's marker | MIT |

`README.md`, this file and `icon.png` are QCLR's own. The package contains no QNX SDP files: the crypto shim loads the
target's own `libcrypto.so.3` and `libssl.so.3`.
