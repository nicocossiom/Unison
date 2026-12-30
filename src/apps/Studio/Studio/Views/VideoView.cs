using System;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>Uniformly fits bitmap and compositor pictures into the same viewport.</summary>
public class VideoView : Control
{
    private static readonly ConditionalWeakTable<CompositionDrawingSurface, WeakReference<VideoView>> SurfaceViews = new();

    public static void NotifySurfaceUpdated(CompositionDrawingSurface surface)
    {
        if (SurfaceViews.TryGetValue(surface, out var reference) && reference.TryGetTarget(out var view))
            view.MarkSurfaceDirty();
    }

    public static readonly StyledProperty<VideoPicture?> PictureProperty =
        AvaloniaProperty.Register<VideoView, VideoPicture?>(nameof(Picture));

    public VideoPicture? Picture
    {
        get => GetValue(PictureProperty);
        set => SetValue(PictureProperty, value);
    }

    private CompositionSurfaceVisual? visual;
    private bool _surfaceDirtyToggle;

    private void MarkSurfaceDirty()
    {
        if (visual == null) return;
        _surfaceDirtyToggle = !_surfaceDirtyToggle;
        visual.CenterPoint = new(_surfaceDirtyToggle ? 1 : 0, 0, 0);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PictureProperty)
        {
            if (change.GetOldValue<VideoPicture?>()?.PixelSize != Picture?.PixelSize)
                InvalidateMeasure();
            UpdateSurface();
            if (Picture?.Surface == null)
                InvalidateVisual();
        }
        else if (change.Property == BoundsProperty)
            UpdateSurface();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateSurface();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (visual != null)
            ElementComposition.SetElementChildVisual(this, null);
        visual = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize) => Picture == null ? default : Fit(availableSize, Picture.PixelSize);

    protected virtual bool AllowUpscaling => false;

    private Size Fit(Size bounds, PixelSize pixels)
    {
        Size size = pixels.ToSize(1);
        double scale = Math.Min(bounds.Width / size.Width, bounds.Height / size.Height);
        return size * (AllowUpscaling ? scale : Math.Min(1, scale));
    }

    private Rect Area(PixelSize pixels) => new Rect(Bounds.Size).CenterRect(new Rect(Fit(Bounds.Size, pixels)));

    private void UpdateSurface()
    {
        if (Picture?.Surface is not { } surface)
        {
            if (visual != null)
                visual.Surface = null;
            return;
        }
        if (visual == null)
        {
            if (ElementComposition.GetElementVisual(this) is not { } parent) return;
            visual = parent.Compositor.CreateSurfaceVisual();
            ElementComposition.SetElementChildVisual(this, visual);
        }
        Rect area = Area(Picture.PixelSize);
        var offset = new Avalonia.Vector3D((float)area.X, (float)area.Y, 0);
        if (visual.Size.X != (float)area.Width || visual.Size.Y != (float)area.Height)
            visual.Size = new((float)area.Width, (float)area.Height);
        if (visual.Offset.X != offset.X || visual.Offset.Y != offset.Y || visual.Offset.Z != 0)
            visual.Offset = offset;
        if (!ReferenceEquals(visual.Surface, surface))
        {
            visual.Surface = surface;
            SurfaceViews.AddOrUpdate(surface, new WeakReference<VideoView>(this));
        }
    }

    public override void Render(DrawingContext context) => DrawBitmap(context, Picture);

    protected void DrawBitmap(DrawingContext context, VideoPicture? picture)
    {
        if (picture?.Bitmap is { } bitmap && Area(picture.PixelSize) is { Width: > 0, Height: > 0 } area)
        {
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
                context.DrawImage(bitmap, new Rect(bitmap.Size), area);
        }
    }
}
