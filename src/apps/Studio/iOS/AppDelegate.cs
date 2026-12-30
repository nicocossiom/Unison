using System;
using System.IO;
using Avalonia;
using Avalonia.iOS;
using Foundation;
using UIKit;

namespace Unison.Studio.iOS;

/// <summary>The Studio on iPhone and iPad: shared servers only, settings in the app's own folder.</summary>
[Register("AppDelegate")]
public sealed class AppDelegate : AvaloniaAppDelegate<App>
{
    /// <inheritdoc/>
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        App.Platform = new PhonePlatform();
        ViewModels.ScreenReplay.CreateDecoder = () => new AppleDecoder();
        return base.CustomizeAppBuilder(builder).WithInterFont();
    }

    /// <summary>Apple gave the device's token for its push service.</summary>
    [Export("application:didRegisterForRemoteNotificationsWithDeviceToken:")]
    public void RegisteredForRemoteNotifications(UIApplication application, NSData deviceToken) =>
        AppleNotifier.Registered(Convert.ToHexString(deviceToken.ToArray()).ToLowerInvariant());

    /// <summary>Apple gave no token: the build is not signed for push, or the device is offline.</summary>
    [Export("application:didFailToRegisterForRemoteNotificationsWithError:")]
    public void FailedToRegisterForRemoteNotifications(UIApplication application, NSError error) =>
        AppleNotifier.Refused(error.LocalizedDescription);

    private sealed class PhonePlatform : IStudioPlatform
    {
        public ISettings Settings { get; } =
            new FileSettings(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "studio.json"));

        public ILocalServer? LocalServer => null;

        public INotifier? Notifier { get; } = new AppleNotifier();
    }
}

/// <summary>Starts the app.</summary>
public static class Program
{
    private static void Main(string[] args) => UIApplication.Main(args, null, typeof(AppDelegate));
}
