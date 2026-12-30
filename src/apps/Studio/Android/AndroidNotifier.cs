using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Firebase.Messaging;
using Unison.Client;

namespace Unison.Studio.Android;

/// <summary>
/// Android's notifications, in a channel of the Studio's runs; servers reach the device through Firebase Cloud
/// Messaging while the Studio is not running (<see cref="StudioMessaging"/>).
/// </summary>
internal sealed class AndroidNotifier : INotifier
{
    /// <summary>The extra of the intent that opens the Studio at what a notification is about.</summary>
    public const string OpenExtra = "unison-open";

    private const string Channel = "runs";
    private static readonly object Lock = new();
    private static string? _pending;
    private static Action<string>? _opened;
    private static TaskCompletionSource<bool>? _asking;

    private static Context App => Application.Context;

    /// <summary>The Studio's activity, which asks for permissions.</summary>
    public static Activity? Activity { get; set; }

    public bool Allowed => NotificationManagerCompat.From(App)!.AreNotificationsEnabled();

    public Task<bool> AllowAsync()
    {
        if (Allowed || !OperatingSystem.IsAndroidVersionAtLeast(33) || Activity is not { } activity)
            return Task.FromResult(Allowed);
        lock (Lock)
        {
            _asking ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ActivityCompat.RequestPermissions(activity, [Manifest.Permission.PostNotifications], 1);
            return _asking.Task;
        }
    }

    /// <summary>The person answered the question of <see cref="AllowAsync"/>.</summary>
    public static void Answered(bool granted)
    {
        TaskCompletionSource<bool>? asking;
        lock (Lock)
            (asking, _asking) = (_asking, null);
        asking?.TrySetResult(granted);
    }

    public event Action<string>? Opened
    {
        add
        {
            string? pending;
            lock (Lock)
            {
                _opened += value;
                (pending, _pending) = (_pending, null);
            }
            if (pending is not null)
                value?.Invoke(pending);
        }
        remove
        {
            lock (Lock)
                _opened -= value;
        }
    }

    /// <summary>A notification was opened: told to the Studio, or kept until it listens.</summary>
    public static void Open(string open)
    {
        Action<string>? opened;
        lock (Lock)
        {
            opened = _opened;
            if (opened is null)
                _pending = open;
        }
        opened?.Invoke(open);
    }

    public void Show(PushNotice notice) => Post(notice);

    /// <summary>Shows a notice in the Studio's channel; one with the same tag shown before is replaced.</summary>
    public static void Post(PushNotice notice)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            NotificationChannel channel = new(Channel, "Runs", NotificationImportance.Default) { Description = "When runs end" };
            ((NotificationManager)App.GetSystemService(Context.NotificationService)!).CreateNotificationChannel(channel);
        }
        Intent open = new Intent(App, typeof(MainActivity))
            .AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop)
            .PutExtra(OpenExtra, notice.Open);
        PendingIntent opening = PendingIntent.GetActivity(
            App,
            notice.Tag.GetHashCode(StringComparison.Ordinal),
            open,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
        )!;
        Notification shown = new NotificationCompat.Builder(App, Channel)
            .SetSmallIcon(Resource.Drawable.notification)!
            .SetContentTitle(notice.Title)!
            .SetContentText(notice.Body)!
            .SetStyle(new NotificationCompat.BigTextStyle().BigText(notice.Body))!
            .SetContentIntent(opening)!
            .SetAutoCancel(true)!
            .SetCategory(NotificationCompat.CategoryStatus)!
            .Build()!;
        if (
            !OperatingSystem.IsAndroidVersionAtLeast(33)
            || ContextCompat.CheckSelfPermission(App, Manifest.Permission.PostNotifications) == Permission.Granted
        )
            NotificationManagerCompat.From(App)!.Notify(notice.Tag, 0, shown);
    }

    public async Task<PushRegistration?> PushAsync(PushSetup setup, string device)
    {
        if (!setup.Firebase || !StudioMessaging.Ready)
            return null;
        string token = await StudioMessaging.TokenAsync();
        PushKeys keys = PushKeys.Load();
        return new PushRegistration(
            device,
            PushServices.Firebase,
            token,
            keys.PublicKey,
            keys.Secret,
            Name: $"{Build.Manufacturer} {Build.Model}"
        );
    }
}

/// <summary>The device's key pair and secret for what servers push, made once and kept in the app's own folder.</summary>
internal sealed record PushKeys(string PrivateKey, string PublicKey, string Secret)
{
    private static readonly FileSettings Kept = new(
        Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "push-keys.json")
    );

    public static PushKeys Load()
    {
        lock (Kept)
        {
            if (Kept.Get("private") is { } privateKey && Kept.Get("public") is { } publicKey && Kept.Get("secret") is { } secret)
                return new PushKeys(privateKey, publicKey, secret);
            (string madePrivate, string madePublic, string madeSecret) = PushCrypto.NewKeys();
            Kept.Set("private", madePrivate);
            Kept.Set("public", madePublic);
            Kept.Set("secret", madeSecret);
            return new PushKeys(madePrivate, madePublic, madeSecret);
        }
    }
}

/// <summary>Takes what servers push through Firebase, and shows it once read with the device's keys.</summary>
[Service(Exported = false)]
[IntentFilter(["com.google.firebase.MESSAGING_EVENT"])]
public sealed class StudioMessaging : FirebaseMessagingService
{
    /// <summary>Whether Firebase is set up in this build: the Studio was built with its project's google-services.json.</summary>
    public static bool Ready => Firebase.FirebaseApp.GetApps(Application.Context).Count > 0;

    /// <summary>The device's token with Firebase.</summary>
    public static Task<string> TokenAsync()
    {
        TaskCompletionSource<string> token = new(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CS0618 // The binding marks getToken deprecated; it is Firebase's way to get the token.
        FirebaseMessaging.Instance.GetToken().AddOnCompleteListener(new Completed(token));
#pragma warning restore CS0618
        return token.Task;
    }

    /// <inheritdoc/>
    public override void OnMessageReceived(RemoteMessage message)
    {
        if (!message.Data.TryGetValue("e", out string? encrypted))
            return;
        PushKeys keys = PushKeys.Load();
        try
        {
            AndroidNotifier.Post(PushCrypto.Decrypt(Convert.FromBase64String(encrypted), keys.PrivateKey, keys.PublicKey, keys.Secret));
        }
        catch (Exception exception)
            when (exception is FormatException or System.Security.Cryptography.CryptographicException or JsonException)
        {
            // Not encrypted to this device's keys: sent before they were made anew.
            global::Android.Util.Log.Warn("Studio", $"A pushed message was not read: {exception.Message}");
        }
    }

    private sealed class Completed(TaskCompletionSource<string> token) : Java.Lang.Object, global::Android.Gms.Tasks.IOnCompleteListener
    {
        public void OnComplete(global::Android.Gms.Tasks.Task task)
        {
            if (task.IsSuccessful && task.Result?.ToString() is { Length: > 0 } got)
                token.TrySetResult(got);
            else
                token.TrySetException(new InvalidOperationException(task.Exception?.Message ?? "Firebase gave no token."));
        }
    }
}
