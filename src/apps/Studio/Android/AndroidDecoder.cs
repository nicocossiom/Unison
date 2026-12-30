using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Android.Media;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Unison.Machine;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Android;

[SupportedOSPlatform("android29.0")]
internal sealed class AndroidDecoder : IReplayDecoder
{
    private const string Mime = "video/avc";
    private MediaCodec? codec;
    private byte[] sps = [], pps = [], pixels = [];
    private PixelSize size;
    private long timestamp;

    private static string? Select(MediaFormat? format)
    {
        using var list = new MediaCodecList(MediaCodecListKind.RegularCodecs);
        foreach (var info in list.GetCodecInfos() ?? [])
        {
            if (info.IsEncoder || !info.IsHardwareAccelerated || !info.GetSupportedTypes().Contains(Mime)) continue;
            using var caps = info.GetCapabilitiesForType(Mime);
            if (caps != null && (format == null || caps.IsFormatSupported(format))) return info.Name;
        }
        return null;
    }

    internal static IReplayDecoder Create() => new AndroidDecoder();

    internal static bool Available() => Select(null) != null;

    private void Open()
    {
        Dispose();
        var (width, height) = Avc.Dimensions(sps);
        using var format = MediaFormat.CreateVideoFormat(Mime, width, height);
        format.SetInteger(MediaFormat.KeyColorFormat, 0x7f420888); // COLOR_FormatYUV420Flexible
        string name = Select(format) ?? throw new PlatformNotSupportedException("No compatible hardware H.264 decoder.");
        if (OperatingSystem.IsAndroidVersionAtLeast(30)) format.SetInteger("low-latency", 1);
        using var sequence = Java.Nio.ByteBuffer.Wrap([0, 0, 0, 1, .. sps]);
        using var picture = Java.Nio.ByteBuffer.Wrap([0, 0, 0, 1, .. pps]);
        format.SetByteBuffer("csd-0", sequence!);
        format.SetByteBuffer("csd-1", picture!);
        codec = MediaCodec.CreateByCodecName(name);
        codec.Configure(format, null, null, MediaCodecConfigFlags.None);
        codec.Start();
    }

    public ValueTask DecodeAsync(ScreenMoment moment)
    {
        if (moment.Frames.Count == 0) throw new InvalidDataException("Empty video batch.");
        using var info = new MediaCodec.BufferInfo();
        for (int i = 0; i < moment.Frames.Count; i++)
        {
            var bytes = moment.Frames[i].AnnexB;
            bool changed = false;
            foreach (var unit in Avc.Units(bytes))
            {
                var nal = unit.AsSpan();
                switch (nal[0] & 31)
                {
                    case 7: if (!nal.SequenceEqual(sps)) { sps = nal.ToArray(); changed = true; } break;
                    case 8: if (!nal.SequenceEqual(pps)) { pps = nal.ToArray(); changed = true; } break;
                }
            }
            if (codec == null || changed)
            {
                if (pps.Length == 0) throw new InvalidDataException("Missing H.264 parameters.");
                Open();
            }
            var decoder = codec!;
            int input = decoder.DequeueInputBuffer(1000000);
            if (input < 0) throw new TimeoutException("MediaCodec input timed out.");
            using (var buffer = decoder.GetInputBuffer(input))
            {
                if (buffer == null || buffer.Remaining() < bytes.Length) throw new InvalidDataException("H.264 frame exceeds input buffer.");
                buffer.Put(bytes);
            }
            decoder.QueueInputBuffer(input, 0, bytes.Length, timestamp += 33333, MediaCodecBufferFlags.None);
            long start = Stopwatch.GetTimestamp();
            int output;
            do
            {
                output = decoder.DequeueOutputBuffer(info, 100000);
                if (output < 0 && Stopwatch.GetElapsedTime(start).TotalSeconds > 2)
                    throw new TimeoutException("MediaCodec did not produce a low-delay H.264 frame.");
            } while (output < 0);
            try
            {
                if (i == moment.Frames.Count - 1)
                {
                    using var image = decoder.GetOutputImage(output) ?? throw new InvalidDataException("Missing decoded image.");
                    Copy(image);
                }
            }
            finally { decoder.ReleaseOutputBuffer(output, false); }
        }
        return ValueTask.CompletedTask;
    }

    private unsafe void Copy(Image image)
    {
        using var crop = image.CropRect ?? throw new InvalidDataException("Missing image crop.");
        int w = crop.Width(), h = crop.Height();
        var planes = image.GetPlanes() ?? throw new InvalidDataException("Missing image planes.");
        if (planes.Length != 3 || w is < 2 or > 3840 || h is < 2 or > 3840 || w*h > 3840*2160 ||
            ((w | h | crop.Left | crop.Top) & 1) != 0) throw new InvalidDataException("Invalid YUV picture.");
        size = new PixelSize(w, h);
        if (pixels.Length != w*h*3/2) pixels = new byte[w*h*3/2];
        for (int p = 0; p < 3; p++)
        {
            using var plane = planes[p];
            using var buffer = plane.Buffer;
            int shift = p == 0 ? 0 : 1;
            int step = plane.PixelStride, stride = plane.RowStride;
            int first = checked((crop.Top >> shift)*stride + (crop.Left >> shift)*step);
            int cols = w >> shift, rows = h >> shift;
            if (buffer == null || !buffer.IsDirect || step <= 0 || stride <= 0 || first < 0 ||
                first + (rows-1L)*stride + (cols-1L)*step >= buffer.Remaining())
                throw new InvalidDataException("Invalid YUV plane.");
            var src = (byte*)buffer.GetDirectBufferAddress() + buffer.Position() + first;
            for (int y = 0; y < rows; y++)
            {
                int dst = (p == 0 ? 0 : w*h + p-1) + y*w;
                if (step == 1 && p == 0) new ReadOnlySpan<byte>(src, w).CopyTo(pixels.AsSpan(dst));
                else for (int x = 0; x < cols; x++) pixels[dst + (x << shift)] = src[x*step];
                src += stride;
            }
        }
    }

    public VideoPicture Render()
    {
        var bitmap = new WriteableBitmap(size, new Vector(96,96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        try { Nv12.Draw(bitmap, pixels); return new(bitmap); }
        catch { bitmap.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (codec == null) return;
        try { codec.Release(); }
        finally { codec.Dispose(); codec = null; }
    }
}
