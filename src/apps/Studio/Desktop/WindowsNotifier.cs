#if WINDOWS10_0_17763_0_OR_GREATER
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Unison.Client;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Unison.Studio.Desktop;

/// <summary>
/// Windows' notifications, as the Studio's own: registered under its app identity, with its name and icon. Opening one
/// opens a <c>unison-studio:</c> link, which a Studio started for it passes to the Studio running, if one is.
/// </summary>
[SupportedOSPlatform("windows10.0.17763.0")]
internal sealed partial class WindowsNotifier : INotifier
{
    /// <summary>The Studio's app identity, as its installer names it.</summary>
    public const string AppId = "Unison.Studio";

    /// <summary>The scheme of the links notifications open.</summary>
    public const string Scheme = "unison-studio";

    private readonly ToastNotifier _toasts;
    private readonly string? _openedWith;
    private Window? _window;
    private Action<string>? _opened;

    private static string Pipe => $"Unison.Studio.{Environment.UserName}.{SessionId()}";

    private WindowsNotifier(string? openedWith)
    {
        _openedWith = openedWith;
        Register();
        _toasts = ToastNotificationManager.CreateToastNotifier(AppId);
        _ = Task.Run(ListenAsync);
    }

    /// <summary>
    /// The notifications of a Studio started with these arguments; null when a Studio already runs and was given the
    /// link the Studio was started with, so this one ends.
    /// </summary>
    public static WindowsNotifier? Start(string[] args)
    {
        string? link = Array.Find(args, arg => arg.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase));
        if (link is not null && PassOn(link))
            return null;
        return new WindowsNotifier(link is null ? null : link[(Scheme.Length + 1)..]);
    }

    public bool Allowed
    {
        get
        {
            try
            {
                return _toasts.Setting == NotificationSetting.Enabled;
            }
            catch (COMException)
            {
                // An app without a package has no setting of its own until it has shown a notification: none turned off.
                return true;
            }
        }
    }

    public Task<bool> AllowAsync() => Task.FromResult(Allowed);

    public event Action<string>? Opened
    {
        add
        {
            _opened += value;
            if (_openedWith is { } open)
                value?.Invoke(open);
        }
        remove => _opened -= value;
    }

    /// <summary>The Studio's window, brought to front when a notification is opened.</summary>
    public void Use(Window window) => _window = window;

    public void Show(PushNotice notice)
    {
        XmlDocument toast = new();
        toast.LoadXml(
            $"""
            <toast launch="{Escape(Scheme + ":" + notice.Open)}" activationType="protocol">
              <visual>
                <binding template="ToastGeneric">
                  <text>{Escape(notice.Title)}</text>
                  <text>{Escape(notice.Body)}</text>
                </binding>
              </visual>
            </toast>
            """
        );
        _toasts.Show(
            new ToastNotification(toast)
            {
                Tag = notice.Tag.Length <= 64 ? notice.Tag : notice.Tag[^64..],
                Group = "runs",
                ExpirationTime = DateTimeOffset.Now.AddDays(1),
            }
        );
    }

    private static string Escape(string text) => SecurityElement.Escape(text) ?? "";

    /// <summary>
    /// Registers the app identity with the Studio's name and icon, which Windows shows on its notifications, and the
    /// scheme they open, for the user.
    /// </summary>
    private static void Register()
    {
        string program = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Unison.Studio.Desktop.exe");
        using (RegistryKey app = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}"))
        {
            app.SetValue("DisplayName", "Unison Studio");
            string icon = Path.Combine(AppContext.BaseDirectory, "studio.png");
            if (File.Exists(icon))
                app.SetValue("IconUri", icon);
        }
        using RegistryKey scheme = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{Scheme}");
        scheme.SetValue("", "URL:Unison Studio");
        scheme.SetValue("URL Protocol", "");
        using RegistryKey command = scheme.CreateSubKey(@"shell\open\command");
        command.SetValue("", $"\"{program}\" \"%1\"");
    }

    /// <summary>Gives a Studio running a link to open, letting it come to front; false when none runs.</summary>
    private static bool PassOn(string link)
    {
        try
        {
            using NamedPipeClientStream pipe = new(".", Pipe, PipeDirection.Out);
            pipe.Connect(500);
            AllowSetForegroundWindow(-1);
            using StreamWriter writer = new(pipe);
            writer.WriteLine(link[(Scheme.Length + 1)..]);
            return true;
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Takes the links Studios started for a notification pass on, as notifications opened.</summary>
    private async Task ListenAsync()
    {
        while (true)
        {
            try
            {
                await using NamedPipeServerStream pipe = new(
                    Pipe,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
                );
                await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                using StreamReader reader = new(pipe);
                if (await reader.ReadLineAsync().ConfigureAwait(false) is { Length: > 0 } open)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_window is { } window)
                        {
                            if (window.WindowState == WindowState.Minimized)
                                window.WindowState = WindowState.Normal;
                            window.Activate();
                        }
                    });
                    _opened?.Invoke(open);
                }
            }
            catch (IOException)
            {
                // A Studio that went before saying anything; the next may.
            }
            catch (UnauthorizedAccessException)
            {
                // Another Studio of this user listens already.
                return;
            }
        }
    }

    private static uint SessionId() => ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) ? session : 0;

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
#endif
