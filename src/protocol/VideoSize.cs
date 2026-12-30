using System;

namespace Unison.Protocol;

/// <summary>Source pixels fitted inside independent limits. Zero means no limit on that axis.</summary>
public readonly record struct VideoSize(int Width, int Height)
{
    public VideoSize Fit(int maxWidth, int maxHeight)
    {
        if (Width <= 0 || Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(Width));
        double scale = 1;
        if (maxWidth > 0)
            scale = Math.Min(scale, (double)maxWidth / Width);
        if (maxHeight > 0)
            scale = Math.Min(scale, (double)maxHeight / Height);
        return new VideoSize(Math.Max(1, (int)Math.Round(Width * scale)), Math.Max(1, (int)Math.Round(Height * scale)));
    }

    /// <summary>Pad the frame for the encoder. Padding must never be used to enlarge the image.</summary>
    public VideoSize Canvas(int alignment)
    {
        if (alignment != 2 && alignment != 16)
            throw new ArgumentOutOfRangeException(nameof(alignment));
        int Align(int value) => checked((value + alignment - 1) / alignment * alignment);
        return new VideoSize(Math.Max(160, Align(Width)), Math.Max(96, Align(Height)));
    }

    public VideoSize RecordingFit(int maxWidth, int maxHeight)
    {
        // At the native limit allow portrait and square canvases within the same pixel budget.
        if (maxWidth == 3840 && maxHeight == 2160)
        {
            var native = Fit(3840, 3840);
            double scale = Math.Sqrt(3840d * 2160 / ((double)native.Width * native.Height));
            if (scale >= 1 && (long)native.Canvas(2).Width * native.Canvas(2).Height <= 3840 * 2160)
                return native;
            return native.Fit((int)(native.Width * scale) & ~1, (int)(native.Height * scale) & ~1);
        }
        return Fit(maxWidth, maxHeight);
    }

    public int TargetBitrate(int fps, int quality) =>
        (int)Math.Max(250000L, Math.Min(8000000L, (long)Width * Height * fps * quality / 500));
}
