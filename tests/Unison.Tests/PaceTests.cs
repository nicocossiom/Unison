using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

[Trait("Speed", "Fast")]
public sealed class PaceTests
{
    [Fact]
    public void Scales_delays_by_speed_and_parses_speed_names()
    {
        Pace full = Pace.Of(RunSpeed.Full);
        Assert.False(full.Shown);
        Assert.Equal(0, full.GlideMs + full.HoldMs + full.PressFrameMs + full.KeyMs + full.ChordMs + full.ItemMs + full.DragMs);
        Assert.Equal(0, full.AfterActionMs + full.StepMs);

        Pace watchable = Pace.Of(RunSpeed.Watchable);
        Pace slow = Pace.Of(RunSpeed.Slow);
        Assert.True(watchable.Shown);
        Assert.Equal(450, watchable.GlideMs);
        Assert.Equal(250, watchable.HoldMs);
        Assert.Equal(80, watchable.KeyMs);
        Assert.Equal(1125, slow.GlideMs);
        Assert.Equal(200, slow.KeyMs);
        Assert.Equal(3000, slow.StepMs);

        Assert.Equal(RunSpeed.Watchable, Pace.Parse(" Watchable\n"));
        Assert.Equal(RunSpeed.Slow, Pace.Parse("slow"));
        Assert.Null(Pace.Parse("fast"));
        Assert.Null(Pace.Parse("7"));
        Assert.Null(Pace.Parse(null));
    }
}
