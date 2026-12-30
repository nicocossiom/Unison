using System;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Unison.Client;

namespace Unison.Studio.Browser;

/// <summary>
/// The browser's notifications, shown by the Studio's service worker; servers reach it through the browser's Web Push
/// service while no tab of the Studio is open.
/// </summary>
internal sealed partial class BrowserNotifier : INotifier
{
    private Action<string>? _opened;

    /// <summary>The browser's notifications, where it has them.</summary>
    public static BrowserNotifier? Start() => Supported() ? new BrowserNotifier() : null;

    public bool Allowed => IsAllowed();

    public Task<bool> AllowAsync() => Allow();

    public event Action<string>? Opened
    {
        add
        {
            bool first = _opened is null;
            _opened += value;
            if (first)
                Listen(open => _opened?.Invoke(open));
        }
        remove => _opened -= value;
    }

    public void Show(PushNotice notice) => _ = ShowAsync(notice.Title, notice.Body, notice.Tag, notice.Open);

    public async Task<PushRegistration?> PushAsync(PushSetup setup, string device)
    {
        if (setup.WebKey.Length == 0)
            return null;
        string[] parts = (await Subscribe(setup.WebKey)).Split('\n');
        return parts.Length == 3 ? new PushRegistration(device, PushServices.Web, parts[0], parts[1], parts[2], Name: "Browser") : null;
    }

    [JSImport("globalThis.unisonStudio.notifications.supported")]
    private static partial bool Supported();

    [JSImport("globalThis.unisonStudio.notifications.allowed")]
    private static partial bool IsAllowed();

    [JSImport("globalThis.unisonStudio.notifications.allow")]
    private static partial Task<bool> Allow();

    [JSImport("globalThis.unisonStudio.notifications.show")]
    private static partial Task ShowAsync(string title, string body, string tag, string open);

    [JSImport("globalThis.unisonStudio.notifications.push")]
    private static partial Task<string> Subscribe(string serverKey);

    [JSImport("globalThis.unisonStudio.notifications.listen")]
    private static partial void Listen([JSMarshalAs<JSType.Function<JSType.String>>] Action<string> tell);
}
