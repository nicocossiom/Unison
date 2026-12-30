using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;

namespace Unison.Endpoint.Avalonia;

/// <summary>
/// Teaches the endpoint what a kind of control can do when the control does not say so itself: for controls of a
/// library that cannot implement the capability interfaces (<see cref="IInvokable"/>, <see cref="IItems"/>…).
/// </summary>
public interface IControlAdapter
{
    /// <summary>
    /// An object implementing the capability interfaces for this control, or null when this adapter does not handle it.
    /// Called on the UI thread; the object is used for one call and dropped.
    /// </summary>
    object? Adapt(Control control);
}

/// <summary>The adapters an app adds; they come before the controls' own interfaces and the built-in adapters.</summary>
public sealed class AdapterRegistry
{
    private IControlAdapter[] _adapters = [];
    private readonly object _lock = new();

    /// <summary>Adds an adapter; later ones come first.</summary>
    public void Add(IControlAdapter adapter)
    {
        // Copied on change, so that reading them takes no lock and no copy.
        lock (_lock)
        {
            IControlAdapter[] adapters = new IControlAdapter[_adapters.Length + 1];
            adapters[0] = adapter;
            Array.Copy(_adapters, 0, adapters, 1, _adapters.Length);
            Volatile.Write(ref _adapters, adapters);
        }
    }

    /// <summary>Adds an adapter for controls of type <typeparamref name="T"/> (and types derived from it).</summary>
    public void Add<T>(Func<T, object?> adapt)
        where T : Control => Add(new TypedAdapter<T>(adapt));

    internal IControlAdapter[] Current => Volatile.Read(ref _adapters);

    private sealed class TypedAdapter<T>(Func<T, object?> adapt) : IControlAdapter
        where T : Control
    {
        public object? Adapt(Control control) => control is T typed ? adapt(typed) : null;
    }
}

/// <summary>
/// The controls a built-in adapter's parts are shown by, which may be in a pop-up of their own: what the cursor goes to.
/// </summary>
internal interface IPartControls
{
    /// <summary>An item's control, by its key; a tree's node, by its path; null when it is not shown.</summary>
    Control? ItemControl(string key);

    /// <summary>A grid's cell; its row with column -1, its column's header with row -1; null when it is not shown.</summary>
    Control? CellControl(int row, int column);
}

/// <summary>
/// What one control can do, each capability taken from the first that has it: the app's adapters, the control itself,
/// the built-in adapters.
/// </summary>
internal sealed class Capabilities
{
    private readonly object[] _sources;

    public Capabilities(Control element, AdapterRegistry registry)
    {
        Element = element;
        List<object> sources = [];
        foreach (IControlAdapter adapter in registry.Current)
        {
            if (adapter.Adapt(element) is { } adapted)
                sources.Add(adapted);
        }
        sources.Add(element);
        sources.AddRange(BuiltIn.Adapt(element));
        _sources = [.. sources];
    }

    public Control Element { get; }

    public T? Get<T>()
        where T : class
    {
        foreach (object source in _sources)
        {
            if (source is T found)
                return found;
        }
        return null;
    }

    /// <summary>Every source that has the capability, the first first.</summary>
    public IEnumerable<T> All<T>()
        where T : class
    {
        foreach (object source in _sources)
        {
            if (source is T found)
                yield return found;
        }
    }

    public T Require<T>(string what)
        where T : class =>
        Get<T>()
        ?? throw AutomationException.NotSupported(
            $"{Elements.PathOf(Element)} ({Elements.TypeName(Element)}) cannot {what}; it can: {string.Join(", ", Names())}."
        );

    /// <summary>The names of what it can do, as <see cref="Protocol.ControlInfo.Capabilities"/> lists them.</summary>
    public List<string> Names()
    {
        // What any source has, in one pass over them.
        bool invoke = false,
            toggle = false,
            value = false,
            range = false,
            items = false,
            activate = false,
            actions = false,
            check = false,
            menu = false,
            grid = false,
            tree = false,
            expand = false,
            dock = false,
            dialog = false;
        foreach (object source in _sources)
        {
            invoke |= source is IInvokable;
            toggle |= source is IToggle;
            value |= source is IValue;
            range |= source is IRange;
            items |= source is IItems;
            activate |= source is IActivatableItems;
            actions |= source is IItemActions;
            check |= source is ICheckableItems;
            menu |= source is IItemMenus;
            grid |= source is IGrid;
            tree |= source is ITree;
            expand |= source is IExpand;
            dock |= source is IDockable;
            dialog |= source is IDialog;
        }
        List<string> names = [];
        void Has(bool has, string name)
        {
            if (has)
                names.Add(name);
        }
        Has(invoke, "invoke");
        Has(toggle, "toggle");
        Has(value, "value");
        Has(range, "range");
        Has(items, "items");
        Has(activate, "activate");
        Has(actions, "actions");
        Has(check, "check");
        Has(menu, "menu");
        Has(grid, "grid");
        Has(tree, "tree");
        Has(expand, "expand");
        Has(dock, "dock");
        Has(dialog, "dialog");
        return names;
    }
}
