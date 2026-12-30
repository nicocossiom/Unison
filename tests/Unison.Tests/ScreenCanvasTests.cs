using System;
using System.Drawing;
using Unison.Host;
using Unison.Machine;
using Xunit;

namespace Unison.Tests;

public sealed class ScreenCanvasTests
{
    [Fact]
    public void Height_cap_and_monitor_coordinates_follow_the_original_display()
    {
        using ScreenCanvas canvas = new(new ScreenRequest(MaxWidth: 3840, MaxHeight: 180));
        var format = canvas.Format;
        Assert.InRange(format.Height, 1, 180);
        Assert.True(format.Width <= format.SourceWidth && format.Height <= format.SourceHeight);
        Assert.Equal((format.SourceWidth / 2, format.SourceHeight / 2), format.MonitorPoint(.5, .5));
        Assert.Equal((format.SourceWidth - 1, format.SourceHeight - 1), format.MonitorPoint(1, 1));
        Assert.Equal((0, 0), format.MonitorPoint(0, 0));
    }

    [Fact]
    public void Desktop_source_is_bounded_and_aligned_for_hardware_video()
    {
        using ScreenCanvas canvas = new(new ScreenRequest(MaxWidth: 641, MaxHeight: 359));
        Assert.InRange(canvas.Picture.Width, 16, 640);
        Assert.InRange(canvas.Picture.Height, 16, 358);
        Assert.Equal(0, (canvas.Picture.Width | canvas.Picture.Height) & 1);
        Assert.Equal(canvas.Format.Width, canvas.Picture.Width);
        Assert.Equal(canvas.Format.Height, canvas.Picture.Height);
    }

    [Fact]
    public void Pixel_probe_validates_sample_count_and_bounds()
    {
        var dup = MonitorDuplication.For(new Rectangle(0, 0, 100, 100));
        try
        {
            long seen = 0;
            Assert.Throws<ArgumentOutOfRangeException>(() => dup.SamplePixels([], new uint[1], ref seen, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                dup.SamplePixels([new Point(100, 0)], new uint[1], ref seen, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                dup.SamplePixels([new Point(-1, 0)], new uint[1], ref seen, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                dup.SamplePixels([new Point(0, 0), new Point(1, 1)], new uint[1], ref seen, 0));
        }
        finally
        {
            dup.Release();
        }
    }
}
