# QClr.PiHw.Framebuffer

Draws on a Raspberry Pi 4's HDMI display from C# programs on [QCLR](https://github.com/allisterb/qclr)'s Mono runtime
(`net10.0` projects on `QClr.Sdk`), through the VideoCore firmware's framebuffer: no QNX Screen or graphics stack.

- `Display.Open()` takes the display at the size the firmware set up at boot (or a size you give it).
- `Display.Canvas` is the back buffer. It has `Clear`, `FillRectangle`, `DrawRectangle`, `DrawText` (an 8×8 font,
  scalable), `DrawNumber` (no allocation) and `DrawRgb` (an RGB image, such as a camera frame, scalable).
- `Display.Post()` shows it; `LastPostMs` says how long that took.

```csharp
using QClr.PiHw.Framebuffer;

using var display = Display.Open();
var canvas = display.Canvas;
canvas.Clear(0x000000);
canvas.FillRectangle(20, 20, 200, 100, 0xFF0000);
canvas.DrawText(20, 140, "hello from C# on QNX", 0xFFFFFF, scale: 2);
display.Post();
```

Colours are `0xRRGGBB`. Requirements:

- a Raspberry Pi 4 running QNX 8, and the program running as root;
- one `Display` at a time, system-wide;
- no QNX Screen in the same boot: `Open` refuses while `/dev/dri` exists (drm-rpi5 has run), and the firmware
  framebuffer stays dark until the next power cycle.

The font is font8x8 by Daniel Hepper (public domain). MIT licence.
