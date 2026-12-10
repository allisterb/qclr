# Test data: a Logitech C270 on QNX (task 0022 step 2a)

Captured 2026-12-10 on a Raspberry Pi 4 under QNX 8.0 (SDP 8.0.6), the C270 (046d:0825, UVC 1.00) on a USB 2 port,
with the step 0 prototype's dump mode (`D:\qnxvms\qflat-rpi4-usb\diag\qflat-uvc.c`, `UVC_DUMP`; not in this repository):

    UVC_NURB=2 UVC_DUMP_SKIP=40 UVC_DUMP_URBS=250 UVC_DUMP=c270-160x120-5 ./qflat-uvc 160 120 5 1 /dev/null

Our own measurements of the user's camera: no third-party content, no licence beyond the repository's.

| File | What |
|---|---|
| `c270-160x120-5-config.bin` | The raw configuration descriptor (`usbd_descriptor`, 2466 bytes) |
| `c270-160x120-5-probe.bin` | Two 26-byte blocks: `VS_PROBE_CONTROL` after SET_CUR/GET_CUR (YUY2 160×120, interval 2000000), then `VS_COMMIT_CONTROL` read back with GET_CUR after the commit |
| `c270-160x120-5-urbs.bin.gz` | 91 consecutive isochronous URBs (64 packets of 384 bytes, alt 2), URBs 80–170 of the 250 captured (40 skipped before them), gzip-compressed, times rebased to the first |

**URB format** (little endian): `"QUVC"`, u32 version (1), u32 packet size, u32 packets per URB, u32 URB count; then
per URB: u32 `usbd_urb_status` status, u32 total length, i64 completion time in ns since the first URB, per packet
u32 `frame_len` + u32 `frame_status`, then each packet's bytes (`min(frame_len, packet size)`; none for a packet whose
status isn't 0).

**What's in it:** every packet starts with a 12-byte payload header (`0c 8c`/`0c 8d`: EOH, SCR, PTS, FID). Most
packets are header-only. EOF is set on the last data packet of a frame, and the FID toggles on the very next packet,
a header-only one in the same URB (URBs 10, 35, 60 and 85, mid-URB). The capture starts in the middle of a frame's
idle period with that frame's FID, so a reassembler that skips the first partial frame returns three complete frames
(38400 bytes each: 160 × 120 × 2), ending in URBs 35, 60 and 85; the frame from URB 85 has no successor. No packet is
errored and none has ERR set. The no-EOF case is synthesised from this capture by clearing the EOF bits (bit 1 of each
header's second byte).

**Measured facts:** the probe's `dwMaxVideoFrameSize` is 38400 (= width × height × 2; spec 0022 open item 4) and
`dwMaxPayloadTransferSize` 384. The C270 reads its commit block back with `dwMaxVideoFrameSize` and
`dwMaxPayloadTransferSize` 0, so only the probe's values count. In low light the camera stretches its frame period
(an earlier capture got one frame in 800 ms at 5 fps), so the first ~40 URBs after start carried no data.
