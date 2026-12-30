using System;
using System.Drawing;
using System.Drawing.Imaging;
using Unison.Protocol;
using System.Runtime.InteropServices;

namespace Unison.Host;

internal sealed unsafe partial class WindowsCodec : IDisposable
{
    internal static void ConvertImage(Unison.Machine.CapturedFrame frame, Bitmap canvas, byte[] nv12)
    {
        fixed (byte* pixels = frame.Pixels)
        {
            if (frame.Width == canvas.Width && frame.Height == canvas.Height)
            {
                ConvertBgra(pixels, frame.Width, frame.Height, frame.Width * 4, nv12);
                return;
            }
            using var source = new Bitmap(frame.Width, frame.Height, frame.Width * 4, PixelFormat.Format32bppRgb, (IntPtr)pixels);
            Scale(source, canvas, nv12);
        }
    }

    private static void Scale(Image source, Bitmap canvas, byte[] nv12)
    {
        int width = canvas.Width,
            height = canvas.Height;
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.Black);
            var fit = new VideoSize(source.Width, source.Height).Fit(width, height);
            g.DrawImage(source, (width - fit.Width) / 2, (height - fit.Height) / 2, fit.Width, fit.Height);
        }
        ConvertPixels(canvas, nv12);
    }

    internal static void ConvertPixels(Bitmap canvas, byte[] nv12)
    {
        int width = canvas.Width,
            height = canvas.Height;
        if (((width | height) & 1) != 0 || nv12.Length < checked(width * height * 3 / 2))
            throw new ArgumentException("NV12 needs even dimensions and a complete frame buffer.");
        BitmapData bits = canvas.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            ConvertBgra((byte*)bits.Scan0, width, height, bits.Stride, nv12);
        }
        finally
        {
            canvas.UnlockBits(bits);
        }
    }

    internal static void ConvertBgra(byte* scan0, int width, int height, int stride, byte[] nv12)
    {
        int pixels = width * height;
        if (((width | height) & 1) != 0 || nv12.Length < checked(pixels * 3 / 2))
            throw new ArgumentException("NV12 needs even dimensions and a complete frame buffer.");
        fixed (byte* dst = nv12)
        {
            byte* yPlane = dst;
            byte* uvPlane = dst + pixels;
            for (int y = 0; y < height; y += 2)
            {
                byte* row0 = scan0 + y * stride;
                byte* row1 = row0 + stride;
                byte* yOut0 = yPlane + y * width;
                byte* yOut1 = yOut0 + width;
                byte* uvOut = uvPlane + (y >> 1) * width;
                for (int x = 0; x < width; x += 2)
                {
                    int b00 = row0[0], g00 = row0[1], r00 = row0[2];
                    int b01 = row0[4], g01 = row0[5], r01 = row0[6];
                    int b10 = row1[0], g10 = row1[1], r10 = row1[2];
                    int b11 = row1[4], g11 = row1[5], r11 = row1[6];

                    yOut0[x] = (byte)(16 + ((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8));
                    yOut0[x + 1] = (byte)(16 + ((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8));
                    yOut1[x] = (byte)(16 + ((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8));
                    yOut1[x + 1] = (byte)(16 + ((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8));

                    int b = (b00 + b01 + b10 + b11 + 2) >> 2;
                    int g = (g00 + g01 + g10 + g11 + 2) >> 2;
                    int r = (r00 + r01 + r10 + r11 + 2) >> 2;
                    uvOut[x] = (byte)(128 + ((-38 * r - 74 * g + 112 * b + 128) >> 8));
                    uvOut[x + 1] = (byte)(128 + ((112 * r - 94 * g - 18 * b + 128) >> 8));

                    row0 += 8;
                    row1 += 8;
                }
            }
        }
    }
}
