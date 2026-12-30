using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace Unison.Driver;

/// <summary>A line chart of a CSV file the session wrote (<see cref="AutomationSession.Chart"/>), as SVG for the report.</summary>
internal static class Chart
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] Colours = ["#394252", "#0b5cad", "#1a7f37", "#bf9000", "#6f42c1", "#555555"];
    private const int Width = 760,
        Height = 260,
        Left = 56,
        Right = 16,
        Top = 30,
        Bottom = 44;

    public static string Svg(string title, string path, string link)
    {
        if (!File.Exists(path))
            return "";
        string[] lines = File.ReadAllLines(path);
        if (lines.Length < 2)
            return "";
        string[] columns = Split(lines[0]);
        List<double[]> rows = [];
        foreach (string line in lines.Skip(1))
        {
            string[] cells = Split(line);
            rows.Add([
                .. Enumerable
                    .Range(0, columns.Length)
                    .Select(i =>
                        i < cells.Length && double.TryParse(cells[i], NumberStyles.Float, Invariant, out double value) ? value : double.NaN
                    ),
            ]);
        }
        double[] xs = [.. rows.Select(row => row[0]).Where(value => !double.IsNaN(value))];
        double[] ys = [.. rows.SelectMany(row => row.Skip(1)).Where(value => !double.IsNaN(value))];
        if (xs.Length == 0 || ys.Length == 0)
            return "";
        double xMin = xs.Min(),
            xMax = xs.Max(),
            yMin = Math.Min(0, ys.Min()),
            yMax = ys.Max();
        if (xMax <= xMin)
            xMax = xMin + 1;
        if (yMax <= yMin)
            yMax = yMin + 1;
        yMax = Nice(yMax);
        double X(double x) => Left + (x - xMin) / (xMax - xMin) * (Width - Left - Right);
        double Y(double y) => Height - Bottom - (y - yMin) / (yMax - yMin) * (Height - Top - Bottom);

        StringBuilder svg = new();
        svg.Append($"<div class=\"chart\"><svg viewBox=\"0 0 {Width} {Height}\" width=\"{Width}\" role=\"img\" aria-label=\"{E(title)}\">");
        svg.Append($"<text class=\"title\" x=\"{Left}\" y=\"18\">{E(title)}</text>");
        for (int i = 0; i <= 4; i++)
        {
            double value = yMin + (yMax - yMin) * i / 4;
            double y = Y(value);
            svg.Append($"<line class=\"axis\" x1=\"{Left}\" x2=\"{Width - Right}\" y1=\"{F(y)}\" y2=\"{F(y)}\"/>");
            svg.Append($"<text x=\"{Left - 6}\" y=\"{F(y + 4)}\" text-anchor=\"end\">{E(Label(value))}</text>");
        }
        for (int i = 0; i <= 4; i++)
        {
            double value = xMin + (xMax - xMin) * i / 4;
            svg.Append($"<text x=\"{F(X(value))}\" y=\"{Height - Bottom + 16}\" text-anchor=\"middle\">{E(Label(value))}</text>");
        }
        svg.Append($"<text x=\"{(Left + Width - Right) / 2}\" y=\"{Height - 8}\" text-anchor=\"middle\">{E(columns[0])}</text>");
        double legend = Left;
        for (int series = 1; series < columns.Length; series++)
        {
            string colour = Colours[(series - 1) % Colours.Length];
            List<string> points = [];
            foreach (double[] row in rows)
                if (!double.IsNaN(row[0]) && !double.IsNaN(row[series]))
                    points.Add($"{F(X(row[0]))},{F(Y(row[series]))}");
            if (points.Count == 1)
                svg.Append($"<circle cx=\"{points[0].Split(',')[0]}\" cy=\"{points[0].Split(',')[1]}\" r=\"3\" fill=\"{colour}\"/>");
            else if (points.Count > 1)
                svg.Append($"<polyline fill=\"none\" stroke=\"{colour}\" stroke-width=\"2\" points=\"{string.Join(" ", points)}\"/>");
            if (columns.Length > 2)
            {
                svg.Append($"<rect x=\"{F(legend + 220)}\" y=\"9\" width=\"10\" height=\"10\" fill=\"{colour}\"/>");
                svg.Append($"<text x=\"{F(legend + 234)}\" y=\"18\">{E(columns[series])}</text>");
                legend += 14 + columns[series].Length * 6.5 + 12;
            }
        }
        svg.Append($"</svg><div><a href=\"{E(link)}\" target=\"_blank\">{E(Path.GetFileName(path))}</a></div></div>");
        return svg.ToString();
    }

    private static double Nice(double value)
    {
        double power = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (double step in new[] { 1, 2, 2.5, 5, 10 })
            if (step * power >= value)
                return step * power;
        return value;
    }

    private static string Label(double value) =>
        Math.Abs(value) >= 1000 ? value.ToString("#,0", Invariant)
        : Math.Abs(value) >= 10 || value == Math.Round(value) ? value.ToString("0", Invariant)
        : value.ToString("0.#", Invariant);

    private static string F(double value) => value.ToString("0.#", Invariant);

    private static string E(string text) => WebUtility.HtmlEncode(text);

    private static string[] Split(string line)
    {
        List<string> cells = [];
        StringBuilder cell = new();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char each = line[i];
            if (quoted)
            {
                if (each == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else if (each == '"')
                    quoted = false;
                else
                    cell.Append(each);
            }
            else if (each == '"')
                quoted = true;
            else if (each == ',')
            {
                cells.Add(cell.ToString());
                cell.Clear();
            }
            else
                cell.Append(each);
        }
        cells.Add(cell.ToString());
        return [.. cells];
    }
}
