using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Unison.Endpoint.Avalonia;

namespace AutomationSampleAvalonia;

/// <summary>A service of the sample's own on its endpoint, beside the generic UI one.</summary>
public interface ISampleService
{
    /// <summary>How many lines the event log has.</summary>
    Task<int> EventCountAsync();

    /// <summary>The event log's last line.</summary>
    Task<string> LastEventAsync();
}

internal static class Program
{
    [STAThread]
    private static void Main(string[] args) =>
        AppBuilder.Configure<SampleApp>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args);
}

internal sealed class SampleApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(
            new StyleInclude(new Uri("avares://AutomationSample.Avalonia/"))
            {
                Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml"),
            }
        );
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AvaloniaAutomationEndpoint? endpoint = AvaloniaAutomationEndpoint.Start(
            new EndpointOptions { AppName = "AutomationSample.Avalonia", ErrorLog = ArgumentAfter("--error-log") },
            started => started.AddService<ISampleService>("sample", new SampleService())
        );
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // A splash screen the app hides, not closes, once its main window shows.
            Window? splash = null;
            if (endpoint is not null && Array.IndexOf(Environment.GetCommandLineArgs(), "--splash") >= 0)
            {
                splash = new Window
                {
                    Name = "splashWindow",
                    Title = "Splash",
                    Width = 200,
                    Height = 100,
                    ShowActivated = false,
                };
                splash.Show();
                // The hidden splash screen is not what keeps the app running.
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            }
            // Driven, it does not take the keyboard from whoever is using the computer.
            SampleWindow main = new(endpoint is not null) { Endpoint = endpoint };
            desktop.MainWindow = main;
            if (splash is not null)
                main.Opened += (_, _) => splash.Hide();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static string? ArgumentAfter(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    /// <summary>Answers from the sample's main window.</summary>
    private sealed class SampleService : ISampleService
    {
        public Task<int> EventCountAsync() => Dispatcher.UIThread.InvokeAsync(() => Window.EventCount).GetTask();

        public Task<string> LastEventAsync() => Dispatcher.UIThread.InvokeAsync(() => Window.LastEvent).GetTask();

        private static SampleWindow Window =>
            (Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as SampleWindow
            ?? throw new InvalidOperationException("The sample's window is not open yet.");
    }
}
