using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// Keeps the main window of an app launched in the background where it is in the z-order while another app is in front:
/// Windows brings a window up with the windows it owns (a tool tip, an error icon's tip shown topmost), which would put the
/// app over the one being used. Once the app is in front (a person chose it, or input that needs it brought it there),
/// its window moves as any other.
/// </summary>
internal sealed class KeptBehind : NativeWindow
{
    private const int WindowPosChanging = 0x0046;
    private const uint NoZOrder = 0x0004;
    private static readonly uint Self = (uint)Process.GetCurrentProcess().Id;

    public KeptBehind(Form form)
    {
        if (form.IsHandleCreated)
            AssignHandle(form.Handle);
        form.HandleCreated += (_, _) => AssignHandle(form.Handle);
        form.HandleDestroyed += (_, _) => ReleaseHandle();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WindowPosChanging && !Behind.Placing && !AppInFront())
        {
            WindowPos position = Marshal.PtrToStructure<WindowPos>(m.LParam);
            if ((position.Flags & NoZOrder) == 0)
            {
                position.Flags |= NoZOrder;
                Marshal.StructureToPtr(position, m.LParam, false);
            }
        }
        base.WndProc(ref m);
    }

    private static bool AppInFront()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint process);
        return process == Self;
    }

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

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
}
