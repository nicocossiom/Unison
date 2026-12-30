using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Unison.Protocol;

namespace Unison.Endpoint.Targeting;

/// <summary>What an element's targets are made of, each part already written as a target's segment.</summary>
/// <param name="Name">Its name; empty when it has none.</param>
/// <param name="AutomationName">Its automation (accessible) name as an <c>@…</c> segment; empty when it has none.</param>
/// <param name="Parents">Its ancestors that have a name or an automation name, as segments, the nearest first.</param>
/// <param name="Text">Its text as a <c>text=…</c> segment, when its text is a label that finds it; else empty.</param>
/// <param name="Type">Its type as a <c>type=…</c> segment.</param>
/// <param name="Fallback">The target when nothing else finds it.</param>
internal sealed record TargetParts(
    string Name,
    string AutomationName,
    IReadOnlyList<string> Parents,
    string Text,
    string Type,
    string Fallback
);

/// <summary>
/// The targets that find an element, each checked with the locator: its own name, then its automation name, then a named
/// ancestor with its type, then its text, then its position. Each kind is scoped by as few of its named ancestors as it
/// takes to find that element only; a kind that finds it only together with others is kept after those that find it alone.
/// </summary>
internal static class TargetChooser
{
    /// <summary>Every target that finds the element, the best first.</summary>
    /// <param name="element">The element.</param>
    /// <param name="parts">What its targets are made of.</param>
    /// <param name="findAll">What a target finds, in the locator's order.</param>
    public static List<TargetChoice> All(object element, TargetParts parts, Func<string, IEnumerable<object>> findAll)
    {
        Dictionary<string, List<object>> found = [];
        List<TargetChoice> choices = [];

        List<object> Matches(string target)
        {
            if (!found.TryGetValue(target, out List<object>? matches))
            {
                matches = [.. findAll(target)];
                found[target] = matches;
            }
            return matches;
        }

        bool FindsFirst(List<object> matches) => matches.Count > 0 && ReferenceEquals(matches[0], element);

        string Under(int depth, string leaf)
        {
            StringBuilder path = new();
            for (int i = depth - 1; i >= 0; i--)
                path.Append(parts.Parents[i]).Append('/');
            return path.Append(leaf).ToString();
        }

        // The fewest ancestors that make the leaf find the element alone; else the fewest with which it finds it first.
        void Scoped(string leaf, TargetStability stability, int fewest, bool onlyAlone)
        {
            if (leaf.Length == 0)
                return;
            string? first = null;
            for (int depth = fewest; depth <= parts.Parents.Count; depth++)
            {
                string candidate = Under(depth, leaf);
                List<object> matches = Matches(candidate);
                if (!FindsFirst(matches))
                    continue;
                if (matches.Count == 1)
                {
                    choices.Add(new TargetChoice(candidate, stability, true));
                    return;
                }
                first ??= candidate;
            }
            if (first is not null && !onlyAlone)
                choices.Add(new TargetChoice(first, stability, false));
        }

        Scoped(parts.Name, TargetStability.Stable, 0, false);
        Scoped(parts.AutomationName, TargetStability.Stable, 0, false);
        if (parts.Name.Length == 0 && parts.AutomationName.Length == 0)
            Scoped(parts.Type, TargetStability.Layout, 1, true);
        Scoped(parts.Text, TargetStability.Text, 0, false);
        if (!choices.Any(choice => choice.Unique))
            AddPosition();
        if (choices.Count == 0)
        {
            List<object> matches = Matches(parts.Fallback);
            choices.Add(new TargetChoice(parts.Fallback, TargetStability.Layout, matches.Count == 1 && FindsFirst(matches)));
        }
        // A stable sort: those that find the element alone first, each group in the order of its kinds.
        return [.. choices.OrderByDescending(choice => choice.Unique)];

        void AddPosition()
        {
            foreach (string leaf in new[] { parts.Name, parts.AutomationName, parts.Text, parts.Type })
            {
                if (leaf.Length == 0)
                    continue;
                for (int depth = Math.Min(1, parts.Parents.Count); depth >= 0; depth--)
                {
                    string all = Under(depth, leaf);
                    int position = Matches(all).FindIndex(each => ReferenceEquals(each, element));
                    if (position < 0)
                        continue;
                    string candidate = $"{all}#{(position + 1).ToString(CultureInfo.InvariantCulture)}";
                    if (FindsFirst(Matches(candidate)))
                    {
                        choices.Add(new TargetChoice(candidate, TargetStability.Layout, true));
                        return;
                    }
                }
            }
        }
    }

    /// <summary>The best target that finds the element.</summary>
    public static string Best(object element, TargetParts parts, Func<string, IEnumerable<object>> findAll) =>
        All(element, parts, findAll)[0].Target;
}
