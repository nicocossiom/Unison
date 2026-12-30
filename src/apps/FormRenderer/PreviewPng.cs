using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Unison.FormRenderer;

// Encodes PNG once in memory, writes once to disk, computes ImageId without
// re-reading from disk, and in persistent sessions optionally retains only the
// previous compressed PNG (<= 64 KiB). Never retains GDI objects or pixel buffers.
internal sealed class PreviewPng
{
    private const int MaxEncodedBytes = 64 * 1024;
    private const int MaxRetainedBuffer = 256 * 1024;
    private readonly bool cacheEnabled;
    private MemoryStream? buffer;
#if NETFRAMEWORK
    private byte[]? scratch;
#endif
    private byte[]? pixels, encoded;
    private Size size;
    private float dpi;
    internal string? ImageId { get; private set; }

    internal PreviewPng(bool cacheEnabled = true) => this.cacheEnabled = cacheEnabled;

    internal bool Save(Bitmap bitmap, string path, bool needImageId)
    {
        byte[]? current = null;
        if (cacheEnabled)
        {
            current = Fingerprint(bitmap);
            if (encoded != null && size == bitmap.Size && dpi == bitmap.HorizontalResolution && BytesEqual(current, pixels!))
            {
                WriteBytes(path, encoded, encoded.Length);
                return true;
            }
            encoded = null;
            pixels = null;
        }

        ImageId = null;
        // Large or noisy images can otherwise grow a MemoryStream to hundreds
        // of MiB before the post-encode retention check. Stream these to disk.
        if ((!needImageId && !cacheEnabled) || (long)bitmap.Width * bitmap.Height > 2 * 1024 * 1024)
        {
            bitmap.Save(path, ImageFormat.Png);
            if (cacheEnabled && new FileInfo(path).Length <= MaxEncodedBytes)
            {
                encoded = File.ReadAllBytes(path);
                pixels = current;
                size = bitmap.Size;
                dpi = bitmap.HorizontalResolution;
                using var digest = SHA256.Create();
                ImageId = Convert.ToBase64String(digest.ComputeHash(encoded));
            }
            return false;
        }
        buffer ??= new MemoryStream(32768);
        buffer.SetLength(0);
        bitmap.Save(buffer, ImageFormat.Png);
        int length = (int)buffer.Length;
        byte[] data = buffer.GetBuffer();
        WriteBytes(path, data, length);

        bool retain = cacheEnabled && length <= MaxEncodedBytes;
        if (needImageId || retain)
        {
#if NETFRAMEWORK
            using var sha = SHA256.Create();
            ImageId = Convert.ToBase64String(sha.ComputeHash(data, 0, length));
#else
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(data.AsSpan(0, length), hash);
            ImageId = Convert.ToBase64String(hash);
#endif
        }
        if (retain)
        {
            encoded = new byte[length];
            Buffer.BlockCopy(data, 0, encoded, 0, length);
            pixels = current;
            size = bitmap.Size;
            dpi = bitmap.HorizontalResolution;
        }
        if (buffer.Capacity > MaxRetainedBuffer)
            buffer = null;
        return false;
    }

    private static void WriteBytes(string path, byte[] data, int length)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        fs.Write(data, 0, length);
    }

    private static bool BytesEqual(byte[] a, byte[] b)
    {
#if NETFRAMEWORK
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i])
                return false;
        return true;
#else
        return a.AsSpan().SequenceEqual(b);
#endif
    }

    private unsafe byte[] Fingerprint(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int rowBytes = data.Width * 4;
#if !NETFRAMEWORK
            if (data.Stride == rowBytes)
                return SHA256.HashData(new ReadOnlySpan<byte>((void*)data.Scan0, checked(data.Height * rowBytes)));
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte* ptr = (byte*)data.Scan0;
            for (int y = 0; y < data.Height; y++)
                sha.AppendData(new ReadOnlySpan<byte>(ptr + (long)y * data.Stride, rowBytes));
            return sha.GetHashAndReset();
#else
            scratch ??= new byte[32768];
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int chunk = data.Stride == rowBytes ? data.Height : 1;
            for (int y = 0; y < data.Height; y += chunk)
            {
                int bytes = chunk * rowBytes;
                for (int offset = 0; offset < bytes; offset += scratch.Length)
                {
                    int length = Math.Min(bytes - offset, scratch.Length);
                    Marshal.Copy(data.Scan0 + y * data.Stride + offset, scratch, 0, length);
                    sha.AppendData(scratch, 0, length);
                }
            }
            return sha.GetHashAndReset();
#endif
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
