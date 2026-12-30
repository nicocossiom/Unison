using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// The keys an action presses and the text it types, shown for people watching: a small dark pill near the bottom
/// middle of the app's window, shortcuts as key caps, text as it is typed (its last characters; a dot for each one of a
/// password). It fades a moment after the last key. Drawn in a window of its own like the endpoint's cursor, so the
/// endpoint's screenshots leave it out while a recording of the screen shows it. Its methods run on the UI thread.
/// </summary>
internal sealed class KeyCast : IDisposable
{
    /// <summary>How long it stays after the last key before it fades.</summary>
    private const int StayMs = 1000;

    /// <summary>How long it takes to fade.</summary>
    private const int FadeMs = 300;

    /// <summary>How many typed characters it shows: the last ones.</summary>
    private const int Shown = 24;

    private static readonly Color Accent = Color.FromArgb(0xDF, 0x00, 0x24);

    private readonly Func<IntPtr, bool> _ours;
    private readonly Timer _fade = new() { Interval = 30 };
    private Overlay? _pill;
    private Bitmap? _drawn;
    private Point _at;
    private IntPtr _window;
    private string _typed = "";
    private IReadOnlyList<string> _caps = [];
    private DateTime _last;

    /// <param name="ours">Whether a window is one of the endpoint's overlays.</param>
    public KeyCast(Func<IntPtr, bool> ours)
    {
        _ours = ours;
        _fade.Tick += (_, _) => Fade();
    }

    /// <summary>Whether it shows; nothing is drawn while false.</summary>
    public bool Enabled { get; private set; }

    public bool Owns(IntPtr window) => window != IntPtr.Zero && window == _pill?.Handle;

    public void Enable(bool enabled)
    {
        Enabled = enabled;
        if (!enabled)
            Hide();
    }

    /// <summary>A character typed into a control; a dot when the control hides what is typed.</summary>
    public void Typed(Control on, string character, bool masked)
    {
        if (!Enabled)
            return;
        if (_caps.Count > 0)
            _typed = "";
        _caps = [];
        _typed += character switch
        {
            "\n" or "\r" => "⏎",
            "\t" => "⇥",
            _ => masked ? "•" : character,
        };
        if (_typed.Length > Shown)
            _typed = "…" + _typed.Substring(_typed.Length - Shown + 1);
        Draw(on);
    }

    /// <summary>A value written at once (a grid's cell), shown as typed.</summary>
    public void Wrote(Control on, string text, bool masked)
    {
        if (!Enabled)
            return;
        _caps = [];
        _typed = "";
        foreach (char each in text)
            _typed += masked ? "•" : each.ToString();
        if (_typed.Length > Shown)
            _typed = "…" + _typed.Substring(_typed.Length - Shown + 1);
        Draw(on);
    }

    /// <summary>A chord pressed, as its keys' caps ("Ctrl", "S").</summary>
    public void Pressed(Control on, IReadOnlyList<string> caps)
    {
        if (!Enabled)
            return;
        _caps = caps;
        _typed = "";
        Draw(on);
    }

    /// <summary>The caps of a chord's keys, as a keyboard shows them.</summary>
    public static IReadOnlyList<string> Caps(Input.Chord chord)
    {
        List<string> caps = [];
        if (chord.Control)
            caps.Add("Ctrl");
        if (chord.Shift)
            caps.Add("Shift");
        if (chord.Alt)
            caps.Add("Alt");
        caps.Add(
            chord.Key switch
            {
                Keys.Escape => "Esc",
                Keys.Enter => "Enter",
                Keys.Tab => "Tab",
                Keys.Back => "⌫",
                Keys.Delete => "Del",
                Keys.Insert => "Ins",
                Keys.Space => "Space",
                Keys.Up => "↑",
                Keys.Down => "↓",
                Keys.Left => "←",
                Keys.Right => "→",
                Keys.PageUp => "PgUp",
                Keys.PageDown => "PgDn",
                Keys.ControlKey => "Ctrl",
                Keys.ShiftKey => "Shift",
                Keys.Menu => "Alt",
                Keys.Apps => "Menu",
                Keys.LWin or Keys.RWin => "Win",
                >= Keys.D0 and <= Keys.D9 => ((int)(chord.Key - Keys.D0)).ToString(CultureInfo.InvariantCulture),
                _ => chord.Key.ToString(),
            }
        );
        return caps;
    }

    private void Draw(Control on)
    {
        Form? form = on.FindForm();
        Control window = form ?? on;
        if (!window.IsHandleCreated)
            return;
        Rectangle bounds = form is not null ? form.Bounds : window.RectangleToScreen(window.ClientRectangle);
        float scale = Math.Max(1f, window.DeviceDpi / 96f);
        _drawn?.Dispose();
        _drawn = Render(scale);
        _at = new Point(bounds.Left + ((bounds.Width - _drawn.Width) / 2), bounds.Bottom - _drawn.Height - (int)(28 * scale));
        _window = form?.Handle ?? window.Handle;
        _pill ??= new Overlay();
        _pill.Draw(_drawn, _at);
        Overlay.StackAbove(_window, _ours, _pill);
        _last = DateTime.UtcNow;
        _fade.Start();
    }

    /// <summary>The pill: key caps side by side, or the text typed.</summary>
    private Bitmap Render(float scale)
    {
        using Font font = new("Segoe UI", 15f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using Font capFont = new("Segoe UI Semibold", 14f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        int padX = (int)(14 * scale);
        int padY = (int)(9 * scale);
        int gap = (int)(6 * scale);
        List<(string Text, SizeF Size)> parts;
        using (Bitmap probe = new(1, 1))
        using (Graphics measure = Graphics.FromImage(probe))
        {
            measure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            parts =
                _caps.Count > 0
                    ? [.. _caps.Select(cap => (cap, measure.MeasureString(cap, capFont)))]
                    : [(_typed, measure.MeasureString(_typed.Length > 0 ? _typed : " ", font))];
        }
        int capPad = _caps.Count > 0 ? (int)(8 * scale) : 0;
        int width = (2 * padX) + (int)parts.Sum(part => part.Size.Width + (2 * capPad)) + (gap * (parts.Count - 1));
        int height = (2 * padY) + (int)parts.Max(part => part.Size.Height) + (_caps.Count > 0 ? (int)(6 * scale) : 0);
        Bitmap bitmap = new(Math.Max(1, width), Math.Max(1, height), PixelFormat.Format32bppArgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using (GraphicsPath back = Rounded(new RectangleF(0.5f, 0.5f, width - 1.5f, height - 1.5f), height / 2f))
        using (SolidBrush fill = new(Color.FromArgb(235, 0x22, 0x22, 0x22)))
            graphics.FillPath(fill, back);
        float x = padX;
        foreach ((string text, SizeF size) in parts)
        {
            if (_caps.Count > 0)
            {
                RectangleF cap = new(x, padY - (2 * scale), size.Width + (2 * capPad), size.Height + (4 * scale));
                using GraphicsPath path = Rounded(cap, 5 * scale);
                using SolidBrush capFill = new(Color.FromArgb(0x3A, 0x3A, 0x3A));
                graphics.FillPath(capFill, path);
                using Pen rim = new(Color.FromArgb(0x60, 0x60, 0x60), 1f * scale);
                graphics.DrawPath(rim, path);
                using Pen under = new(Accent, 2f * scale);
                graphics.DrawLine(under, cap.Left + (4 * scale), cap.Bottom, cap.Right - (4 * scale), cap.Bottom);
                graphics.DrawString(text, capFont, Brushes.White, x + capPad, padY);
                x += size.Width + (2 * capPad) + gap;
            }
            else
                graphics.DrawString(text, font, Brushes.White, x, padY);
        }
        return bitmap;
    }

    private void Fade()
    {
        double since = (DateTime.UtcNow - _last).TotalMilliseconds - StayMs;
        if (since < 0 || _pill is null || _drawn is null)
            return;
        if (since >= FadeMs)
        {
            Hide();
            return;
        }
        _pill.Draw(_drawn, _at, (byte)(255 * (1 - (since / FadeMs))));
        Overlay.StackAbove(_window, _ours, _pill);
    }

    private void Hide()
    {
        _fade.Stop();
        _pill?.Hide();
        _typed = "";
        _caps = [];
    }

    private static GraphicsPath Rounded(RectangleF box, float radius)
    {
        GraphicsPath path = new();
        float d = Math.Min(radius * 2, Math.Min(box.Width, box.Height));
        path.AddArc(box.Left, box.Top, d, d, 180, 90);
        path.AddArc(box.Right - d, box.Top, d, d, 270, 90);
        path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
        path.AddArc(box.Left, box.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _fade.Dispose();
        _drawn?.Dispose();
        _pill?.DestroyHandle();
    }
}
