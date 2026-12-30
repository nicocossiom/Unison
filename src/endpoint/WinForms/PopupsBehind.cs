using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Unison.Endpoint;

/// <summary>
/// Keeps the windows of an app launched in the background (menus, drop-downs, tool tips, dialogs, other windows) under
/// the window in front while another app is there. Windows puts a new window on top of the others and an activated one
/// at the top, and Windows Forms and Avalonia show menus and tool tips topmost, over every window. Whenever a top-level
/// window of the UI thread has moved (seen as it is told so, before it is drawn) or Windows says one was shown or
/// reordered, every window of the app above the window in front is put just under it, above the app's other windows.
/// </summary>
internal static class PopupsBehind
{
    private const int CallWndProc = 4;
    private const int Cbt = 5;
    private const int CreatingWindow = 3;
    private const uint WindowPosChanging = 0x0046;
    private const uint WindowPosChanged = 0x0047;
    private const uint NoZOrder = 0x0004;
    private const uint ShowWindow = 0x0040;
    private const uint NoSize = 0x0001;
    private const uint NoMove = 0x0002;
    private const uint NoActivate = 0x0010;
    private const uint NoOwnerZOrder = 0x0200;
    private const int Style = -16;
    private const int ExStyle = -20;
    private const int Topmost = 0x00000008;
    private const int Child = 0x40000000;
    private const uint Previous = 3;
    private static readonly IntPtr NoTopmost = new(-2);
    private static readonly uint Self = (uint)Process.GetCurrentProcess().Id;
    private const uint ObjectShow = 0x8002;
    private const uint ObjectReorder = 0x8004;
    private static readonly HookProc Sent = OnCallWndProc;
    private static readonly HookProc Creating = OnCbt;
    private static readonly WinEventProc Told = OnWinEvent;
    private static readonly int MessageOffset = 2 * IntPtr.Size;
    private static IntPtr _sentHook;
    private static IntPtr _creatingHook;
    private static IntPtr _toldHook;

    /// <summary>Watches the UI thread's windows until <see cref="Uninstall"/>. On the UI thread.</summary>
    public static void Install()
    {
        if (_sentHook != IntPtr.Zero || _creatingHook != IntPtr.Zero || _toldHook != IntPtr.Zero)
            return;
        _sentHook = SetWindowsHookEx(CallWndProc, Sent, IntPtr.Zero, GetCurrentThreadId());
        _creatingHook = SetWindowsHookEx(Cbt, Creating, IntPtr.Zero, GetCurrentThreadId());
        // Out of context: told on the UI thread, from its message loop.
        _toldHook = SetWinEventHook(ObjectShow, ObjectReorder, IntPtr.Zero, Told, Self, GetCurrentThreadId(), 0);
        // All or none: a hook that could not be set leaves the others off.
        if (_sentHook == IntPtr.Zero || _creatingHook == IntPtr.Zero || _toldHook == IntPtr.Zero)
            Uninstall();
    }

    /// <summary>Stops watching. On the UI thread that installed it.</summary>
    public static void Uninstall()
    {
        if (_sentHook != IntPtr.Zero)
            UnhookWindowsHookEx(_sentHook);
        if (_creatingHook != IntPtr.Zero)
            UnhookWindowsHookEx(_creatingHook);
        if (_toldHook != IntPtr.Zero)
            UnhookWinEvent(_toldHook);
        _sentHook = IntPtr.Zero;
        _creatingHook = IntPtr.Zero;
        _toldHook = IntPtr.Zero;
    }

    private static void OnWinEvent(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        // The window itself (OBJID_WINDOW), not a part of it.
        if (objectId == 0 && window != IntPtr.Zero && !Behind.Placing)
            Place(window);
    }

    /// <summary>A message sent to a window of the UI thread: a top-level window that has moved in the z-order.</summary>
    private static IntPtr OnCallWndProc(int code, IntPtr wParam, IntPtr lParam)
    {
        // Told of every message sent to any window of the thread: its kind read first, the rest only for the two wanted.
        if (code >= 0 && !Behind.Placing && (uint)Marshal.ReadInt32(lParam, MessageOffset) is WindowPosChanging or WindowPosChanged)
        {
            try
            {
                Call call = Marshal.PtrToStructure<Call>(lParam);
                if (call.Message == WindowPosChanging && call.Pointer != IntPtr.Zero)
                    Steer(call.Window, call.Pointer);
                else if (call.Message == WindowPosChanged)
                    Place(call.Window);
            }
#pragma warning disable CA1031 // An exception must not cross into the system's message handling.
            catch (Exception)
#pragma warning restore CA1031
            { }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    /// <summary>The window in front when it is another app's; none otherwise.</summary>
    private static IntPtr OtherFront()
    {
        IntPtr front = GetForegroundWindow();
        if (front == IntPtr.Zero)
            return IntPtr.Zero;
        GetWindowThreadProcessId(front, out uint process);
        return process == Self ? IntPtr.Zero : front;
    }

    /// <summary>A top-level window being created while another app is in front: without the topmost style.</summary>
    private static IntPtr OnCbt(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code == CreatingWindow)
        {
            try
            {
                CreatingNow creating = Marshal.PtrToStructure<CreatingNow>(lParam);
                Create create = Marshal.PtrToStructure<Create>(creating.Create);
                if ((create.Style & Child) == 0 && (create.ExStyle & Topmost) != 0 && OtherFront() != IntPtr.Zero)
                {
                    create.ExStyle &= ~Topmost;
                    Marshal.StructureToPtr(create, creating.Create, false);
                }
            }
#pragma warning disable CA1031 // An exception must not cross into the system's window creation.
            catch (Exception)
#pragma warning restore CA1031
            { }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    /// <summary>
    /// A top-level window about to move: when it would go to the top (shown where Windows created it, activated, or
    /// made topmost) while another app is in front, it goes just under that app's window instead.
    /// </summary>
    private static void Steer(IntPtr window, IntPtr pointer)
    {
        IntPtr front = OtherFront();
        if ((GetWindowLong(window, Style) & Child) != 0 || front == IntPtr.Zero || front == window)
            return;
        WindowPos position = Marshal.PtrToStructure<WindowPos>(pointer);
        bool reorders = (position.Flags & NoZOrder) == 0;
        bool shows = (position.Flags & ShowWindow) != 0;
        if (reorders)
        {
            bool toTop = position.After == IntPtr.Zero || position.After == new IntPtr(-1) || position.After == NoTopmost;
            if (!toTop && !IsAbove(position.After, front) && position.After != front)
                return;
        }
        else if (!shows || !IsAbove(window, front))
            return;
        position.After = (GetWindowLong(front, ExStyle) & Topmost) != 0 ? NoTopmost : front;
        position.Flags &= ~NoZOrder;
        Marshal.StructureToPtr(position, pointer, false);
    }

    /// <summary>Whether a window is above another in the z-order.</summary>
    private static bool IsAbove(IntPtr window, IntPtr other)
    {
        for (IntPtr at = GetWindow(other, Previous); at != IntPtr.Zero; at = GetWindow(at, Previous))
        {
            if (at == window)
                return true;
        }
        return false;
    }

    private static void Place(IntPtr window)
    {
        if ((GetWindowLong(window, Style) & Child) != 0)
            return;
        IntPtr front = GetForegroundWindow();
        if (front == IntPtr.Zero || front == window)
            return;
        GetWindowThreadProcessId(front, out uint process);
        if (process == Self)
            return;
        // Every window of the app above the one in front (a menu with its shadow, the frame of a run, a dialog), the
        // nearest first: each put just under it in turn keeps their order.
        List<IntPtr> above = [];
        for (IntPtr at = GetWindow(front, Previous); at != IntPtr.Zero; at = GetWindow(at, Previous))
        {
            GetWindowThreadProcessId(at, out uint owner);
            if (owner == Self && IsWindowVisible(at))
                above.Add(at);
        }
        if (above.Count == 0)
            return;
        bool frontTopmost = (GetWindowLong(front, ExStyle) & Topmost) != 0;
        Behind.Placing = true;
        try
        {
            uint flags = NoSize | NoMove | NoActivate | NoOwnerZOrder;
            foreach (IntPtr each in above)
            {
                if ((GetWindowLong(each, ExStyle) & Topmost) != 0)
                    SetWindowPos(each, NoTopmost, 0, 0, 0, 0, flags);
                // Under the window in front; under a topmost one, the top of the windows that are not is as low as it goes.
                if (!frontTopmost)
                    SetWindowPos(each, front, 0, 0, 0, 0, flags);
            }
        }
        finally
        {
            Behind.Placing = false;
        }
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    private delegate void WinEventProc(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Window;
        public IntPtr After;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CreatingNow
    {
        public IntPtr Create;
        public IntPtr InsertAfter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Create
    {
        public IntPtr Parameters;
        public IntPtr Instance;
        public IntPtr Menu;
        public IntPtr Parent;
        public int Height;
        public int Width;
        public int Y;
        public int X;
        public int Style;
        public IntPtr Name;
        public IntPtr Class;
        public int ExStyle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Call
    {
        public IntPtr Pointer;
        public IntPtr WParam;
        public uint Message;
        public IntPtr Window;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookEx(int kind, HookProc proc, IntPtr module, uint thread);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
