using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// A window the endpoint draws in for people watching (its cursor, the frame around the app): drawn with per-pixel alpha,
/// the mouse goes through it, it never activates. Not topmost: it is kept just above the app's window it is about, so
/// that another app in front covers it as it covers the app.
/// </summary>
internal sealed class Overlay : NativeWindow
{
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const uint NoSize = 0x0001;
    private const uint NoMove = 0x0002;
    private const uint NoActivate = 0x0010;
    private const uint NoOwnerZOrder = 0x0200;

    private Size _size;
    private Bitmap? _pixels;
    private byte _opacity;

    // Layered windows do not paint through PrintWindow. Retain the pixels for application video.
    public void PaintVideo(Graphics graphics, int x, int y)
    {
        if (_pixels is null)
            return;
        using System.Drawing.Imaging.ImageAttributes attributes = new();
        attributes.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = _opacity / 255f });
        graphics.DrawImage(_pixels, new Rectangle(x, y, _pixels.Width, _pixels.Height),
            0, 0, _pixels.Width, _pixels.Height, GraphicsUnit.Pixel, attributes);
    }

    protected override void OnHandleChange()
    {
        if (Handle == IntPtr.Zero)
        {
            _pixels?.Dispose();
            _pixels = null;
        }
        base.OnHandleChange();
    }

    private readonly bool _record;

    public Overlay(bool record = true)
    {
        _record = record;
        CreateHandle(
            new CreateParams
            {
                Caption = "",
                Style = WsPopup,
                ExStyle = WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate,
            }
        );
    }

    public float Scale { get; set; } = 1;

    /// <summary>The size it was last drawn at.</summary>
    public Size Size => _size;

    public bool Visible => IsWindowVisible(Handle);

    /// <summary>Draws a bitmap at a point of the screen, at an opacity (255: as drawn) for fading.</summary>
    public void Draw(Bitmap bitmap, Point at, byte opacity = 255)
    {
        if (_record)
        {
            _pixels?.Dispose();
            _pixels = (Bitmap)bitmap.Clone();
            _opacity = opacity;
        }
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr memory = CreateCompatibleDC(screen);
        IntPtr hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
        IntPtr old = SelectObject(memory, hBitmap);
        try
        {
            _size = bitmap.Size;
            Point position = at;
            Point source = Point.Empty;
            Blend blend = new()
            {
                Operation = 0,
                Flags = 0,
                SourceConstantAlpha = opacity,
                AlphaFormat = 1,
            };
            UpdateLayeredWindow(Handle, screen, ref position, ref _size, memory, ref source, 0, ref blend, 2);
        }
        finally
        {
            SelectObject(memory, old);
            DeleteObject(hBitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
        if (!Visible)
        {
            // Shown at the bottom, where nothing of it shows over another app, until it is stacked above the app's window.
            SetWindowPos(Handle, new IntPtr(1), 0, 0, 0, 0, NoSize | NoMove | NoActivate | NoOwnerZOrder);
            ShowWindow(Handle, 8);
        }
    }

    public void MoveTo(Point at) => SetWindowPos(Handle, IntPtr.Zero, at.X, at.Y, 0, 0, NoSize | NoActivate | 0x0004 | NoOwnerZOrder);

    public void Hide() => ShowWindow(Handle, 0);

    /// <summary>
    /// Puts overlays just above a window, the first highest: above it and below whatever was above it. Overlays of the
    /// endpoint already there (<paramref name="ours"/>) are passed over.
    /// </summary>
    public static void StackAbove(IntPtr window, Func<IntPtr, bool> ours, params Overlay?[] fromTop)
    {
        if (window == IntPtr.Zero)
            return;
        IntPtr above = GetWindow(window, 3);
        while (above != IntPtr.Zero && ours(above))
            above = GetWindow(above, 3);
        IntPtr after = above;
        foreach (Overlay? overlay in fromTop)
        {
            if (overlay is null || !overlay.Visible)
                continue;
            // Placed below "after": the first goes just below the window above the app's (or on top when there is none).
            SetWindowPos(overlay.Handle, after, 0, 0, 0, 0, NoSize | NoMove | NoActivate | NoOwnerZOrder);
            after = overlay.Handle;
        }
    }

    /// <summary>
    /// The app's own window that is highest at a point of the screen, whatever is in front of it; zero when none is
    /// there. Overlays (<paramref name="ours"/>) are left out.
    /// </summary>
    public static IntPtr AppWindowAt(Point at, Func<IntPtr, bool> ours)
    {
        uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        for (IntPtr window = GetTopWindow(IntPtr.Zero); window != IntPtr.Zero; window = GetWindow(window, 2))
        {
            if (ours(window) || !IsWindowVisible(window) || IsIconic(window))
                continue;
            GetWindowThreadProcessId(window, out uint process);
            if (process != self || !GetWindowRect(window, out Rect rect))
                continue;
            if (at.X >= rect.Left && at.X < rect.Right && at.Y >= rect.Top && at.Y < rect.Bottom)
                return window;
        }
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Blend
    {
        public byte Operation;
        public byte Flags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(
        IntPtr window,
        IntPtr screen,
        ref Point position,
        ref Size size,
        IntPtr source,
        ref Point sourcePoint,
        int key,
        ref Blend blend,
        int flags
    );

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetTopWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr gdiObject);
}
