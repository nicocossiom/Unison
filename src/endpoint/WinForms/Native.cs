using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Unison.Endpoint.WinForms;

/// <summary>The Win32 calls the endpoint needs: windows of the process, their classes and texts, messages.</summary>
internal static class Native
{
    /// <summary>
    /// What shows of a window on screen, without the resize border Windows draws outside it, in the process's own
    /// coordinates; its whole rectangle when that is not known.
    /// </summary>
    /// <remarks>
    /// Windows' compositor says where the visible frame is in physical pixels, which a process that is not aware of each
    /// display's DPI does not use: there only borders of a believable size are taken off.
    /// </remarks>
    public static System.Drawing.Rectangle VisibleFrame(IntPtr window, float scale)
    {
        GetWindowRect(window, out Rect whole);
        System.Drawing.Rectangle bounds = System.Drawing.Rectangle.FromLTRB(whole.Left, whole.Top, whole.Right, whole.Bottom);
        if (DwmGetWindowAttribute(window, 9, out Rect frame, Marshal.SizeOf<Rect>()) != 0)
            return bounds;
        int left = frame.Left - whole.Left,
            top = frame.Top - whole.Top,
            right = whole.Right - frame.Right,
            bottom = whole.Bottom - frame.Bottom;
        int most = (int)(16 * scale);
        bool believable = new[] { left, top, right, bottom }.All(border => border >= 0 && border <= most);
        return believable ? System.Drawing.Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom) : bounds;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);

    public const uint WmClose = 0x0010;
    public const uint BmClick = 0x00F5;
    public static readonly uint PrintWindowRenderFullContent = Environment.OSVersion.Version < new Version(6, 2) ? 0u : 2u;

    // GetQueueStatus: what waits in the thread's queue, timers left out (they come all the time).
    public const uint QsKey = 0x0001;
    public const uint QsMouseMove = 0x0002;
    public const uint QsMouseButton = 0x0004;
    public const uint QsPostMessage = 0x0008;
    public const uint QsPaint = 0x0020;
    public const uint QsSendMessage = 0x0040;
    public const uint QsHotkey = 0x0080;
    public const uint QsWork = QsKey | QsMouseMove | QsMouseButton | QsPostMessage | QsPaint | QsSendMessage | QsHotkey;

    private static readonly uint OwnProcess = (uint)Process.GetCurrentProcess().Id;

    public delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

    public delegate void WinEventProc(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time);

    /// <summary>
    /// Tells <paramref name="told"/>, from the calling thread's message loop, each time a window of the calling thread is
    /// shown.
    /// </summary>
    public static IntPtr WhenShown(WinEventProc told) =>
        SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, told, OwnProcess, GetCurrentThreadId(), 0);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint first,
        uint last,
        IntPtr module,
        WinEventProc proc,
        uint process,
        uint thread,
        uint flags
    );

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    /// <summary>The visible top-level windows of this process, top of the z-order first.</summary>
    public static List<IntPtr> ProcessWindows()
    {
        List<IntPtr> windows = [];
        EnumWindows(
            (handle, _) =>
            {
                GetWindowThreadProcessId(handle, out uint process);
                if (process == OwnProcess && IsWindowVisible(handle))
                    windows.Add(handle);
                return true;
            },
            IntPtr.Zero
        );
        return windows;
    }

    /// <summary>The child windows of a window, at every depth.</summary>
    public static List<IntPtr> Children(IntPtr parent)
    {
        List<IntPtr> children = [];
        EnumChildWindows(
            parent,
            (child, _) =>
            {
                children.Add(child);
                return true;
            },
            IntPtr.Zero
        );
        return children;
    }

    public static string ClassOf(IntPtr handle)
    {
        StringBuilder name = new(256);
        GetClassName(handle, name, name.Capacity);
        return name.ToString();
    }

    public static string TextOf(IntPtr handle)
    {
        int length = GetWindowTextLength(handle);
        StringBuilder text = new(Math.Max(length + 1, 16));
        GetWindowText(handle, text, text.Capacity);
        return text.ToString();
    }

    /// <summary>A label's window class: Windows' own, or Windows Forms' (WindowsForms10.STATIC.…).</summary>
    public static bool IsStatic(string windowClass) =>
        windowClass == "Static" || windowClass.IndexOf(".STATIC.", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>A button's window class: Windows' own, or Windows Forms' (WindowsForms10.BUTTON.…).</summary>
    public static bool IsButton(string windowClass) =>
        windowClass == "Button" || windowClass.IndexOf(".BUTTON.", StringComparison.OrdinalIgnoreCase) >= 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint process);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll")]
    public static extern bool IsWindowEnabled(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr handle, StringBuilder name, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr handle, StringBuilder text, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr handle);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr handle, out Rect rect);

    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr handle, IntPtr hdc, uint flags);

    [DllImport("user32.dll")]
    public static extern uint GetQueueStatus(uint flags);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr handle, int command);

    /// <summary>
    /// Sets a form's state as <see cref="Form.WindowState"/> does, but restores and minimizes it without activating it,
    /// so that a window behind others stays there.
    /// </summary>
    public static void SetState(Form form, FormWindowState state)
    {
        if (form.WindowState == state)
            return;
        if (state == FormWindowState.Maximized || !form.IsHandleCreated || !form.Visible)
            form.WindowState = state;
        else
            ShowWindow(form.Handle, state == FormWindowState.Minimized ? 7 : 4);
    }

    /// <summary>
    /// Whether nothing waits in the calling thread's queue. The high word says what is there now; the low word only what
    /// arrived since the queue was last looked at. Painting is left out: an animated window always has some due.
    /// </summary>
    public static bool QueueIsEmpty() => GetQueueStatus(QsWork & ~QsPaint) >> 16 == 0;

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr handle, uint command);

    [DllImport("user32.dll")]
    public static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    public static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll")]
    public static extern IntPtr GetDlgItem(IntPtr dialog, int id);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr window);

    /// <summary>
    /// The standard role of a dialog button by its id, in English whatever the language of Windows: OK, Cancel, Abort,
    /// Retry, Ignore, Yes, No, Close, Help, Try Again or Continue; null for other buttons.
    /// </summary>
    public static string? RoleOf(IntPtr button) =>
        GetDlgCtrlID(button) switch
        {
            1 => "OK",
            2 => "Cancel",
            3 => "Abort",
            4 => "Retry",
            5 => "Ignore",
            6 => "Yes",
            7 => "No",
            8 => "Close",
            9 => "Help",
            10 => "Try Again",
            11 => "Continue",
            _ => null,
        };

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, string text);

    /// <summary>Sets a window's text, as typing into an edit box leaves it.</summary>
    public static void SetText(IntPtr window, string text) => SendMessage(window, 0x000C, IntPtr.Zero, text);

    /// <summary>
    /// The file name box of a Windows Open, Save or folder dialog: the edit box of its file name combo box (id 1148),
    /// else its edit box with id 1152 (older dialogs), else none.
    /// </summary>
    public static IntPtr? FileNameBox(IntPtr dialog)
    {
        List<IntPtr> children = Children(dialog);
        foreach (IntPtr child in children)
        {
            if (GetDlgCtrlID(child) == 1148 && IsWindowVisible(child))
            {
                if (ClassOf(child) == "Edit")
                    return child;
                foreach (IntPtr inner in Children(child))
                {
                    if (ClassOf(inner) == "Edit")
                        return inner;
                }
            }
        }
        foreach (IntPtr child in children)
        {
            if (GetDlgCtrlID(child) == 1152 && ClassOf(child) == "Edit" && IsWindowVisible(child))
                return child;
        }
        return null;
    }
}
