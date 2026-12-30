using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Unison.Host;

/// <summary>An item of the tray's menu: a command, a line that cannot be chosen, a separator or a submenu.</summary>
/// <param name="Text">Its text; null for a separator.</param>
/// <param name="Chosen">What choosing it does; null for a line that cannot be chosen.</param>
/// <param name="Checked">Whether it has a tick.</param>
/// <param name="Items">Its submenu's items.</param>
internal sealed record TrayMenuItem(string? Text, Action? Chosen = null, bool Checked = false, IReadOnlyList<TrayMenuItem>? Items = null)
{
    public static readonly TrayMenuItem Separator = new(Text: null);
}

/// <summary>
/// The tray's menu, as Windows' own native menu: drawn by Windows on every version, dark beside a dark taskbar from
/// Windows 10 1903 on. Owned by a hidden window, as a menu of the notification area has to be.
/// </summary>
internal sealed class TrayMenu : NativeWindow, IDisposable
{
    public TrayMenu() =>
        CreateHandle(
            new CreateParams
            {
                Caption = HostText.UnisonAutomationHostMenu,
                ExStyle = 0x80, /* WS_EX_TOOLWINDOW */
            }
        );

    /// <summary>Shows the menu at a point, away from the icon's rectangle, and does what is chosen.</summary>
    public void Show(IReadOnlyList<TrayMenuItem> items, Point at, Rectangle icon)
    {
        TrayTheme.PrepareMenus(Handle);
        List<Action> actions = [];
        IntPtr menu = Build(items, actions);
        try
        {
            // A menu of the notification area closes when clicked away from only if its owner is in front.
            SetForegroundWindow(Handle);
            int flags = TpmReturnCommand | TpmRightButton | TpmBottomAlign | TpmVertical;
            flags |=
                GetSystemMetrics(
                    40 /* SM_MENUDROPALIGNMENT */
                ) != 0
                    ? TpmRightAlign
                    : 0;
            TpmParams exclude = new() { Size = Marshal.SizeOf<TpmParams>(), Exclude = Rect.From(icon) };
            int chosen = TrackPopupMenuEx(menu, flags, at.X, at.Y, Handle, ref exclude);
            PostMessage(
                Handle,
                0 /* WM_NULL */
                ,
                IntPtr.Zero,
                IntPtr.Zero
            );
            if (chosen > 0 && chosen <= actions.Count)
                actions[chosen - 1]();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose() => DestroyHandle();

    private static IntPtr Build(IReadOnlyList<TrayMenuItem> items, List<Action> actions)
    {
        IntPtr menu = CreatePopupMenu();
        foreach (TrayMenuItem item in items)
        {
            if (item.Text is null)
            {
                AppendMenu(menu, MfSeparator, IntPtr.Zero, null);
                continue;
            }
            int flags = item.Checked ? MfChecked : 0;
            if (item.Items is { Count: > 0 } sub)
            {
                AppendMenu(menu, flags | MfPopup, Build(sub, actions), item.Text);
                continue;
            }
            if (item.Chosen is null)
            {
                AppendMenu(menu, flags | MfGrayed, IntPtr.Zero, item.Text);
                continue;
            }
            actions.Add(item.Chosen);
            AppendMenu(menu, flags, new IntPtr(actions.Count), item.Text);
        }
        return menu;
    }

    private const int MfGrayed = 0x1;
    private const int MfChecked = 0x8;
    private const int MfPopup = 0x10;
    private const int MfSeparator = 0x800;
    private const int TpmRightAlign = 0x8;
    private const int TpmBottomAlign = 0x20;
    private const int TpmVertical = 0x40;
    private const int TpmRightButton = 0x2;
    private const int TpmReturnCommand = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public static Rect From(Rectangle rectangle) =>
            new()
            {
                Left = rectangle.Left,
                Top = rectangle.Top,
                Right = rectangle.Right,
                Bottom = rectangle.Bottom,
            };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TpmParams
    {
        public int Size;
        public Rect Exclude;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, int flags, IntPtr id, string? text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, int flags, int x, int y, IntPtr window, ref TpmParams parameters);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
