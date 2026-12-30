using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Unison.Studio.Localization;

namespace Unison.Studio.Views;

/// <summary>
/// What a <see cref="LineChart"/> draws: one or two series over the same times, on one scale from zero.
/// </summary>
/// <param name="Times">When each value was taken, oldest first.</param>
/// <param name="First">The first series.</param>
/// <param name="Second">A second series on the same scale, or null.</param>
/// <param name="Maximum">The top of the scale; the largest value (and a little room) when 0.</param>
/// <param name="Window">How much time the chart spans, ending at the newest value.</param>
/// <param name="Format">A value in words, for the scale and the tooltip.</param>
/// <param name="FirstName">The first series' name, for the tooltip.</param>
/// <param name="SecondName">The second series' name.</param>
public sealed record ChartData(
    IReadOnlyList<DateTime> Times,
    IReadOnlyList<double> First,
    IReadOnlyList<double>? Second,
    double Maximum,
    TimeSpan Window,
    Func<double, string> Format,
    string FirstName,
    string? SecondName = null
)
{
    /// <summary>Nothing to draw.</summary>
    public static ChartData Empty { get; } =
        new([], [], null, 100, TimeSpan.FromMinutes(10), value => value.ToString("0", CultureInfo.CurrentCulture), "");
}

/// <summary>
/// A line chart of recent values: a thin line over a faint area, a recessive grid with the scale at the top line, and
/// a crosshair with the values at the pointer.
/// </summary>
public sealed class LineChart : Control
{
    /// <summary>What it draws.</summary>
    public static readonly StyledProperty<ChartData?> DataProperty = AvaloniaProperty.Register<LineChart, ChartData?>(nameof(Data));

    /// <summary>The first series' colour.</summary>
    public static readonly StyledProperty<IBrush?> StrokeProperty = AvaloniaProperty.Register<LineChart, IBrush?>(nameof(Stroke));

    /// <summary>The second series' colour.</summary>
    public static readonly StyledProperty<IBrush?> SecondStrokeProperty = AvaloniaProperty.Register<LineChart, IBrush?>(
        nameof(SecondStroke)
    );

    /// <summary>The grid's colour.</summary>
    public static readonly StyledProperty<IBrush?> GridProperty = AvaloniaProperty.Register<LineChart, IBrush?>(nameof(Grid));

    /// <summary>The scale's and tooltip's text colour.</summary>
    public static readonly StyledProperty<IBrush?> TextProperty = AvaloniaProperty.Register<LineChart, IBrush?>(nameof(Text));

    /// <summary>The tooltip's background.</summary>
    public static readonly StyledProperty<IBrush?> TipProperty = AvaloniaProperty.Register<LineChart, IBrush?>(nameof(Tip));

    private const double Top = 16;
    private const double Bottom = 14;
    private Point? _pointer;

    static LineChart() =>
        AffectsRender<LineChart>(DataProperty, StrokeProperty, SecondStrokeProperty, GridProperty, TextProperty, TipProperty);

    /// <summary>What it draws.</summary>
    public ChartData? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    /// <summary>The first series' colour.</summary>
    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    /// <summary>The second series' colour.</summary>
    public IBrush? SecondStroke
    {
        get => GetValue(SecondStrokeProperty);
        set => SetValue(SecondStrokeProperty, value);
    }

    /// <summary>The grid's colour.</summary>
    public IBrush? Grid
    {
        get => GetValue(GridProperty);
        set => SetValue(GridProperty, value);
    }

    /// <summary>The scale's and tooltip's text colour.</summary>
    public IBrush? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>The tooltip's background.</summary>
    public IBrush? Tip
    {
        get => GetValue(TipProperty);
        set => SetValue(TipProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointer = e.GetPosition(this);
        InvalidateVisual();
    }

    /// <inheritdoc/>
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        InvalidateVisual();
    }

    /// <inheritdoc/>
    public override void Render(DrawingContext context)
    {
        // Transparent, so that the pointer is seen everywhere on it.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        ChartData data = Data ?? ChartData.Empty;
        double width = Bounds.Width;
        double height = Math.Max(1, Bounds.Height - Top - Bottom);
        IBrush text = Text ?? Brushes.Gray;
        Pen grid = new(Grid ?? Brushes.LightGray, 1);
        double top =
            data.Maximum > 0
                ? data.Maximum
                : Nice(Math.Max(data.First.DefaultIfEmpty(0).Max(), (data.Second ?? []).DefaultIfEmpty(0).Max()));

        // The grid: the top of the scale, its middle, and zero.
        foreach (double share in new[] { 0.0, 0.5, 1.0 })
        {
            double y = Math.Round(Top + height * (1 - share)) + 0.5;
            context.DrawLine(grid, new Point(0, y), new Point(width, y));
        }
        Draw(context, data.Format(top), text, new Point(0, 0), 11);
        Draw(context, (UiText.Spanish ? $"Hace {data.Window.TotalMinutes:0} min" : $"{data.Window.TotalMinutes:0} min ago"), text, new Point(0, Top + height + 1), 10);
        FormattedText now = Label("now", text, 10);
        context.DrawText(now, new Point(width - now.Width, Top + height + 1));

        if (data.Times.Count == 0)
            return;
        DateTime newest = data.Times[^1];
        double X(DateTime time) => width * (1 - (newest - time).TotalSeconds / data.Window.TotalSeconds);
        double Y(double value) => Top + height * (1 - Math.Clamp(value / top, 0, 1));

        Line(context, data.Times, data.Second, SecondStroke ?? text, X, Y, Top + height);
        Line(context, data.Times, data.First, Stroke ?? Brushes.Red, X, Y, Top + height);

        if (_pointer is not { } pointer || pointer.X < 0 || pointer.X > width)
            return;
        int nearest = 0;
        for (int i = 1; i < data.Times.Count; i++)
        {
            if (Math.Abs(X(data.Times[i]) - pointer.X) < Math.Abs(X(data.Times[nearest]) - pointer.X))
                nearest = i;
        }
        double at = X(data.Times[nearest]);
        if (at < 0)
            return;
        context.DrawLine(new Pen(text, 1, new DashStyle([2, 2], 0)), new Point(at, Top), new Point(at, Top + height));
        Dot(context, at, Y(data.First[nearest]), Stroke ?? Brushes.Red, Tip);
        List<string> lines = [data.Times[nearest].ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)];
        if (data.Second is { } second && nearest < second.Count)
        {
            Dot(context, at, Y(second[nearest]), SecondStroke ?? text, Tip);
            lines.Add($"{data.FirstName} {data.Format(data.First[nearest])}");
            lines.Add($"{data.SecondName} {data.Format(second[nearest])}");
        }
        else
            lines.Add(data.Format(data.First[nearest]));
        FormattedText tip = Label(string.Join("\n", lines), Ink(), 11);
        double left = at + 10 + tip.Width + 12 > width ? at - 10 - tip.Width - 12 : at + 10;
        Rect box = new(Math.Max(0, left), Top + 4, tip.Width + 12, tip.Height + 8);
        context.DrawRectangle(Tip ?? Brushes.White, grid, box, 4, 4);
        context.DrawText(tip, box.TopLeft + new Point(6, 4));
    }

    private IBrush Ink() =>
        Application.Current?.TryGetResource("Ink", Application.Current.ActualThemeVariant, out object? ink) == true && ink is IBrush brush
            ? brush
            : Brushes.Black;

    private static void Line(
        DrawingContext context,
        IReadOnlyList<DateTime> times,
        IReadOnlyList<double>? values,
        IBrush brush,
        Func<DateTime, double> x,
        Func<double, double> y,
        double baseline
    )
    {
        if (values is null || values.Count == 0)
            return;
        int count = Math.Min(times.Count, values.Count);
        StreamGeometry line = new();
        StreamGeometry area = new();
        using (StreamGeometryContext stroke = line.Open())
        using (StreamGeometryContext fill = area.Open())
        {
            Point first = new(x(times[0]), y(values[0]));
            stroke.BeginFigure(first, false);
            fill.BeginFigure(new Point(first.X, baseline), true);
            fill.LineTo(first);
            for (int i = 1; i < count; i++)
            {
                Point point = new(x(times[i]), y(values[i]));
                stroke.LineTo(point);
                fill.LineTo(point);
            }
            fill.LineTo(new Point(x(times[count - 1]), baseline));
            fill.EndFigure(true);
            stroke.EndFigure(false);
        }
        Color colour = brush is ISolidColorBrush solid ? solid.Color : Colors.Gray;
        context.DrawGeometry(new SolidColorBrush(colour, 0.14), null, area);
        context.DrawGeometry(null, new Pen(brush, 2, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round), line);
    }

    private static void Dot(DrawingContext context, double x, double y, IBrush brush, IBrush? ring) =>
        context.DrawEllipse(brush, new Pen(ring ?? Brushes.White, 2), new Point(x, y), 4, 4);

    private static void Draw(DrawingContext context, string words, IBrush brush, Point where, double size) =>
        context.DrawText(Label(words, brush, size), where);

    private static FormattedText Label(string words, IBrush brush, double size) =>
        new(words, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, size, brush);

    /// <summary>A round top for a scale: 1, 2 or 5 times a power of ten, at or above the value.</summary>
    private static double Nice(double value)
    {
        if (value <= 0)
            return 1;
        double power = Math.Pow(10, Math.Floor(Math.Log10(value * 1.1)));
        foreach (double step in new[] { 1.0, 2.0, 5.0, 10.0 })
        {
            if (step * power >= value * 1.1)
                return step * power;
        }
        return 10 * power;
    }
}
