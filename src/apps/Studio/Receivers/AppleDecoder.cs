using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Unison.Machine;
using Unison.Studio.ViewModels;

namespace Unison.Studio;

// CoreMedia/VideoToolbox C ABI shared by the macOS and iOS clients.
internal sealed unsafe class AppleDecoder : IReplayDecoder
{
    private const string Root = "/System/Library/Frameworks/";
    private const string CF = Root + "CoreFoundation.framework/CoreFoundation";
    private const string CM = Root + "CoreMedia.framework/CoreMedia";
    private const string CV = Root + "CoreVideo.framework/CoreVideo";
    private const string VT = Root + "VideoToolbox.framework/VideoToolbox";

    [DllImport(CF)] static extern void CFRelease(nint obj);
    [DllImport(CF)] static extern nint CFRetain(nint obj);
    [DllImport(CF)] static extern nint CFDictionaryCreate(nint allocator, nint* keys, nint* values, nint count, nint kc, nint vc);
    [DllImport(CF)] static extern nint CFNumberCreate(nint allocator, nint type, int* value);
    [DllImport(CM)] static extern int CMVideoFormatDescriptionCreateFromH264ParameterSets(nint allocator, nuint count, byte** sets, nuint* sizes, int header, out nint format);
    [DllImport(CM)] static extern int CMBlockBufferCreateWithMemoryBlock(nint allocator, nint data, nuint length, nint blockAllocator, nint source, nuint offset, nuint size, uint flags, out nint block);
    [DllImport(CM)] static extern int CMBlockBufferReplaceDataBytes(byte* src, nint block, nuint offset, nuint size);
    [DllImport(CM)] static extern int CMSampleBufferCreateReady(nint allocator, nint block, nint format, nint count, nint timings, nint times, nint sizes, nuint* size, out nint sample);
    [DllImport(VT)] static extern int VTDecompressionSessionCreate(nint allocator, nint format, nint spec, nint attributes, nint* callback, out nint session);
    [DllImport(VT)] static extern int VTDecompressionSessionDecodeFrame(nint session, nint sample, uint flags, nint context, nint info);
    [DllImport(VT)] static extern void VTDecompressionSessionInvalidate(nint session);
    [DllImport(CV)] static extern int CVPixelBufferLockBaseAddress(nint buffer, nuint flags);
    [DllImport(CV)] static extern int CVPixelBufferUnlockBaseAddress(nint buffer, nuint flags);
    [DllImport(CV)] static extern nint CVPixelBufferGetBaseAddress(nint buffer);
    [DllImport(CV)] static extern nuint CVPixelBufferGetWidth(nint buffer);
    [DllImport(CV)] static extern nuint CVPixelBufferGetHeight(nint buffer);
    [DllImport(CV)] static extern nuint CVPixelBufferGetBytesPerRow(nint buffer);
    [DllImport(CV)] static extern uint CVPixelBufferGetPixelFormatType(nint buffer);

    private const int Bgra = 0x42475241;
    private nint format, session, image;
    private byte[] sps = [], pps = [], storage = [];

    [StructLayout(LayoutKind.Sequential)]
    private struct Time { public long Value; public int Scale; public uint Flags; public long Epoch; }

    [UnmanagedCallersOnly]
    private static void Output(nint owner, nint context, int status, uint flags, nint pixel, Time pts, Time duration)
    {
        if (context != 0 && status == 0 && pixel != 0) *(nint*)context = CFRetain(pixel);
    }

    private static nint Constant(string library, string name)
    {
        nint module = NativeLibrary.Load(library);
        try { return Marshal.ReadIntPtr(NativeLibrary.GetExport(module, name)); }
        finally { NativeLibrary.Free(module); }
    }

    private static void Check(int status)
    {
        if (status != 0) throw new InvalidDataException($"VideoToolbox H.264 error {status}.");
    }

    private static void Release(ref nint value)
    {
        if (value != 0) CFRelease(value);
        value = 0;
    }

    private void Open()
    {
        Dispose();
        Avc.Dimensions(sps);
        fixed (byte* a = sps, b = pps)
        {
            byte** sets = stackalloc byte*[2] { a, b };
            nuint* sizes = stackalloc nuint[2] { (nuint)sps.Length, (nuint)pps.Length };
            Check(CMVideoFormatDescriptionCreateFromH264ParameterSets(0, 2, sets, sizes, 4, out format));
        }
        nint key = Constant(CV, "kCVPixelBufferPixelFormatTypeKey");
        int bgra = Bgra;
        nint number = CFNumberCreate(0, 3, &bgra); // kCFNumberSInt32Type
        if (number == 0) throw new OutOfMemoryException();
        nint spec = 0, attributes = 0, module = 0;
        try
        {
            // These exports are callback structures, not pointers to CF objects.
            module = NativeLibrary.Load(CF);
            nint keys = NativeLibrary.GetExport(module, "kCFTypeDictionaryKeyCallBacks");
            nint values = NativeLibrary.GetExport(module, "kCFTypeDictionaryValueCallBacks");
            if (OperatingSystem.IsMacOS())
            {
                nint required = Constant(VT, "kVTVideoDecoderSpecification_RequireHardwareAcceleratedVideoDecoder");
                nint yes = Constant(CF, "kCFBooleanTrue");
                spec = CFDictionaryCreate(0, &required, &yes, 1, keys, values);
                if (spec == 0) throw new OutOfMemoryException();
            }
            attributes = CFDictionaryCreate(0, &key, &number, 1, keys, values);
            if (attributes == 0) throw new OutOfMemoryException();
            nint* callback = stackalloc nint[2] { (nint)(delegate* unmanaged<nint,nint,int,uint,nint,Time,Time,void>)&Output, 0 };
            Check(VTDecompressionSessionCreate(0, format, spec, attributes, callback, out session));
        }
        finally
        {
            Release(ref attributes);
            Release(ref spec);
            Release(ref number);
            if (module != 0) NativeLibrary.Free(module);
        }
    }

    public ValueTask DecodeAsync(ScreenMoment moment)
    {
        Release(ref image);
        for (int i = 0; i < moment.Frames.Count; i++)
        {
            byte[] data = moment.Frames[i].AnnexB;
            int length = 0;
            bool changed = false;
            foreach (var unit in Avc.Units(data))
            {
                var nal = unit.AsSpan();
                switch (nal[0] & 31)
                {
                    case 7: if (!nal.SequenceEqual(sps)) { sps = nal.ToArray(); changed = true; } continue;
                    case 8: if (!nal.SequenceEqual(pps)) { pps = nal.ToArray(); changed = true; } continue;
                }
                int end = checked(length + nal.Length + 4);
                if (storage.Length < end) Array.Resize(ref storage, Math.Max(end, data.Length));
                BinaryPrimitives.WriteInt32BigEndian(storage.AsSpan(length), nal.Length);
                nal.CopyTo(storage.AsSpan(length + 4));
                length = end;
            }
            if (pps.Length == 0 || length == 0) throw new InvalidDataException("Incomplete H.264 access unit.");
            if (session == 0 || changed) Open();
            Decode((nuint)length, i == moment.Frames.Count - 1);
        }
        if (image == 0) throw new InvalidDataException("VideoToolbox produced no picture.");
        return ValueTask.CompletedTask;
    }

    private void Decode(nuint size, bool display)
    {
        nint block = 0, sample = 0, result = 0;
        try
        {
            Check(CMBlockBufferCreateWithMemoryBlock(0, 0, size, 0, 0, 0, size, 1, out block));
            fixed (byte* bytes = storage) Check(CMBlockBufferReplaceDataBytes(bytes, block, 0, size));
            Check(CMSampleBufferCreateReady(0, block, format, 1, 0, 0, 1, &size, out sample));
            // No async or temporal processing flags. The callback completes before return.
            Check(VTDecompressionSessionDecodeFrame(session, sample, display ? 0u : 2u, display ? (nint)(&result) : 0, 0));
            if (result == 0) return;
            Release(ref image);
            image = result;
            result = 0;
        }
        finally { Release(ref result); Release(ref sample); Release(ref block); }
    }

    public VideoPicture Render()
    {
        if (image == 0) throw new InvalidOperationException();
        Check(CVPixelBufferLockBaseAddress(image, 1));
        try
        {
            int w = checked((int)CVPixelBufferGetWidth(image)), h = checked((int)CVPixelBufferGetHeight(image));
            int stride = checked((int)CVPixelBufferGetBytesPerRow(image));
            nint address = CVPixelBufferGetBaseAddress(image);
            if (address == 0 || CVPixelBufferGetPixelFormatType(image) != Bgra || w is < 1 or > 3840 ||
                h is < 1 or > 3840 || w*h > 3840*2160 || stride < w*4) throw new InvalidDataException("Invalid VideoToolbox picture.");
            return new(new WriteableBitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, address, new PixelSize(w,h), new Vector(96,96), stride));
        }
        finally { CVPixelBufferUnlockBaseAddress(image, 1); Release(ref image); }
    }

    public void Dispose()
    {
        Release(ref image);
        if (session != 0) VTDecompressionSessionInvalidate(session);
        Release(ref session);
        Release(ref format);
    }
}
