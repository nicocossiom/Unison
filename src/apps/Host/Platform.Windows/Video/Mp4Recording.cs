using System;
using System.Drawing;
using System.IO;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

internal sealed class Mp4Recording : IVideoFile
{
    private readonly FileStream? file;
    private readonly RecordingQueue? queue;
    private readonly int fps,
        bitrate,
        maxWidth,
        maxHeight;

    private Bitmap? canvas;
    private WindowsCodec? codec;
    private FragmentedMp4? writer;
    private byte[] pixels = [];
    private int rate;
    private long lastKey,
        origin;
    private bool disposed;

    internal Mp4Recording(string path, RecordingQueue? queue, int fps, int bitrate, int width, int height)
    {
        this.queue = queue;
        file = queue != null ? null : new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        this.fps = fps;
        this.bitrate = bitrate;
        maxWidth = width;
        maxHeight = height;
    }

    public void Append(CapturedFrame frame, long ticks)
    {
        if (canvas == null)
        {
            origin = DateTime.UtcNow.Ticks;
            var fit = new VideoSize(frame.Width, frame.Height).RecordingFit(maxWidth, maxHeight);
            var padded = fit.Canvas(16);
            var size = padded.Width <= Math.Min(maxWidth, 1280) && padded.Height <= Math.Min(maxHeight, 720) ? padded : fit.Canvas(2);
            canvas = new Bitmap(size.Width, size.Height);
            pixels = new byte[size.Width * size.Height * 3 / 2];
            rate = Math.Min(bitrate, fit.TargetBitrate(fps, 100));
            codec = new WindowsCodec(fps, rate, size.Width, size.Height);
            if (file != null)
                writer = new FragmentedMp4(file, size.Width, size.Height, fps);
        }
        WindowsCodec.ConvertImage(frame, canvas, pixels);
        int length = codec!.Process(pixels, ticks, rate, ticks - lastKey >= TimeSpan.TicksPerSecond);
        if (length == 0)
            throw new IOException("H.264 encoder did not produce a low-latency frame.");
        var data = codec.Output.AsSpan(0, length).ToArray();
        bool key = writer?.Append(data, ticks, origin) ?? FragmentedMp4.IsKey(data);
        queue?.Append(data, ticks, origin, canvas.Width, canvas.Height);
        if (key)
            lastKey = ticks;
    }

    public long Length => file?.Length ?? queue!.Bytes;

    public void Finish(long ticks)
    {
        writer?.Extend(ticks);
        file?.Flush();
        queue?.Complete(ticks);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        codec?.Dispose();
        canvas?.Dispose();
        file?.Dispose();
    }
}
