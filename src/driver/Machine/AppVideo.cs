using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unison.Protocol;

namespace Unison.Machine;

/// <summary>Final accounting for one app, including unchanged sampling intervals.</summary>
public sealed record AppRecordingInfo(long Bytes, long Frames, long PixelBytes, double DurationSeconds, string? Problem);

internal sealed record CapturedFrame(int Width, int Height, byte[] Pixels, long Id);

internal interface IVideoFile : IDisposable
{
    long Length { get; }

    void Append(CapturedFrame frame, long ticks);
    void Finish(long ticks);
}

/// <summary>Samples changed application frames for the Host stream or MP4 writer.</summary>
internal static class AppVideo
{
    internal static int SampleInterval(int fps, double captureMs) =>
        (int)Math.Ceiling(Math.Max(1000d / fps, captureMs + Math.Min(captureMs, 100)));

    internal static async Task<AppRecordingInfo> WriteAsync(
        VideoSettings limits,
        Func<long, CancellationToken, Task<CapturedFrame>> capture,
        Func<bool> connected,
        CancellationToken stop,
        IVideoFile video
    )
    {
        long firstTicks = 0;
        long frames = 0,
            bytes = 0,
            previous = 0;
        string? problem = null;
        Task? starting = null;
        Stopwatch clock = Stopwatch.StartNew();
        AppRecordingInfo Snapshot() => new(video.Length, frames, bytes, clock.Elapsed.TotalSeconds, problem);
        try
        {
            while (!stop.IsCancellationRequested && connected())
            {
                double started = clock.Elapsed.TotalMilliseconds;
                CapturedFrame picture = await capture(previous, stop).ConfigureAwait(false);
                double captureMs = clock.Elapsed.TotalMilliseconds - started;
                if (picture.Pixels.Length > 0)
                {
                    long now = clock.Elapsed.Ticks;
                    if (frames == 0)
                    {
                        // Driver activation may take longer than a short test. Keep
                        // sampling until the next change, with only one write in flight.
                        firstTicks = now;
                        starting = Task.Run(() => video.Append(picture, 0));
                    }
                    else
                    {
                        if (starting != null)
                        {
                            await starting.ConfigureAwait(false);
                            starting = null;
                        }
                        video.Append(picture, now - firstTicks);
                    }
                    bytes += picture.Pixels.Length;
                    previous = picture.Id;
                    frames++;
                    if (starting == null && video.Length >= 5L * 1024 * 1024 * 1024)
                        throw new IOException("Application video reached its 5 GiB limit.");
                }
                if (starting?.IsCompleted == true)
                {
                    await starting.ConfigureAwait(false);
                    starting = null;
                }
                // FPS is a ceiling. On a slow machine, immediately asking the UI
                // thread to paint again can starve the very actions being measured.
                int interval = SampleInterval(limits.Fps, captureMs);
                int delay = (int)Math.Ceiling(interval - (clock.Elapsed.TotalMilliseconds - started));
                if (delay > 0)
                    await Task.Delay(delay, stop).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            if (!stop.IsCancellationRequested && connected())
                problem = error.Message;
        }
        long end = clock.Elapsed.Ticks;
        // Observe activation failures even if the caller stopped during startup.
        if (starting != null)
        {
            try
            {
                await starting.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                frames = bytes = 0;
                problem = error.Message;
            }
        }
        video.Finish(end - firstTicks);
        return Snapshot();
    }
}
