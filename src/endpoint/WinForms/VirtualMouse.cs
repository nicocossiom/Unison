using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// The mouse as the app reads it while posted mouse input is handled: the cursor where that input says it is, and the
/// app's own window under it, whatever covers the app on the screen.
/// </summary>
/// <remarks>
/// Windows Forms takes a release of the button for a click only when the window under the cursor's point on the screen is
/// the control's (<c>WindowFromPoint</c>), and some controls ask where the cursor is (<c>GetCursorPos</c>). For an app in
/// the background both answer with the window in front and the person's own cursor. The two calls of user32 go through
/// its import table to win32u; while a posted mouse message is handled on the UI thread, the entries of that table point
/// to the answers of the posted input, and otherwise straight through to win32u. Where the table does not look as
/// expected, nothing is changed and the calls answer as before.
/// </remarks>
internal static class VirtualMouse
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WindowFromPointCall(Point point);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int GetCursorPosCall(IntPtr point, int mode);

    private static readonly WindowFromPointCall WindowFromPointHook = OnWindowFromPoint;
    private static readonly GetCursorPosCall GetCursorPosHook = OnGetCursorPos;
    private static WindowFromPointCall? _windowFromPoint;
    private static GetCursorPosCall? _getCursorPos;
    private static IntPtr _windowFromPointSlot;
    private static IntPtr _getCursorPosSlot;
    private static IntPtr _windowFromPointOriginal;
    private static IntPtr _getCursorPosOriginal;

    // Set and read on the UI thread only: other threads always get the system's answers.
    private static uint _thread;
    private static Point? _at;

    /// <summary>Whether the app's reading of the cursor follows posted input.</summary>
    public static bool Installed => _windowFromPoint is not null;

    /// <summary>Points user32's calls through this class. On the UI thread, once.</summary>
    public static void Install()
    {
        if (_windowFromPoint is not null)
            return;
        _thread = GetCurrentThreadId();
        if (
            Redirect(
                "WindowFromPoint",
                "NtUserWindowFromPoint",
                WindowFromPointHook,
                out _windowFromPointSlot,
                out _windowFromPointOriginal
            )
        )
            _windowFromPoint = Marshal.GetDelegateForFunctionPointer<WindowFromPointCall>(_windowFromPointOriginal);
        if (Redirect("GetCursorPos", "NtUserGetCursorPos", GetCursorPosHook, out _getCursorPosSlot, out _getCursorPosOriginal))
            _getCursorPos = Marshal.GetDelegateForFunctionPointer<GetCursorPosCall>(_getCursorPosOriginal);
        if (_windowFromPoint is not null || _getCursorPos is not null)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Uninstall();
    }

    /// <summary>Points user32's calls straight to win32u again.</summary>
    public static void Uninstall()
    {
        if (_windowFromPointSlot != IntPtr.Zero)
            Write(_windowFromPointSlot, _windowFromPointOriginal);
        if (_getCursorPosSlot != IntPtr.Zero)
            Write(_getCursorPosSlot, _getCursorPosOriginal);
        _windowFromPointSlot = IntPtr.Zero;
        _getCursorPosSlot = IntPtr.Zero;
    }

    /// <summary>The cursor is at a point on the screen for the posted input being handled now. On the UI thread.</summary>
    public static void Place(Point screen)
    {
        if (GetCurrentThreadId() == _thread)
            _at = screen;
    }

    /// <summary>The posted input is handled: the cursor is the person's again.</summary>
    public static void Release() => _at = null;

    private static bool Ours => _at is not null && GetCurrentThreadId() == _thread;

    private static IntPtr OnWindowFromPoint(Point point)
    {
        if (Ours && AppWindowAt(point) is { } window)
            return window;
        return _windowFromPoint!(point);
    }

    private static int OnGetCursorPos(IntPtr point, int mode)
    {
        // Mode 1 is GetCursorPos itself; other modes are other questions of the same entry.
        if (mode == 1 && point != IntPtr.Zero && Ours && _at is { } at)
        {
            Marshal.WriteInt32(point, at.X);
            Marshal.WriteInt32(point, 4, at.Y);
            return 1;
        }
        return _getCursorPos!(point, mode);
    }

    /// <summary>
    /// The window of the UI thread under a point on the screen, as Windows would find it if the app were in front: the
    /// first of its visible top-level windows in the z-order holding the point, then the deepest visible, enabled child
    /// there. None when no window of the thread holds the point.
    /// </summary>
    private static IntPtr? AppWindowAt(Point point)
    {
        for (IntPtr top = GetTopWindow(IntPtr.Zero); top != IntPtr.Zero; top = GetWindow(top, 2))
        {
            // Drawn layers the input passes through (the cursor and captions of a slowed run) are left out, as Windows does.
            if (GetWindowThreadProcessId(top, out _) != _thread || !IsWindowVisible(top) || (GetWindowLong(top, -20) & 0x20) != 0)
                continue;
            if (!GetWindowRect(top, out Rect bounds) || !Contains(bounds, point))
                continue;
            IntPtr at = top;
            while (true)
            {
                Point local = point;
                if (!ScreenToClient(at, ref local))
                    break;
                IntPtr child = ChildWindowFromPointEx(at, local, 0x0001 | 0x0002 | 0x0004);
                if (child == IntPtr.Zero || child == at)
                    break;
                at = child;
            }
            return at;
        }
        return null;
    }

    private static bool Contains(Rect bounds, Point point) =>
        point.X >= bounds.Left && point.X < bounds.Right && point.Y >= bounds.Top && point.Y < bounds.Bottom;

    /// <summary>
    /// Points the import table entry user32's <paramref name="export"/> jumps or calls through, which holds win32u's
    /// <paramref name="system"/>, to <paramref name="hook"/>.
    /// </summary>
    private static bool Redirect(string export, string system, Delegate hook, out IntPtr slot, out IntPtr original)
    {
        slot = IntPtr.Zero;
        original = IntPtr.Zero;
        IntPtr user32 = GetModuleHandle("user32.dll");
        IntPtr win32u = GetModuleHandle("win32u.dll");
        if (user32 == IntPtr.Zero || win32u == IntPtr.Zero)
            return false;
        IntPtr entry = GetProcAddress(user32, export);
        IntPtr target = GetProcAddress(win32u, system);
        if (entry == IntPtr.Zero || target == IntPtr.Zero || SlotOf(entry) is not { } found)
            return false;
        if (Marshal.ReadIntPtr(found) != target)
            return false;
        if (!Write(found, Marshal.GetFunctionPointerForDelegate(hook)))
            return false;
        slot = found;
        original = target;
        return true;
    }

    /// <summary>
    /// The address of the pointer the first indirect jump or call of a function's opening bytes goes through:
    /// <c>FF 25</c> or <c>FF 15</c> with a 32-bit displacement, relative to the next instruction on x64 and absolute on x86.
    /// </summary>
    private static IntPtr? SlotOf(IntPtr entry)
    {
        byte[] code = new byte[24];
        Marshal.Copy(entry, code, 0, code.Length);
        for (int i = 0; i + 6 <= code.Length; i++)
        {
            if (code[i] != 0xFF || (code[i + 1] != 0x25 && code[i + 1] != 0x15))
                continue;
            int displacement = BitConverter.ToInt32(code, i + 2);
            return IntPtr.Size == 8 ? new IntPtr(entry.ToInt64() + i + 6 + displacement) : new IntPtr(displacement);
        }
        return null;
    }

    private static bool Write(IntPtr slot, IntPtr value)
    {
        if (!VirtualProtect(slot, (UIntPtr)IntPtr.Size, 0x04, out uint old))
            return false;
        Marshal.WriteIntPtr(slot, value);
        VirtualProtect(slot, (UIntPtr)IntPtr.Size, old, out _);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, BestFitMapping = false)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protection, out uint old);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern IntPtr GetTopWindow(IntPtr parent);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr window, ref Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr ChildWindowFromPointEx(IntPtr parent, Point point, uint flags);
}
