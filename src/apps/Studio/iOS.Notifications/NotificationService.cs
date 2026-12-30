using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Foundation;
using Unison.Client;
using UserNotifications;

namespace Unison.Studio.iOS.Notifications;

/// <summary>
/// Reads what a server pushed through Apple, encrypted to the device, and puts it in place of the placeholder Apple
/// carried. What cannot be read in time is shown as the placeholder, which says nothing of the run.
/// </summary>
[Register("NotificationService")]
public sealed class NotificationService(ObjCRuntime.NativeHandle handle) : UNNotificationServiceExtension(handle)
{
    private const string Group = "group.com.unison.studio";

    private UNMutableNotificationContent? _content;
    private Action<UNNotificationContent>? _done;

    /// <inheritdoc/>
    public override void DidReceiveNotificationRequest(UNNotificationRequest request, Action<UNNotificationContent> contentHandler)
    {
        _done = contentHandler;
        _content = (UNMutableNotificationContent)request.Content.MutableCopy();
        try
        {
            if (request.Content.UserInfo["e"] is NSString encrypted && Keys() is { } keys)
            {
                PushNotice notice = PushCrypto.Decrypt(
                    Convert.FromBase64String(encrypted.ToString()),
                    keys["private"],
                    keys["public"],
                    keys["secret"]
                );
                _content.Title = notice.Title;
                _content.Body = notice.Body;
                _content.UserInfo = NSDictionary.FromObjectAndKey(new NSString(notice.Open), new NSString("open"));
            }
        }
        catch (Exception exception)
            when (exception is FormatException or CryptographicException or JsonException or IOException or KeyNotFoundException)
        {
            // Not encrypted to this device's keys, which were made anew: the placeholder is shown.
        }
        contentHandler(_content);
    }

    /// <inheritdoc/>
    public override void TimeWillExpire()
    {
        if (_content is not null)
            _done?.Invoke(_content);
    }

    /// <summary>The device's keys, which the Studio made; null before it has.</summary>
    private static Dictionary<string, string>? Keys()
    {
        string? folder = NSFileManager.DefaultManager.GetContainerUrl(Group)?.Path;
        string? file = folder is null ? null : Path.Combine(folder, "push-keys.json");
        return file is not null && File.Exists(file)
            ? JsonSerializer.Deserialize(File.ReadAllText(file), ClientJson.Default.DictionaryStringString)
            : null;
    }
}
