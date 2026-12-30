using System;
using System.IO;
using System.Linq;
using Unison.Studio;
using Xunit;

namespace Unison.Tests;

public sealed class AvcReceiverTests
{
    [Theory]
    [InlineData("2742402895B01901CFE7C04400000300040000030063A1000D2F0000D2F06F7BE0ED0E1970", 1600, 900)]
    [InlineData("674D401F959005005BB01100000303E800005DC0E00000DBB80006DDD2EF288F8E1524", 1280, 720)]
    [InlineData("674D401695900D83DE7F011000003E800005DC0E0000186A00030D42EF288F8E1324", 852, 480)]
    public void Reads_cropped_dimensions_from_Host_and_preview_streams(string hex, int width, int height)
    {
        Assert.Equal((width, height), Avc.Dimensions(Convert.FromHexString(hex)));
    }

    [Fact]
    public void Handles_short_and_long_start_codes_and_escaped_payloads()
    {
        byte[] bytes = [0,0,0,1,103,0,0,3,1,0,0,1,104,4,0,0,0,1,101,2];
        Assert.Equal(new[] { "6700000301", "6804", "6502" },
            Avc.Units(bytes).Select(unit => Convert.ToHexString(unit.AsSpan())));
    }

    [Fact]
    public void Rejects_truncated_headers()
    {
        Assert.Throws<InvalidDataException>(() => Avc.Dimensions([103,66,0,31,0]));
        Assert.Throws<InvalidDataException>(() => Avc.Units([0,0,1]).ToList());
    }
}
