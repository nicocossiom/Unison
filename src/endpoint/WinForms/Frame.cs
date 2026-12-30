using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// A red frame around the app's main window, with a tag at its top, while a driver is connected: so that a person at the
/// computer sees that a test or tool is driving the app, and what step it is at. Drawn in a window of its own that the
/// mouse goes through, just above the app's window (another app in front covers it), following it as it moves; hidden
/// while the window is minimized or hidden. Left out of the endpoint's screenshots.
/// </summary>
/// <remarks>Used on the UI thread only.</remarks>
internal sealed class Frame : IDisposable
{
    private static readonly Color Accent = Color.FromArgb(0xDF, 0x00, 0x24);

    private readonly Func<Form?> _window;
    private readonly Func<IntPtr, bool> _ours;
    private readonly Timer _follow = new() { Interval = 120 };
    private Overlay? _overlay;
    private bool _shown;
    private string? _step;
    private Rectangle _drawnFor;
    private string? _drawnStep;

    public Frame(Func<Form?> window, Func<IntPtr, bool> ours)
    {
        _window = window;
        _ours = ours;
        _follow.Tick += (_, _) => Follow();
    }

    /// <summary>Whether a window is the frame's.</summary>
    public bool Owns(IntPtr window) => window != IntPtr.Zero && window == _overlay?.Handle;

    /// <summary>Shows it, or hides it.</summary>
    public void Show(bool shown)
    {
        _shown = shown;
        if (shown)
        {
            _follow.Start();
            Follow();
        }
        else
        {
            _follow.Stop();
            _overlay?.Hide();
        }
    }

    /// <summary>The step the driver says it is at, shown in the tag; null for none.</summary>
    public void Step(string? text)
    {
        _step = string.IsNullOrWhiteSpace(text) ? null : text;
        if (_shown)
            Follow();
    }

    private void Follow()
    {
        if (!_shown)
            return;
        if (_window() is not { IsHandleCreated: true } main || main.WindowState == FormWindowState.Minimized)
        {
            _overlay?.Hide();
            return;
        }
        float scale = main.DeviceDpi / 96f;
        Rectangle window = Native.VisibleFrame(main.Handle, scale);
        _overlay ??= new Overlay(record: false);
        if (window != _drawnFor || _step != _drawnStep || !_overlay.Visible)
            Draw(window, scale);
        Overlay.StackAbove(main.Handle, _ours, _overlay);
    }

    private void Draw(Rectangle window, float scale)
    {
        int border = (int)Math.Round(3 * scale);
        Rectangle around = Rectangle.Inflate(window, border, border);
        using Bitmap bitmap = new(Math.Max(1, around.Width), Math.Max(1, around.Height), PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            // The border, outside the window: Windows 11's corners, the window's radius and the border's width.
            float half = border / 2f;
            using (
                GraphicsPath edge = Rounded(new RectangleF(half, half, around.Width - border, around.Height - border), (8 * scale) + half)
            )
            using (Pen pen = new(Color.FromArgb(235, Accent), border))
                graphics.DrawPath(pen, edge);
            // The tag, hanging from the top edge in the middle.
            string text = _step is null ? "Under automation" : "Under automation · " + _step;
            using Font font = new("Segoe UI Semibold", 15f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            int maxWidth = Math.Max((int)(120 * scale), around.Width - (int)(160 * scale));
            SizeF size = graphics.MeasureString(text, font);
            int padX = (int)(14 * scale);
            int height = (int)(size.Height + (8 * scale));
            // Room to spare: text measured to the pixel is cut by the drawing's own rounding.
            int width = Math.Min(maxWidth, (int)Math.Ceiling(size.Width) + (2 * padX) + (int)(6 * scale));
            RectangleF tag = new((around.Width - width) / 2f, 0, width, height);
            using (GraphicsPath shape = Tag(tag, 6 * scale))
            using (SolidBrush fill = new(Accent))
                graphics.FillPath(fill, shape);
            using StringFormat format = new(StringFormatFlags.NoWrap)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
            };
            graphics.DrawString(
                text,
                font,
                Brushes.White,
                new RectangleF(tag.X + (padX / 2f), tag.Y, tag.Width - padX, tag.Height),
                format
            );
        }
        _overlay!.Draw(bitmap, around.Location);
        _drawnFor = window;
        _drawnStep = _step;
    }

    private static GraphicsPath Rounded(RectangleF box, float radius)
    {
        GraphicsPath path = new();
        float d = radius * 2;
        path.AddArc(box.Left, box.Top, d, d, 180, 90);
        path.AddArc(box.Right - d, box.Top, d, d, 270, 90);
        path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
        path.AddArc(box.Left, box.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>A tab: square at the top, where it joins the border, rounded below.</summary>
    private static GraphicsPath Tag(RectangleF box, float radius)
    {
        GraphicsPath path = new();
        float d = radius * 2;
        path.AddLine(box.Left, box.Top, box.Right, box.Top);
        path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
        path.AddArc(box.Left, box.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _follow.Dispose();
        _overlay?.DestroyHandle();
    }
}
