using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

// One writer per observer. The RPC reply is the publication barrier. A changed
// frame must survive the next capture while independent encoders consume it.
internal sealed class WindowsAppCapture(int processId) : IAppCapture
{
    private Guid id;
    private int capacity;
    private MemoryMappedFile? mapping;
    private MemoryMappedViewAccessor? view;
    private CapturedFrame? last;
    private bool external = Environment.GetEnvironmentVariable("UNISON_VIDEO_CAPTURE") == "print";

    public async Task<CapturedFrame> ReadAsync(IUiAutomation ui, long previous, CancellationToken cancellation)
    {
        if (mapping == null)
            Allocate(1920 * 1080 * 4);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            VideoSurface surface;
            try
            {
                surface = await ui.CaptureSurfaceAsync(id, capacity, external, cancellation).ConfigureAwait(false);
            }
            catch (StreamJsonRpc.RemoteMethodNotFoundException e)
            {
                throw new InvalidOperationException("Application video requires an updated endpoint with shared surface capture.", e);
            }
            if (surface.Window != 0 && external && GetWindowThreadProcessId((nint)surface.Window, out _) == 0)
            {
                // A hidden desktop can make HWNDs inaccessible from this thread.
                external = false;
                continue;
            }
            int length = Bytes(surface);
            if (length > capacity)
            {
                Allocate(length);
                continue;
            }
            return Snapshot(surface, length, previous);
        }
        throw new IOException("Application surface kept growing during capture.");
    }

    internal static int Bytes(VideoSurface surface)
    {
        if (surface.Width <= 0 || surface.Height <= 0 || (long)surface.Width * surface.Height > 32_000_000)
            throw new InvalidDataException("Invalid application surface dimensions.");
        return surface.Width * surface.Height * 4;
    }

    private void Allocate(int bytes)
    {
        Dispose();
        id = Guid.NewGuid();
        capacity = bytes;
        mapping = MemoryMappedFile.CreateNew("Unison.Video." + id.ToString("N"), capacity);
        try { view = mapping.CreateViewAccessor(); }
        catch
        {
            Dispose();
            throw;
        }
    }

    private unsafe CapturedFrame Snapshot(VideoSurface surface, int length, long previous)
    {
        byte* data = null;
        var handle = view!.SafeMemoryMappedViewHandle;
        handle.AcquirePointer(ref data);
        try
        {
            if (surface.Window != 0)
            {
                nint window = (nint)surface.Window;
                if (!external || GetWindowThreadProcessId(window, out int owner) == 0 || owner != processId)
                    throw new InvalidDataException("Unexpected application window.");
                new Span<byte>(data, length).Clear();
                using var bitmap = new Bitmap(surface.Width, surface.Height, surface.Width * 4, PixelFormat.Format32bppRgb, (nint)data);
                using var graphics = Graphics.FromImage(bitmap);
                var dc = graphics.GetHdc();
                try
                {
                    if (!PrintWindow(window, dc, Environment.OSVersion.Version < new Version(6, 2) ? 0u : 2u))
                        throw new IOException("External window capture failed.");
                }
                finally { graphics.ReleaseHdc(dc); }
            }
            var pixels = new ReadOnlySpan<byte>(data, length);
            if (last == null || last.Width != surface.Width || last.Height != surface.Height || !pixels.SequenceEqual(last.Pixels))
                last = new CapturedFrame(surface.Width, surface.Height, pixels.ToArray(), (last?.Id ?? 0) + 1);
            return previous == last.Id ? last with { Pixels = [] } : last;
        }
        finally { handle.ReleasePointer(); }
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out int owner);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint window, nint dc, uint flags);

    public void Dispose()
    {
        view?.Dispose();
        view = null;
        mapping?.Dispose();
        mapping = null;
        capacity = 0;
    }
}
