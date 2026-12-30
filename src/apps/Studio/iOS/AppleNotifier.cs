using System;
using System.IO;
using System.Threading.Tasks;
using Foundation;
using Unison.Client;
using UIKit;
using UserNotifications;

namespace Unison.Studio.iOS;

/// <summary>
/// iOS's notifications. Servers reach the device through Apple's push service while the Studio is not running; the
/// Studio's notification extension reads what they push with the device's keys, kept in the app group they share.
/// </summary>
internal sealed class AppleNotifier : UNUserNotificationCenterDelegate, INotifier
{
    private static readonly object Lock = new();
    private static TaskCompletionSource<string>? _token;
    private string? _pending;
    private Action<string>? _opened;
    private bool _allowed;

    public AppleNotifier()
    {
        UNUserNotificationCenter.Current.Delegate = this;
        UNUserNotificationCenter.Current.GetNotificationSettings(settings =>
            _allowed = settings.AuthorizationStatus is UNAuthorizationStatus.Authorized or UNAuthorizationStatus.Provisional
        );
    }

    public bool Allowed => _allowed;

    public async Task<bool> AllowAsync()
    {
        (bool granted, _) = await UNUserNotificationCenter.Current.RequestAuthorizationAsync(
            UNAuthorizationOptions.Alert | UNAuthorizationOptions.Sound
        );
        return _allowed = granted;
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

    public void Show(PushNotice notice)
    {
        UNMutableNotificationContent content = new()
        {
            Title = notice.Title,
            Body = notice.Body,
            ThreadIdentifier = "runs",
            UserInfo = NSDictionary.FromObjectAndKey(new NSString(notice.Open), new NSString("open")),
        };
        // The same identifier as Apple's push of the same run: one takes the other's place.
        UNUserNotificationCenter.Current.AddNotificationRequest(UNNotificationRequest.FromIdentifier(notice.Tag, content, null), null);
    }

    public async Task<PushRegistration?> PushAsync(PushSetup setup, string device)
    {
        if (!setup.Apple)
            return null;
        TaskCompletionSource<string> token;
        lock (Lock)
            token = _token = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        UIApplication.SharedApplication.InvokeOnMainThread(UIApplication.SharedApplication.RegisterForRemoteNotifications);
        string got = await token.Task.WaitAsync(TimeSpan.FromSeconds(30));
        PushKeys keys = PushKeys.Load();
        return new PushRegistration(device, PushServices.Apple, got, keys.PublicKey, keys.Secret, Name: UIDevice.CurrentDevice.Name);
    }

    /// <summary>Apple gave the device's token.</summary>
    public static void Registered(string token)
    {
        lock (Lock)
            _token?.TrySetResult(token);
    }

    /// <summary>Apple gave no token.</summary>
    public static void Refused(string why)
    {
        lock (Lock)
            _token?.TrySetException(new InvalidOperationException(why));
    }

    /// <summary>While the Studio is in front it says itself how runs went: no banner.</summary>
    public override void WillPresentNotification(
        UNUserNotificationCenter center,
        UNNotification notification,
        Action<UNNotificationPresentationOptions> completionHandler
    ) => completionHandler(UNNotificationPresentationOptions.None);

    /// <summary>A notification was opened: what it is about is opened, once the Studio listens.</summary>
    public override void DidReceiveNotificationResponse(
        UNUserNotificationCenter center,
        UNNotificationResponse response,
        Action completionHandler
    )
    {
        if (response.Notification.Request.Content.UserInfo["open"] is NSString open)
        {
            Action<string>? opened;
            lock (Lock)
            {
                opened = _opened;
                if (opened is null)
                    _pending = open.ToString();
            }
            opened?.Invoke(open.ToString());
        }
        completionHandler();
    }
}

/// <summary>The device's key pair and secret for what servers push, made once and kept in the app group.</summary>
internal sealed record PushKeys(string PrivateKey, string PublicKey, string Secret)
{
    /// <summary>The app group the Studio shares with its notification extension.</summary>
    public const string Group = "group.com.unison.studio";

    public static PushKeys Load()
    {
        string folder =
            NSFileManager.DefaultManager.GetContainerUrl(Group)?.Path
            ?? throw new InvalidOperationException($"The app is not signed with its app group, {Group}.");
        FileSettings kept = new(Path.Combine(folder, "push-keys.json"));
        lock (Lock)
        {
            if (kept.Get("private") is { } privateKey && kept.Get("public") is { } publicKey && kept.Get("secret") is { } secret)
                return new PushKeys(privateKey, publicKey, secret);
            (string madePrivate, string madePublic, string madeSecret) = PushCrypto.NewKeys();
            kept.Set("private", madePrivate);
            kept.Set("public", madePublic);
            kept.Set("secret", madeSecret);
            return new PushKeys(madePrivate, madePublic, madeSecret);
        }
    }

    private static readonly object Lock = new();
}
