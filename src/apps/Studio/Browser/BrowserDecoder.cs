using System;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Unison.Machine;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Browser;

internal sealed partial class BrowserDecoder : IReplayDecoder
{
    private readonly JSObject session = Open();
    private PixelSize size;

    [JSImport("globalThis.unisonVideo.available")]
    internal static partial Task<bool> Available();

    [JSImport("globalThis.unisonVideo.open")]
    private static partial JSObject Open();

    [JSImport("globalThis.unisonVideo.push")]
    private static partial void Push(JSObject session, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

    [JSImport("globalThis.unisonVideo.ready")]
    private static partial Task<int> Ready(JSObject session);

    [JSImport("globalThis.unisonVideo.copy")]
    private static partial void Copy(JSObject session, [JSMarshalAs<JSType.MemoryView>] Span<byte> pixels, int stride);

    [JSImport("globalThis.unisonVideo.close")]
    private static partial void Close(JSObject session);

    public async ValueTask DecodeAsync(ScreenMoment moment)
    {
        if (moment.Frames.Count == 0) throw new InvalidDataException("Empty video batch.");
        for (int i = 0; i < moment.Frames.Count; i++)
        {
            // Bound queued browser frames on long seeks without flushing the reference chain.
            if (i > 0 && i % 8 == 0) await Ready(session);
            Push(session, moment.Frames[i].AnnexB);
        }
        int dimensions = await Ready(session);
        size = new PixelSize(dimensions >> 16, dimensions & 65535);
    }

    VideoPicture IReplayDecoder.Render() => new(Render());

    public unsafe WriteableBitmap Render()
    {
        var bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
        try
        {
            using var buffer = bitmap.Lock();
            Copy(session, new Span<byte>((void*)buffer.Address, checked(buffer.RowBytes * size.Height)), buffer.RowBytes);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try { Close(session); }
        finally { session.Dispose(); }
    }
}
