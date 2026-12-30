using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// Finds elements by a target: segments joined by '/', each matched below the one before it at any depth (the first
/// among the top-level windows too). A segment is a name, <c>text=…</c>, <c>text*=…</c> (contains), <c>type=…</c> or
/// <c>@…</c> (accessible name), optionally ending with <c>#n</c> (the n-th match, from 1). '\' escapes '/', '#' and '\'.
/// Called on the UI thread only.
/// </summary>
internal static class Locator
{
    /// <summary>The first element the target finds, or null.</summary>
    public static object? Find(string target) => Find(Parse(target));

    /// <summary>The element a parsed target finds, or null: the first match that is shown, else the first match.</summary>
    public static object? Find(Target target)
    {
        object? first = null;
        foreach (object found in Search(target))
        {
            if (Elements.IsVisible(found))
                return found;
            first ??= found;
        }
        return first;
    }

    /// <summary>Every element the target finds, in search order.</summary>
    public static List<object> FindAll(string target) => [.. Search(Parse(target))];

    /// <summary>A target read once, for searches repeated while waiting for it.</summary>
    public static Target Parse(string target) => new(ParseSegments(target));

    /// <summary>
    /// The elements a target finds, in search order, as they are found: each segment's matches below the previous
    /// segment's, every one once, the n-th alone when the segment says which.
    /// </summary>
    private static IEnumerable<object> Search(Target target)
    {
        IEnumerable<object> current = Elements.RootsAndDescendants();
        for (int i = 0; i < target.Segments.Count; i++)
        {
            Segment segment = target.Segments[i];
            IEnumerable<object> candidates = i == 0 ? current : current.SelectMany(Elements.Descendants);
            IEnumerable<object> matches = Distinct(candidates.Where(segment.Matches));
            current = segment.Index is { } index ? matches.Skip(index - 1).Take(1) : matches;
        }
        return current;
    }

    private static IEnumerable<object> Distinct(IEnumerable<object> elements)
    {
        HashSet<object> seen = [];
        foreach (object element in elements)
        {
            if (seen.Add(element))
                yield return element;
        }
    }

    /// <summary>A parsed target: its segments.</summary>
    internal sealed class Target(List<Segment> segments)
    {
        public List<Segment> Segments { get; } = segments;
    }

    /// <summary>A name written so that it parses as one name segment.</summary>
    public static string Escape(string name)
    {
        StringBuilder escaped = new();
        foreach (char c in name)
        {
            if (c is '/' or '#' or '\\')
                escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    private static List<Segment> ParseSegments(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            throw AutomationException.BadArgument("The target is empty.");
        List<Segment> segments = [];
        StringBuilder text = new();
        int? index = null;
        bool inIndex = false;
        StringBuilder number = new();
        for (int i = 0; i < target.Length; i++)
        {
            char c = target[i];
            if (c == '\\' && i + 1 < target.Length)
            {
                (inIndex ? number : text).Append(target[++i]);
            }
            else if (c == '/')
            {
                segments.Add(Segment.From(text.ToString(), Finish()));
                text.Clear();
            }
            else if (c == '#')
            {
                inIndex = true;
            }
            else
            {
                (inIndex ? number : text).Append(c);
            }
        }
        segments.Add(Segment.From(text.ToString(), Finish()));
        return segments;

        int? Finish()
        {
            index = null;
            if (inIndex)
            {
                if (!int.TryParse(number.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1)
                    throw AutomationException.BadArgument($"\"#{number}\" in \"{target}\" is not a position (from 1).");
                index = n;
            }
            inIndex = false;
            number.Clear();
            return index;
        }
    }

    internal sealed class Segment
    {
        private readonly Func<object, bool> _matches;

        private Segment(Func<object, bool> matches, int? index)
        {
            _matches = matches;
            Index = index;
        }

        public int? Index { get; }

        public bool Matches(object element) => _matches(element);

        public static Segment From(string text, int? index)
        {
            if (text.Length == 0)
                throw AutomationException.BadArgument("A target has an empty part.");
            if (text.StartsWith("text*=", StringComparison.Ordinal))
            {
                string part = text.Substring(6);
                return new(element => Elements.Text(element).IndexOf(part, StringComparison.Ordinal) >= 0, index);
            }
            if (text.StartsWith("text=", StringComparison.Ordinal))
            {
                string whole = text.Substring(5);
                return new(element => Elements.Text(element) == whole, index);
            }
            if (text.StartsWith("type=", StringComparison.Ordinal))
            {
                string type = text.Substring(5);
                return new(element => Elements.IsOfType(element, type), index);
            }
            if (text.StartsWith("@", StringComparison.Ordinal))
            {
                string name = text.Substring(1);
                return new(element => Elements.AccessibleName(element) == name, index);
            }
            return new(element => Elements.Name(element) == text, index);
        }
    }
}
