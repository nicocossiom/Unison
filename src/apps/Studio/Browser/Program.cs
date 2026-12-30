using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Browser;

[assembly: SupportedOSPlatform("browser")]

namespace Unison.Studio.Browser;

/// <summary>The Studio in a browser: shared servers only, settings in the browser's local storage.</summary>
internal sealed partial class Program
{
    private static async Task Main()
    {
        if (await BrowserDecoder.Available())
            ViewModels.ScreenReplay.CreateDecoder = () => new BrowserDecoder();
        App.Platform = new BrowserPlatform();
        await AppBuilder.Configure<App>().WithInterFont().StartBrowserAppAsync("out");
    }

    private sealed class BrowserPlatform : IStudioPlatform
    {
        public ISettings Settings { get; } = new LocalStorage();

        public ILocalServer? LocalServer => null;

        public string? OpenedWith => LinkedServer();

        public INotifier? Notifier { get; } = BrowserNotifier.Start();
    }

    [JSImport("globalThis.unisonStudio.server")]
    private static partial string? LinkedServer();

    /// <summary>Settings in the browser's local storage, kept between visits.</summary>
    private sealed partial class LocalStorage : ISettings
    {
        public string? Get(string key) => GetItem("unison-studio-" + key);

        public void Set(string key, string value) => SetItem("unison-studio-" + key, value);

        public void RemovePrefix(string prefix) => RemoveItems("unison-studio-" + prefix);

        [JSImport("globalThis.unisonStudio.removePrefix")]
        private static partial void RemoveItems(string prefix);

        [JSImport("globalThis.unisonStudio.get")]
        private static partial string? GetItem(string key);

        [JSImport("globalThis.unisonStudio.set")]
        private static partial void SetItem(string key, string value);
    }
}
