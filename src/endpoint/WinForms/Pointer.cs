using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Protocol;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// The endpoint's own cursor, for people watching a run: before each action it glides to the action's target, outlines
/// it, shows the press, then the action runs; the step's caption is shown beside it. Drawn in windows of its own that
/// let the mouse through and never take the focus, just above the app's window it acts on, so another app in front
/// covers it; not the real cursor, which stays where it is. Left out of the endpoint's screenshots. It hides after a
/// moment without actions, and starts its next glide from where the last cursor of any app was, so several apps driven
/// in turn show one cursor going from one to the next.
/// </summary>
/// <remarks>Its methods are called from the endpoint's connections; its windows live on the UI thread.</remarks>
internal sealed class Pointer : IDisposable
{
    // The arrow's tip is at this point of its window, so that the press's ring fits around it.
    private const int Tip = 28;
    private const int Size = 84;

    private static readonly Color Accent = Color.FromArgb(0xDF, 0x00, 0x24);

    /// <summary>How long it stays after an action before it hides.</summary>
    private const int IdleMs = 1500;

    private readonly UiThread _ui;
    private readonly Func<IntPtr, bool> _ours;
    private readonly SemaphoreSlim _one = new(1, 1);
    private IntPtr _window;
    private int _actions;
    private Overlay? _arrow;
    private Overlay? _outline;
    private Overlay? _caption;
    private Point? _at;
    private string? _text;

    /// <param name="ui">The app's UI thread.</param>
    /// <param name="ours">Whether a window is one of the endpoint's overlays, this cursor's or others.</param>
    public Pointer(UiThread ui, Func<IntPtr, bool> ours)
    {
        _ui = ui;
        _ours = ours;
    }

    /// <summary>Whether it shows; nothing is drawn while false.</summary>
    public bool Shown { get; private set; }

    /// <summary>How slowly it goes: its glide, its hold on a target and its press.</summary>
    public Pace Pace { get; private set; } = Pace.Full;

    /// <summary>The windows it draws in: not the app's, so screenshots leave them out.</summary>
    public bool Owns(IntPtr window) =>
        window != IntPtr.Zero && (window == _arrow?.Handle || window == _outline?.Handle || window == _caption?.Handle);

    /// <summary>Goes at a pace: shown when slower than full speed.</summary>
    public void SetPace(Pace pace)
    {
        Pace = pace;
        bool shown = pace.Shown;
        Shown = shown;
        if (!shown)
            _ui.Post(() =>
            {
                _arrow?.Hide();
                _outline?.Hide();
                _caption?.Hide();
            });
    }

    /// <summary>The caption shown beside it from now on; null for none.</summary>
    public void Caption(string? text)
    {
        _text = string.IsNullOrWhiteSpace(text) ? null : text;
        // Only beside a cursor showing now: a cursor hidden after its last action shows the caption when it next moves.
        if (Shown && _at is { } at)
            _ui.Post(() =>
            {
                if (_arrow is { Visible: true })
                    DrawCaption(at);
            });
    }

    /// <summary>
    /// Glides to the middle of a target (on the screen, in physical pixels), outlines it, holds there (the pace's hold,
    /// or <paramref name="holdMs"/>), shows the press; done when the action may run. Nothing when not shown.
    /// </summary>
    public async Task PointAtAsync(Rectangle target, CancellationToken cancellation, int? holdMs = null)
    {
        if (!Shown || target.Width <= 0 || target.Height <= 0)
            return;
        await _one.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _actions);
            Point to = new(target.Left + (target.Width / 2), target.Top + (target.Height / 2));
            // From where the last cursor of any of the computer's apps was, if that is newer than this one's.
            Point from =
                SharedPosition.Read(_at) ?? _at ?? await _ui.InvokeAsync(() => Cursor.Position, cancellation).ConfigureAwait(false);
            await _ui.InvokeAsync(
                    () =>
                    {
                        _arrow ??= new Overlay();
                        _outline ??= new Overlay();
                        _caption ??= new Overlay();
                        _outline.Hide();
                        _window = Overlay.AppWindowAt(to, _ours);
                        DrawArrow(from, 0);
                        Stack();
                    },
                    cancellation
                )
                .ConfigureAwait(false);

            // Eased in and out: slow from rest, fast on the way, slow to stop.
            double distance = Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2));
            Pace pace = Pace;
            int glide = distance < 4 ? 0 : (int)Math.Max(Math.Min(120, pace.GlideMs), pace.GlideMs * Math.Min(1, 0.35 + (distance / 900)));
            DateTime start = DateTime.UtcNow;
            while (glide > 0)
            {
                double share = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / glide);
                double eased = share < 0.5 ? 4 * share * share * share : 1 - (Math.Pow((-2 * share) + 2, 3) / 2);
                Point now = new((int)(from.X + ((to.X - from.X) * eased)), (int)(from.Y + ((to.Y - from.Y) * eased)));
                await _ui.InvokeAsync(() => MoveArrow(now), cancellation).ConfigureAwait(false);
                if (share >= 1)
                    break;
                await Task.Delay(15, cancellation).ConfigureAwait(false);
            }
            _at = to;
            SharedPosition.Write(to);
            await _ui.InvokeAsync(
                    () =>
                    {
                        MoveArrow(to);
                        DrawOutline(target);
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            await Task.Delay(holdMs ?? pace.HoldMs, cancellation).ConfigureAwait(false);
            // The press: a ring opening around the tip.
            for (int frame = 1; frame <= 6; frame++)
            {
                int ring = frame;
                await _ui.InvokeAsync(() => DrawArrow(to, ring), cancellation).ConfigureAwait(false);
                await Task.Delay(pace.PressFrameMs, cancellation).ConfigureAwait(false);
            }
            await _ui.InvokeAsync(() => DrawArrow(to, 0), cancellation).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Moves to a point of the screen at once, without an outline or a press, as a drag on its way does; on the UI
    /// thread. Nothing when not shown.
    /// </summary>
    public void Follow(Point to)
    {
        if (!Shown || _arrow is null)
            return;
        Interlocked.Increment(ref _actions);
        _outline?.Hide();
        if (!_arrow.Visible)
            DrawArrow(to, 0);
        MoveArrow(to);
        _at = to;
        SharedPosition.Write(to);
    }

    /// <summary>Takes the outline away once the action ran; the cursor itself goes after a moment without another.</summary>
    public void Done()
    {
        if (!Shown)
            return;
        _ui.Post(() => _outline?.Hide());
        int action = Volatile.Read(ref _actions);
        _ = Task.Delay(IdleMs)
            .ContinueWith(
                _ =>
                {
                    if (Volatile.Read(ref _actions) == action)
                        _ui.Post(() =>
                        {
                            _arrow?.Hide();
                            _caption?.Hide();
                        });
                },
                TaskScheduler.Default
            );
    }

    /// <summary>The cursor's windows just above the app's window it is on: the caption highest, then the arrow, the outline.</summary>
    private void Stack() => Overlay.StackAbove(_window, _ours, _caption, _arrow, _outline);

    public void Dispose() =>
        _ui.Post(() =>
        {
            _arrow?.DestroyHandle();
            _outline?.DestroyHandle();
            _caption?.DestroyHandle();
        });

    // ---- Drawing ----------------------------------------------------------------------------------------------------

    /// <summary>The display's scale at a point of the screen: 1 at 96 DPI.</summary>
    private static float Scale(Point at)
    {
        try
        {
            IntPtr monitor = MonitorFromPoint(at, 2);
            if (GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0)
                return Math.Max(1f, dpi / 96f);
        }
        catch (EntryPointNotFoundException)
        {
            // Before Windows 8.1.
        }
        using Graphics screen = Graphics.FromHwnd(IntPtr.Zero);
        return Math.Max(1f, screen.DpiX / 96f);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point at, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    private void MoveArrow(Point at)
    {
        _arrow!.MoveTo(new Point(at.X - (int)(Tip * _arrow.Scale), at.Y - (int)(Tip * _arrow.Scale)));
        if (_text is not null && _caption!.Visible)
            _caption.MoveTo(OnScreen(CaptionAt(at), _caption.Size, at));
        // On its way it may pass over another of the app's windows; it stays with the one it goes to.
        Stack();
    }

    private void DrawArrow(Point at, int ring)
    {
        float scale = Scale(at);
        int size = (int)(Size * scale);
        using Bitmap bitmap = new(size, size, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.ScaleTransform(scale, scale);
            if (ring > 0)
            {
                float radius = 6 + (ring * 4.5f);
                int alpha = 220 - (ring * 30);
                using Pen pen = new(Color.FromArgb(alpha, Accent), 3f);
                graphics.DrawEllipse(pen, Tip - radius, Tip - radius, radius * 2, radius * 2);
                using SolidBrush fill = new(Color.FromArgb(alpha / 3, Accent));
                graphics.FillEllipse(fill, Tip - radius, Tip - radius, radius * 2, radius * 2);
            }
            // The arrow: the system's shape, larger, white with a dark rim and a soft shadow.
            PointF[] arrow = [new(0, 0), new(0, 25), new(6, 19.5f), new(10.5f, 29), new(14.5f, 27), new(10.2f, 18), new(18, 18)];
            graphics.TranslateTransform(Tip, Tip);
            using (GraphicsPath shadow = new())
            {
                shadow.AddPolygon(Array.ConvertAll(arrow, point => new PointF(point.X + 2, point.Y + 2.5f)));
                using SolidBrush brush = new(Color.FromArgb(70, 0, 0, 0));
                graphics.FillPath(brush, shadow);
            }
            using GraphicsPath path = new();
            path.AddPolygon(arrow);
            graphics.FillPath(Brushes.White, path);
            using Pen rim = new(Color.FromArgb(0x20, 0x20, 0x20), 1.6f) { LineJoin = LineJoin.Round };
            graphics.DrawPath(rim, path);
        }
        _arrow!.Scale = scale;
        _arrow.Draw(bitmap, new Point(at.X - (int)(Tip * scale), at.Y - (int)(Tip * scale)));
        if (_text is not null)
            DrawCaption(at);
        else
            _caption?.Hide();
    }

    private void DrawOutline(Rectangle target)
    {
        float scale = Scale(target.Location);
        int margin = (int)(4 * scale);
        Rectangle around = Rectangle.Inflate(target, margin, margin);
        using Bitmap bitmap = new(Math.Max(1, around.Width), Math.Max(1, around.Height), PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float width = 2.5f * scale;
            RectangleF box = new(width / 2, width / 2, around.Width - width - 1, around.Height - width - 1);
            using GraphicsPath path = Rounded(box, 6 * scale);
            using SolidBrush fill = new(Color.FromArgb(28, Accent));
            graphics.FillPath(fill, path);
            using Pen pen = new(Color.FromArgb(230, Accent), width);
            graphics.DrawPath(pen, path);
        }
        _outline!.Draw(bitmap, around.Location);
        Stack();
    }

    /// <summary>The caption where it fits on the cursor's screen: to the cursor's left, or above it, where it would run off.</summary>
    private static Point OnScreen(Point wanted, Size size, Point cursor)
    {
        Rectangle area = Screen.FromPoint(cursor).WorkingArea;
        int x = wanted.X + size.Width > area.Right ? Math.Max(area.Left, cursor.X - size.Width - 8) : wanted.X;
        int y = wanted.Y + size.Height > area.Bottom ? Math.Max(area.Top, cursor.Y - size.Height - 8) : wanted.Y;
        return new Point(x, y);
    }

    private Point CaptionAt(Point at) => new(at.X + (int)(22 * (_arrow?.Scale ?? 1)), at.Y + (int)(30 * (_arrow?.Scale ?? 1)));

    private void DrawCaption(Point at)
    {
        if (_text is null)
        {
            _caption?.Hide();
            return;
        }
        DrawLabel(_text, CaptionAt(at), at);
    }

    /// <summary>Outlines a control with its name beside it, for a person choosing one; on the UI thread.</summary>
    public void Mark(Rectangle target, string label)
    {
        _outline ??= new Overlay();
        _caption ??= new Overlay();
        Point middle = new(target.Left + (target.Width / 2), target.Top + (target.Height / 2));
        _window = Overlay.AppWindowAt(middle, _ours);
        DrawOutline(target);
        DrawLabel(label, new Point(target.Left, target.Bottom + (int)(6 * Scale(middle))), middle);
        Stack();
    }

    /// <summary>Takes away what <see cref="Mark"/> drew; on the UI thread.</summary>
    public void Unmark()
    {
        _outline?.Hide();
        _caption?.Hide();
    }

    private void DrawLabel(string label, Point wanted, Point at)
    {
        _caption ??= new Overlay();
        float scale = Scale(at);
        using Font font = new("Segoe UI", 10.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        SizeF text;
        using (Bitmap probe = new(1, 1))
        using (Graphics measure = Graphics.FromImage(probe))
            text = measure.MeasureString(label, font, (int)(420 * scale));
        int padX = (int)(10 * scale);
        int padY = (int)(6 * scale);
        using Bitmap bitmap = new((int)text.Width + (2 * padX) + 2, (int)text.Height + (2 * padY) + 2, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using GraphicsPath path = Rounded(new RectangleF(0.5f, 0.5f, bitmap.Width - 1.5f, bitmap.Height - 1.5f), 6 * scale);
            using SolidBrush back = new(Color.FromArgb(235, 0x22, 0x22, 0x22));
            graphics.FillPath(back, path);
            using SolidBrush bar = new(Accent);
            graphics.FillRectangle(bar, 0, padY, 3 * scale, bitmap.Height - (2 * padY));
            graphics.DrawString(label, font, Brushes.White, new RectangleF(padX, padY, text.Width + 1, text.Height + 1));
        }
        _caption.Draw(bitmap, OnScreen(wanted, bitmap.Size, at));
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
}

/// <summary>
/// Where the last cursor of any app on the computer was, and when: shared memory every endpoint reads and writes, so
/// a cursor starts where the previous one, maybe another app's, stopped.
/// </summary>
internal static class SharedPosition
{
    private static readonly System.IO.MemoryMappedFiles.MemoryMappedFile? Memory = Open();
    private static long _written;

    private static System.IO.MemoryMappedFiles.MemoryMappedFile? Open()
    {
        try
        {
            return System.IO.MemoryMappedFiles.MemoryMappedFile.CreateOrOpen("Unison.Pointer", 16);
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Write(Point at)
    {
        if (Memory is null)
            return;
        using System.IO.MemoryMappedFiles.MemoryMappedViewAccessor view = Memory.CreateViewAccessor();
        _written = DateTime.UtcNow.Ticks;
        view.Write(0, at.X);
        view.Write(4, at.Y);
        view.Write(8, _written);
    }

    /// <summary>The last position any app wrote, if another wrote it after this one did; null otherwise.</summary>
    public static Point? Read(Point? own)
    {
        if (Memory is null)
            return null;
        using System.IO.MemoryMappedFiles.MemoryMappedViewAccessor view = Memory.CreateViewAccessor();
        long when = view.ReadInt64(8);
        if (when == 0 || (own is not null && when <= _written))
            return null;
        return new Point(view.ReadInt32(0), view.ReadInt32(4));
    }
}
