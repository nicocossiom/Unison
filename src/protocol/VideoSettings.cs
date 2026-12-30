using System;
using System.Linq;

namespace Unison.Protocol;

/// <summary>Sampling and H.264 limits for one application recording.</summary>
public sealed record VideoSettings
{
    /// <summary>Maximum capture rate, before time spent rendering and transporting frames.</summary>
    public int Fps { get; }
    /// <summary>Maximum encoded width in pixels. Smaller windows are never enlarged.</summary>
    public int Width { get; }
    /// <summary>H.264 bitrate quality setting.</summary>
    public int Quality { get; }

    /// <summary>Choose a capture rate, maximum width and H.264 bitrate quality setting.</summary>
    public VideoSettings(int fps = 12, int width = 1280, int quality = 80)
    {
        if (fps is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(fps), "Video rate must be 1 to 30 fps.");
        if (width is < 160 or > 3840)
            throw new ArgumentOutOfRangeException(nameof(width), "Video width must be 160 to 3840 pixels.");
        if (quality is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(quality), "H.264 bitrate quality setting must be 1 to 100.");
        Fps = fps;
        Width = width;
        Quality = quality;
    }

    /// <summary>Reads a profile or fps,width,quality.</summary>
    public static VideoSettings Parse(string? value)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null:
            case "balanced": return new();
            case "detailed": return new(15, 1920, 90);
            case "compact": return new(8, 854, 65);
            case "smooth": return new(20, 1280, 85);
        }
        if (value!.Split(',') is [var f, var w, var q] && int.TryParse(f, out int fps)
            && int.TryParse(w, out int width) && int.TryParse(q, out int quality))
            return new(fps, width, quality);
        throw new ArgumentException("Choose compact, balanced, smooth, detailed or fps,width,quality for video.");
    }

    /// <summary>The setting as passed to the test process.</summary>
    public override string ToString() => FormattableString.Invariant($"{Fps},{Width},{Quality}");

    /// <summary>Host canvas limits and H.264 bitrate before fitting to the actual captured windows.</summary>
    public (VideoSize Limit, int Bitrate) RecordingTarget()
    {
        int width = Math.Min(1920, Width) & ~1;
        var limit = new VideoSize(width, Math.Max(96, (width * 9 / 16) & ~1));
        return (limit, limit.TargetBitrate(Fps, Quality));
    }

    /// <summary>Target for continuous changes before MP4 overhead. Static intervals may use much less.</summary>
    public (VideoSize Size, double Mbps, double MegabytesPerMinute) EstimateMp4(VideoSize source)
    {
        var (limit, bitrate) = RecordingTarget();
        var size = source.RecordingFit(limit.Width, limit.Height);
        double mbps = Math.Min(bitrate, size.TargetBitrate(Fps, 100)) / 1e6;
        return (size, mbps, mbps * 7.5);
    }

    /// <summary>Upper bound on local BGRA writes in decimal MB/s before change detection.</summary>
    public double SurfaceMegabytesPerSecond(VideoSize source)
    {
        if (source.Width <= 0 || source.Height <= 0 || (long)source.Width * source.Height > 32_000_000)
            throw new ArgumentOutOfRangeException(nameof(source));
        return 4d * source.Width * source.Height * Fps / 1e6;
    }
}

/// <summary>Only the most recent image is retained. Each caller identifies the last frame it received.</summary>
public sealed class VideoFrameCache
{
    private VideoFrame? _last;
    private readonly object _gate = new();

    /// <summary>Suppress repeated JPEG payloads without sharing playback state between clients.</summary>
    public VideoFrame Send(VideoFrame frame, long previous)
    {
        lock (_gate)
        {
            if (_last is null || !_last.Jpeg.SequenceEqual(frame.Jpeg))
                _last = frame with { Id = (_last?.Id ?? 0) + 1 };
            return previous == _last.Id ? _last with { Jpeg = [] } : _last;
        }
    }
}
