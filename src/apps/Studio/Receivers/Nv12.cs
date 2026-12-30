using Avalonia.Media.Imaging;

namespace Unison.Studio;

internal static class Nv12
{
    internal static unsafe void Draw(WriteableBitmap bitmap, byte[] nv)
    {
        int width = bitmap.PixelSize.Width,
            height = bitmap.PixelSize.Height,
            pixels = width * height;
        using var b = bitmap.Lock();
        fixed (byte* src = nv)
        {
            byte* yPlane = src;
            byte* uvPlane = src + pixels;
            for (int y = 0; y < height; y++)
            {
                byte* px = (byte*)b.Address + y * b.RowBytes;
                byte* yRow = yPlane + y * width;
                byte* uvRow = uvPlane + (y >> 1) * width;
                int x = 0;
                for (; x + 1 < width; x += 2, px += 8)
                {
                    int u = uvRow[x] - 128;
                    int v = uvRow[x + 1] - 128;
                    int cB = 516 * u;
                    int cG = -100 * u - 208 * v;
                    int cR = 409 * v;

                    int l0 = 298 * (yRow[x] - 16) + 128;
                    px[0] = ClampByte((l0 + cB) >> 8);
                    px[1] = ClampByte((l0 + cG) >> 8);
                    px[2] = ClampByte((l0 + cR) >> 8);
                    px[3] = 255;

                    int l1 = 298 * (yRow[x + 1] - 16) + 128;
                    px[4] = ClampByte((l1 + cB) >> 8);
                    px[5] = ClampByte((l1 + cG) >> 8);
                    px[6] = ClampByte((l1 + cR) >> 8);
                    px[7] = 255;
                }
                if (x < width)
                {
                    int u = uvRow[x & ~1] - 128;
                    int v = uvRow[(x & ~1) + 1] - 128;
                    int l = 298 * (yRow[x] - 16) + 128;
                    px[0] = ClampByte((l + 516 * u) >> 8);
                    px[1] = ClampByte((l - 100 * u - 208 * v) >> 8);
                    px[2] = ClampByte((l + 409 * v) >> 8);
                    px[3] = 255;
                }
            }
        }
    }

    private static byte ClampByte(int v) => (uint)v <= 255u ? (byte)v : (v < 0 ? (byte)0 : (byte)255);
}
