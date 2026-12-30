using Unison.Endpoint.Avalonia;
using Unison.Protocol;
using Xunit;

namespace Unison.Avalonia.Tests;

[Trait("Speed", "Fast")]
public sealed class WaitSayTests
{
    [Fact]
    public void A_negated_wait_for_dialogs_says_what_it_waits_for()
    {
        Assert.Equal("a dialog", UiAutomationService.Say(new WaitCondition(null, WaitState.Dialog)));
        Assert.Equal("no dialog \"Save\"", UiAutomationService.Say(new WaitCondition(null, WaitState.Dialog, "Save", Negated: true)));
        Assert.Equal("no dialog", UiAutomationService.Say(new WaitCondition(null, WaitState.NoDialog)));
        Assert.Equal("a dialog", UiAutomationService.Say(new WaitCondition(null, WaitState.NoDialog, Negated: true)));
    }
}
