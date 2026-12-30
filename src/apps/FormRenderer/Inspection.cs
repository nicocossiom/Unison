using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
#if !NETFRAMEWORK
using System.Numerics;
#endif
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;

namespace Unison.FormRenderer;

internal sealed class Inspection
{
    internal sealed record Node(
        string path,
        string name,
        string type,
        Rectangle bounds,
        string dock,
        string anchor,
        string text,
        bool enabled,
        bool? visible,
        string font,
        Size preferred
    );

    internal sealed record Finding(string code, string path, string detail);

    internal sealed record CheckResult(
        string Expression,
        bool Passed,
        string? ActualText = null,
        Rectangle? ActualBounds = null,
        Rectangle? ReferenceBounds = null,
        string? Error = null
    );

    internal sealed record LayoutChange(string Path, int[]? Before, int[]? After);

    internal sealed record ComparisonResult(
        int ChangedPixels,
        double Fraction,
        Size Before,
        Size After,
        Rectangle Bounds,
        List<Rectangle> Regions
    );

    internal readonly List<Node> Nodes = [];
    internal readonly List<Finding> Issues = [];

    // Explicit constraints run independently of the heuristic warnings.
    internal CheckResult Check(string expression)
    {
        Node Resolve(string key)
        {
            Node? match = null;
            for (int i = 0; i < Nodes.Count; i++)
            {
                var n = Nodes[i];
                if (n.path == key || (key != "root" && n.name == key))
                {
                    if (match != null)
                        throw new ArgumentException($"Expected one node for '{key}', found multiple.");
                    match = n;
                }
            }
            if (match == null)
                throw new ArgumentException($"Expected one node for '{key}', found 0.");
            return match;
        }
        try
        {
            int equals = expression.IndexOf('=');
            int dot = expression.LastIndexOf('.', equals);
            if (dot <= 0)
                throw new ArgumentException("Expected node.rule=value.");
            var node = Resolve(expression.Substring(0, dot));
            string rule = expression.Substring(dot + 1, equals - dot - 1);
            string value = expression.Substring(equals + 1);
            var rect = node.bounds;
            if (rule is "leftOf" or "above" or "inside" or "disjoint" or "alignedTop")
            {
                var other = Resolve(value);
                bool passed =
                    node.visible == true
                    && other.visible == true
                    && rule switch
                    {
                        "leftOf" => rect.Right <= other.bounds.Left,
                        "above" => rect.Bottom <= other.bounds.Top,
                        "inside" => other.bounds.Contains(rect),
                        "alignedTop" => rect.Top == other.bounds.Top,
                        _ => !rect.IntersectsWith(other.bounds),
                    };
                return new CheckResult(expression, passed, ActualBounds: rect, ReferenceBounds: other.bounds);
            }
            string actual = rule switch
            {
                "width" => rect.Width.ToString(CultureInfo.InvariantCulture),
                "height" => rect.Height.ToString(CultureInfo.InvariantCulture),
                "bounds" => $"{rect.X},{rect.Y},{rect.Width},{rect.Height}",
                "visible" => node.visible == true ? "true" : "false",
                "enabled" => node.enabled ? "true" : "false",
                _ => throw new ArgumentException($"Unknown layout rule '{rule}'."),
            };
            return new CheckResult(expression, actual == value, ActualText: actual);
        }
        catch (ArgumentException error)
        {
            return new CheckResult(expression, false, Error: error.Message);
        }
    }

    internal static int[] Bounds(Rectangle r) => [r.X, r.Y, r.Width, r.Height];

    internal static void WriteRect(Utf8JsonWriter w, Rectangle r)
    {
        w.WriteStartArray();
        w.WriteNumberValue(r.X);
        w.WriteNumberValue(r.Y);
        w.WriteNumberValue(r.Width);
        w.WriteNumberValue(r.Height);
        w.WriteEndArray();
    }

    internal static void WriteBounds(Utf8JsonWriter w, int[] b)
    {
        w.WriteStartArray();
        w.WriteNumberValue(b[0]);
        w.WriteNumberValue(b[1]);
        w.WriteNumberValue(b[2]);
        w.WriteNumberValue(b[3]);
        w.WriteEndArray();
    }

    internal void WriteTree(Utf8JsonWriter w)
    {
        w.WriteStartArray();
        for (int i = 0; i < Nodes.Count; i++)
        {
            var n = Nodes[i];
            w.WriteStartObject();
            w.WriteString("path", n.path);
            w.WriteString("name", n.name);
            w.WriteString("type", n.type);
            w.WritePropertyName("bounds");
            WriteRect(w, n.bounds);
            w.WriteString("dock", n.dock);
            w.WriteString("anchor", n.anchor);
            w.WriteString("text", n.text);
            w.WriteBoolean("enabled", n.enabled);
            if (n.visible.HasValue)
                w.WriteBoolean("visible", n.visible.Value);
            else
                w.WriteNull("visible");
            w.WriteString("font", n.font);
            w.WriteStartArray("preferred");
            w.WriteNumberValue(n.preferred.Width);
            w.WriteNumberValue(n.preferred.Height);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    internal void WriteIssues(Utf8JsonWriter w)
    {
        w.WriteStartArray();
        for (int i = 0; i < Issues.Count; i++)
        {
            var f = Issues[i];
            w.WriteStartObject();
            w.WriteString("code", f.code);
            w.WriteString("path", f.path);
            w.WriteString("detail", f.detail);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    internal static void WriteChecks(Utf8JsonWriter w, CheckResult[] checks)
    {
        w.WriteStartArray();
        for (int i = 0; i < checks.Length; i++)
        {
            var c = checks[i];
            w.WriteStartObject();
            w.WriteString("expression", c.Expression);
            w.WriteBoolean("passed", c.Passed);
            if (c.Error != null)
                w.WriteString("error", c.Error);
            else if (c.ActualBounds.HasValue)
            {
                w.WritePropertyName("actual");
                WriteRect(w, c.ActualBounds.Value);
                w.WritePropertyName("reference");
                WriteRect(w, c.ReferenceBounds!.Value);
            }
            else
                w.WriteString("actual", c.ActualText);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    internal static void WriteLayoutChanges(Utf8JsonWriter w, List<LayoutChange> changes)
    {
        w.WriteStartArray();
        for (int i = 0; i < changes.Count; i++)
        {
            var item = changes[i];
            w.WriteStartObject();
            w.WriteString("path", item.Path);
            w.WritePropertyName("before");
            if (item.Before != null)
                WriteBounds(w, item.Before);
            else
                w.WriteNullValue();
            w.WritePropertyName("after");
            if (item.After != null)
                WriteBounds(w, item.After);
            else
                w.WriteNullValue();
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    internal static void WriteComparison(Utf8JsonWriter w, ComparisonResult c)
    {
        static void WriteSize(Utf8JsonWriter w, Size s)
        {
            w.WriteStartObject();
            w.WriteBoolean("IsEmpty", s.IsEmpty);
            w.WriteNumber("Width", s.Width);
            w.WriteNumber("Height", s.Height);
            w.WriteEndObject();
        }

        w.WriteStartObject();
        w.WriteNumber("changedPixels", c.ChangedPixels);
        w.WriteNumber("fraction", c.Fraction);
        w.WritePropertyName("before");
        WriteSize(w, c.Before);
        w.WritePropertyName("after");
        WriteSize(w, c.After);
        w.WritePropertyName("bounds");
        WriteRect(w, c.Bounds);
        w.WriteStartArray("regions");
        for (int i = 0; i < c.Regions.Count; i++)
            WriteRect(w, c.Regions[i]);
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static string ImageId(string file)
    {
        using var stream = File.OpenRead(file);
        using var hash = SHA256.Create();
        return Convert.ToBase64String(hash.ComputeHash(stream));
    }

    internal List<LayoutChange>? Snapshot(string output, string baseline, string? imageId = null)
    {
        string id = imageId ?? ImageId(output);
        using (var stream = new FileStream(output + ".layout", FileMode.Create, FileAccess.Write, FileShare.None, 8192))
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("imageId", id);
            writer.WriteStartObject("controls");
            for (int i = 0; i < Nodes.Count; i++)
            {
                var n = Nodes[i];
                writer.WritePropertyName(n.path);
                WriteRect(writer, n.bounds);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        string baselineLayout = baseline + ".layout.json";
        if (baseline.Length == 0 || !File.Exists(baselineLayout))
            return null;
        Dictionary<string, int[]> old;
        string? prevImageId;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(baselineLayout));
            var root = doc.RootElement;
            if (!root.TryGetProperty("imageId", out var idEl) || idEl.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("controls", out var ctrlEl) || ctrlEl.ValueKind != JsonValueKind.Object)
                return null;
            prevImageId = idEl.GetString();
            if (prevImageId != ImageId(baseline))
                return null;
            old = new Dictionary<string, int[]>();
            foreach (var prop in ctrlEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Array || prop.Value.GetArrayLength() != 4)
                    return null;
                var arr = new int[4];
                int idx = 0;
                foreach (var v in prop.Value.EnumerateArray())
                    arr[idx++] = v.GetInt32();
                old[prop.Name] = arr;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        var current = new Dictionary<string, int[]>(Nodes.Count);
        for (int i = 0; i < Nodes.Count; i++)
            current[Nodes[i].path] = Bounds(Nodes[i].bounds);

        List<LayoutChange> changes = [];
        foreach (var kv in old)
        {
            if (!current.TryGetValue(kv.Key, out var after))
                changes.Add(new LayoutChange(kv.Key, kv.Value, null));
            else if (kv.Value[0] != after[0] || kv.Value[1] != after[1] || kv.Value[2] != after[2] || kv.Value[3] != after[3])
                changes.Add(new LayoutChange(kv.Key, kv.Value, after));
        }
        foreach (var kv in current)
        {
            if (!old.ContainsKey(kv.Key))
                changes.Add(new LayoutChange(kv.Key, null, kv.Value));
        }
        return changes;
    }

    internal Inspection(Control root, bool hidden, bool detailed)
    {
        Font? lastFont = null;
        string lastFontText = "";
        string FormatFont(Font font)
        {
            if (ReferenceEquals(font, lastFont))
                return lastFontText;
            lastFont = font;
            return lastFontText = $"{font.Name} {font.SizeInPoints:0.##}pt";
        }

        void Walk(Control c, string path, Point origin)
        {
            var box = new Rectangle(origin, c.Size);
            string caption =
                c is TextBox { UseSystemPasswordChar: true } or TextBox { PasswordChar: not '\0' }
                || c is MaskedTextBox { UseSystemPasswordChar: true } or MaskedTextBox { PasswordChar: not '\0' }
                    ? "[masked]"
                    : c.Text;
            var preferred = !detailed ? Size.Empty : c.GetPreferredSize(c is Label && c.Width > 0 ? new Size(c.Width, 0) : Size.Empty);
            bool shown = c == root || NativeCapture.Shown(c, hidden);
            Nodes.Add(
                new(
                    path,
                    c.Name,
                    c.GetType().FullName!,
                    box,
                    c.Dock.ToString(),
                    c.Anchor.ToString(),
                    caption.Length > 160 ? caption.Substring(0, 160) : caption,
                    c.Enabled,
                    shown,
                    FormatFont(c.Font),
                    preferred
                )
            );
            if (!shown)
                return;
            if (!detailed)
            {
                if (!c.HasChildren)
                    return;
                int index = 0;
                foreach (Control child in c.Controls)
                    Walk(child, path + "/" + index++ + "-" + child.Name, root.PointToClient(c.PointToScreen(child.Location)));
                return;
            }
            void Flag(string code, string message) => Issues.Add(new(code, path, message));
            if (box.Width < 2 || box.Height < 2)
                Flag("small", "Less than two pixels on one axis.");
            if (
                c is Label or ButtonBase
                && caption.Length > 0
                && !c.AutoSize
                && (preferred.Width > c.Width + 2 || preferred.Height > c.Height + 2)
            )
                Flag("text-fit", "Preferred size exceeds bounds. Check wrapping or clipping.");
            if (c is PictureBox { Image: null, BackgroundImage: null } || c is Button { Image: null, Text: "", BackgroundImage: null })
                Flag("empty-image", "Check for an unassigned image or custom painting.");
            if (!c.HasChildren)
                return;
            List<Control>? siblings = null;
            int i = 0;
            foreach (Control child in c.Controls)
            {
                string key = path + "/" + i++ + "-" + child.Name;
                if (NativeCapture.Shown(child, hidden) && c is not TabControl)
                {
                    if (!c.ClientRectangle.Contains(child.Bounds) && c is not ScrollableControl { AutoScroll: true })
                        Issues.Add(new("outside", key, "Extends beyond the parent client area."));
                    if (siblings != null)
                    {
                        var childBounds = child.Bounds;
                        var childType = child.GetType();
                        bool childNoDock = child.Dock == DockStyle.None;
                        for (int s = 0; s < siblings.Count; s++)
                        {
                            var other = siblings[s];
                            var otherBounds = other.Bounds;
                            var overlap = Rectangle.Intersect(childBounds, otherBounds);
                            if (overlap.Width > 2 && overlap.Height > 2 && childNoDock && other.Dock == DockStyle.None)
                                Issues.Add(new("overlap", key, $"Intersects sibling {other.Name} by {overlap.Width}x{overlap.Height}."));
                            if (
                                other.GetType() == childType
                                && Math.Abs(otherBounds.Top - childBounds.Top) is 1 or 2
                                && !otherBounds.IntersectsWith(childBounds)
                            )
                                Issues.Add(new("alignment", key, $"Top differs slightly from {other.Name}."));
                        }
                    }
                    (siblings ??= []).Add(child);
                }
                var offset = root.PointToClient(c.PointToScreen(child.Location));
                Walk(child, key, offset);
            }
            if (siblings != null && siblings.Count >= 3)
            {
                siblings.Sort((x, y) =>
                {
                    int cmp = x.Top.CompareTo(y.Top);
                    return cmp != 0 ? cmp : x.Left.CompareTo(y.Left);
                });
                for (int j = 2; j < siblings.Count; j++)
                {
                    var a = siblings[j - 2];
                    var b = siblings[j - 1];
                    var d = siblings[j];
                    if (a.Top != b.Top || b.Top != d.Top || a.GetType() != b.GetType() || b.GetType() != d.GetType())
                        continue;
                    int left = b.Left - a.Right,
                        right = d.Left - b.Right;
                    if (left >= 0 && right >= 0 && Math.Abs(left - right) > 3)
                        Flag("spacing", $"Uneven gaps around {b.Name}: {left} and {right}px.");
                }
            }
        }
        Walk(root, "root", Point.Empty);
    }

    internal void Annotate(Bitmap source, string path, string flags)
    {
        var bitmap = source;
        using var g = Graphics.FromImage(bitmap);
        var options = flags.Split(',');
        bool showIssues = Array.IndexOf(options, "issues") >= 0;
        bool showBounds = Array.IndexOf(options, "bounds") >= 0;
        bool showNames = Array.IndexOf(options, "names") >= 0;
        HashSet<string>? flagged = showIssues ? new HashSet<string>(Issues.Select(x => x.path)) : null;
        for (int i = 0; i < Nodes.Count; i++)
        {
            var node = Nodes[i];
            if (node.visible == false)
                continue;
            bool issue = flagged != null && flagged.Contains(node.path);
            if (issue || showBounds)
                g.DrawRectangle(
                    issue ? Pens.Red : Pens.DodgerBlue,
                    node.bounds.X,
                    node.bounds.Y,
                    Math.Max(0, node.bounds.Width - 1),
                    Math.Max(0, node.bounds.Height - 1)
                );
            if (showNames && node.name.Length > 0)
            {
                var label = g.MeasureString(node.name, SystemFonts.DefaultFont);
                g.FillRectangle(issue ? Brushes.DarkRed : Brushes.MidnightBlue, node.bounds.X, node.bounds.Y, label.Width, label.Height);
                g.DrawString(node.name, SystemFonts.DefaultFont, Brushes.White, node.bounds.Location);
            }
        }
        bitmap.Save(path, ImageFormat.Png);
    }

    internal static unsafe ComparisonResult Compare(Bitmap current, string baseline, string output)
    {
        using var before = new Bitmap(baseline);
        int width = Math.Max(before.Width, current.Width),
            height = Math.Max(before.Height, current.Height);
        if ((long)width * height > 32000000)
            throw new ArgumentException("Comparison canvas too large.");
        // The decoded baseline is private to this comparison. Reuse its pixels
        // as the diff canvas when no conversion or enlargement is needed.
        using var canvas = before.Size == current.Size && before.PixelFormat == PixelFormat.Format32bppArgb
            ? null
            : new Bitmap(width, height);
        int count = 0,
            x1 = width,
            y1 = height,
            x2 = -1,
            y2 = -1;
        int columns = (width + 63) / 64;
        var flags = new bool[columns * ((height + 63) / 64)];
        var tiles = new List<Point>();
        int pink = Color.DeepPink.ToArgb();
        BitmapData Lock(Bitmap b, ImageLockMode mode) => b.LockBits(new Rectangle(Point.Empty, b.Size), mode, PixelFormat.Format32bppArgb);
        var a = Lock(before, canvas == null ? ImageLockMode.ReadWrite : ImageLockMode.ReadOnly);
        var b = Lock(current, ImageLockMode.ReadOnly);
        var d = canvas == null ? a : Lock(canvas, ImageLockMode.WriteOnly);
        try
        {
            byte* aBase = (byte*)a.Scan0;
            byte* bBase = (byte*)b.Scan0;
            byte* dBase = (byte*)d.Scan0;
            int aW = a.Width, aH = a.Height, bW = b.Width, bH = b.Height;
            int aStride = a.Stride, bStride = b.Stride, dStride = d.Stride;
#if !NETFRAMEWORK
            bool simd = Vector.IsHardwareAccelerated;
            int vecLen = Vector<int>.Count;
            var rgbMask = new Vector<int>(0xffffff);
            var alphaMask = new Vector<int>(0x40000000);
#endif
            for (int y = 0; y < height; y++)
            {
                int* dst = (int*)(dBase + (long)y * dStride);
                bool inA = y < aH;
                bool inB = y < bH;
                int* srcA = inA ? (int*)(aBase + (long)y * aStride) : null;
                int* srcB = inB ? (int*)(bBase + (long)y * bStride) : null;
                int commonW = inA && inB ? Math.Min(aW, bW) : 0;
                int x = 0;
                int tileRow = (y >> 6) * columns;
#if !NETFRAMEWORK
                if (simd && commonW >= vecLen)
                {
                    int limit = commonW - vecLen;
                    while (x <= limit)
                    {
                        var va = *(Vector<int>*)(srcA + x);
                        var vb = *(Vector<int>*)(srcB + x);
                        if (Vector.EqualsAll(va, vb))
                        {
                            *(Vector<int>*)(dst + x) = (vb & rgbMask) | alphaMask;
                            x += vecLen;
                            continue;
                        }
                        for (int k = 0; k < vecLen; k++, x++)
                        {
                            int np = srcB[x];
                            if (srcA[x] == np)
                            {
                                dst[x] = (np & 0xffffff) | 0x40000000;
                            }
                            else
                            {
                                dst[x] = pink;
                                count++;
                                if (x < x1) x1 = x;
                                if (y < y1) y1 = y;
                                if (x > x2) x2 = x;
                                if (y > y2) y2 = y;
                                int tile = tileRow + (x >> 6);
                                if (!flags[tile])
                                {
                                    flags[tile] = true;
                                    tiles.Add(new Point(x >> 6, y >> 6));
                                }
                            }
                        }
                    }
                }
#endif
                for (; x < commonW; x++)
                {
                    int np = srcB[x];
                    if (srcA[x] == np)
                    {
                        dst[x] = (np & 0xffffff) | 0x40000000;
                    }
                    else
                    {
                        dst[x] = pink;
                        count++;
                        if (x < x1) x1 = x;
                        if (y < y1) y1 = y;
                        if (x > x2) x2 = x;
                        if (y > y2) y2 = y;
                        int tile = tileRow + (x >> 6);
                        if (!flags[tile])
                        {
                            flags[tile] = true;
                            tiles.Add(new Point(x >> 6, y >> 6));
                        }
                    }
                }
                for (; x < width; x++)
                {
                    bool oldPixel = inA && x < aW,
                        newPixel = inB && x < bW;
                    if (oldPixel != newPixel)
                    {
                        dst[x] = pink;
                        count++;
                        if (x < x1) x1 = x;
                        if (y < y1) y1 = y;
                        if (x > x2) x2 = x;
                        if (y > y2) y2 = y;
                        int tile = tileRow + (x >> 6);
                        if (!flags[tile])
                        {
                            flags[tile] = true;
                            tiles.Add(new Point(x >> 6, y >> 6));
                        }
                    }
                    else
                        dst[x] = 0;
                }
            }
            if (canvas == null)
            {
                // Wrap the locked pixels without inheriting the source file's
                // DPI or metadata. Dispose the view before releasing the lock.
                using var view = new Bitmap(width, height, d.Stride, PixelFormat.Format32bppArgb, d.Scan0);
                view.Save(output, ImageFormat.Png);
            }
        }
        finally
        {
            before.UnlockBits(a);
            current.UnlockBits(b);
            canvas?.UnlockBits(d);
        }
        canvas?.Save(output, ImageFormat.Png);
        var regions = new List<Rectangle>(tiles.Count);
        var canvasRect = new Rectangle(0, 0, width, height);
        for (int i = 0; i < tiles.Count; i++)
            regions.Add(Rectangle.Intersect(new Rectangle(tiles[i].X * 64, tiles[i].Y * 64, 64, 64), canvasRect));
        return new ComparisonResult(
            count,
            (double)count / (width * height),
            before.Size,
            current.Size,
            count == 0 ? Rectangle.Empty : Rectangle.FromLTRB(x1, y1, x2 + 1, y2 + 1),
            regions
        );
    }
}
