# Notices

QClr.Runtime.NanoClr.Qnx is part of QCLR (https://github.com/allisterb/qclr), MIT.

| Files (per architecture) | Source | Licence |
|---|---|---|
| `nanoclr/<arch>/bin/nanoFramework.nanoCLR.test`, `nanoclr/<arch>/lib/nanoFramework.nanoCLR.so`, and the same under `nanoclr-debug/<arch>/` | .NET nanoFramework's nf-interpreter (`targets/posix`), built for QNX from QCLR's fork (https://github.com/allisterb/nf-interpreter, the package's commit's `ext/nf-interpreter`) | MIT, as nanoFramework licenses it (`nf-interpreter-LICENSE.md`) |
| `native_assemblies.json` beside each | written by the same builds | MIT |

The source files compiled into these builds carry these copyright notices, as their headers state them:

- Copyright (c) .NET Foundation and Contributors;
- Portions Copyright (c) Microsoft Corporation (the .NET Micro Framework, from which nanoFramework descends);
- Portions Copyright (c) 2006-2021 Skirrid Systems (nanoprintf, `src/CLR/Helpers/nanoprintf`);
- Portions Copyright (c) The Mbed TLS Contributors (`src/CLR/Helpers/Base64/base64.c`; Mbed TLS itself is
  Apache-2.0 or GPL-2.0-or-later);
- Portions Copyright (C) 2002-2019 Free Software Foundation, Inc. (`src/CLR/CorLib/corlib_native_System_Convert.cpp`,
  whose date parsing its comments describe as inspired by the GNU C library's strptime).

`README.md`, this file and `icon.png` are QCLR's own. The package contains no QNX SDP files.
