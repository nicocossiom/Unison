using System.Threading.Tasks;
using Unison.Driver;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

/// <summary>An app that starts the endpoint before it sets its DPI mode, as the docs say to.</summary>
public sealed class DpiOrderTests
{
    [Fact]
    public async Task Controls_made_during_a_call_fit_the_main_window_when_the_dpi_mode_is_set_after_the_endpoint_starts()
    {
        await using AutomationSession session = new();
        session.ThisComputer.AppWindows = AppWindows.Background;
        AutomatedApp app = await session.ThisComputer.LaunchAsync(
            SampleFixture.ExecutableFor("net10.0-windows"),
            new LaunchOptions { Arguments = ["--high-dpi"] }
        );
        await app.Ui.SelectAsync("tabs", "Dialogs");
        await app.Ui.ClickAsync("addPanelButton");
        await app.Ui.Expect("addedPanel").ToBeVisibleAsync();
        Assert.Equal(
            "panel added in the main window's DPI awareness: True",
            await app.Service<AutomationSample.ISampleService>("sample").LastEventAsync()
        );
    }
}
