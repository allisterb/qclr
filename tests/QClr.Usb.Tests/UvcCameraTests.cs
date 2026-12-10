namespace QClr.Usb.Tests;

using QClr.Usb.Video;
using Xunit;

/// <summary><see cref="UvcCamera.UrbShape"/>: packets per URB and the URB duration (task 0022, "Start" step 6).</summary>
public sealed class UvcCameraTests
{
    // libusbdi's speed encoding
    private const byte FullSpeed = 0, LowSpeed = 1, HighSpeed = 2, SuperSpeed = 3;

    // USB 2.0 9.6.6, isochronous: the service interval is 2^(bInterval-1) microframes (high speed and above) or frames
    [Theory]
    [InlineData(HighSpeed, 1, 64u, 8000000L)]      // every microframe: the C270
    [InlineData(HighSpeed, 2, 32u, 8000000L)]
    [InlineData(HighSpeed, 4, 8u, 8000000L)]       // 1 ms
    [InlineData(HighSpeed, 0, 64u, 8000000L)]      // below 1: as 1
    [InlineData(HighSpeed, 8, 1u, 16000000L)]      // 16 ms > 8: one packet
    [InlineData(HighSpeed, 16, 1u, 4096000000L)]   // the largest
    [InlineData(HighSpeed, 200, 1u, 4096000000L)]  // above 16: as 16
    [InlineData(SuperSpeed, 1, 64u, 8000000L)]     // as high speed
    [InlineData(FullSpeed, 1, 8u, 8000000L)]       // every frame
    [InlineData(FullSpeed, 0, 8u, 8000000L)]
    [InlineData(FullSpeed, 2, 4u, 8000000L)]
    [InlineData(FullSpeed, 3, 2u, 8000000L)]       // 4 ms
    [InlineData(FullSpeed, 4, 1u, 8000000L)]
    [InlineData(FullSpeed, 10, 1u, 512000000L)]    // 512 ms
    [InlineData(FullSpeed, 200, 1u, 32768000000L)] // above 16: as 16
    [InlineData(LowSpeed, 1, 8u, 8000000L)]        // low speed: as full
    [InlineData(LowSpeed, 3, 2u, 8000000L)]
    public void UrbShape_IsPacketsTimesTheServiceInterval(byte speed, byte interval, uint packets, long urbNs)
    {
        UvcCamera.UrbShape(speed, interval, out uint packetsPerUrb, out long ns);

        Assert.Equal(packets, packetsPerUrb);
        Assert.Equal(urbNs, ns);
    }
}
