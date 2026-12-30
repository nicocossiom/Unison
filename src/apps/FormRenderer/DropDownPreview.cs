using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Unison.FormRenderer;

internal static class DropDownPreview
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        internal int Size;
        internal Rectangle Item,
            Button;
        internal int State;
        internal IntPtr Combo,
            Edit,
            List;
    }

    [DllImport("user32.dll")]
    private static extern bool GetComboBoxInfo(IntPtr handle, ref Info info);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr handle, out Rectangle rect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr handle, IntPtr dc, uint flags);

    internal static void Capture(Control root, string name, Bitmap bitmap)
    {
        var matches = name == "root" ? new[] { root } : root.Controls.Find(name, true);
        if (matches.Length != 1 || matches[0] is not ComboBox box || !box.Visible || box.DropDownStyle == ComboBoxStyle.Simple)
            throw new ArgumentException("--open requires a visible runtime ComboBox name or root.");
        try
        {
            box.DroppedDown = true;
            Application.DoEvents();
            var info = new Info { Size = Marshal.SizeOf(typeof(Info)) };
            if (!box.DroppedDown || !GetComboBoxInfo(box.Handle, ref info) || !GetWindowRect(info.List, out var rect))
                throw new InvalidOperationException("The combo popup could not be opened.");
            var position = root.PointToClient(box.PointToScreen(new Point(0, box.Height)));
            // Native RECT stores right and bottom in the last two integer slots.
            int width = rect.Width - rect.X,
                height = rect.Height - rect.Y;
            if (position.Y + height > bitmap.Height && position.Y - box.Height >= height)
                position.Y -= height + box.Height;
            if (
                width <= 0
                || height <= 0
                || !new Rectangle(Point.Empty, bitmap.Size).Contains(new Rectangle(position, new Size(width, height)))
            )
                throw new InvalidOperationException("Combo popup exceeds the preview. Increase the root dimensions.");
            using var popup = new Bitmap(width, height);
            using (var g = Graphics.FromImage(popup))
            {
                var dc = g.GetHdc();
                try
                {
                    if (!PrintWindow(info.List, dc, 0))
                        throw new InvalidOperationException("Cannot paint combo popup.");
                }
                finally
                {
                    g.ReleaseHdc(dc);
                }
            }
            using var destination = Graphics.FromImage(bitmap);
            destination.DrawImageUnscaled(popup, position);
        }
        finally
        {
            box.DroppedDown = false;
        }
    }
}
