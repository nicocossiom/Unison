using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Unison.Endpoint.Targeting;
using Unison.Protocol;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// What the endpoint works on: controls and tool strip items (which are not controls), seen alike. Called on the UI
/// thread only.
/// </summary>
internal static class Elements
{
    /// <summary>The top-level windows to search, newest first: open forms, then menus open outside any form.</summary>
    public static List<object> Roots() => [.. RootsInOrder()];

    /// <summary>
    /// <see cref="Roots"/> as they are reached: the menus open outside any form are looked for only once the forms have
    /// been gone through.
    /// </summary>
    private static IEnumerable<object> RootsInOrder()
    {
        List<Form> forms = [.. Application.OpenForms.Cast<Form>()];
        for (int i = forms.Count - 1; i >= 0; i--)
            yield return forms[i];
        foreach (IntPtr handle in Native.ProcessWindows())
        {
            if (Control.FromHandle(handle) is ToolStripDropDown dropDown)
                yield return dropDown;
        }
    }

    /// <summary>Every root and every element below it, in search order, as they are reached.</summary>
    public static IEnumerable<object> RootsAndDescendants()
    {
        foreach (object root in RootsInOrder())
        {
            yield return root;
            foreach (object below in Descendants(root))
                yield return below;
        }
    }

    /// <summary>
    /// The components of a kind (tool tips, error providers) that a control's form or containers hold in their fields, as
    /// the designer leaves them: what a control's tool tip or error text is found through.
    /// </summary>
    public static IEnumerable<T> Components<T>(Control control)
        where T : class
    {
        HashSet<T> found = [];
        for (Control? at = control; at is not null; at = at.Parent)
        {
            if (at is not ContainerControl and not UserControl and not Form)
                continue;
            for (Type? type = at.GetType(); type is not null && type != typeof(ContainerControl); type = type.BaseType)
            {
                foreach (
                    FieldInfo field in type.GetFields(
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
                    )
                )
                {
                    if (typeof(T).IsAssignableFrom(field.FieldType) && field.GetValue(at) is T component && found.Add(component))
                        yield return component;
                }
            }
        }
    }

    /// <summary>The open forms, newest first.</summary>
    public static IEnumerable<Form> Forms() => Application.OpenForms.Cast<Form>().Reverse();

    /// <summary>
    /// The control with the keyboard's focus: the UI thread's focus, else the newest form's active control (a window
    /// in the background has no focus of the system's, but keys are sent to its active control).
    /// </summary>
    public static Control? Focused()
    {
        if (Control.FromChildHandle(Native.GetFocus()) is { } focused)
            return focused;
        foreach (Form form in Forms())
        {
            Control? active = form.ActiveControl;
            while (active is ContainerControl { ActiveControl: { } inner })
                active = inner;
            if (active is not null)
                return active;
        }
        return null;
    }

    /// <summary>An element's children: a control's controls (and a tool strip's items), an item's drop-down items.</summary>
    public static IEnumerable<object> Children(object element)
    {
        switch (element)
        {
            case ToolStrip strip:
                foreach (ToolStripItem item in strip.Items)
                    yield return item;
                break;
            case Control control:
                foreach (Control child in control.Controls)
                    yield return child;
                break;
            case ToolStripControlHost host when host.Control is not null:
                yield return host.Control;
                break;
            case ToolStripDropDownItem drop when drop.HasDropDownItems:
                foreach (ToolStripItem item in drop.DropDownItems)
                    yield return item;
                break;
        }
    }

    /// <summary>Every element below this one, depth first, each with its children before its next sibling.</summary>
    public static IEnumerable<object> Descendants(object element)
    {
        Stack<object> next = new();
        List<object> children = [];
        AddChildrenReversed(element, next, children);
        while (next.Count > 0)
        {
            object at = next.Pop();
            yield return at;
            AddChildrenReversed(at, next, children);
        }
    }

    private static void AddChildrenReversed(object element, Stack<object> next, List<object> children)
    {
        children.Clear();
        switch (element)
        {
            case ToolStrip strip:
                foreach (ToolStripItem item in strip.Items)
                    children.Add(item);
                break;
            case Control control:
                foreach (Control child in control.Controls)
                    children.Add(child);
                break;
            case ToolStripControlHost host when host.Control is not null:
                children.Add(host.Control);
                break;
            case ToolStripDropDownItem drop when drop.HasDropDownItems:
                foreach (ToolStripItem item in drop.DropDownItems)
                    children.Add(item);
                break;
        }
        for (int i = children.Count - 1; i >= 0; i--)
            next.Push(children[i]);
    }

    public static object? Parent(object element) =>
        element switch
        {
            Control control => control.Parent,
            ToolStripItem item => item.OwnerItem ?? (object?)item.Owner,
            _ => null,
        };

    public static string Name(object element) =>
        element switch
        {
            Control control => control.Name ?? "",
            ToolStripItem item => item.Name ?? "",
            _ => "",
        };

    /// <summary>The text it shows, without the access key's '&amp;'.</summary>
    public static string Text(object element) =>
        StripAccessKey(
            element switch
            {
                Control control => control.Text ?? "",
                ToolStripItem item => item.Text ?? "",
                _ => "",
            }
        );

    public static string StripAccessKey(string text) => text.Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&");

    public static string AccessibleName(object element) =>
        element switch
        {
            Control control => control.AccessibleName ?? "",
            ToolStripItem item => item.AccessibleName ?? "",
            _ => "",
        };

    /// <summary>Whether it is shown now: a control and its parents visible; a tool strip item available.</summary>
    public static bool IsVisible(object element) =>
        element switch
        {
            Control control => control.Visible,
            ToolStripItem item => item.Available && (item.Owner is null || item.Owner.Visible || item.Owner is ToolStripDropDown),
            _ => false,
        };

    public static bool IsEnabled(object element) =>
        element switch
        {
            Control control => control.Enabled,
            ToolStripItem item => item.Enabled,
            _ => false,
        };

    public static bool IsFocused(object element) =>
        element switch
        {
            Control control => control.ContainsFocus,
            ToolStripItem item => item.Selected,
            _ => false,
        };

    public static Rectangle Bounds(object element) =>
        element switch
        {
            Control control => control.Bounds,
            ToolStripItem item => item.Bounds,
            _ => Rectangle.Empty,
        };

    /// <summary>Where it is on the screen, in physical pixels; null before it has a window.</summary>
    public static Rectangle? Screen(object element)
    {
        switch (element)
        {
            case Control { IsHandleCreated: true } control:
                // A top-level window's bounds are on the screen already.
                return control.Parent is { } parent ? parent.RectangleToScreen(control.Bounds) : control.Bounds;
            case ToolStripItem { Owner: { IsHandleCreated: true } owner } item when item.Visible:
                return owner.RectangleToScreen(item.Bounds);
            default:
                return null;
        }
    }

    /// <summary>The form an element is on (for a menu item, the form its menu belongs to).</summary>
    public static Form? FormOf(object element)
    {
        for (object? at = element; at is not null; at = Parent(at))
        {
            if (at is Form form)
                return form;
            if (at is ToolStripDropDown { OwnerItem: { } owner })
                return FormOf(owner);
            if (at is Control control && Parent(at) is null)
                return control.FindForm();
        }
        return null;
    }

    /// <summary>
    /// The window an element is in: its form, or the form that owns it (a docking layout's floating windows belong to the
    /// window they float from) or holds it (an MDI child), up to one that has none.
    /// </summary>
    public static Form? WindowOf(object element)
    {
        Form? window = FormOf(element);
        while ((window?.Owner ?? window?.MdiParent) is { } above)
            window = above;
        return window;
    }

    /// <summary>A target that finds it: the names of it and its named parents, from its form down.</summary>
    public static string PathOf(object element)
    {
        List<string> parts = [];
        for (object? at = element; at is not null; at = Parent(at))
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
    public static List<TargetChoice> TargetsOf(object element) => TargetChooser.All(element, TargetPartsOf(element), Locator.FindAll);

    /// <summary>The most stable target that finds it, and only it when one does.</summary>
    public static string TargetOf(object element) => TargetsOf(element)[0].Target;

    private static TargetParts TargetPartsOf(object element)
    {
        List<string> parents = [];
        for (object? at = Parent(element); at is not null; at = Parent(at))
        {
            if (Segment(at) is { Length: > 0 } segment)
                parents.Add(segment);
        }
        string automationName = AccessibleName(element);
        // The text of a button, label or menu item names it; another control's text is what a person typed or chose.
        string text = element is ButtonBase or Label or ToolStripItem ? Text(element) : "";
        return new TargetParts(
            Locator.Escape(Name(element)),
            automationName.Length > 0 ? "@" + Locator.Escape(automationName) : "",
            parents,
            text.Length > 0 ? "text=" + Locator.Escape(text) : "",
            "type=" + element.GetType().Name,
            PathOf(element)
        );

        static string Segment(object at) =>
            Name(at) is { Length: > 0 } name ? Locator.Escape(name)
            : AccessibleName(at) is { Length: > 0 } accessible ? "@" + Locator.Escape(accessible)
            : "";
    }

    public static string TypeName(object element) => element.GetType().Name;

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
