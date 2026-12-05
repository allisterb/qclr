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
