using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Unison.Machine;
using Unison.Studio.ViewModels;
using Unison.Studio.Views;

namespace Unison.Studio.Desktop;

/// <summary>One producer texture per decoder. Wait for the compositor to finish before writing again.</summary>
internal sealed class CompositionDecoder(bool useSharedTexture = true) : IReplayDecoder
{
    private static readonly string HandleType = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;
    internal static TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);
    private static readonly object PoolLock = new();
    private static FfmpegDecoder? IdleDecoder;
    private static Timer? IdleTimer;
    private static Task? Prewarming;
    private static int PoolGeneration;

    static CompositionDecoder()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ReleaseIdle();
    }

    internal static void ReleaseIdle()
    {
        FfmpegDecoder? toDispose;
        lock (PoolLock)
        {
            PoolGeneration++;
            toDispose = IdleDecoder;
            IdleDecoder = null;
            IdleTimer?.Dispose();
            IdleTimer = null;
        }
        toDispose?.Dispose();
    }

    internal static void Prewarm()
    {
        int generation;
        lock (PoolLock)
        {
            if (IdleDecoder != null)
            {
                ResetIdleTimerLocked();
                return;
            }
            if (Prewarming != null && !Prewarming.IsCompleted)
                return;
            generation = PoolGeneration;
            Prewarming = Task.Run(() => CreateForPool(generation));
        }
    }

    private static void CreateForPool(int generation)
    {
        FfmpegDecoder? created = null;
        try
        {
            created = new FfmpegDecoder(replay: true, shared: true);
            // D3D11 creates the video decoder lazily on the first SPS. Advance consumes
            // a synthetic black IDR without exporting a texture or displaying a frame.
            // ffmpeg -f lavfi -i color=black:s=320x180:r=15 -frames:v 1 -c:v libx264
            //   -profile:v main -tune zerolatency -threads 1 -bsf:v filter_units=remove_types=6 -f h264 -
            created.Advance(Convert.FromBase64String(
                "AAAAAWdNQAzZAUGfnwEQAAADABAAAAMB6PFCpIAAAAABaOvDyyAAAAFliIQEv/73rd+BTcMrNWu6Vzi0y6uUND1R9pSmeLZIAGQFi9RBFUhvHPKgScAAAqAUmywEJlNeNLk="));
            lock (PoolLock)
            {
                if (generation != PoolGeneration || IdleDecoder != null)
                    return;
                IdleDecoder = created;
                ResetIdleTimerLocked();
                created = null;
            }
        }
        catch
        {
            // Optional warm-up; live open will report any real decoder error.
        }
        finally
        {
            created?.Dispose();
        }
    }

    private static void ResetIdleTimerLocked()
    {
        IdleTimer?.Dispose();
        IdleTimer = null;
        if (IdleDecoder == null)
            return;
        int ms = (int)Math.Max(1, Math.Min(int.MaxValue, IdleTimeout.TotalMilliseconds));
        // Disposing a timer does not cancel a callback that was already queued.
        int gen = ++PoolGeneration;
        IdleTimer = new Timer(_ =>
        {
            FfmpegDecoder? expired = null;
            lock (PoolLock)
            {
                if (gen == PoolGeneration && IdleDecoder != null)
                {
                    expired = IdleDecoder;
                    IdleDecoder = null;
                    IdleTimer?.Dispose();
                    IdleTimer = null;
                }
            }
            expired?.Dispose();
        }, null, ms, Timeout.Infinite);
    }

    private static FfmpegDecoder? TakeIdleDecoder(out Task? pending)
    {
        FfmpegDecoder? found;
        lock (PoolLock)
        {
            pending = Prewarming is { IsCompleted: false } ? Prewarming : null;
            found = IdleDecoder;
            IdleDecoder = null;
            IdleTimer?.Dispose();
            IdleTimer = null;
        }
        // Native teardown can block. Other viewers can acquire a decoder while it finishes.
        if (found is { IsHealthy: false })
        {
            found.Dispose();
            return null;
        }
        return found;
    }

    private static async ValueTask<FfmpegDecoder> AcquireSharedDecoderAsync()
    {
        var found = TakeIdleDecoder(out var pending);
        if (found == null && pending != null)
        {
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            found = TakeIdleDecoder(out _);
        }
        return found ?? new FfmpegDecoder(replay: true, shared: true);
    }

    private static void ReturnSharedDecoder(FfmpegDecoder current)
    {
        if (!current.IsShared || !current.IsHealthy)
        {
            current.Dispose();
            return;
        }
        FfmpegDecoder? excess = null;
        lock (PoolLock)
        {
            if (IdleDecoder == null)
            {
                IdleDecoder = current;
                ResetIdleTimerLocked();
            }
            else
            {
                excess = current;
            }
        }
        excess?.Dispose();
    }

    private FfmpegDecoder? decoder;
    private ICompositionGpuInterop? interop;
    private CompositionDrawingSurface? surface;
    private ICompositionImportedGpuImage? image;
    private nint imported;
    private PixelSize size;

    private bool Shared => surface != null;
    internal long LastNativeDecodeTicks { get; private set; }
    internal long LastCompositorTicks { get; private set; }

    private async Task Initialize()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } window }
            || ElementComposition.GetElementVisual(window) is not { } visual)
            return;
        var gpu = await visual.Compositor.TryGetCompositionGpuInterop();
        if (gpu == null || !gpu.SupportedImageHandleTypes.Contains(HandleType) ||
            !gpu.GetSynchronizationCapabilities(HandleType).HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex))
            return;
        interop = gpu;
        surface = visual.Compositor.CreateDrawingSurface();
    }

    private async ValueTask<FfmpegDecoder> GetDecoderAsync()
    {
        if (decoder == null)
        {
            if (useSharedTexture) await Dispatcher.UIThread.InvokeAsync(Initialize).ConfigureAwait(false);
            decoder = Shared
                ? await AcquireSharedDecoderAsync().ConfigureAwait(false)
                : new FfmpegDecoder(replay: true, shared: false);
        }
        return decoder;
    }

    public async Task PrepareAsync() => await GetDecoderAsync().ConfigureAwait(false);

    public async ValueTask DecodeAsync(ScreenMoment moment)
    {
        var codec = await GetDecoderAsync().ConfigureAwait(false);
        await PresentAsync(codec.DecodeBatch(moment), codec.PictureSize).ConfigureAwait(false);
    }

    internal async ValueTask AdvanceAsync(byte[] packet) => (await GetDecoderAsync().ConfigureAwait(false)).Advance(packet);

    internal async ValueTask<VideoPicture?> DecodeDesktopAsync(byte[] packet)
    {
        var codec = await GetDecoderAsync().ConfigureAwait(false);
        long t0 = Stopwatch.GetTimestamp();
        if (!codec.TryDecode(packet, out nint handle)) return null;
        long t1 = Stopwatch.GetTimestamp();
        LastNativeDecodeTicks = t1 - t0;
        var pixels = codec.PictureSize;
        if (Math.Max(pixels.Width, pixels.Height) > 3840 || Math.Min(pixels.Width, pixels.Height) > 2160)
            throw new System.IO.InvalidDataException("Unexpected desktop dimensions.");
        await PresentAsync(handle, pixels).ConfigureAwait(false);
        LastCompositorTicks = Stopwatch.GetTimestamp() - t1;
        return Render();
    }

    internal void Reset()
    {
        decoder?.Reset();
        // A fresh device can reuse a numeric handle even at the same size.
        imported = 0;
    }

    private async ValueTask PresentAsync(nint handle, PixelSize pixels)
    {
        if (!Shared) return;
        ICompositionImportedGpuImage? retiring = null;
        try
        {
            // Submit the GPU surface update synchronously on the UI render tick and await its
            // completion off the UI thread, avoiding a second UI-thread continuation hop per frame.
            Task? update = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (image == null || handle != imported || size != pixels)
                {
                    retiring = image;
                    image = null;
                    size = pixels;
                    image = interop!.ImportImage(new PlatformHandle(handle, HandleType), new PlatformGraphicsExternalImageProperties
                    {
                        Width = size.Width,
                        Height = size.Height,
                        Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm,
                        TopLeftOrigin = true,
                    });
                    imported = handle;
                }
                // Dirty the host VideoView in the same compositor commit as UpdateWithKeyedMutexAsync so
                // Avalonia renders the updated surface on the current vsync instead of deferring to the next one.
                VideoView.NotifySurfaceUpdated(surface!);
                update = surface!.UpdateWithKeyedMutexAsync(image, 0, 0);
            }, DispatcherPriority.Render).GetTask().ConfigureAwait(false);
            await update!.ConfigureAwait(false);
        }
        finally
        {
            if (retiring != null)
                Retire(retiring);
        }
    }

    private static void Retire(ICompositionImportedGpuImage texture)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await texture.DisposeAsync();
            }
            catch (Exception error)
            {
                Trace.TraceError("Video texture cleanup failed: {0}", error);
            }
        });
    }

    public VideoPicture Render() => surface != null ? new(surface, size) : new(decoder!.Render());

    public void Dispose()
    {
        var current = decoder;
        if (current == null && surface == null) return;
        decoder = null;
        if (surface is not { } drawing)
        {
            current?.Dispose();
            return;
        }
        surface = null;
        var texture = image;
        image = null;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                drawing.Dispose();
                if (texture != null) await texture.DisposeAsync();
                // Reuse the producer only after the compositor releases the previous import.
                if (current != null)
                    ReturnSharedDecoder(current);
            }
            catch (Exception error)
            {
                current?.Dispose();
                Trace.TraceError("Video surface cleanup failed: {0}", error);
            }
        });
    }
}
