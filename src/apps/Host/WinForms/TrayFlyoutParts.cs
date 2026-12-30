using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Unison.Host;

/// <summary>The flyout's palette, fonts and scale, shared by its parts.</summary>
internal sealed class FlyoutLook : IDisposable
{
    public FlyoutLook(TrayPalette palette, int dpi)
    {
        Palette = palette;
        Dpi = dpi;
        Scale = dpi / 96f;
        using FontFamily regular = TrayTheme.Family(semibold: false);
        using FontFamily semibold = TrayTheme.Family(semibold: true);
        Body = new Font(regular, 14 * Scale, GraphicsUnit.Pixel);
        Strong = new Font(semibold, 14 * Scale, semibold.Name == regular.Name ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        Caption = new Font(regular, 12 * Scale, GraphicsUnit.Pixel);
    }

    public TrayPalette Palette { get; }

    public int Dpi { get; }

    public float Scale { get; }

    public Font Body { get; }

    public Font Strong { get; }

    public Font Caption { get; }

    /// <summary>A length in pixels at this scale.</summary>
    public int S(float length) => (int)Math.Round(length * Scale);

    /// <summary>What is under a part: the window's background, or the footer's.</summary>
    public Color Under(bool footer)
    {
        return footer ? Over(Palette.Back, Palette.Footer) : Palette.Back;
    }

    public void Dispose()
    {
        Body.Dispose();
        Strong.Dispose();
        Caption.Dispose();
    }

    private static Color Over(Color back, Color top)
    {
        float a = top.A / 255f;
        return Color.FromArgb(
            (int)Math.Round((top.R * a) + (back.R * (1 - a))),
            (int)Math.Round((top.G * a) + (back.G * (1 - a))),
            (int)Math.Round((top.B * a) + (back.B * (1 - a)))
        );
    }
}

/// <summary>
/// A drawing surface with an alpha channel that Windows' compositor reads as it is: what is left clear shows the
/// backdrop behind the window. Drawn with GDI+ and copied to the window in one piece.
/// </summary>
internal sealed class Surface : IDisposable
{
    private readonly IntPtr _dc;
    private readonly IntPtr _dib;
    private readonly IntPtr _previous;
    private readonly int _width;
    private readonly int _height;

    public Surface(int width, int height)
    {
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);
        BitmapInfoHeader header = new()
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = _width,
            Height = -_height,
            Planes = 1,
            BitCount = 32,
        };
        _dib = CreateDIBSection(IntPtr.Zero, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero)
            throw new OutOfMemoryException(HostText.NoDrawingSurface);
        _dc = CreateCompatibleDC(IntPtr.Zero);
        _previous = SelectObject(_dc, _dib);
        Bitmap = new Bitmap(_width, _height, _width * 4, PixelFormat.Format32bppPArgb, bits);
    }

    public Bitmap Bitmap { get; }

    /// <summary>Draws on the surface, its every pixel first set to the colour under it.</summary>
    public void Draw(Color under, Action<Graphics> draw)
    {
        using Graphics graphics = Graphics.FromImage(Bitmap);
        graphics.Clear(under);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        // ClearType needs an opaque background to blend with.
        graphics.TextRenderingHint = under.A == 255 ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.AntiAliasGridFit;
        draw(graphics);
    }

    /// <summary>Copies the surface to a device context, alpha channel included.</summary>
    public void CopyTo(Graphics target)
    {
        GdiFlush();
        IntPtr dc = target.GetHdc();
        try
        {
            BitBlt(
                dc,
                0,
                0,
                _width,
                _height,
                _dc,
                0,
                0,
                0x00CC0020 /* SRCCOPY */
            );
        }
        finally
        {
            target.ReleaseHdc(dc);
        }
    }

    public void Dispose()
    {
        Bitmap.Dispose();
        SelectObject(_dc, _previous);
        DeleteDC(_dc);
        DeleteObject(_dib);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr dc,
        ref BitmapInfoHeader header,
        int usage,
        out IntPtr bits,
        IntPtr section,
        int offset
    );

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr selected);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr selected);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr target,
        int x,
        int y,
        int width,
        int height,
        IntPtr source,
        int sourceX,
        int sourceY,
        int operation
    );

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
}

/// <summary>Shapes and text as the flyout draws them.</summary>
internal static class Ink
{
    private static readonly Bitmap Measuring = new(1, 1);

    public static GraphicsPath Rounded(RectangleF box, float radius)
    {
        GraphicsPath path = new();
        float diameter = Math.Min(radius * 2, Math.Min(box.Width, box.Height));
        if (diameter <= 0)
        {
            path.AddRectangle(box);
            return path;
        }
        path.AddArc(box.X, box.Y, diameter, diameter, 180, 90);
        path.AddArc(box.Right - diameter, box.Y, diameter, diameter, 270, 90);
        path.AddArc(box.Right - diameter, box.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(box.X, box.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void Fill(Graphics graphics, RectangleF box, float radius, Color color)
    {
        if (color.A == 0)
            return;
        using GraphicsPath path = Rounded(box, radius);
        using SolidBrush brush = new(color);
        graphics.FillPath(brush, path);
    }

    public static void Stroke(Graphics graphics, RectangleF box, float radius, Color color, float width)
    {
        if (color.A == 0)
            return;
        RectangleF inner = RectangleF.Inflate(box, -width / 2, -width / 2);
        using GraphicsPath path = Rounded(inner, Math.Max(0, radius - (width / 2)));
        using Pen pen = new(color, width);
        graphics.DrawPath(pen, path);
    }

    public static void Text(Graphics graphics, string text, Font font, Color color, RectangleF box, StringAlignment alignment)
    {
        using StringFormat format = new(StringFormat.GenericTypographic)
        {
            Alignment = alignment,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        using SolidBrush brush = new(color);
        graphics.DrawString(text, font, brush, box, format);
    }

    public static float Width(string text, Font font)
    {
        using Graphics graphics = Graphics.FromImage(Measuring);
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using StringFormat format = new(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
        return graphics.MeasureString(text, font, PointF.Empty, format).Width;
    }
}

/// <summary>
/// A part of the flyout: a window of its own, so that it takes the focus, the keyboard and a screen reader's
/// questions as any control does, drawn by the flyout's look on what is under it.
/// </summary>
internal abstract class FlyoutPart : Control
{
    private bool _shown = true;

    protected FlyoutPart(FlyoutLook look)
    {
        Look = look;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, false);
    }

    public FlyoutLook Look { get; set; }

    /// <summary>Whether the flyout shows it; unlike <see cref="Control.Visible"/>, true while the flyout itself is hidden.</summary>
    public bool Shown
    {
        get => _shown;
        set
        {
            _shown = value;
            Visible = value;
        }
    }

    /// <summary>Whether it stands on the footer.</summary>
    public bool OnFooter { get; set; }

    /// <summary>The room kept around the part's shape for the focus ring.</summary>
    public int Pad => Focusable ? Look.S(3) : 0;

    /// <summary>The visible shape, inside the room for the focus ring.</summary>
    protected RectangleF Shape => RectangleF.Inflate(ClientRectangle, -Pad, -Pad);

    protected virtual bool Focusable => false;

    /// <summary>Places the part by its visible shape.</summary>
    public void Place(int x, int y, int width, int height) =>
        Bounds = new Rectangle(x - Pad, y - Pad, width + (2 * Pad), height + (2 * Pad));

    /// <summary>Draws the part at its place on another surface: for a picture of the whole flyout.</summary>
    public void DrawAt(Graphics graphics)
    {
        GraphicsState state = graphics.Save();
        graphics.TranslateTransform(Left, Top);
        graphics.SetClip(new Rectangle(Point.Empty, Size));
        Draw(graphics);
        graphics.Restore(state);
    }

    protected abstract void Draw(Graphics graphics);

    protected override void OnPaint(PaintEventArgs e)
    {
        using Surface surface = new(Width, Height);
        surface.Draw(Look.Under(OnFooter), Draw);
        surface.CopyTo(e.Graphics);
    }

    protected void DrawFocus(Graphics graphics, float radius)
    {
        if (!Focused || !ShowFocusCues)
            return;
        float width = Math.Max(2, Look.S(2));
        RectangleF ring = RectangleF.Inflate(Shape, Pad - 0.5f, Pad - 0.5f);
        Ink.Stroke(graphics, ring, radius + Pad, Look.Palette.Focus, width);
    }
}

/// <summary>A line of text, with a coloured dot before it when given one.</summary>
internal sealed class TextPart : FlyoutPart
{
    private string _line = "";

    public TextPart(FlyoutLook look)
        : base(look)
    {
        TabStop = false;
        SetStyle(ControlStyles.Selectable, false);
        AccessibleRole = AccessibleRole.StaticText;
    }

    public string Line
    {
        get => _line;
        set
        {
            if (_line == value)
                return;
            _line = value;
            AccessibleName = value;
            Invalidate();
        }
    }

    public bool Bold { get; set; }

    public bool Small { get; set; }

    public bool Quiet { get; set; }

    public bool RightAligned { get; set; }

    public Color? Dot { get; set; }

    public Font LineFont =>
        Bold ? Look.Strong
        : Small ? Look.Caption
        : Look.Body;

    public int TextWidth => (int)Math.Ceiling(Ink.Width(_line, LineFont)) + (Dot is null ? 0 : Look.S(16));

    protected override void Draw(Graphics graphics)
    {
        RectangleF box = Shape;
        if (Dot is { } dot)
        {
            float size = Look.S(8);
            using SolidBrush brush = new(dot);
            graphics.FillEllipse(brush, box.X, box.Y + ((box.Height - size) / 2), size, size);
            box = new RectangleF(box.X + Look.S(16), box.Y, box.Width - Look.S(16), box.Height);
        }
        Color color = Quiet ? Look.Palette.Secondary : Look.Palette.Text;
        Ink.Text(graphics, _line, LineFont, color, box, RightAligned ? StringAlignment.Far : StringAlignment.Near);
    }
}

/// <summary>What a flyout button looks like.</summary>
internal enum ButtonKind
{
    /// <summary>A Windows 11 standard button.</summary>
    Standard,

    /// <summary>The one accent button.</summary>
    Accent,

    /// <summary>Text without a fill until pointed at.</summary>
    Subtle,
}

/// <summary>A small drawing on a button instead of text.</summary>
internal enum Glyph
{
    None,
    Copy,
    Done,
    Down,
    Up,
}

/// <summary>A button, drawn as Windows 11 draws one: 4 px corners, a fill and a fine edge.</summary>
internal sealed class ButtonPart : FlyoutPart
{
    private bool _hover;
    private bool _pressed;
    private bool _spaceDown;
    private Glyph _glyph;

    public ButtonPart(FlyoutLook look, ButtonKind kind, string text, string? name = null)
        : base(look)
    {
        Kind = kind;
        Text = text;
        AccessibleName = name ?? text;
        AccessibleRole = AccessibleRole.PushButton;
        TabStop = true;
        SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, true);
    }

    public ButtonKind Kind { get; set; }

    public Glyph Glyph
    {
        get => _glyph;
        set
        {
            _glyph = value;
            Invalidate();
        }
    }

    /// <summary>The width its text needs.</summary>
    public int NeededWidth => Glyph != Glyph.None ? Look.S(28) : (int)Math.Ceiling(Ink.Width(Text, Look.Body)) + Look.S(24);

    protected override bool Focusable => true;

    public void PerformClick()
    {
        if (Enabled)
            OnClick(EventArgs.Empty);
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new ButtonAccessible(this);

    protected override void Draw(Graphics graphics)
    {
        TrayPalette palette = Look.Palette;
        RectangleF shape = Shape;
        float radius = Look.S(4);
        Color fill;
        Color text;
        if (Kind == ButtonKind.Accent)
        {
            fill =
                !Enabled ? palette.Disabled
                : _pressed ? palette.AccentPressed
                : _hover ? palette.AccentHover
                : palette.Accent;
            text = palette.AccentText;
        }
        else if (Kind == ButtonKind.Subtle)
        {
            fill =
                !Enabled ? Color.Transparent
                : _pressed ? palette.SubtlePressed
                : _hover ? palette.SubtleHover
                : Color.Transparent;
            text = Enabled ? palette.Text : palette.Disabled;
        }
        else
        {
            fill =
                _pressed ? palette.FillPressed
                : _hover && Enabled ? palette.FillHover
                : palette.Fill;
            text =
                !Enabled ? palette.Disabled
                : _pressed ? palette.Secondary
                : palette.Text;
        }
        Ink.Fill(graphics, shape, radius, fill);
        if (Kind == ButtonKind.Standard || (Kind == ButtonKind.Accent && palette.Mode == TrayMode.System))
            Ink.Stroke(graphics, shape, radius, palette.Stroke, Math.Max(1, Look.S(1)));
        if (Glyph != Glyph.None)
            DrawGlyph(graphics, shape, text);
        else
            Ink.Text(graphics, Text, Look.Body, text, shape, StringAlignment.Center);
        DrawFocus(graphics, radius);
    }

    private void DrawGlyph(Graphics graphics, RectangleF shape, Color color)
    {
        // Drawn on a 16-unit grid centred in the button.
        float unit = Look.Scale;
        float x = shape.X + ((shape.Width - (16 * unit)) / 2);
        float y = shape.Y + ((shape.Height - (16 * unit)) / 2);
        PointF At(float gx, float gy) => new(x + (gx * unit), y + (gy * unit));
        using Pen pen = new(color, Math.Max(1f, 1.1f * unit))
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        switch (Glyph)
        {
            case Glyph.Copy:
                graphics.DrawLines(pen, [At(5.5f, 4.5f), At(5.5f, 2.5f), At(13.5f, 2.5f), At(13.5f, 10.5f), At(11.5f, 10.5f)]);
                using (GraphicsPath front = Ink.Rounded(new RectangleF(At(2.5f, 4.5f), new SizeF(9 * unit, 9 * unit)), 1.5f * unit))
                    graphics.DrawPath(pen, front);
                break;
            case Glyph.Done:
                graphics.DrawLines(pen, [At(3, 8.5f), At(6.5f, 12), At(13, 4.5f)]);
                break;
            case Glyph.Down:
                graphics.DrawLines(pen, [At(4, 6), At(8, 10), At(12, 6)]);
                break;
            case Glyph.Up:
                graphics.DrawLines(pen, [At(4, 10), At(8, 6), At(12, 10)]);
                break;
        }
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Enter or Keys.Space || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space)
        {
            _spaceDown = true;
            _pressed = true;
            Invalidate();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Enter)
        {
            e.Handled = true;
            PerformClick();
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space && _spaceDown)
        {
            _spaceDown = false;
            _pressed = false;
            Invalidate();
            e.Handled = true;
            PerformClick();
        }
        base.OnKeyUp(e);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _pressed = true;
            Invalidate();
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _pressed = false;
        Invalidate();
        base.OnMouseUp(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        Invalidate();
        base.OnGotFocus(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        _spaceDown = false;
        _pressed = false;
        Invalidate();
        base.OnLostFocus(e);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        Invalidate();
        base.OnTextChanged(e);
    }

    private sealed class ButtonAccessible(ButtonPart owner) : ControlAccessibleObject(owner)
    {
        public override string DefaultAction => HostText.Press;

        public override void DoDefaultAction() => owner.PerformClick();
    }
}

/// <summary>A line with a label and Windows 11's toggle switch at its end; the whole line toggles it.</summary>
internal sealed class SwitchPart : FlyoutPart
{
    private bool _on;
    private bool _hover;
    private bool _pressed;

    public SwitchPart(FlyoutLook look, string text)
        : base(look)
    {
        Text = text;
        AccessibleName = text;
        AccessibleRole = AccessibleRole.CheckButton;
        TabStop = true;
        SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, true);
    }

    /// <summary>Raised when the user toggles it; <see cref="On"/> is then the new state.</summary>
    public event EventHandler? Toggled;

    public bool On
    {
        get => _on;
        set
        {
            if (_on == value)
                return;
            _on = value;
            Invalidate();
            AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        }
    }

    protected override bool Focusable => true;

    public void Toggle()
    {
        if (!Enabled)
            return;
        On = !On;
        Toggled?.Invoke(this, EventArgs.Empty);
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new SwitchAccessible(this);

    protected override void Draw(Graphics graphics)
    {
        TrayPalette palette = Look.Palette;
        RectangleF shape = Shape;
        float radius = Look.S(4);
        Color text = Enabled ? palette.Text : palette.Disabled;
        Ink.Text(graphics, Text, Look.Body, text, shape, StringAlignment.Near);

        float width = Look.S(40);
        float height = Look.S(20);
        RectangleF track = new(shape.Right - width, shape.Y + ((shape.Height - height) / 2), width, height);
        float knob = Look.S(_pressed || _hover ? 14 : 12);
        float knobWidth = _pressed ? knob + Look.S(3) : knob;
        float inset = (height - knob) / 2;
        float knobX = _on ? track.Right - inset - knobWidth : track.X + inset;
        RectangleF thumb = new(knobX, track.Y + inset, knobWidth, knob);
        if (_on)
        {
            Color fill =
                !Enabled ? palette.Disabled
                : _pressed ? palette.AccentPressed
                : _hover ? palette.AccentHover
                : palette.Accent;
            Ink.Fill(graphics, track, height / 2, fill);
            Ink.Fill(graphics, thumb, knob / 2, palette.AccentText);
        }
        else
        {
            Color edge = Enabled ? palette.SwitchOff : palette.Disabled;
            if (_hover && Enabled)
                Ink.Fill(graphics, track, height / 2, palette.SubtleHover);
            Ink.Stroke(graphics, track, height / 2, edge, Math.Max(1, Look.S(1)));
            Ink.Fill(graphics, thumb, knob / 2, edge);
        }
        DrawFocus(graphics, radius);
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        Toggle();
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Enter or Keys.Space || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            e.Handled = true;
            Toggle();
        }
        base.OnKeyDown(e);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _pressed = true;
            Invalidate();
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _pressed = false;
        Invalidate();
        base.OnMouseUp(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        Invalidate();
        base.OnGotFocus(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        Invalidate();
        base.OnLostFocus(e);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Invalidate();
        base.OnEnabledChanged(e);
    }

    private sealed class SwitchAccessible(SwitchPart owner) : ControlAccessibleObject(owner)
    {
        public override AccessibleStates State => base.State | (owner.On ? AccessibleStates.Checked : AccessibleStates.None);

        public override string DefaultAction => owner.On ? HostText.TurnOff : HostText.TurnOn;

        public override void DoDefaultAction() => owner.Toggle();
    }
}
