using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Unison.Endpoint.Targeting;
using Unison.Protocol;

namespace Unison.Endpoint.Avalonia;

/// <summary>Where something is shown: the top level it is in, and its rectangle there.</summary>
internal readonly record struct Spot(TopLevel Top, Rect Rect);

/// <summary>What the endpoint works on: an app's windows, their open pop-ups and controls. Called on the UI thread only.</summary>
internal static class Elements
{
    /// <summary>The main window, for apps without a desktop lifetime's list of windows.</summary>
    public static Window? Main { get; set; }

    /// <summary>The open windows, newest first.</summary>
    public static List<Window> Windows()
    {
        List<Window> windows = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? [.. desktop.Windows.Reverse()]
            : [];
        if (Main is { } main && !windows.Contains(main))
            windows.Add(main);
        return windows;
    }

    /// <summary>The pop-ups open over a top level and over those, the innermost first.</summary>
    public static IEnumerable<Popup> OpenPopups(TopLevel top)
    {
        List<Popup> found = [];
        void Walk(IEnumerable<Popup> popups)
        {
            foreach (Popup popup in popups)
            {
                if (found.Contains(popup))
                    continue;
                found.Add(popup);
                if (popup.Child is { } child && TopLevel.GetTopLevel(child) is { } inner && inner != top)
                    Walk(inner.OpenedPopups);
            }
        }
        Walk(top.OpenedPopups);
        found.Reverse();
        return found;
    }

    /// <summary>What to search, newest first: the content of open pop-ups (menus, drop-downs, flyouts), then the windows.</summary>
    public static List<Control> Roots()
    {
        List<Window> windows = Windows();
        List<Control> roots = [];
        foreach (Window window in windows)
        {
            foreach (Popup popup in OpenPopups(window))
            {
                if (popup.Child is { } child && !roots.Contains(child))
                    roots.Add(child);
            }
        }
        roots.AddRange(windows);
        return roots;
    }

    /// <summary>A control's logical children that are controls.</summary>
    public static IEnumerable<Control> Children(Control element) => element.GetLogicalChildren().OfType<Control>();

    /// <summary>Every control below this one in the logical tree, depth first.</summary>
    public static IEnumerable<Control> Descendants(Control element)
    {
        Stack<Control> next = new();
        List<Control> children = [];
        AddChildrenReversed(element, next, children);
        while (next.Count > 0)
        {
            Control at = next.Pop();
            yield return at;
            AddChildrenReversed(at, next, children);
        }
    }

    private static void AddChildrenReversed(Control element, Stack<Control> next, List<Control> children)
    {
        children.Clear();
        foreach (ILogical child in element.GetLogicalChildren())
        {
            if (child is Control control)
                children.Add(control);
        }
        for (int i = children.Count - 1; i >= 0; i--)
            next.Push(children[i]);
    }

    /// <summary>Every control below this one in the visual tree, depth first: template parts too.</summary>
    public static IEnumerable<Control> VisualDescendants(Control element) => element.GetVisualDescendants().OfType<Control>();

    /// <summary>Its parent, up to its top level: what hosts a top level is not part of the app's tree.</summary>
    public static Control? Parent(Control element) =>
        element is TopLevel ? null : element.GetLogicalParent() as Control ?? element.GetVisualParent() as Control;

    /// <summary>The name given to it in the code: its x:Name, else its automation id.</summary>
    public static string Name(Control element) =>
        element.Name is { Length: > 0 } name ? name : AutomationProperties.GetAutomationId(element) ?? "";

    /// <summary>
    /// The text a control shows itself, or else, for a content control, the first text in its content: the first one
    /// shown, when its content switches between texts.
    /// </summary>
    public static string Text(Control element)
    {
        string own = OwnText(element);
        if (own.Length > 0 || element is not (ContentControl or HeaderedItemsControl))
            return own;
        List<TextBlock> texts = [.. element.GetVisualDescendants().OfType<TextBlock>().Where(block => TextOf(block).Length > 0)];
        return (texts.FirstOrDefault(block => block.IsEffectivelyVisible) ?? texts.FirstOrDefault()) is { } shown ? TextOf(shown) : "";
    }

    /// <summary>
    /// All an item shows as text: its own text, or else the texts shown in it, in order, joined by spaces (a title and
    /// its details).
    /// </summary>
    public static string ItemText(Control container)
    {
        string own = OwnText(container);
        if (own.Length > 0)
            return own;
        IEnumerable<string> shown = container
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(block => block.IsEffectivelyVisible)
            .Select(TextOf)
            .Where(text => text.Trim().Length > 0);
        return string.Join(" ", shown);
    }

    /// <summary>The text of the control itself, without an access key's '_': what <c>text=</c> matches.</summary>
    public static string OwnText(Control element) =>
        element switch
        {
            Window window => window.Title ?? "",
            AccessText access => StripAccessKey(access.Text ?? ""),
            TextBlock block => TextOf(block),
            TextBox box => box.Text ?? "",
            AutoCompleteBox box => box.Text ?? "",
            HeaderedItemsControl { Header: { } header } => Say(header),
            HeaderedContentControl { Header: { } header } => Say(header),
            HeaderedSelectingItemsControl { Header: { } header } => Say(header),
            ContentControl { Content: string content } => StripAccessKey(content),
            ContentControl { Content: TextBlock inner } => TextOf(inner),
            ContentControl or ItemsControl or Panel or Decorator => "",
            _ => TextProperty(element),
        };

    /// <summary>
    /// A control's own public string <c>Text</c> property, for text controls of other libraries (a code editor); empty
    /// without one.
    /// </summary>
    private static string TextProperty(Control element) =>
        element.GetType().GetProperty("Text", typeof(string)) is { CanRead: true } property && property.GetIndexParameters().Length == 0
            ? property.GetValue(element) as string ?? ""
            : "";

    /// <summary>A text block's text, or the text of its runs when it is made of runs.</summary>
    public static string TextOf(TextBlock block) => block.Text is { Length: > 0 } text ? text : block.Inlines?.Text ?? "";

    private static string Say(object value) =>
        value switch
        {
            string text => StripAccessKey(text),
            TextBlock block => TextOf(block),
            Control control => Text(control),
            _ => value.ToString() ?? "",
        };

    /// <summary>A value shown as text: a control's own text, or the value's.</summary>
    public static string TextOfValue(object? value) =>
        value switch
        {
            null => "",
            Control control => Text(control),
            IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };

    public static string StripAccessKey(string text) => text.Replace("__", "\u0001").Replace("_", "").Replace("\u0001", "_");

    public static string AccessibleName(Control element) => AutomationProperties.GetName(element) ?? "";

    /// <summary>
    /// Whether it is shown now: attached to a window and visible with its parents. An item of a closed menu counts as
    /// shown when it and its parents are visible, as it is reached by opening its menu.
    /// </summary>
    public static bool IsVisible(Control element)
    {
        if (element is MenuItem)
        {
            for (Control? at = element; at is not null; at = at.GetLogicalParent() as Control)
            {
                if (!at.IsVisible)
                    return false;
            }
            return true;
        }
        return element.IsEffectivelyVisible && TopLevel.GetTopLevel(element) is not null;
    }

    public static bool IsEnabled(Control element) => element.IsEffectivelyEnabled;

    public static bool IsFocused(Control element) => element.IsKeyboardFocusWithin;

    /// <summary>Within its parent, in device-independent pixels.</summary>
    public static System.Drawing.Rectangle Bounds(Control element) =>
        new(
            (int)Math.Round(element.Bounds.X),
            (int)Math.Round(element.Bounds.Y),
            (int)Math.Round(element.Bounds.Width),
            (int)Math.Round(element.Bounds.Height)
        );

    /// <summary>Where it is in its top level; null when it is not shown in one.</summary>
    public static Spot? SpotOf(Control element)
    {
        if (TopLevel.GetTopLevel(element) is not { } top)
            return null;
        if (element == top)
            return new Spot(top, new Rect(top.ClientSize));
        return element.TranslatePoint(default, top) is { } at ? new Spot(top, new Rect(at, element.Bounds.Size)) : null;
    }

    /// <summary>Where it is on the screen, in physical pixels; null when it is not shown.</summary>
    public static System.Drawing.Rectangle? Screen(Control element)
    {
        if (SpotOf(element) is not { } spot)
            return null;
        PixelPoint at = spot.Top.PointToScreen(spot.Rect.TopLeft);
        double scale = spot.Top.RenderScaling;
        return new System.Drawing.Rectangle(
            at.X,
            at.Y,
            (int)Math.Round(spot.Rect.Width * scale),
            (int)Math.Round(spot.Rect.Height * scale)
        );
    }

    /// <summary>The window a control is on (for a pop-up's content, the window the pop-up is over).</summary>
    public static Window? WindowOf(Control element)
    {
        TopLevel? top = TopLevel.GetTopLevel(element);
        while (top is PopupRoot { ParentTopLevel: { } parent })
            top = parent;
        if (top is Window window)
            return window;
        for (Control? at = element; at is not null; at = Parent(at))
        {
            if (at is Window owner)
                return owner;
        }
        return null;
    }

    /// <summary>The window an element is in, or the window that owns it, up to one that has none.</summary>
    public static Window? RootWindowOf(Control element)
    {
        Window? window = WindowOf(element);
        while (window?.Owner is Window owner)
            window = owner;
        return window;
    }

    /// <summary>A target that finds it: the names of it and its named parents, from its window down.</summary>
    public static string PathOf(Control element)
    {
        List<string> parts = [];
        for (Control? at = element; at is not null; at = Parent(at))
        {
            string name = Name(at);
            if (name.Length > 0)
                parts.Add(Locator.Escape(name));
            else if (ReferenceEquals(at, element))
                parts.Add("type=" + at.GetType().Name);
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    /// <summary>Every target that finds it, the most stable first (see <see cref="TargetChooser"/>).</summary>
    public static List<TargetChoice> TargetsOf(Control element) =>
        TargetChooser.All(element, TargetPartsOf(element), target => Locator.FindAll(target));

    /// <summary>The most stable target that finds it, and only it when one does.</summary>
    public static string TargetOf(Control element) => TargetsOf(element)[0].Target;

    private static TargetParts TargetPartsOf(Control element)
    {
        List<string> parents = [];
        for (Control? at = Parent(element); at is not null; at = Parent(at))
        {
            if (Segment(at) is { Length: > 0 } segment)
                parents.Add(segment);
        }
        string automationName = AccessibleName(element);
        // The text of a button, check box, menu item or text block names it; another control's text is what a person typed or chose.
        string text = element is Button or ToggleButton or MenuItem or TextBlock ? OwnText(element) : "";
        return new TargetParts(
            Locator.Escape(Name(element)),
            automationName.Length > 0 ? "@" + Locator.Escape(automationName) : "",
            parents,
            text.Length > 0 ? "text=" + Locator.Escape(text) : "",
            "type=" + element.GetType().Name,
            PathOf(element)
        );

        static string Segment(Control at) =>
            Name(at) is { Length: > 0 } name ? Locator.Escape(name)
            : AccessibleName(at) is { Length: > 0 } accessible ? "@" + Locator.Escape(accessible)
            : "";
    }

    public static string TypeName(Control element) => element.GetType().Name;

    /// <summary>Whether its type, or one of its base types, has this name.</summary>
    public static bool IsOfType(object element, string name)
    {
        for (Type? type = element.GetType(); type is not null; type = type.BaseType)
        {
            if (type.Name == name || type.FullName == name)
                return true;
        }
        return false;
    }
}
