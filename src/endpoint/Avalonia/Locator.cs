using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Avalonia.Controls;

namespace Unison.Endpoint.Avalonia;

/// <summary>
/// Finds controls by a target: segments joined by '/', each matched below the one before it at any depth (the first
/// among the top-level windows too). A segment is a name, <c>text=…</c>, <c>text*=…</c> (contains), <c>item=…</c> (an
/// item of a list whose shown text contains it: <c>contacts/item=Ana/deleteButton</c>), <c>type=…</c> or <c>@…</c>
/// (automation name), optionally ending with <c>#n</c> (the n-th match, from 1). '\' escapes '/', '#' and '\'.
/// The logical tree is searched first; a segment found nowhere in it is looked for in the visual tree (template parts).
/// A target without <c>#n</c> finds the first match that is shown, or the first match when none is.
/// Called on the UI thread only.
/// </summary>
internal static class Locator
{
    /// <summary>The first control the target finds, or null.</summary>
    public static Control? Find(string target) => Find(Parse(target));

    /// <summary>
    /// The control a parsed target finds, or null: the first match that is shown (a name repeated in every item of a list
    /// finds the one in a shown item), else the first match.
    /// </summary>
    public static Control? Find(Target target)
    {
        Control? first = null;
        foreach (Control found in Search(target))
        {
            if (Elements.IsVisible(found))
                return found;
            first ??= found;
        }
        return first;
    }

    /// <summary>Every control the target finds, in search order.</summary>
    public static List<Control> FindAll(string target) => [.. Search(Parse(target))];

    /// <summary>A target read once, for searches repeated while waiting for it.</summary>
    public static Target Parse(string target) => new(ParseSegments(target));

    /// <summary>
    /// The controls a target finds, in search order, as they are found: each segment's matches below the previous
    /// segment's in the logical tree, or in the visual tree when the logical has none, every one once, the n-th alone
    /// when the segment says which.
    /// </summary>
    private static IEnumerable<Control> Search(Target target)
    {
        IEnumerable<Control> current = [];
        for (int i = 0; i < target.Segments.Count; i++)
        {
            Segment segment = target.Segments[i];
            IEnumerable<Control> previous = current;
            bool first = i == 0;
            IEnumerable<Control> logical = first
                ? Elements.Roots().SelectMany(root => new[] { root }.Concat(Elements.Descendants(root)))
                : previous.SelectMany(Elements.Descendants);
            IEnumerable<Control> Visual() =>
                first
                    ? Elements.Roots().SelectMany(root => new[] { root }.Concat(Elements.VisualDescendants(root)))
                    : previous.SelectMany(Elements.VisualDescendants);
            IEnumerable<Control> matches = OrElse(
                Distinct(logical.Where(segment.Matches)),
                () => Distinct(Visual().Where(segment.Matches))
            );
            current = segment.Index is { } index ? matches.Skip(index - 1).Take(1) : matches;
        }
        return current;
    }

    /// <summary>The first sequence's elements, or the second's when the first has none.</summary>
    private static IEnumerable<Control> OrElse(IEnumerable<Control> first, Func<IEnumerable<Control>> otherwise)
    {
        bool any = false;
        foreach (Control control in first)
        {
            any = true;
            yield return control;
        }
        if (any)
            yield break;
        foreach (Control control in otherwise())
            yield return control;
    }

    private static IEnumerable<Control> Distinct(IEnumerable<Control> controls)
    {
        HashSet<Control> seen = [];
        foreach (Control control in controls)
        {
            if (seen.Add(control))
                yield return control;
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
            int? index = null;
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
        private readonly Func<Control, bool> _matches;

        private Segment(Func<Control, bool> matches, int? index)
        {
            _matches = matches;
            Index = index;
        }

        public int? Index { get; }

        public bool Matches(Control element) => _matches(element);

        public static Segment From(string text, int? index)
        {
            if (text.Length == 0)
                throw AutomationException.BadArgument("A target has an empty part.");
            if (text.StartsWith("text*=", StringComparison.Ordinal))
            {
                string part = text.Substring(6);
                return new(element => Elements.OwnText(element).Contains(part, StringComparison.Ordinal), index);
            }
            if (text.StartsWith("text=", StringComparison.Ordinal))
            {
                string whole = text.Substring(5);
                return new(element => Elements.OwnText(element) == whole, index);
            }
            if (text.StartsWith("item=", StringComparison.Ordinal))
            {
                string part = text.Substring(5);
                return new(
                    element =>
                        ItemsControl.ItemsControlFromItemContainer(element) is not null
                        && Elements.ItemText(element).Contains(part, StringComparison.Ordinal),
                    index
                );
            }
            if (text.StartsWith("type=", StringComparison.Ordinal))
            {
                string type = text.Substring(5);
                return new(element => Elements.IsOfType(element, type), index);
            }
            if (text.StartsWith('@'))
            {
                string name = text.Substring(1);
                return new(element => Elements.AccessibleName(element) == name, index);
            }
            return new(element => Elements.Name(element) == text, index);
        }
    }
}
