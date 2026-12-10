namespace QClr.Usb.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

/// <summary><see cref="UsbDescriptorReader"/>: the bounds-checked walk over a raw configuration descriptor.</summary>
public sealed class UsbDescriptorReaderTests
{
    private static List<byte[]> Walk(byte[] data)
    {
        var list = new List<byte[]>();
        var reader = new UsbDescriptorReader(data);
        while (reader.Next(out var d))
        {
            list.Add(d.ToArray());
        }

        // once stopped, it stays stopped
        Assert.False(reader.Next(out var after));
        Assert.True(after.IsEmpty);
        return list;
    }

    [Fact]
    public void Next_OnTheC270Config_WalksEveryByte()
    {
        var config = TestData.Config;

        var all = Walk(config);

        Assert.Equal(2466, config.Length);
        Assert.Equal(config.Length, all.Sum(d => d.Length));
        Assert.Equal(0x02, all[0][1]);
        Assert.Equal(config.Length, UsbDescriptorReader.ReadUInt16(all[0], 2));
        Assert.All(all, d => Assert.Equal(d[0], d.Length));
    }

    [Fact]
    public void Next_OnEmptyAndOneByteData_ReturnsFalse()
    {
        Assert.Empty(Walk([]));
        Assert.Empty(Walk([9]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Next_AtBLengthBelowTwo_StopsThere(byte badLength)
    {
        byte[] data = [3, 0x24, 0xAA, badLength, 0x24, 4, 0x24, 1, 2];

        var all = Walk(data);

        Assert.Equal(new[] { new byte[] { 3, 0x24, 0xAA } }, all);
    }

    [Fact]
    public void Next_WhenBLengthOverrunsTheEnd_StopsBeforeIt()
    {
        byte[] data = [2, 0x24, 10, 0x24, 1, 2, 3];

        var all = Walk(data);

        Assert.Equal(new[] { new byte[] { 2, 0x24 } }, all);
    }

    [Fact]
    public void Next_WithOneTrailingByte_StopsAtTheEnd()
    {
        Assert.Equal(new[] { new byte[] { 2, 0x24 } }, Walk([2, 0x24, 7]));
    }

    [Fact]
    public void Next_OnATruncatedConfig_ReturnsOnlyWholeDescriptors()
    {
        var config = TestData.Config;
        foreach (int cut in new[] { 1, 9, 10, 100, 1000, 2465 })
        {
            var all = Walk(config[..cut]);

            Assert.True(all.Sum(d => d.Length) <= cut);
            Assert.All(all, d => Assert.Equal(d[0], d.Length));
        }
    }

    [Fact]
    public void ReadUInt16_IsLittleEndianAndZeroOutOfBounds()
    {
        byte[] data = [0x34, 0x12, 0x78];

        Assert.Equal(0x1234, UsbDescriptorReader.ReadUInt16(data, 0));
        Assert.Equal(0x7812, UsbDescriptorReader.ReadUInt16(data, 1));
        Assert.Equal(0, UsbDescriptorReader.ReadUInt16(data, 2));
        Assert.Equal(0, UsbDescriptorReader.ReadUInt16(data, -1));
        Assert.Equal(0, UsbDescriptorReader.ReadUInt16(data, int.MaxValue));
    }

    [Fact]
    public void ReadUInt32_IsLittleEndianAndZeroOutOfBounds()
    {
        byte[] data = [0x78, 0x56, 0x34, 0x12, 0xFF];

        Assert.Equal(0x12345678u, UsbDescriptorReader.ReadUInt32(data, 0));
        Assert.Equal(0xFF123456u, UsbDescriptorReader.ReadUInt32(data, 1));
        Assert.Equal(0u, UsbDescriptorReader.ReadUInt32(data, 2));
        Assert.Equal(0u, UsbDescriptorReader.ReadUInt32(data, -1));
        Assert.Equal(0u, UsbDescriptorReader.ReadUInt32(data, int.MaxValue));
    }

    [Fact]
    public void Write_ThenRead_RoundTrips()
    {
        var data = new byte[6];

        UsbDescriptorReader.WriteUInt16(data, 0, 0xBEEF);
        UsbDescriptorReader.WriteUInt32(data, 2, 0xCAFEF00D);

        Assert.Equal(new byte[] { 0xEF, 0xBE, 0x0D, 0xF0, 0xFE, 0xCA }, data);
        Assert.Equal(0xBEEF, UsbDescriptorReader.ReadUInt16(data, 0));
        Assert.Equal(0xCAFEF00Du, UsbDescriptorReader.ReadUInt32(data, 2));
    }
}
