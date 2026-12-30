using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Unison.Protocol;

namespace Unison.Endpoint;

/// <summary>Where an app launched in the background (<see cref="AppWindows.Background"/>) puts its windows: behind the window in front.</summary>
internal static class Behind
{
    private const int ExStyle = -20;
    private const int Topmost = 0x00000008;
    private const uint NoSize = 0x0001;
    private const uint NoMove = 0x0002;
    private const uint NoActivate = 0x0010;
    private const uint NoOwnerZOrder = 0x0200;
    private static readonly int Self = Process.GetCurrentProcess().Id;

    /// <summary>Whether the endpoint is placing a window itself, which what keeps the window in place lets through.</summary>
    [ThreadStatic]
    public static bool Placing;

    /// <summary>The launch's choice, read from the app's command line: <c>--automation-windows background|front</c>.</summary>
    public static AppWindows? Parse(string? value) =>
        value is null ? null
        : Enum.TryParse(value, true, out AppWindows windows) && Enum.IsDefined(typeof(AppWindows), windows) ? windows
        : throw new ArgumentException($"{ProtocolInfo.WindowsOption} takes background or front, not \"{value}\".");

    /// <summary>
    /// Puts a top-level window just behind the window in front, without activating it: before it first shows, it then
    /// shows there. Nothing happens when the window in front is the app's own or there is none.
    /// </summary>
    public static void PutBehindForeground(IntPtr window)
    {
        if (window == IntPtr.Zero || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;
        IntPtr front = GetForegroundWindow();
        if (front == IntPtr.Zero || front == window)
            return;
        GetWindowThreadProcessId(front, out uint process);
        if (process == Self)
            return;
        // Behind a topmost window is the top of the windows that are not.
        IntPtr after = (GetWindowLong(front, ExStyle) & Topmost) != 0 ? IntPtr.Zero : front;
        Placing = true;
        try
        {
            SetWindowPos(window, after, 0, 0, 0, 0, NoSize | NoMove | NoActivate | NoOwnerZOrder);
        }
        finally
        {
            Placing = false;
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
