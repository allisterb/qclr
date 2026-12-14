# QClr.Usb

USB devices from C# Tier 0 programs (`netrt1.0`, C# compiled ahead of time into a QNX executable with no GC) on
QNX 8, through QNX's `libusbdi`, with no QNX camera stack. `QClr.Usb.Video` streams UVC webcams, such as a Logitech
C270:

- `UvcCamera.Open` attaches to a camera and reserves everything the stream will need. `GetModes` lists its sizes and
  formats.
- `Start` negotiates a width, height and frame rate (YUY2 for now) and starts streaming.
- `UvcStream.Next` returns each frame as a read-only, bounds-checked span of storage the program owns (a static inline
  array, for example). It allocates nothing, and reports the frame's completion time and any frames dropped before it.
- `GetStats` gives overruns, bus losses and errored packets.

```csharp
using System;
using QClr.Rt;
using QClr.Usb.Video;

[System.Runtime.CompilerServices.InlineArray(640 * 480 * 2 * 2)]
struct FrameStorage { private byte element; }

static class Program
{
    static FrameStorage storage;

    // start-up and shutdown: the only code that may reserve and free the camera's resources
    [Allocates]
    static int Main()
    {
        UvcCamera.Open(0, 2000, out var camera).Check();
        using (camera)
        {
            camera.Start(320, 240, 15, out var stream).Check();
            using (stream)
            {
                Stream(stream);
                stream.Stop().Check();
            }
            camera.Close().Check();
        }
        return 0;
    }

    // the frame loop: not [Allocates], so the build proves it reaches no allocation
    static void Stream(in UvcStream stream)
    {
        for (int i = 0; i < 100; i++)
        {
            stream.Next(3000, storage, out ReadOnlySpan<byte> frame, out var info).Check();
            // frame: one YUY2 image; info.CompletedNs, info.DroppedBefore
        }
    }
}
```

`Open`, `Start`, `Stop` and `Close` are `[Allocates]`, and QClr.Sdk's analyzer (QCLR2010) only lets methods marked
`[Allocates]` call them. So a frame loop that isn't marked, like `Stream` above, is checked to reach no allocation.

How it builds: the package's `QClr.Usb.targets` adds the library and the source of its small C shim (`qclr_usbdi.c`)
to a `netrt1.0` build, including a program that gets the package through a Tier 0 library. QClr.Sdk compiles the shim
with your QNX SDP and links it into the program, which then needs only QNX's own `libusbdi.so.2` and base libraries.

QClr.Sdk still prints QCLR1066 ("Tier 0 uses no package assets… Reference Tier 0 libraries as projects") naming this
package. It is wrong for this package: keep the `PackageReference`. To silence it (also under `TreatWarningsAsErrors`),
add this to the program's `.csproj`:

```xml
<MSBuildWarningsAsMessages>$(MSBuildWarningsAsMessages);QCLR1066</MSBuildWarningsAsMessages>
```

Requirements:

- **Build:** QClr.Sdk of the same version (the library is built against its QClr.Rt), a `netrt1.0` project, and the
  QNX 8 SDP.
- **Target:** QNX's USB stack (`io-usb-otg`) running, and the program running as root.
- **The camera:** one client at a time, so stop the Sensor Framework or libcapture first.

There is no Mono (`net10.0`) build yet: a `net10.0` project referencing it gets warning QCLR1080. MIT licence.
