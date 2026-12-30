using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// Makes the process's windows believe they are on a display of another scale, to check the layout at every scale on
/// one display (<c>--emulate-dpi N</c>, for tests only). Windows' <c>GetDpiForWindow</c> and <c>GetDpiForMonitor</c> are
/// patched in this process to answer N for every window and screen, while the system DPI stays the display's: the case
/// of a window on a display other than the one Windows started on, where Windows Forms rescales fonts and sizes itself.
/// <see cref="Move"/> then replays the messages Windows sends when a window moves to a display of another scale.
/// Windows' own metrics (scroll bars, system fonts) stay at the real scale. 64-bit processes only.
/// </summary>
public static class DpiEmulation
{
    /// <summary>The command-line option that starts the emulation, with the DPI.</summary>
    public const string Option = "--emulate-dpi";

    private const uint WmDpiChanged = 0x02E0;
    private const uint WmDpiChangedBeforeParent = 0x02E2;
    private const uint WmDpiChangedAfterParent = 0x02E3;
    private const uint PageExecuteReadWrite = 0x40;

    private static int EmulatedDpi;

    // Kept alive: native code calls them for as long as the process runs.
    private static GetDpiForWindowHandler? WindowHandler;
    private static GetDpiForMonitorHandler? MonitorHandler;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint GetDpiForWindowHandler(IntPtr window);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int GetDpiForMonitorHandler(IntPtr monitor, int type, IntPtr dpiX, IntPtr dpiY);

    /// <summary>The DPI windows are told they have; 0 when not emulated.</summary>
    public static int Dpi => EmulatedDpi;

    /// <summary>
    /// Starts the emulation when the command line has <c>--emulate-dpi N</c>; call it before the first window is created.
    /// </summary>
    /// <returns>Whether it started.</returns>
    public static bool StartIfRequested(string[] args)
    {
        int at = Array.IndexOf(args, Option);
        if (at < 0 || at + 1 >= args.Length)
            return false;
        Start(int.Parse(args[at + 1], NumberStyles.None, CultureInfo.InvariantCulture));
        return true;
    }

    /// <summary>From now on every window of the process is told it has <paramref name="dpi"/>.</summary>
    /// <exception cref="PlatformNotSupportedException">Not a 64-bit process.</exception>
    public static void Start(int dpi)
    {
        if (IntPtr.Size != 8)
            throw new PlatformNotSupportedException("DPI emulation patches 64-bit code only.");
        EmulatedDpi = dpi;
        if (WindowHandler is not null)
            return;
        WindowHandler = _ => (uint)EmulatedDpi;
        MonitorHandler = (_, _, dpiX, dpiY) =>
        {
            Marshal.WriteInt32(dpiX, EmulatedDpi);
            Marshal.WriteInt32(dpiY, EmulatedDpi);
            return 0;
        };
        Patch(GetModuleHandle("user32.dll"), "GetDpiForWindow", Marshal.GetFunctionPointerForDelegate(WindowHandler));
        Patch(LoadLibrary("shcore.dll"), "GetDpiForMonitor", Marshal.GetFunctionPointerForDelegate(MonitorHandler));
    }

    /// <summary>The start of a function in a loaded module replaced with a jump to <paramref name="hook"/>.</summary>
    private static void Patch(IntPtr module, string function, IntPtr hook)
    {
        IntPtr target = GetProcAddress(module, function);
        if (target == IntPtr.Zero)
            throw new InvalidOperationException(function + " was not found.");
        // mov rax, hook; jmp rax
        byte[] code = new byte[12];
        code[0] = 0x48;
        code[1] = 0xB8;
        BitConverter.GetBytes(hook.ToInt64()).CopyTo(code, 2);
        code[10] = 0xFF;
        code[11] = 0xE0;
        if (!VirtualProtect(target, (UIntPtr)code.Length, PageExecuteReadWrite, out uint old))
            throw new InvalidOperationException(function + " could not be patched.");
        Marshal.Copy(code, 0, target, code.Length);
        VirtualProtect(target, (UIntPtr)code.Length, old, out _);
        FlushInstructionCache(GetCurrentProcess(), target, (UIntPtr)code.Length);
    }

    /// <summary>
    /// As if <paramref name="form"/> moved to a display at <paramref name="dpi"/>: every window is told so, and the form
    /// and its child windows get the messages Windows sends then, with the size Windows would suggest.
    /// </summary>
    public static void Move(Form form, int dpi)
    {
        int old = form.DeviceDpi;
        Start(dpi);
        if (old == dpi)
            return;
        List<IntPtr> children = Native.Children(form.Handle);
        // Windows: before the top-level window, from the bottom of the tree up; after it, from the top down.
        for (int i = children.Count - 1; i >= 0; i--)
            SendMessage(children[i], WmDpiChangedBeforeParent, IntPtr.Zero, IntPtr.Zero);
        Rectangle bounds = form.Bounds;
        Native.Rect suggested = new()
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Right = bounds.Left + (bounds.Width * dpi / old),
            Bottom = bounds.Top + (bounds.Height * dpi / old),
        };
        IntPtr rect = Marshal.AllocHGlobal(Marshal.SizeOf<Native.Rect>());
        try
        {
            Marshal.StructureToPtr(suggested, rect, false);
            SendMessage(form.Handle, WmDpiChanged, (IntPtr)((dpi << 16) | dpi), rect);
        }
        finally
        {
            Marshal.FreeHGlobal(rect);
        }
        foreach (IntPtr child in children)
            SendMessage(child, WmDpiChangedAfterParent, IntPtr.Zero, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, BestFitMapping = false)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protection, out uint old);

    [DllImport("kernel32.dll")]
    private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
}
