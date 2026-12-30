using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Unison.Studio.ViewModels;
using Unison.Studio.Views;

namespace Unison.Studio;

/// <summary>The Studio: its theme, and its shell, in a window on the desktop or as the page on a phone or in a browser.</summary>
public partial class App : Application
{
    /// <summary>What the app running the Studio gives it; set before the app starts.</summary>
    public static IStudioPlatform Platform { get; set; } = new NullPlatform();

    /// <inheritdoc/>
    public override void Initialize()
    {
        // Change only UI resources. Dates, numbers and test input keep their original culture.
        string? language = Platform.Settings.Get("language");
        if (language is "en" or "es")
        {
            var culture = System.Globalization.CultureInfo.GetCultureInfo(language);
            System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
            System.Globalization.CultureInfo.CurrentUICulture = culture;
        }
        AvaloniaXamlLoader.Load(this);
        Resources["BrandLogoLight"] = Logo("studio-light.png");
        Resources["BrandLogoDark"] = Logo("studio-dark.png");
        Resources["BrandLogo"] = Resources["BrandLogoDark"];
    }

    private static Bitmap Logo(string file) => new(AssetLoader.Open(new System.Uri($"avares://Unison.Studio/Assets/{file}")));

    /// <inheritdoc/>
    public override void OnFrameworkInitializationCompleted()
    {
        MainViewModel model = new(Platform);
        ShellView view = new() { DataContext = model };
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // On Windows the Studio draws its own title bar, with Windows' own caption buttons, to use the space better;
            // elsewhere the system's title bar stays.
            model.OwnTitleBar = System.OperatingSystem.IsWindows();
            Window window = new()
            {
                Title = "Unison Studio",
                Content = view,
                Width = 1360,
                Height = 860,
                MinWidth = 360,
                MinHeight = 480,
                ExtendClientAreaToDecorationsHint = model.OwnTitleBar,
                WindowDecorations = model.OwnTitleBar ? WindowDecorations.BorderOnly : WindowDecorations.Full,
            };
            window.Bind(Window.BackgroundProperty, window.GetResourceObservable("Canvas"));
            window.ShowActivated = !Platform.Automated;
            window.Activated += (_, _) => model.InFront = true;
            window.Deactivated += (_, _) => model.InFront = false;
            Platform.WindowMade(window);
            desktop.MainWindow = window;
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
            single.MainView = view;
        // On a phone or in a browser, the Studio is not in front while another app or tab is.
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, change) =>
            {
                if (change.Kind == ActivationKind.Background)
                    model.InFront = true;
            };
            activatable.Deactivated += (_, change) =>
            {
                if (change.Kind == ActivationKind.Background)
                    model.InFront = false;
            };
        }
        if (Platform.Notifier is { } notifier)
            notifier.Opened += open => Dispatcher.UIThread.Post(() => model.OpenNotification(open));
        _ = model.StartAsync();
        base.OnFrameworkInitializationCompleted();
    }

    private sealed class NullPlatform : IStudioPlatform
    {
        public ISettings Settings { get; } = new MemorySettings();

        public ILocalServer? LocalServer => null;
    }
}
