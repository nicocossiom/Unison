using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Unison.Studio.Views;

/// <summary>A marker drawn on <see cref="TimelineScrubber"/>: a tall test-start tick, a step dot, or a failure diamond.</summary>
public sealed record ScrubberMark(double Position, string Label, string Detail, bool IsTestStart, bool Passed, bool Failed, bool Running);

/// <summary>
/// Interactive video-style timeline scrubber with differentiated test-start ticks, step/event dots, failure diamonds,
/// drag scrubbing, and an inline hover preview tooltip.
/// </summary>
public sealed class TimelineScrubber : Control
{
    public static readonly StyledProperty<double> MinimumProperty = AvaloniaProperty.Register<TimelineScrubber, double>(nameof(Minimum), 0);

    public static readonly StyledProperty<double> MaximumProperty = AvaloniaProperty.Register<TimelineScrubber, double>(nameof(Maximum), 1);

    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<TimelineScrubber, double>(
        nameof(Value),
        0,
        defaultBindingMode: Avalonia.Data.BindingMode.TwoWay
    );

    public static readonly StyledProperty<IEnumerable<ScrubberMark>?> MarksProperty = AvaloniaProperty.Register<
        TimelineScrubber,
        IEnumerable<ScrubberMark>?
    >(nameof(Marks));

    public double Minimum
    {
        get => GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public IEnumerable<ScrubberMark>? Marks
    {
        get => GetValue(MarksProperty);
        set => SetValue(MarksProperty, value);
    }

    private bool _dragging;
    private double? _hoverX;
    private INotifyCollectionChanged? _observed;

    static TimelineScrubber()
    {
        AffectsRender<TimelineScrubber>(MinimumProperty, MaximumProperty, ValueProperty, MarksProperty);
    }

    public TimelineScrubber()
    {
        Height = 46;
        Cursor = new Cursor(StandardCursorType.Hand);
        ClipToBounds = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MarksProperty)
        {
            if (_observed is not null)
                _observed.CollectionChanged -= OnMarksChanged;
            _observed = change.NewValue as INotifyCollectionChanged;
            if (_observed is not null)
                _observed.CollectionChanged += OnMarksChanged;
            InvalidateVisual();
        }
    }

    private void OnMarksChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    private double TrackLeft => 8;
    private double TrackRight => Math.Max(TrackLeft + 1, Bounds.Width - 8);
    private double TrackWidth => TrackRight - TrackLeft;
    private double TrackY => 20;

    private double ValueToX(double value)
    {
        double span = Math.Max(0.0001, Maximum - Minimum);
        double ratio = Math.Clamp((value - Minimum) / span, 0, 1);
        return TrackLeft + ratio * TrackWidth;
    }

    private double XToValue(double x)
    {
        double ratio = Math.Clamp((x - TrackLeft) / Math.Max(1, TrackWidth), 0, 1);
        return Minimum + ratio * Math.Max(0, Maximum - Minimum);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _dragging = true;
        e.Pointer.Capture(this);
        Point pos = e.GetPosition(this);
        Value = XToValue(pos.X);
        _hoverX = pos.X;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point pos = e.GetPosition(this);
        _hoverX = pos.X;
        if (_dragging)
            Value = XToValue(pos.X);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
            return;
        _dragging = false;
        e.Pointer.Capture(null);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!_dragging)
        {
            _hoverX = null;
            InvalidateVisual();
        }
    }

    private IBrush Brush(string key, Color fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out object? found) && found is IBrush brush ? brush : new SolidColorBrush(fallback);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width < 20)
            return;

        IBrush line = Brush("Line", Colors.Gray);
        IBrush ink = Brush("Ink", Colors.White);
        IBrush muted = Brush("Muted", Colors.Gray);
        IBrush panel = Brush("Panel", Color.Parse("#181A1F"));
        IBrush pass = Brush("Pass", Colors.LimeGreen);
        IBrush fail = Brush("Fail", Colors.Red);
        IBrush busy = Brush("Busy", Colors.Orange);

        double y = TrackY;
        double left = TrackLeft;
        double width = TrackWidth;

        // Base track
        context.DrawRectangle(line, null, new RoundedRect(new Rect(left, y - 3, width, 6), 3));

        // Progress fill
        double playheadX = ValueToX(Value);
        if (playheadX > left)
            context.DrawRectangle(ink, null, new RoundedRect(new Rect(left, y - 3, playheadX - left, 6), 3));

        // Marks: draw step/event dots first, then test-start ticks on top
        List<ScrubberMark> marks = Marks is { } m ? [.. m] : [];
        foreach (ScrubberMark mark in marks)
        {
            if (mark.IsTestStart)
                continue;
            double mx = ValueToX(mark.Position);
            if (mark.Failed)
            {
                // Rotated failure diamond
                StreamGeometry diamond = new();
                using (StreamGeometryContext g = diamond.Open())
                {
                    g.BeginFigure(new Point(mx, y - 5), true);
                    g.LineTo(new Point(mx + 5, y));
                    g.LineTo(new Point(mx, y + 5));
                    g.LineTo(new Point(mx - 5, y));
                    g.EndFigure(true);
                }
                context.DrawGeometry(fail, new Pen(panel, 1), diamond);
            }
            else
            {
                context.DrawEllipse(muted, new Pen(panel, 1), new Point(mx, y), 3, 3);
            }
        }

        double lastLabelRight = -100;
        Typeface mono = new(new FontFamily("Cascadia Mono,Consolas,monospace"));
        foreach (ScrubberMark mark in marks)
        {
            if (!mark.IsTestStart)
                continue;
            double mx = ValueToX(mark.Position);
            IBrush color =
                mark.Failed ? fail
                : mark.Running ? busy
                : mark.Passed ? pass
                : muted;
            context.DrawRectangle(color, null, new Rect(mx - 1, y - 10, 2, 20));
            if (!string.IsNullOrEmpty(mark.Label))
            {
                FormattedText label = new(
                    mark.Label,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    mono,
                    10,
                    muted
                );
                if (mx - 2 > lastLabelRight + 6 && mx + label.Width <= Bounds.Width)
                {
                    context.DrawText(label, new Point(mx - 2, y + 12));
                    lastLabelRight = mx - 2 + label.Width;
                }
            }
        }

        // Playhead thumb
        context.DrawEllipse(ink, new Pen(panel, 2), new Point(playheadX, y), _dragging ? 7 : 6, _dragging ? 7 : 6);

        // Hover preview tooltip
        if (_hoverX is { } hx && marks.Count > 0)
        {
            double hoverVal = XToValue(hx);
            ScrubberMark? nearest = null;
            double best = double.MaxValue;
            foreach (ScrubberMark mark in marks)
            {
                double dist = Math.Abs(mark.Position - hoverVal);
                if (dist < best)
                {
                    best = dist;
                    nearest = mark;
                }
            }
            if (nearest is not null)
            {
                string tip = string.IsNullOrEmpty(nearest.Label) ? nearest.Detail : $"{nearest.Label} · {nearest.Detail}";
                FormattedText text = new(
                    tip,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Inter,Segoe UI,sans-serif"),
                    11,
                    ink
                );
                double padX = 8;
                double boxW = Math.Min(Bounds.Width - 8, text.Width + padX * 2);
                double boxH = 22;
                double bx = Math.Clamp(hx - boxW / 2, 4, Math.Max(4, Bounds.Width - boxW - 4));
                double by = y - 34;
                context.DrawRectangle(panel, new Pen(line, 1), new RoundedRect(new Rect(bx, by, boxW, boxH), 5));
                context.DrawText(text, new Point(bx + padX, by + 4));
            }
        }
    }
}
