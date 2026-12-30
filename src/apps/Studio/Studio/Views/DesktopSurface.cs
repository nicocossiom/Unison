using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Unison.Machine;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>Separate video and pointer layers with one mapping between view and monitor coordinates.</summary>
public abstract class DesktopSurface : Panel
{
    private sealed class DesktopVideo : VideoView
    {
        protected override bool AllowUpscaling => true;
    }

    private sealed class Overlay(DesktopSurface owner) : Control
    {
        public override void Render(DrawingContext context) => owner.DrawOverlay(context);
    }

    private static readonly Geometry Arrow = StreamGeometry.Parse("M0,0 L0,17 L4.5,13 L7.5,20 L10,19 L7,12 L13,12 Z");
    private readonly DesktopVideo video = new() { IsHitTestVisible = false, UseLayoutRounding = false };
    private readonly Overlay overlay;
    private ScreenFormat? format;
    private ScreenCursor? cursor;
    private bool control;
    private string _waiting = "Connecting…";

    protected DesktopSurface()
    {
        Background = Brushes.Black;
        overlay = new Overlay(this) { IsHitTestVisible = false };
        Children.Add(video);
        Children.Add(overlay);
    }

    protected void ShowPicture(VideoPicture? picture)
    {
        var old = video.Picture;
        if (picture?.Surface != null && old?.Surface != null
            && ReferenceEquals(old.Surface, picture.Surface)
            && old.PixelSize == picture.PixelSize)
            return;
        video.Picture = picture;
        if (old?.PixelSize != picture?.PixelSize)
        {
            InvalidateArrange();
            overlay.InvalidateVisual();
        }
        old?.Dispose();
    }

    protected void ShowOverlay(ScreenFormat? source, ScreenCursor? pointer, bool inControl, string waiting)
    {
        if (format == source && cursor == pointer && control == inControl && _waiting == waiting)
            return;
        if (format != source) InvalidateArrange();
        (format, cursor, control, _waiting) = (source, pointer, inControl, waiting);
        overlay.InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        video.Measure(availableSize);
        overlay.Measure(availableSize);
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Rect area = default;
        if (video.Picture is { } picture)
        {
            Size size = picture.PixelSize.ToSize(1);
            double scale = Math.Min(finalSize.Width / size.Width, finalSize.Height / size.Height);
            if (format is { } source)
            {
                double dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
                scale = Math.Min(scale, Math.Min(source.SourceWidth / size.Width, source.SourceHeight / size.Height) / dpi);
            }
            area = new Rect(finalSize).CenterRect(new Rect(size * scale));
        }
        if (area != video.Bounds) overlay.InvalidateVisual();
        video.Arrange(area);
        overlay.Arrange(new Rect(finalSize));
        return finalSize;
    }

    protected (int X, int Y)? ToMonitor(Point point)
    {
        Rect area = video.Bounds;
        if (video.Picture == null || format == null || area.Width <= 0 || area.Height <= 0 || !area.Contains(point))
            return null;
        return format.MonitorPoint((point.X - area.X) / area.Width, (point.Y - area.Y) / area.Height);
    }

    private void DrawOverlay(DrawingContext context)
    {
        Rect area = video.Bounds;
        if (video.Picture != null && area.Width > 0 && area.Height > 0)
        {
            if (cursor is { Visible: true } && format != null)
            {
                Matrix place = Matrix.CreateTranslation(
                    area.X + cursor.X * area.Width / format.SourceWidth,
                    area.Y + cursor.Y * area.Height / format.SourceHeight);
                using (context.PushTransform(place))
                    context.DrawGeometry(Brushes.White, new Pen(Brushes.Black, 1), Arrow);
            }
            if (control)
            {
                var accent = this.TryFindResource("Accent", ActualThemeVariant, out object? found) && found is IBrush brush
                    ? brush : Brushes.Gray;
                context.DrawRectangle(null, new Pen(accent, 3), area);
            }
        }
        if (_waiting.Length > 0)
        {
            FormattedText text = new(
                _waiting,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                13,
                Brushes.Gainsboro
            )
            {
                MaxTextWidth = Math.Max(1, Bounds.Width - 24),
            };
            context.DrawText(text, new Point(12, Math.Max(8, (Bounds.Height - text.Height) / 2)));
        }
    }
}
