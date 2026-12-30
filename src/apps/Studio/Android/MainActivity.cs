using System;
using System.IO;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace Unison.Studio.Android;

/// <summary>The Studio on a phone or tablet: shared servers only, settings in the app's own folder.</summary>
[Application]
public class StudioApplication(IntPtr handle, JniHandleOwnership ownership) : AvaloniaAndroidApplication<App>(handle, ownership)
{
    /// <inheritdoc/>
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        App.Platform = new PhonePlatform();
        if (OperatingSystem.IsAndroidVersionAtLeast(29) && AndroidDecoder.Available())
            ViewModels.ScreenReplay.CreateDecoder = AndroidDecoder.Create;
        return base.CustomizeAppBuilder(builder).WithInterFont();
    }

    private sealed class PhonePlatform : IStudioPlatform
    {
        public ISettings Settings { get; } =
            new FileSettings(
                Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "studio.json")
            );

        public ILocalServer? LocalServer => null;

        public INotifier? Notifier { get; } = new AndroidNotifier();
    }
}

/// <summary>The Studio's one screen.</summary>
[Activity(
    Label = "Unison Studio",
    Icon = "@mipmap/icon",
    Theme = "@style/Theme.AppCompat.NoActionBar",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode
)]
public class MainActivity : AvaloniaMainActivity
{
    /// <inheritdoc/>
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AndroidNotifier.Activity = this;
        base.OnCreate(savedInstanceState);
        Opened(Intent);
    }

    /// <inheritdoc/>
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Opened(intent);
    }

    /// <inheritdoc/>
    protected override void OnDestroy()
    {
        if (AndroidNotifier.Activity == this)
            AndroidNotifier.Activity = null;
        base.OnDestroy();
    }

    /// <inheritdoc/>
    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return;
        int at = Array.IndexOf(permissions, Manifest.Permission.PostNotifications);
        if (at >= 0)
            AndroidNotifier.Answered(grantResults[at] == Permission.Granted);
    }

    /// <summary>The Studio was opened by a notification: what it is about is opened.</summary>
    private static void Opened(Intent? intent)
    {
        if (intent?.GetStringExtra(AndroidNotifier.OpenExtra) is { Length: > 0 } open)
            AndroidNotifier.Open(open);
    }
}
