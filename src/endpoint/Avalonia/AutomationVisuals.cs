using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.VisualTree;
using Unison.Protocol;

namespace Unison.Endpoint.Avalonia;

/// <summary>
/// What a person watching a run sees, drawn inside each window's own overlay layer, which the mouse goes through: so it
/// follows its window, is covered by whatever covers it and can never show over another app. A cursor that glides to
/// the part acted on, outlines it and shows the press, with the step's caption beside it, hidden after a moment without
/// actions; the keys pressed and the text typed, in a pill near the bottom of the window, fading a moment after the last
/// key; and a red frame with a tag on every window while a driver is connected. Left out of screenshots.
/// </summary>
/// <remarks>Its drawing is on the UI thread; <see cref="PointAtAsync"/> is called from the endpoint's connections.</remarks>
internal sealed class AutomationVisuals : IDisposable
{
    private const int IdleMs = 1500;

    /// <summary>How long the keys stay after the last one, before they fade.</summary>
    private const int KeysMs = 1000;

    /// <summary>How many characters typed the keys show: the last ones.</summary>
    private const int TypedShown = 24;

    private readonly UiThread _ui;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly ConditionalWeakTable<TopLevel, AutomationLayer> _layers = [];
    private readonly List<WeakReference<AutomationLayer>> _all = [];
    private AutomationLayer? _cursorLayer;
    private AutomationLayer? _markLayer;
    private PixelPoint? _at;
    private string? _step;
    private double _pace;
    private bool _frameShown;
    private int _actions;
    private int _keys;
    private string _typed = "";

    public AutomationVisuals(UiThread ui) => _ui = ui;

    /// <summary>
    /// How slowly actions go; the cursor and the keys show when slower than full speed. Read from any thread; set it
    /// with <see cref="SetPace"/>.
    /// </summary>
    public Pace Pace => new(Volatile.Read(ref _pace));

    /// <summary>Whether the cursor is shown; nothing of it is drawn while false.</summary>
    public bool CursorShown => Pace.Shown;

    /// <summary>Changes the pace; at full speed the cursor and the keys are taken away. On any thread.</summary>
    public void SetPace(Pace pace)
    {
        Volatile.Write(ref _pace, pace.Factor);
        if (!pace.Shown)
            _ui.Post(() =>
            {
                HideCursor();
                HideKeys();
            });
    }

    /// <summary>Shows or hides the frame on every window.</summary>
    public void ShowFrame(bool shown)
    {
        _frameShown = shown;
        FollowWindows();
    }

    /// <summary>The step the driver is at, in the frame's tag and beside a cursor showing now.</summary>
    public void Step(string? text)
    {
        _step = string.IsNullOrWhiteSpace(text) ? null : text;
        if (_cursorLayer is { Arrow: not null } layer)
            layer.Caption = _step;
        FollowWindows();
    }

    /// <summary>Brings the frame up to date on the windows open now.</summary>
    public void FollowWindows()
    {
        foreach (Window window in Elements.Windows())
        {
            if (!_frameShown && !_layers.TryGetValue(window, out _))
                continue;
            if (LayerOf(window) is { } layer)
            {
                layer.FrameShown = _frameShown;
                layer.FrameStep = _step;
            }
        }
    }

    /// <summary>The layer drawn in a top level, added to its overlay layer the first time; null when it has none.</summary>
    private AutomationLayer? LayerOf(TopLevel top)
    {
        if (_layers.TryGetValue(top, out AutomationLayer? known))
        {
            if (known.Parent is not null)
                return known;
            _layers.Remove(top);
        }
        Canvas? host = (Canvas?)OverlayLayer.GetOverlayLayer(top) ?? AdornerLayer.GetAdornerLayer(top);
        if (host is null)
            return null;
        AutomationLayer layer = new(top);
        host.Children.Add(layer);
        _layers.Add(top, layer);
        _all.Add(new WeakReference<AutomationLayer>(layer));
        return layer;
    }

    /// <summary>
    /// Runs <paramref name="draw"/> with every layer hidden, for pictures of the app alone. Box shadows are left out
    /// meanwhile: drawn into a bitmap, a border with one loses everything inside it. All of it is put back before the
    /// screen is drawn again.
    /// </summary>
    public T WithoutLayers<T>(Func<T> draw)
    {
        List<AutomationLayer> hidden = [];
        foreach (WeakReference<AutomationLayer> each in _all)
        {
            if (each.TryGetTarget(out AutomationLayer? layer) && layer.IsVisible)
            {
                layer.IsVisible = false;
                hidden.Add(layer);
            }
        }
        List<IDisposable> shadows = [];
        foreach (Window window in Elements.Windows())
        {
            IEnumerable<Visual> roots = [window, .. Elements.OpenPopups(window).Select(popup => popup.Child).OfType<Visual>()];
            foreach (Border border in roots.SelectMany(root => root.GetVisualDescendants().Prepend(root)).OfType<Border>())
            {
                if (
                    border.BoxShadow.Count > 0
                    && border.SetValue(Border.BoxShadowProperty, default, BindingPriority.Animation) is { } shadow
                )
                    shadows.Add(shadow);
            }
        }
        try
        {
            return draw();
        }
        finally
        {
            foreach (IDisposable shadow in shadows)
                shadow.Dispose();
            foreach (AutomationLayer layer in hidden)
                layer.IsVisible = true;
        }
    }

    /// <summary>
    /// Glides to the middle of a target, outlines it, holds there (<paramref name="holdMs"/>, else the pace's hold), shows
    /// the press; done when the action may run. Nothing when the cursor is not shown.
    /// </summary>
    public async Task PointAtAsync(Spot target, CancellationToken cancellation, int? holdMs = null)
    {
        Pace pace = Pace;
        if (!CursorShown || target.Rect.Width <= 0 || target.Rect.Height <= 0)
            return;
        await _one.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _actions);
            Point to = target.Rect.Center;
            (AutomationLayer? layer, Point from) = _ui.Invoke(() =>
            {
                AutomationLayer? on = LayerOf(target.Top);
                if (on is null)
                    return ((AutomationLayer?)null, default(Point));
                if (_cursorLayer != on)
                    HideCursor();
                _cursorLayer = on;
                PixelPoint? start = SharedPosition.Read(_at) ?? _at;
                Point inside = start is { } screen ? target.Top.PointToClient(screen) : to;
                Size size = target.Top.ClientSize;
                inside = new Point(Math.Clamp(inside.X, 0, size.Width), Math.Clamp(inside.Y, 0, size.Height));
                on.Outline = null;
                on.Caption = _step;
                on.Arrow = inside;
                return (on, inside);
            });
            if (layer is null)
                return;

            // Eased in and out: slow from rest, fast on the way, slow to stop.
            double distance = Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2));
            int glide = distance < 4 ? 0 : (int)Math.Max(120, pace.GlideMs * Math.Min(1, 0.35 + (distance / 900)));
            DateTime start = DateTime.UtcNow;
            while (glide > 0)
            {
                double share = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / glide);
                double eased = share < 0.5 ? 4 * share * share * share : 1 - (Math.Pow((-2 * share) + 2, 3) / 2);
                Point now = new(from.X + ((to.X - from.X) * eased), from.Y + ((to.Y - from.Y) * eased));
                _ui.Post(() => layer.Arrow = now);
                if (share >= 1)
                    break;
                await Task.Delay(15, cancellation).ConfigureAwait(false);
            }
            _ui.Invoke(() =>
            {
                layer.Arrow = to;
                layer.Outline = target.Rect;
                _at = target.Top.PointToScreen(to);
                SharedPosition.Write(_at.Value);
                return 0;
            });
            await Task.Delay(holdMs ?? pace.HoldMs, cancellation).ConfigureAwait(false);
            // The press: a ring opening around the tip.
            for (int frame = 1; frame <= 6; frame++)
            {
                int ring = frame;
                _ui.Post(() => layer.Ring = ring);
                await Task.Delay(pace.PressFrameMs, cancellation).ConfigureAwait(false);
            }
            _ui.Post(() => layer.Ring = 0);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// The cursor at a point of a top level, as it moves with a drag; on the UI thread. Where it ends is where the next
    /// glide starts.
    /// </summary>
    public void Follow(TopLevel top, Point at)
    {
        if (!CursorShown || LayerOf(top) is not { } layer)
            return;
        if (_cursorLayer != layer)
            HideCursor();
        _cursorLayer = layer;
        Interlocked.Increment(ref _actions);
        layer.Outline = null;
        layer.Caption = _step;
        layer.Arrow = at;
        _at = top.PointToScreen(at);
        SharedPosition.Write(_at.Value);
    }

    /// <summary>A shortcut's keys shown as key caps (<c>Ctrl</c> <c>S</c>); on the UI thread. Nothing at full speed.</summary>
    public void Pressed(TopLevel top, IReadOnlyList<string> caps)
    {
        _typed = "";
        ShowKeys(top, caps, true);
    }

    /// <summary>
    /// A character typed, shown after those typed just before it (the last few); a masked one (a password's) as a dot.
    /// On the UI thread. Nothing at full speed.
    /// </summary>
    public void Typed(TopLevel top, string character, bool masked)
    {
        if (!CursorShown)
            return;
        string shown =
            masked ? "•"
            : character is "\n" or "\r" ? "⏎"
            : character == "\t" ? "⇥"
            : character;
        _typed += shown;
        if (_typed.Length > TypedShown)
            _typed = _typed.Substring(_typed.Length - TypedShown);
        ShowKeys(top, [_typed], false);
    }

    /// <summary>A value given at once, shown as if typed (a cell's); on the UI thread. Nothing at full speed.</summary>
    public void Wrote(TopLevel top, string value, bool masked)
    {
        _typed = "";
        foreach (string each in Characters(value))
            Typed(top, each, masked);
    }

    /// <summary>A text's characters as a person sees them: a surrogate pair or a letter with its accents is one.</summary>
    public static IEnumerable<string> Characters(string text)
    {
        System.Globalization.TextElementEnumerator each = System.Globalization.StringInfo.GetTextElementEnumerator(
            text.Replace("\r\n", "\n")
        );
        while (each.MoveNext())
            yield return each.GetTextElement();
    }

    private void ShowKeys(TopLevel top, IReadOnlyList<string> parts, bool caps)
    {
        if (!CursorShown || LayerOf(top) is not { } layer)
            return;
        foreach (WeakReference<AutomationLayer> each in _all)
        {
            if (each.TryGetTarget(out AutomationLayer? other) && other != layer)
                other.Keys = null;
        }
        layer.Keys = new KeyCast(parts, caps);
        layer.KeysOpacity = 1;
        int shown = Interlocked.Increment(ref _keys);
        _ = FadeKeysAsync(shown);
    }

    /// <summary>Fades the keys out a moment after the last one, unless another comes meanwhile.</summary>
    private async Task FadeKeysAsync(int shown)
    {
        await Task.Delay(KeysMs).ConfigureAwait(false);
        for (int step = 1; step <= 6; step++)
        {
            if (Volatile.Read(ref _keys) != shown)
                return;
            double opacity = 1 - (step / 6.0);
            _ui.Post(() =>
            {
                if (Volatile.Read(ref _keys) != shown)
                    return;
                if (opacity <= 0)
                {
                    HideKeys();
                    return;
                }
                foreach (WeakReference<AutomationLayer> each in _all)
                {
                    if (each.TryGetTarget(out AutomationLayer? layer) && layer.Keys is not null)
                        layer.KeysOpacity = opacity;
                }
            });
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private void HideKeys()
    {
        _typed = "";
        foreach (WeakReference<AutomationLayer> each in _all)
        {
            if (each.TryGetTarget(out AutomationLayer? layer))
                layer.Keys = null;
        }
    }

    /// <summary>Takes the outline away once the action ran; the cursor itself goes after a moment without another.</summary>
    public void Done()
    {
        if (!CursorShown)
            return;
        _ui.Post(() =>
        {
            if (_cursorLayer is { } layer)
                layer.Outline = null;
        });
        int action = Volatile.Read(ref _actions);
        _ = Task.Delay(IdleMs)
            .ContinueWith(
                _ =>
                {
                    if (Volatile.Read(ref _actions) == action)
                        _ui.Post(HideCursor);
                },
                TaskScheduler.Default
            );
    }

    /// <summary>Outlines a control with its name beside it, for a person choosing one; on the UI thread.</summary>
    public void Mark(Spot spot, string label)
    {
        AutomationLayer? layer = LayerOf(spot.Top);
        if (!ReferenceEquals(_markLayer, layer))
            Unmark();
        _markLayer = layer;
        if (layer is null)
            return;
        layer.Outline = spot.Rect;
        layer.Label = label;
    }

    /// <summary>Takes away what <see cref="Mark"/> drew; on the UI thread.</summary>
    public void Unmark()
    {
        if (_markLayer is { } layer)
        {
            layer.Outline = null;
            layer.Label = null;
        }
        _markLayer = null;
    }

    private void HideCursor()
    {
        if (_cursorLayer is not { } layer)
            return;
        layer.Arrow = null;
        layer.Outline = null;
        layer.Caption = null;
        layer.Ring = 0;
    }

    /// <summary>
    /// What the layers show now, for tests and tools: <c>frame</c>, <c>cursor</c>, <c>outline</c>, <c>keys</c>, by top
    /// level.
    /// </summary>
    public string Describe(TopLevel top) =>
        _layers.TryGetValue(top, out AutomationLayer? layer)
            ? string.Join(
                " ",
                new[]
                {
                    layer.FrameShown ? "frame" : null,
                    layer.Arrow is not null ? "cursor" : null,
                    layer.Outline is not null ? "outline" : null,
                    layer.Keys is not null ? "keys" : null,
                }.Where(part => part is not null)
            )
            : "";

    /// <summary>The tag the frame shows on a top level; null when it shows none.</summary>
    public string? FrameTag(TopLevel top) =>
        _layers.TryGetValue(top, out AutomationLayer? layer) && layer.FrameShown ? layer.FrameText : null;

    public void Dispose()
    {
        _ui.Post(() =>
        {
            foreach (WeakReference<AutomationLayer> each in _all)
            {
                if (each.TryGetTarget(out AutomationLayer? layer) && layer.Parent is Panel panel)
                    panel.Children.Remove(layer);
            }
            _all.Clear();
        });
    }
}

/// <summary>One top level's drawing of the cursor and the frame: fills it, and the mouse goes through it.</summary>
internal sealed class AutomationLayer : Control
{
    private static readonly Color Accent = Color.FromRgb(0xDF, 0x00, 0x24);
    private static readonly StreamGeometry ArrowShape = StreamGeometry.Parse("M0,0 L0,25 L6,19.5 L10.5,29 L14.5,27 L10.2,18 L18,18 Z");

    private readonly TopLevel _top;
    private Point? _arrow;
    private Rect? _outline;
    private string? _caption;
    private string? _label;
    private int _ring;
    private bool _frameShown;
    private string? _frameStep;
    private KeyCast? _keys;
    private double _keysOpacity = 1;

    public AutomationLayer(TopLevel top)
    {
        _top = top;
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = false;
        ZIndex = int.MaxValue;
        top.PropertyChanged += (_, e) =>
        {
            if (e.Property == TopLevel.ClientSizeProperty)
            {
                InvalidateMeasure();
                InvalidateVisual();
            }
        };
    }

    public Point? Arrow
    {
        get => _arrow;
        set => Change(ref _arrow, value);
    }

    public Rect? Outline
    {
        get => _outline;
        set => Change(ref _outline, value);
    }

    public string? Caption
    {
        get => _caption;
        set => Change(ref _caption, value);
    }

    /// <summary>The name shown under the outline, without the cursor.</summary>
    public string? Label
    {
        get => _label;
        set => Change(ref _label, value);
    }

    public int Ring
    {
        get => _ring;
        set => Change(ref _ring, value);
    }

    public bool FrameShown
    {
        get => _frameShown;
        set => Change(ref _frameShown, value);
    }

    public string? FrameStep
    {
        get => _frameStep;
        set => Change(ref _frameStep, value);
    }

    /// <summary>The keys pressed or the text typed, in a pill near the bottom; null for none.</summary>
    public KeyCast? Keys
    {
        get => _keys;
        set => Change(ref _keys, value);
    }

    /// <summary>How opaque the keys are, as they fade.</summary>
    public double KeysOpacity
    {
        get => _keysOpacity;
        set => Change(ref _keysOpacity, value);
    }

    /// <summary>What the frame's tag says.</summary>
    public string FrameText => _frameStep is null ? "Under automation" : "Under automation · " + _frameStep;

    private void Change<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => _top.ClientSize;

    protected override Size ArrangeOverride(Size finalSize) => _top.ClientSize;

    public override void Render(DrawingContext context)
    {
        Size size = _top.ClientSize;
        if (_frameShown)
            DrawFrame(context, size);
        if (_keys is { } keys)
        {
            using (context.PushOpacity(_keysOpacity))
                DrawKeys(context, keys, size);
        }
        if (_outline is { } outline)
        {
            Rect around = outline.Inflate(4);
            context.DrawRectangle(
                new SolidColorBrush(Accent, 28 / 255.0),
                new Pen(new SolidColorBrush(Accent, 230 / 255.0), 2.5),
                around,
                6,
                6
            );
            if (_label is { } label)
                DrawCaption(context, label, new Point(around.X - 22, around.Bottom - 24), size);
        }
        if (_arrow is not { } at)
            return;
        if (_ring > 0)
        {
            double radius = 6 + (_ring * 4.5);
            double alpha = (220 - (_ring * 30)) / 255.0;
            context.DrawEllipse(new SolidColorBrush(Accent, alpha / 3), new Pen(new SolidColorBrush(Accent, alpha), 3), at, radius, radius);
        }
        using (context.PushTransform(Matrix.CreateTranslation(at.X + 2, at.Y + 2.5)))
            context.DrawGeometry(new SolidColorBrush(Colors.Black, 70 / 255.0), null, ArrowShape);
        using (context.PushTransform(Matrix.CreateTranslation(at.X, at.Y)))
            context.DrawGeometry(Brushes.White, new Pen(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)), 1.6), ArrowShape);
        if (_caption is { } caption)
            DrawCaption(context, caption, at, size);
    }

    private void DrawFrame(DrawingContext context, Size size)
    {
        const double Border = 3;
        Pen pen = new(new SolidColorBrush(Accent, 235 / 255.0), Border);
        context.DrawRectangle(null, pen, new Rect(size).Deflate(Border / 2));
        FormattedText text = Text(FrameText, 13, FontWeight.SemiBold);
        double width = Math.Min(Math.Max(120, size.Width - 40), text.Width + 28);
        text.MaxTextWidth = Math.Max(1, width - 16);
        text.MaxLineCount = 1;
        text.Trimming = TextTrimming.CharacterEllipsis;
        double height = text.Height + 8;
        Rect tag = new((size.Width - width) / 2, 0, width, height);
        context.DrawRectangle(new SolidColorBrush(Accent), null, tag, 0, 0);
        context.DrawText(text, new Point(tag.X + ((width - text.Width) / 2), 4));
    }

    /// <summary>The keys in a dark pill at the bottom middle: each a key cap, or the text typed.</summary>
    private static void DrawKeys(DrawingContext context, KeyCast keys, Size size)
    {
        const double Pad = 10;
        const double Gap = 6;
        List<FormattedText> texts = [.. keys.Parts.Select(part => Text(part, 15, FontWeight.SemiBold))];
        if (texts.Count == 0)
            return;
        double capPad = keys.Caps ? 8 : 0;
        double width = (Pad * 2) + texts.Sum(text => text.Width + (capPad * 2)) + (Gap * (texts.Count - 1));
        double height = texts.Max(text => text.Height) + (keys.Caps ? 10 : 0) + (Pad * 1.4);
        width = Math.Min(width, Math.Max(60, size.Width - 24));
        Rect pill = new((size.Width - width) / 2, Math.Max(0, size.Height - height - 36), width, height);
        context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22), 235 / 255.0), null, pill, height / 2, height / 2);
        using (context.PushClip(pill))
        {
            double x = pill.X + Pad;
            foreach (FormattedText text in texts)
            {
                if (keys.Caps)
                {
                    Rect cap = new(x, pill.Y + (Pad * 0.7), text.Width + (capPad * 2), height - (Pad * 1.4));
                    context.DrawRectangle(
                        new SolidColorBrush(Colors.White, 0.12),
                        new Pen(new SolidColorBrush(Colors.White, 0.35), 1),
                        cap,
                        5,
                        5
                    );
                }
                context.DrawText(text, new Point(x + capPad, pill.Y + ((height - text.Height) / 2)));
                x += text.Width + (capPad * 2) + Gap;
            }
        }
    }

    private static void DrawCaption(DrawingContext context, string caption, Point at, Size size)
    {
        FormattedText text = Text(caption, 11, FontWeight.Normal);
        text.MaxTextWidth = Math.Max(40, Math.Min(420, size.Width - 24));
        double width = text.Width + 20;
        double height = text.Height + 12;
        double x = at.X + 22;
        double y = at.Y + 30;
        if (x + width > size.Width)
            x = Math.Max(0, at.X - width - 8);
        if (y + height > size.Height)
            y = Math.Max(0, at.Y - height - 8);
        Rect box = new(x, y, width, height);
        context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22), 235 / 255.0), null, box, 6, 6);
        context.DrawRectangle(new SolidColorBrush(Accent), null, new Rect(x, y + 6, 3, Math.Max(1, height - 12)));
        context.DrawText(text, new Point(x + 10, y + 6));
    }

    private static FormattedText Text(string text, double size, FontWeight weight) =>
        new(
            text,
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, weight),
            size,
            Brushes.White
        );
}

/// <summary>What the keys pill shows: key caps, or the text typed as one part.</summary>
/// <param name="Parts">The caps, or the text.</param>
/// <param name="Caps">Whether the parts are key caps.</param>
internal sealed record KeyCast(IReadOnlyList<string> Parts, bool Caps);

/// <summary>
/// Where the last cursor of any app on the computer was, and when: shared memory every endpoint reads and writes, so a
/// cursor starts where the previous one, maybe another app's, stopped.
/// </summary>
internal static class SharedPosition
{
    private static readonly MemoryMappedFile? Memory = Open();
    private static long _written;

    private static MemoryMappedFile? Open()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            return MemoryMappedFile.CreateOrOpen("Unison.Pointer", 16);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Write(PixelPoint at)
    {
        if (Memory is null)
            return;
        using MemoryMappedViewAccessor view = Memory.CreateViewAccessor();
        _written = DateTime.UtcNow.Ticks;
        view.Write(0, at.X);
        view.Write(4, at.Y);
        view.Write(8, _written);
    }

    /// <summary>The last position any app wrote, if another wrote it after this one did; null otherwise.</summary>
    public static PixelPoint? Read(PixelPoint? own)
    {
        if (Memory is null)
            return null;
        using MemoryMappedViewAccessor view = Memory.CreateViewAccessor();
        long when = view.ReadInt64(8);
        if (when == 0 || (own is not null && when <= _written))
            return null;
        return new PixelPoint(view.ReadInt32(0), view.ReadInt32(4));
    }
}
