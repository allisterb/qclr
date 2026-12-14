QNX probe libraries for the ELF and native-library tests (task 0012), copied on 2026-12-04 from the output of
`docs/internal/agent/spikes/0003-native-libraries/build_probes.py --sdp D:/qnx800 --arch <arch>`, which builds them with
the QNX SDP 8.0 `qcc` (`gcc_ntox86_64`, `gcc_ntoaarch64le`). Our own build, no third-party code.

| File | What it is |
|---|---|
| `libqclrb.so.1` | from `ld/`: SONAME `libqclrb.so.1`; NEEDED `libc.so.6`, `libgcc_s.so.1` |
| `libqclra-plain.so.1` | SONAME `libqclra.so.1`; NEEDED `libqclrb.so.1`, `libc.so.6`, `libgcc_s.so.1` |
| `libqclra-origin.so.1` | as plain, `DT_RUNPATH $ORIGIN` |
| `libqclra-runpath.so.1` | as plain, `DT_RUNPATH /tmp/qclr-ne0/rp` |
| `libqclra-rpath.so.1` | as plain, `DT_RPATH /tmp/qclr-ne0/rp` |
| `loadtest` | a position-independent executable (`ET_DYN`, `DF_1_PIE`) |

`nettrace/tflite-alloc-filemode.nettrace` (task 0027 phase 1): a NetTrace (format 4) file that Mono wrote in EventPipe
file mode on the Raspberry Pi 4 under QNX on 2026-12-14 while running our TfliteBench example with `--alloc 1` (150
frames, 1 thread), copied from `D:\qclr-tflite\trace`. Settings: `DOTNET_EnableEventPipe=1`,
`DOTNET_EventPipeConfig=Microsoft-DotNETRuntimeMonoProfiler:0x1:5`, `DOTNET_EventPipeRundown=0`,
`MONO_DIAGNOSTICS=--diagnostic-mono-profiler=enable`. Our own generated data, no third-party content. It holds 26
stop-the-world pauses (MonoProfilerGCEvent phases 6 to 11), total 37.282 ms, max 2.3157 ms; those figures were checked
with an independent decoder written from the format description, not only with `NetTrace`/`GcTrace`.
