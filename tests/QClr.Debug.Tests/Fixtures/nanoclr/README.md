# nanoCLR symbol fixtures (task 0014)

`nfdebug.dll`, `nfdebug.pdb` (portable) and `nfdebug.pdbx` (the MetadataProcessor's JSON) are one build of
`tests/nfdebug/DebugTarget.cs`, copied here as `DebugTarget.cs.txt` (git blob `96852946`, the source the PDB's
sequence points refer to; its document path in the PDB is the build machine's `C:\Projects\qflat\tests\nfdebug\DebugTarget.cs`).

Built on 2026-12-06 by `tools/nf_debug_test.py`'s `compile_target` (Roslyn, Debug, against `tools/nf_corelib_build.py`'s
`mscorlib.dll`, then `ext/metadata-processor`'s .NET 10 MetadataProcessor), through task 0014's step 3 smoke test.
QCLR's own code and build output: MIT, like the repository.

`NanoSymbolsTests` reads them. Rebuild all four together if `DebugTarget.cs` changes.
