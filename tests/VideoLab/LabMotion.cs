#if VIDEOLAB_MOTION
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;

namespace Unison.Host;

internal static class LabMotion
{
    private static int frames;

    internal static void Draw(byte[] nv12, int width, int height)
    {
        if (System.Threading.Interlocked.Increment(ref frames) == 1)
            System.IO.File.WriteAllText("motion-host.txt", Environment.ProcessId.ToString());
        using var frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(frame))
        {
            double t = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            g.Clear(Color.WhiteSmoke);
            g.ScaleTransform(width / 1920f, height / 1080f);
            using var font = new Font("Segoe UI", 16, GraphicsUnit.Pixel);
            g.SetClip(new Rectangle(50, 50, 1080, 650));
            for (int i = 0; i < 50; i++)
            {
                int y = 18 + (i * 32 + 1600 - (int)(t * 280 % 1600)) % 1600;
                if (y > 700) continue;
                g.FillRectangle(i % 2 == 0 ? Brushes.LightBlue : Brushes.White, 50, y, 1080, 32);
                g.DrawString($"Order {i:000}          Warehouse {i%7}          Dispatch {i%24:00}:30          Qty {i*73}          Ready for review", font, Brushes.Black, 62, y + 5);
            }
            int x = 390 + (int)(250 * Math.Sin(t * 2));
            g.FillRectangle(Brushes.SlateGray, x, 170, 310, 160);
            g.FillRectangle(Brushes.WhiteSmoke, x + 2, 198, 306, 130);
            g.FillRectangle(Brushes.Green, x + 12, 268, 140 + (int)(120 * Math.Sin(t * 4)), 16);
        }
        WindowsCodec.ConvertPixels(frame, nv12);
    }
}
#endif
