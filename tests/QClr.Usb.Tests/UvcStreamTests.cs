namespace QClr.Usb.Tests;

using System;
using System.Linq;
using QClr.Usb.Video;
using Xunit;

/// <summary>The pure parts of <see cref="UvcStream"/> and <see cref="UvcErrorExtensions"/>.</summary>
public sealed class UvcStreamTests
{
    [Theory]
    [InlineData(160, 120, 1, 38400)]
    [InlineData(160, 120, 2, 76800)]
    [InlineData(320, 240, 4, 614400)]
    [InlineData(640, 480, 2, 1228800)]
    public void StorageSize_IsWidthTimesHeightTimesTwoPerFrame(int width, int height, int frames, int expected)
    {
        Assert.Equal(expected, UvcStream.StorageSize(width, height, frames));
    }

    [Theory]
    [InlineData(65536, 65536, 2)]      // 2^32 pixels: the product wraps to 0 unchecked
    [InlineData(65535, 65535, 1)]      // 8.6e9 bytes
    [InlineData(16384, 16384, 4)]      // 2^31 exactly: one past int.MaxValue
    public void StorageSize_Overflowing_Throws(int width, int height, int frames)
    {
        Assert.Throws<OverflowException>(() => UvcStream.StorageSize(width, height, frames));
    }

    [Fact]
    public void StorageSize_JustBelowTheLimit_IsExact()
    {
        // 16384 × 16383 × 2 × 4 = 2^31 − 2^17
        Assert.Equal(int.MaxValue - (1 << 17) + 1, UvcStream.StorageSize(16384, 16383, 4));
    }

    [Fact]
    public void StorageSize_DefaultsToTwoFrames()
    {
        Assert.Equal(2 * 160 * 120 * 2, UvcStream.StorageSize(160, 120));
    }

    [Fact]
    public void StorageSize_OfTheC270Mode_IsWhatThePumpNeedsForTwoFrames()
    {
        Assert.Equal(2 * (int)TestData.FrameSize, UvcStream.StorageSize(160, 120));
    }

    [Fact]
    public void Message_NamesEachError()
    {
        var errors = Enum.GetValues<UvcError>();

        var messages = errors.Select(UvcErrorExtensions.Message).ToArray();

        Assert.All(messages, m => Assert.False(string.IsNullOrEmpty(m)));
        Assert.Equal(errors.Length, messages.Distinct().Count());
        Assert.Contains("transferBytes", UvcErrorExtensions.Message(UvcError.ENOSPC));
        Assert.Contains("memory", UvcErrorExtensions.Message(UvcError.ENOMEM));
        Assert.Contains("storage", UvcErrorExtensions.Message(UvcError.EINVAL));
    }

    [Fact]
    public void Check_ThrowsOnErrorsWithTheMessage_AndNotOnOk()
    {
        UvcError.Ok.Check();

        var e = Assert.Throws<InvalidOperationException>(() => UvcError.ENOSPC.Check());

        Assert.Equal(UvcErrorExtensions.Message(UvcError.ENOSPC), e.Message);
    }
}
