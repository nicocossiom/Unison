using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Unison.Host;

/// <summary>What the tray's flyout and menu show of the host at a moment.</summary>
/// <param name="Look">What the host is doing.</param>
/// <param name="State">The host's state in words.</param>
/// <param name="Version">The host's version.</param>
/// <param name="Address">The computer's name and the port.</param>
/// <param name="Others">The computer's other addresses, with the port.</param>
/// <param name="Connected">Who is connected now, a line each.</param>
/// <param name="Note">A line about how the host takes drivers, when it has something to say.</param>
/// <param name="Elevated">Whether the host runs as administrator.</param>
/// <param name="CanChange">Whether its settings and starting at sign-in are the user's to change.</param>
/// <param name="StartsAtSignIn">Whether it starts at sign-in; null when that could not be read.</param>
/// <param name="RequireApproval">Whether remote computers must be approved before connecting.</param>
/// <param name="HasConnections">Whether any active network connection can be disconnected.</param>
internal sealed record TrayView(
    HostLook Look,
    string State,
    string Version,
    string Address,
    IReadOnlyList<string> Others,
    IReadOnlyList<string> Connected,
    string? Note,
    bool Elevated,
    bool CanChange,
    bool? StartsAtSignIn,
    bool RequireApproval = false,
    bool HasConnections = false
)
{
    public bool Paused => Look == HostLook.Paused;
}

/// <summary>What the tray's flyout and menu ask the host to do.</summary>
internal enum TrayCommand
{
    Pause,
    Restart,
    RestartAsAdministrator,
    StartAtSignIn,
    ToggleApproval,
    DisconnectAll,
    CopyConnectionInfo,
    ExportConnectionFile,
    Settings,
    OpenLog,
    OpenFiles,
    Quit,
}

/// <summary>
/// The host's flyout, opened by a click on its icon in the notification area, as Windows 11's own (volume, network):
/// above the icon, or beside it with the taskbar on another edge; Windows' backdrop, corners and light or dark mode
/// where Windows has them, the system's colours where not. It closes when it loses the focus, or on Esc.
/// </summary>
internal sealed class TrayFlyout : Form
{
    private const int Width100 = 360;
    private const int Margin100 = 16;

    private readonly Func<TrayView> _view;
    private readonly Action<TrayCommand> _run;
    private readonly ToolTip _tips = new();
    private readonly Timer _refresh = new() { Interval = 1000 };
    private readonly Timer _entrance = new() { Interval = 10 };
    private readonly Stopwatch _entering = new();
    private readonly List<TextPart> _connected = [];
    private readonly List<(TextPart Text, ButtonPart Copy)> _others = [];
    private readonly List<int> _dividers = [];
    private FlyoutLook _look;
    private Rectangle _anchor;
    private TrayView _shown;
    private bool _expanded;
    private int _footerTop;
    private Point _resting;
    private Edge _edge;

    private readonly TextPart _title;
    private readonly TextPart _version;
    private readonly TextPart _state;
    private readonly TextPart _address;
    private readonly ButtonPart _copy;
    private readonly ButtonPart _expand;
    private readonly TextPart _note;
    private readonly ButtonPart _copyInfo;
    private readonly ButtonPart _exportFile;
    private readonly TextPart _connectedTitle;
    private readonly ButtonPart _disconnectAll;
    private readonly ButtonPart _pause;
    private readonly ButtonPart _restart;
    private readonly ButtonPart _restartElevated;
    private readonly SwitchPart _signIn;
    private readonly ButtonPart _settings;
    private readonly ButtonPart _log;
    private readonly ButtonPart _files;
    private readonly ButtonPart _quit;

    /// <param name="view">What to show, asked again each second while open.</param>
    /// <param name="run">Does what a button asks.</param>
    /// <param name="anchor">The icon's rectangle on the screen.</param>
    /// <param name="mode">The colours.</param>
    /// <param name="dpi">The scale of the monitor the flyout opens on.</param>
    public TrayFlyout(Func<TrayView> view, Action<TrayCommand> run, Rectangle anchor, TrayMode mode, int dpi)
    {
        _view = view;
        _run = run;
        _anchor = anchor;
        _look = new FlyoutLook(TrayPalette.For(mode), dpi);
        _shown = view();

        Text = "Unison Host";
        AccessibleName = Text;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);

        _title = Line(bold: true);
        _title.Line = "Unison Host";
        _version = Line(small: true, quiet: true);
        _version.RightAligned = true;
        _state = Line();
        _address = Line(quiet: true);
        _copy = Button(ButtonKind.Subtle, "", HostText.Copy + _shown.Address, HostText.CopyLabel);
        _copy.Glyph = Glyph.Copy;
        _copy.Click += (_, _) => Copy(_copy, _shown.Address);
        _expand = Button(ButtonKind.Subtle, "", HostText.OtherAddresses, HostText.OtherAddresses);
        _expand.Glyph = Glyph.Down;
        _expand.Click += (_, _) =>
        {
            _expanded = !_expanded;
            _expand.Glyph = _expanded ? Glyph.Up : Glyph.Down;
            Arrange();
        };
        foreach (string other in _shown.Others)
        {
            TextPart text = Line(quiet: true);
            text.Line = other;
            ButtonPart copy = Button(ButtonKind.Subtle, "", HostText.Copy + other, HostText.CopyLabel);
            copy.Glyph = Glyph.Copy;
            copy.Click += (_, _) => Copy(copy, other);
            _others.Add((text, copy));
        }
        _note = Line(small: true, quiet: true);
        _copyInfo = Button(ButtonKind.Standard, HostText.CopyConnectionInfo, tip: HostText.CopyJsonConnectionInfoToClipboard);
        _copyInfo.Click += (_, _) => CopyConnectionInfo();
        _exportFile = Button(ButtonKind.Standard, HostText.ExportFilePrompt, HostText.ExportConnectionFile, HostText.ExportUnisonhostJsonFile);
        _exportFile.Click += (_, _) => Do(TrayCommand.ExportConnectionFile, close: true);
        _connectedTitle = Line(small: true, quiet: true);
        _connectedTitle.Line = HostText.Connected;
        _disconnectAll = Button(ButtonKind.Standard, HostText.DisconnectAll);
        _disconnectAll.Click += (_, _) => Do(TrayCommand.DisconnectAll);

        _pause = Button(ButtonKind.Accent, HostText.Pause);
        _pause.Click += (_, _) => Do(TrayCommand.Pause);
        _restart = Button(ButtonKind.Standard, HostText.Restart);
        _restart.Click += (_, _) => Do(TrayCommand.Restart);
        _restartElevated = Button(ButtonKind.Standard, HostText.RestartAsAdministrator);
        _restartElevated.Click += (_, _) => Do(TrayCommand.RestartAsAdministrator);
        _signIn = new SwitchPart(_look, HostText.StartAtSignIn);
        _signIn.Toggled += (_, _) => _run(TrayCommand.StartAtSignIn);
        Controls.Add(_signIn);

        _settings = Button(ButtonKind.Subtle, HostText.Settings, HostText.Settings);
        _settings.Click += (_, _) => Do(TrayCommand.Settings, close: true);
        _log = Button(ButtonKind.Subtle, HostText.Log, HostText.OpenTheLog);
        _log.Click += (_, _) => Do(TrayCommand.OpenLog, close: true);
        _files = Button(ButtonKind.Subtle, HostText.Files, HostText.OpenTheFilesFolder);
        _files.Click += (_, _) => Do(TrayCommand.OpenFiles, close: true);
        _quit = Button(ButtonKind.Subtle, HostText.Quit, HostText.QuitTheHost);
        _quit.Click += (_, _) => Do(TrayCommand.Quit, close: true);
        foreach (ButtonPart footer in new[] { _settings, _log, _files, _quit })
            footer.OnFooter = true;

        Fill(_shown);
        Arrange();
        _refresh.Tick += (_, _) => Renew(_view());
        _entrance.Tick += (_, _) => Slide();
        ActiveControl = _pause;
    }

    private enum Edge
    {
        Bottom,
        Top,
        Left,
        Right,
    }

    /// <summary>Whether it closed because it lost the focus, rather than by a key or a button.</summary>
    public bool ClosedByLeaving { get; private set; }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: not in Alt+Tab
            if (!TrayTheme.RoundedByWindows)
                parameters.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return parameters;
        }
    }

    /// <summary>Opens it at its place, sliding in from the taskbar as Windows' flyouts do.</summary>
    public void Open()
    {
        if (!IsHandleCreated)
            CreateHandle();
        Point start = _resting;
        int offset = _look.S(12);
        bool animate = TrayTheme.Animates();
        if (animate)
        {
            start = _edge switch
            {
                Edge.Top => new Point(_resting.X, _resting.Y - offset),
                Edge.Left => new Point(_resting.X - offset, _resting.Y),
                Edge.Right => new Point(_resting.X + offset, _resting.Y),
                _ => new Point(_resting.X, _resting.Y + offset),
            };
            Opacity = 0;
        }
        Location = start;
        Show();
        Activate();
        _refresh.Start();
        if (animate)
        {
            _entering.Restart();
            _entrance.Start();
        }
    }

    /// <summary>A picture of the flyout as it is drawn, for checking how it looks.</summary>
    public Bitmap Picture()
    {
        Bitmap picture = new(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using Graphics graphics = Graphics.FromImage(picture);
        graphics.Clear(_look.Under(footer: false));
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        DrawBackground(graphics);
        foreach (FlyoutPart part in Controls.OfType<FlyoutPart>().Where(each => each.Shown).Reverse())
            part.DrawAt(graphics);
        return picture;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TrayTheme.Dress(Handle, _look.Palette.Mode);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!Visible || IsDisposed)
            return;
        ClosedByLeaving = true;
        Close();
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Close();
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using Surface surface = new(ClientSize.Width, ClientSize.Height);
        surface.Draw(_look.Under(footer: false), DrawBackground);
        surface.CopyTo(e.Graphics);
    }

    protected override void WndProc(ref Message m)
    {
        const int WmDpiChanged = 0x02E0;
        if (m.Msg == WmDpiChanged)
        {
            int dpi = (int)((long)m.WParam & 0xFFFF);
            if (dpi > 0 && dpi != _look.Dpi)
                Rescale(dpi);
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refresh.Dispose();
            _entrance.Dispose();
            _tips.Dispose();
            _look.Dispose();
        }
        base.Dispose(disposing);
    }

    private TextPart Line(bool bold = false, bool small = false, bool quiet = false)
    {
        TextPart part = new(_look)
        {
            Bold = bold,
            Small = small,
            Quiet = quiet,
        };
        Controls.Add(part);
        return part;
    }

    private ButtonPart Button(ButtonKind kind, string text, string? name = null, string? tip = null)
    {
        ButtonPart part = new(_look, kind, text, name);
        if (tip is not null)
            _tips.SetToolTip(part, tip);
        Controls.Add(part);
        return part;
    }

    private void Do(TrayCommand command, bool close = false)
    {
        if (close)
            Close();
        _run(command);
        if (!close && !IsDisposed)
            Renew(_view());
    }

    private void Copy(ButtonPart button, string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException)
        {
            // The clipboard is held by another program: nothing copied, nothing shown.
            return;
        }
        button.Glyph = Glyph.Done;
        Timer back = new() { Interval = 1500 };
        back.Tick += (_, _) =>
        {
            back.Dispose();
            if (!button.IsDisposed)
                button.Glyph = Glyph.Copy;
        };
        back.Start();
    }

    private void CopyConnectionInfo()
    {
        _run(TrayCommand.CopyConnectionInfo);
        _copyInfo.Text = HostText.CopiedLabel;
        Timer back = new() { Interval = 1500 };
        back.Tick += (_, _) =>
        {
            back.Dispose();
            if (!_copyInfo.IsDisposed)
                _copyInfo.Text = HostText.CopyConnectionInfo;
        };
        back.Start();
    }

    /// <summary>Puts the host's state in the parts; true when the lines changed and the parts need placing again.</summary>
    private bool Fill(TrayView view)
    {
        bool moved =
            _shown.Connected.Count != view.Connected.Count
            || _shown.HasConnections != view.HasConnections
            || _shown.Note != view.Note
            || _connected.Count != view.Connected.Count;
        _shown = view;
        _version.Line = view.Elevated ? (HostText.Spanish ? $"{view.Version} · administrador" : $"{view.Version} · administrator") : view.Version;
        _state.Line = view.State;
        _state.Dot = view.Look switch
        {
            HostLook.Idle => TrayIcons.Ready,
            HostLook.Paused => TrayIcons.Grey,
            _ => TrayIcons.Busy,
        };
        _state.Invalidate();
        _address.Line = view.Address;
        _note.Line = view.Note ?? "";
        _note.Shown = view.Note is not null;
        _pause.Text = view.Paused ? HostText.Resume : HostText.Pause;
        _pause.AccessibleName = _pause.Text;
        _restartElevated.Shown = !view.Elevated;
        _signIn.Shown = view.CanChange;
        _signIn.Enabled = view.StartsAtSignIn is not null;
        _signIn.On = view.StartsAtSignIn == true;
        _settings.Shown = view.CanChange;
        _expand.Shown = view.Others.Count > 0;

        while (_connected.Count > view.Connected.Count)
        {
            TextPart last = _connected[_connected.Count - 1];
            _connected.RemoveAt(_connected.Count - 1);
            Controls.Remove(last);
            last.Dispose();
        }
        while (_connected.Count < view.Connected.Count)
            _connected.Add(Line());
        for (int i = 0; i < view.Connected.Count; i++)
            _connected[i].Line = view.Connected[i];
        _connectedTitle.Shown = view.Connected.Count > 0 || view.HasConnections;
        _disconnectAll.Shown = view.HasConnections;
        return moved;
    }

    private void Renew(TrayView view)
    {
        if (Fill(view))
            Arrange();
    }

    /// <summary>Places the parts top to bottom, then the window at its place by the icon.</summary>
    private void Arrange()
    {
        FlyoutLook look = _look;
        int width = look.S(Width100);
        int margin = look.S(Margin100);
        int inner = width - (2 * margin);
        int line = look.S(20);
        int small = look.S(16);
        int button = look.S(32);
        int glyph = look.S(28);
        int y = margin;
        _dividers.Clear();

        int versionWidth = _version.TextWidth + look.S(4);
        _version.Place(width - margin - versionWidth, y, versionWidth, line);
        _title.Place(margin, y, inner - versionWidth - look.S(8), line);
        y += line + look.S(12);

        _state.Place(margin, y, inner, line);
        y += line + look.S(4);

        int glyphs = _expand.Shown ? (2 * glyph) + look.S(4) : glyph;
        _address.Place(margin, y, inner - glyphs - look.S(8), glyph);
        _copy.Place(width - margin - glyphs, y, glyph, glyph);
        if (_expand.Shown)
            _expand.Place(width - margin - glyph, y, glyph, glyph);
        y += glyph;
        foreach ((TextPart text, ButtonPart copy) in _others)
        {
            text.Shown = _expanded;
            copy.Shown = _expanded;
            if (!_expanded)
                continue;
            text.Place(margin, y, inner - glyphs - look.S(8), glyph);
            copy.Place(width - margin - glyphs, y, glyph, glyph);
            y += glyph;
        }
        if (_note.Shown)
        {
            y += look.S(4);
            _note.Place(margin, y, inner, small);
            y += small;
        }
        y += look.S(10);
        {
            int shareGap = look.S(8);
            int copyWidth = (int)Math.Ceiling(Ink.Width(HostText.CopyConnectionInfo, look.Body)) + look.S(24);
            int exportWidth = inner - copyWidth - shareGap;
            _copyInfo.Place(margin, y, copyWidth, button);
            _exportFile.Place(margin + copyWidth + shareGap, y, exportWidth, button);
            y += button;
        }
        y += look.S(16);

        if (_connected.Count > 0 || _disconnectAll.Shown)
        {
            _dividers.Add(y);
            y += look.S(16);
            _connectedTitle.Place(margin, y, inner, small);
            y += small + look.S(4);
            foreach (TextPart each in _connected)
            {
                each.Place(margin, y, inner, line);
                y += line + look.S(4);
            }
            if (_disconnectAll.Shown)
            {
                y += look.S(4);
                _disconnectAll.Place(margin, y, inner, button);
                y += button + look.S(4);
            }
            y += look.S(12);
        }

        _dividers.Add(y);
        y += look.S(16);
        // The commands fill the line, each as wide as its text and an even share of what is left.
        ButtonPart[] commands = [.. new[] { _pause, _restart, _restartElevated }.Where(each => each.Shown)];
        int gap = look.S(8);
        int[] texts = [.. commands.Select(each => (int)Math.Ceiling(Ink.Width(each.Text, look.Body)))];
        int left = inner - ((commands.Length - 1) * gap) - texts.Sum();
        int x = margin;
        for (int i = 0; i < commands.Length; i++)
        {
            int share = left / (commands.Length - i);
            int needed = texts[i] + share;
            left -= share;
            commands[i].Place(x, y, needed, button);
            x += needed + gap;
        }
        y += button + look.S(12);
        if (_signIn.Shown)
        {
            _signIn.Place(margin, y, inner, button);
            y += button + look.S(12);
        }
        y += look.S(4);

        _footerTop = y;
        int footerButton = button;
        int footerY = y + look.S(8);
        x = margin - look.S(8);
        foreach (ButtonPart each in new[] { _settings, _log, _files }.Where(each => each.Shown))
        {
            each.Place(x, footerY, each.NeededWidth, footerButton);
            x += each.NeededWidth + look.S(8);
        }
        _quit.Place(width - margin + look.S(8) - _quit.NeededWidth, footerY, _quit.NeededWidth, footerButton);
        int height = footerY + footerButton + look.S(8);

        Size size = new(width, height);
        _resting = Place(_anchor, size, look.S(12), out _edge);
        if (_entrance.Enabled)
        {
            _entrance.Stop();
            Opacity = 1;
        }
        Bounds = new Rectangle(_resting, size);
        Invalidate(true);
    }

    private void DrawBackground(Graphics graphics)
    {
        TrayPalette palette = _look.Palette;
        Rectangle footer = new(0, _footerTop, ClientSize.Width, ClientSize.Height - _footerTop);
        using (SolidBrush fill = new(_look.Under(footer: true)))
        {
            System.Drawing.Drawing2D.CompositingMode was = graphics.CompositingMode;
            graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            graphics.FillRectangle(fill, footer);
            graphics.CompositingMode = was;
        }
        int margin = _look.S(Margin100);
        int thickness = Math.Max(1, _look.S(1));
        using SolidBrush line = new(palette.Divider);
        foreach (int y in _dividers)
            graphics.FillRectangle(line, margin, y, ClientSize.Width - (2 * margin), thickness);
        graphics.FillRectangle(line, 0, _footerTop, ClientSize.Width, thickness);
        if (!TrayTheme.RoundedByWindows)
        {
            // Windows 10 and older draw no edge around a borderless window.
            Color edge = palette.Mode == TrayMode.System ? SystemColors.WindowFrame : palette.Stroke;
            using Pen pen = new(Color.FromArgb(255, edge.A == 255 ? edge : Over(palette.Back, edge)));
            graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }
    }

    private static Color Over(Color back, Color top)
    {
        float a = top.A / 255f;
        return Color.FromArgb(
            (int)((top.R * a) + (back.R * (1 - a))),
            (int)((top.G * a) + (back.G * (1 - a))),
            (int)((top.B * a) + (back.B * (1 - a)))
        );
    }

    private void Slide()
    {
        const double Duration = 150;
        double t = Math.Min(1, _entering.Elapsed.TotalMilliseconds / Duration);
        double eased = 1 - Math.Pow(1 - t, 3);
        int offset = (int)Math.Round(_look.S(12) * (1 - eased));
        Location = _edge switch
        {
            Edge.Top => new Point(_resting.X, _resting.Y - offset),
            Edge.Left => new Point(_resting.X - offset, _resting.Y),
            Edge.Right => new Point(_resting.X + offset, _resting.Y),
            _ => new Point(_resting.X, _resting.Y + offset),
        };
        Opacity = eased;
        if (t >= 1)
            _entrance.Stop();
    }

    private void Rescale(int dpi)
    {
        FlyoutLook old = _look;
        _look = new FlyoutLook(old.Palette, dpi);
        foreach (FlyoutPart part in Controls.OfType<FlyoutPart>())
            part.Look = _look;
        old.Dispose();
        Arrange();
    }

    /// <summary>
    /// Where the flyout goes: centred on the icon and against the taskbar's edge of the work area, a gap away; above
    /// the icon when the icon is inside the work area (the hidden icons' panel, a taskbar that hides itself).
    /// </summary>
    private static Point Place(Rectangle anchor, Size size, int gap, out Edge edge)
    {
        Point centre = new(anchor.X + (anchor.Width / 2), anchor.Y + (anchor.Height / 2));
        Rectangle work = Screen.FromPoint(centre).WorkingArea;
        int x = centre.X - (size.Width / 2);
        int y = centre.Y - (size.Height / 2);
        if (anchor.Top >= work.Bottom)
        {
            edge = Edge.Bottom;
            y = work.Bottom - gap - size.Height;
        }
        else if (anchor.Bottom <= work.Top)
        {
            edge = Edge.Top;
            y = work.Top + gap;
        }
        else if (anchor.Right <= work.Left)
        {
            edge = Edge.Left;
            x = work.Left + gap;
        }
        else if (anchor.Left >= work.Right)
        {
            edge = Edge.Right;
            x = work.Right - gap - size.Width;
        }
        else
        {
            edge = Edge.Bottom;
            y = anchor.Top - gap - size.Height;
            if (y < work.Top + gap)
            {
                edge = Edge.Top;
                y = anchor.Bottom + gap;
            }
        }
        x = Math.Max(work.Left + gap, Math.Min(x, work.Right - gap - size.Width));
        y = Math.Max(work.Top + gap, Math.Min(y, work.Bottom - gap - size.Height));
        return new Point(x, y);
    }
}
