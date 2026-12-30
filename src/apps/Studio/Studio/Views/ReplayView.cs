using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>A recorded screen (<see cref="ScreenReplay"/>), scaled to fit; why there is none when there is none.</summary>
public sealed class ReplayView : VideoView
{
    /// <summary>The recorded screen shown.</summary>
    public static readonly StyledProperty<ScreenReplay?> ReplayProperty = AvaloniaProperty.Register<ReplayView, ScreenReplay?>(
        nameof(Replay)
    );

    protected override bool AllowUpscaling => true;
    protected override Size MeasureOverride(Size availableSize) => default;
    private ScreenReplay? _shown;
    private int _redrawQueued;

    /// <summary>The recorded screen shown.</summary>
    public ScreenReplay? Replay
    {
        get => GetValue(ReplayProperty);
        set => SetValue(ReplayProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ReplayProperty)
            Follow(TopLevel.GetTopLevel(this) is not null ? Replay : null);
    }

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(Replay);
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Follow(null);
    }

    private void Follow(ScreenReplay? replay)
    {
        if (_shown is not null)
        {
            _shown.Changed -= Redraw;
            _shown.PropertyChanged -= OnReplayChanged;
        }
        _shown = replay;
        if (replay is not null)
        {
            replay.Changed += Redraw;
            replay.PropertyChanged += OnReplayChanged;
        }
        Redraw();
    }

    private void OnReplayChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        if (Interlocked.Exchange(ref _redrawQueued, 1) == 0)
            Dispatcher.UIThread.Post(
                () =>
                {
                    Volatile.Write(ref _redrawQueued, 0);
                    VideoPicture? next = null;
                    _shown?.Draw(picture => next = picture);
                    Picture = next?.Surface != null ? next : null;
                    InvalidateVisual();
                },
                DispatcherPriority.Render
            );
    }

    /// <inheritdoc/>
    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        // A seek can replace and retire a bitmap before the queued redraw runs.
        _shown?.Draw(picture => DrawBitmap(context, picture));
        if (_shown?.Note is { Length: > 0 } note)
        {
            FormattedText text = new(
                note,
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
