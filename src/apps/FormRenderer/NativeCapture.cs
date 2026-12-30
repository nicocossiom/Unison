using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Unison.FormRenderer;

internal static class NativeCapture
{
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, int flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rcUpdate, IntPtr hrgnUpdate, uint flags);

    internal static void HideFast(Control? control)
    {
        if (control != null && control.IsHandleCreated)
            ShowWindow(control.Handle, 0); // SW_HIDE
    }

    // Clear queued WM_PAINT regions on the invisible surface host before pumping
    // non-paint messages; PrintWindow (PW_CLIENTONLY) paints synchronously right after.
    internal static void SuppressPendingPaint(Control control)
    {
        if (control.IsHandleCreated)
            RedrawWindow(control.Handle, IntPtr.Zero, IntPtr.Zero, 0x0008u | 0x0080u | 0x0800u); // RDW_VALIDATE | RDW_ALLCHILDREN | RDW_NOFRAME
    }

    internal static bool PrintClient(IntPtr hwnd, Bitmap bitmap, bool renderFullContent = false)
    {
        using var graphics = Graphics.FromImage(bitmap);
        var dc = graphics.GetHdc();
        // Local WinForms design views use PW_CLIENTONLY (1) for synchronous WM_PRINT
        // capture without DWM layered-redirection clipping; VS uses PW_RENDERFULLCONTENT (3).
        try
        {
            return PrintWindow(hwnd, dc, renderFullContent ? 3 : 1);
        }
        finally
        {
            graphics.ReleaseHdc(dc);
        }
    }

    internal sealed record Display(string name, bool primary, int dpi, int[] bounds)
    {
        internal Point Position(Size size) =>
            new(bounds[0] + Math.Max(0, (bounds[2] - size.Width) / 2), bounds[1] + Math.Max(0, (bounds[3] - size.Height) / 2));
    }

    internal sealed class PreviewHost : Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        internal int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        internal int Size;
        internal NativeRect Monitor;
        internal NativeRect Work;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string Device;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, ref NativeRect rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    internal static Display[] Displays()
    {
        List<Display> list = [];
        int infoSize = Marshal.SizeOf(typeof(MonitorInfoEx));
        EnumDisplayMonitors(
            IntPtr.Zero,
            IntPtr.Zero,
            (IntPtr monitor, IntPtr _, ref NativeRect _, IntPtr _) =>
            {
                var info = new MonitorInfoEx { Size = infoSize };
                if (GetMonitorInfo(monitor, ref info))
                {
                    int dpi = GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0 ? (int)dpiX : 96;
                    string device = info.Device ?? "";
                    int slash = device.LastIndexOf('\\');
                    string shortName = slash >= 0 ? device.Substring(slash + 1) : device;
                    list.Add(
                        new Display(
                            shortName,
                            (info.Flags & 1u) != 0,
                            dpi,
                            [
                                info.Monitor.Left,
                                info.Monitor.Top,
                                info.Monitor.Right - info.Monitor.Left,
                                info.Monitor.Bottom - info.Monitor.Top,
                            ]
                        )
                    );
                }
                return true;
            },
            IntPtr.Zero
        );
        list.Sort((a, b) => b.primary.CompareTo(a.primary));
        return list.ToArray();
    }

    internal static Display SelectDisplay(string name, int dpi)
    {
        var screens = Displays();
        for (int i = 0; i < screens.Length; i++)
        {
            var d = screens[i];
            if ((name.Length == 0 || string.Equals(d.name, name, StringComparison.OrdinalIgnoreCase)) && (dpi == 0 || dpi == d.dpi))
                return d;
        }
        throw new InvalidOperationException(
            $"No matching display for '{name}' at {(dpi == 0 ? "any" : dpi.ToString())} DPI. Available: {string.Join(", ", screens.Select(d => $"{d.name} ({d.dpi} DPI)"))}. No scaling applied."
        );
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(IntPtr hwnd);

    internal static void EnableNativeDpi()
    {
#if NETFRAMEWORK
        if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
#else
        if (!Application.SetHighDpiMode(HighDpiMode.PerMonitorV2))
#endif
            throw new NotSupportedException("Could not enable per-monitor DPI awareness.");
    }

    // Control.Visible inherits the hidden preview host's state. WS_VISIBLE is
    // local to the child and preserves deliberately hidden pages and panels.
    internal static bool Shown(Control child, bool hiddenHost) =>
        hiddenHost ? child.IsHandleCreated && (GetWindowLong(child.Handle, -16) & 0x10000000) != 0 : child.Visible;

    [StructLayout(LayoutKind.Sequential)]
    private struct FormatRange
    {
        internal IntPtr Dc,
            Target;
        internal int Left,
            Top,
            Right,
            Bottom;
        internal int PageLeft,
            PageTop,
            PageRight,
            PageBottom;
        internal int First,
            Last;
    }

    private const int Format = 0x400 + 57; // EM_FORMATRANGE

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr FormatText(IntPtr hwnd, int message, IntPtr paint, ref FormatRange range);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr window, out Rectangle rect);

    internal static void CheckListFrame(Control root, ListView list, Bitmap bitmap, List<string> warnings)
    {
        // A native column header can leave the adjacent non-client strip
        // blank. Use actual HWND geometry, including the theme's inset.
        const int LvmGetHeader = 0x101F;
        const int WmNcPaint = 0x0085;
        const int VerticalScroll = 0x00200000;
        if (list.Parent == null || !list.IsHandleCreated || !list.Visible || list.View != View.Details
            || list.HeaderStyle == ColumnHeaderStyle.None || list.BorderStyle == BorderStyle.None
            || (GetWindowLong(list.Handle, -16) & VerticalScroll) != 0)
            return;
        var client = root.PointToClient(list.PointToScreen(Point.Empty));
        int right = root.PointToClient(list.Parent.PointToScreen(new Point(list.Right, list.Top))).X;
        int inset = right - client.X - list.ClientSize.Width;
        if (inset < 2)
            return;
        var header = SendMessage(list.Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero);
        // A horizontal scrollbar can leave less client height than the header
        // itself. Only the outer window must contain the probe.
        if (header == IntPtr.Zero || !GetClientRect(header, out var bounds) || bounds.Height < 1
            || client.Y + bounds.Height >= root.PointToClient(list.Parent.PointToScreen(new Point(list.Left, list.Bottom))).Y)
            return;
        var strip = new Rectangle(right - inset, client.Y, inset, bounds.Height);
        var probe = new Rectangle(strip.X, strip.Y, strip.Width, strip.Height + 1);
        if (!new Rectangle(Point.Empty, bitmap.Size).Contains(probe) || !Program.IsUniform(bitmap, strip)
            || Program.IsUniform(bitmap, probe) || Obstructed(list, root, root.RectangleToScreen(probe)))
            return;
        // Retry only on the blank-strip signature. Never synthesize border pixels.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            SendMessage(list.Handle, WmNcPaint, new IntPtr(1), IntPtr.Zero);
            if (!PrintClient(root.Handle, bitmap) || Program.IsUniform(bitmap))
                throw new InvalidOperationException($"Failed to recapture the frame of list '{list.Name}'.");
            if (!Program.IsUniform(bitmap, strip))
                return;
        }
        warnings.Add($"List '{list.Name}' may have an incomplete border beside its header after repaint.");
    }

    private static bool Obstructed(Control control, Control root, Rectangle screen)
    {
        while (control != root && control.Parent is Control parent)
        {
            foreach (Control sibling in parent.Controls)
            {
                if (sibling == control)
                    break;
                if (sibling.Visible && screen.IntersectsWith(parent.RectangleToScreen(sibling.Bounds)))
                    return true;
            }
            control = parent;
        }
        return false;
    }

    internal static int PaintChildren(Control root, Bitmap bitmap, bool hidden, bool printed, List<string> warnings)
    {
        int painted = 0;
        void Visit(Control control, Rectangle clip)
        {
            var origin = root.PointToClient(control.PointToScreen(Point.Empty));
            clip.Intersect(new Rectangle(origin, control.ClientSize));
            if (clip.Width <= 0 || clip.Height <= 0)
                return;
            // A successful PrintWindow can still contain a blank child. Request
            // WM_PRINT only for that child, preserving the rest of the design view.
            if (printed && control is Button button && button.Text.Length > 0 && button.Region == null
                && clip.Size == button.Size && Program.IsUniform(bitmap, clip)
                && !Obstructed(button, root, root.RectangleToScreen(clip)))
            {
                using var layer = new Bitmap(clip.Width, clip.Height);
                button.DrawToBitmap(layer, new Rectangle(Point.Empty, layer.Size));
                if (Program.IsUniform(layer))
                    warnings.Add($"Button '{button.Name}' remained blank after repaint.");
                else
                {
                    using var output = Graphics.FromImage(bitmap);
                    output.DrawImageUnscaled(layer, origin);
                    warnings.Add($"Repainted blank button '{button.Name}' using DrawToBitmap.");
                }
            }
            if (control is RichTextBox box && box.TextLength > 0)
            {
                using var layer = new Bitmap(box.ClientSize.Width, box.ClientSize.Height);
                using var g = Graphics.FromImage(layer);
                g.Clear(box.BackColor);
                int right = (int)Math.Round(layer.Width * 1440 / g.DpiX),
                    bottom = (int)Math.Round(layer.Height * 1440 / g.DpiY);
                var dc = g.GetHdc();
                int end;
                try
                {
                    var range = new FormatRange
                    {
                        Dc = dc,
                        Target = dc,
                        Right = right,
                        Bottom = bottom,
                        PageRight = right,
                        PageBottom = bottom,
                        Last = -1,
                    };
                    end = FormatText(box.Handle, Format, new IntPtr(1), ref range).ToInt32();
                }
                finally
                {
                    SendMessage(box.Handle, Format, IntPtr.Zero, IntPtr.Zero);
                    g.ReleaseHdc(dc);
                }
                if (end > 0)
                {
                    using var output = Graphics.FromImage(bitmap);
                    output.SetClip(clip);
                    output.DrawImageUnscaled(layer, origin);
                    painted++;
                }
                if (end < box.TextLength)
                    warnings.Add($"Rich text did not fit or could not be formatted ({box.Name}).");
            }
            if (control.HasChildren)
                foreach (Control child in control.Controls)
                    if (Shown(child, hidden))
                        Visit(child, clip);
        }
        Visit(root, new Rectangle(Point.Empty, bitmap.Size));
        return painted;
    }
}
