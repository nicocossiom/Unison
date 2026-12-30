using System;
using System.IO;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Unison.Machine;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Desktop;

internal sealed unsafe class FfmpegDecoder : IReplayDecoder
{
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;

    [DefaultDllImportSearchPaths(Search)]
    [DllImport("UnisonDecoder", CallingConvention = CallingConvention.Cdecl)]
    private static extern int decoder_open(out nint decoder);

    [DefaultDllImportSearchPaths(Search)]
    [DllImport("UnisonDecoder", CallingConvention = CallingConvention.Cdecl)]
    private static extern int decoder_read(
        nint decoder,
        byte* packet,
        int length,
        byte* output,
        int capacity,
        out int width,
        out int height
    );

    [DefaultDllImportSearchPaths(Search)]
    [DllImport("UnisonDecoder", CallingConvention = CallingConvention.Cdecl)]
    private static extern int decoder_advance(nint decoder, byte* packet, int length);

    [DefaultDllImportSearchPaths(Search)]
    [DllImport("UnisonDecoder", CallingConvention = CallingConvention.Cdecl)]
    private static extern void decoder_close(nint decoder);

    [DefaultDllImportSearchPaths(Search)]
    [DllImport("UnisonDecoder", CallingConvention = CallingConvention.Cdecl)]
    private static extern int decoder_present(nint decoder, byte* packet, int length, out nint handle, out int width, out int height);

    // A disconnect can dispose the viewer while a native read is still in flight.
    private readonly object lifetime = new();
    private nint decoder;
    private bool faulted;
    internal byte[] Output { get; }
    internal PixelSize PictureSize { get; private set; }
    internal bool IsShared => Output.Length == 0;
    internal bool IsHealthy
    {
        get
        {
            lock (lifetime)
                return !faulted && decoder != 0;
        }
    }

    internal FfmpegDecoder(bool replay = false, bool shared = false)
    {
        Output = shared ? [] : new byte[(replay ? 3840 * 2160 : 1280 * 720) * 3 / 2];
        Open();
    }

    private void Open()
    {
        int result;
        try { result = decoder_open(out decoder); }
        catch (DllNotFoundException e) when (OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Linux video requires the Studio decoder and matching FFmpeg libraries.", e);
        }
        if (result < 0 && OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException($"Cannot start VA-API H.264 decoding. Check your GPU driver and render device permissions (FFmpeg {result}).");
        if (result < 0)
            throw new PlatformNotSupportedException($"Cannot start hardware H.264 decoding (FFmpeg {result}).");
    }

    internal void Reset()
    {
        lock (lifetime)
        {
            Dispose();
            Open();
        }
    }

    internal int Process(byte[] packet)
    {
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(decoder == 0, this);
            fixed (
                byte* data = packet,
                    output = Output
            )
            {
                int length = decoder_read(decoder, data, packet.Length, output, Output.Length, out int width, out int height);
                if (length < 0)
                {
                    faulted = true;
                    throw new InvalidDataException($"Hardware H.264 decoding failed (FFmpeg {length}).");
                }
                if (length > 0)
                    PictureSize = new PixelSize(width, height);
                return length;
            }
        }
    }

    public ValueTask DecodeAsync(ScreenMoment moment)
    {
        DecodeBatch(moment);
        return ValueTask.CompletedTask;
    }

    internal nint DecodeBatch(ScreenMoment moment)
    {
        if (moment.Frames.Count == 0) throw new InvalidDataException("Empty video batch.");
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(decoder == 0, this);
            for (int i = 0; i < moment.Frames.Count - 1; i++)
            {
                Advance(moment.Frames[i].AnnexB);
            }
            if (!TryDecode(moment.Frames[^1].AnnexB, out nint handle))
                throw new InvalidDataException("Incomplete H.264 recording frame.");
            return handle;
        }
    }

    internal void Advance(byte[] packet)
    {
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(decoder == 0, this);
            fixed (byte* data = packet)
            {
                int result = decoder_advance(decoder, data, packet.Length);
                if (result < 0)
                {
                    faulted = true;
                    throw new InvalidDataException($"Hardware H.264 decoding failed (FFmpeg {result}).");
                }
            }
        }
    }

    // WebRTC can deliver an access unit before the decoder has a picture ready.
    internal bool TryDecode(byte[] packet, out nint handle)
    {
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(decoder == 0, this);
            handle = 0;
            if (Output.Length != 0)
            {
                int length = Process(packet);
                if (length == 0) return false;
                if (length != PictureSize.Width * PictureSize.Height * 3 / 2)
                    throw new InvalidDataException("Incomplete H.264 frame.");
                return true;
            }
            fixed (byte* data = packet)
            {
                int result = decoder_present(decoder, data, packet.Length, out handle, out int width, out int height);
                if (result < 0)
                {
                    faulted = true;
                    throw new InvalidDataException($"Direct3D presentation failed (0x{result:X8}).");
                }
                if (result == 0) return false;
                PictureSize = new PixelSize(width, height);
                return true;
            }
        }
    }

    internal WriteableBitmap Decode(ScreenMoment moment)
    {
        DecodeAsync(moment).GetAwaiter().GetResult();
        return Render();
    }

    VideoPicture IReplayDecoder.Render() => new(Render());

    public WriteableBitmap Render()
    {
        var bitmap = new WriteableBitmap(PictureSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        WindowsVideoPlayer.Draw(bitmap, Output);
        return bitmap;
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            decoder_close(decoder);
            decoder = 0;
        }
    }
}
