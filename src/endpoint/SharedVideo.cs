using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Unison.Protocol;

namespace Unison.Endpoint;

internal static class SharedVideo
{
    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
    private static extern void Copy(IntPtr destination, IntPtr source, UIntPtr bytes);

    internal static VideoSurface Publish(Guid mapping, int capacity, int width, int height, IntPtr pixels, int stride)
    {
#if NET10_0_OR_GREATER
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Shared application capture requires Windows.");
#endif
        var size = new VideoSurface(width, height);
        int length = checked(width * height * 4);
        if (capacity < length)
            return size;
        if (stride != width * 4 || pixels == IntPtr.Zero)
            throw new InvalidOperationException("Expected contiguous BGRA pixels.");
        using var buffer = MemoryMappedFile.OpenExisting("Unison.Video." + mapping.ToString("N"), MemoryMappedFileRights.Write);
        using var view = buffer.CreateViewAccessor(0, length, MemoryMappedFileAccess.Write);
        // Offset zero, with the view kept alive until the synchronous copy completes.
        Copy(view.SafeMemoryMappedViewHandle.DangerousGetHandle(), pixels, (UIntPtr)(uint)length);
        GC.KeepAlive(view);
        return size;
    }
}
