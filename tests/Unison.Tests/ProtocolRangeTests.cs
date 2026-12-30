using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

/// <summary>When two sides of a connection can talk, and which one the refusal says to update.</summary>
[Trait("Speed", "Fast")]
public sealed class ProtocolRangeTests
{
    [Fact]
    public void Shared_video_requires_a_newer_endpoint_than_ordinary_automation()
    {
        var original = new ProtocolRange(1, 1);
        Assert.Null(ProtocolInfo.Range.Mismatch(original, "Endpoint", "endpoint", "Host"));
        var video = ProtocolInfo.CaptureSurfaceRange;
        Assert.Contains("update endpoint", video.Mismatch(original, "Endpoint", "endpoint", "Host"));
        Assert.Null(video.Mismatch(ProtocolInfo.Range, "Endpoint", "endpoint", "Host"));
        var future = new ProtocolRange(video.Current + 1, video.Current + 1);
        Assert.Contains("update Host", video.Mismatch(future, "Endpoint", "endpoint", "Host"));
    }

    private static readonly ProtocolRange Ours = new(5, 3);

    private static string? MismatchWith(int current, int minimum) =>
        Ours.Mismatch(new ProtocolRange(current, minimum), "The other side", "THEM", "US");

    [Theory]
    [InlineData(5, 3)]
    [InlineData(3, 1)]
    [InlineData(7, 5)]
    [InlineData(4, 0)]
    public void Sides_whose_numbers_overlap_talk(int current, int minimum) => Assert.Null(MismatchWith(current, minimum));

    [Fact]
    public void An_older_side_than_our_minimum_is_the_one_to_update()
    {
        string? mismatch = MismatchWith(2, 1);
        Assert.NotNull(mismatch);
        Assert.Contains("update THEM", mismatch);
        Assert.Contains("needs 3 or newer", mismatch);
    }

    [Fact]
    public void A_side_without_numbers_is_older_and_the_one_to_update()
    {
        string? mismatch = Ours.Mismatch(null, "The other side", "THEM", "US");
        Assert.NotNull(mismatch);
        Assert.Contains("update THEM", mismatch);
    }

    [Fact]
    public void A_side_that_needs_more_than_we_speak_asks_us_to_update()
    {
        string? mismatch = MismatchWith(8, 6);
        Assert.NotNull(mismatch);
        Assert.Contains("update US", mismatch);
        Assert.Contains("needs protocol 6 or newer", mismatch);
    }
}
