using System;
using System.Collections.Generic;
using System.Threading;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// Teaches the endpoint what a kind of control can do when the control does not say so itself: for controls of a
/// library that cannot implement the capability interfaces (<see cref="IInvokable"/>, <see cref="IItems"/>…).
/// </summary>
public interface IControlAdapter
{
    /// <summary>
    /// An object implementing the capability interfaces for this element (a control or tool strip item), or null when
    /// this adapter does not handle it. Called on the UI thread; the object is used for one call and dropped.
    /// </summary>
    object? Adapt(object element);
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
        where T : class => Add(new TypedAdapter<T>(adapt));

    internal IControlAdapter[] Current => Volatile.Read(ref _adapters);

    private sealed class TypedAdapter<T>(Func<T, object?> adapt) : IControlAdapter
        where T : class
    {
        public object? Adapt(object element) => element is T typed ? adapt(typed) : null;
    }
}

/// <summary>
/// What one element can do, each capability taken from the first that has it: the app's adapters, the element
/// itself, the built-in adapters.
/// </summary>
internal sealed class Capabilities
{
    private readonly object[] _sources;

    public Capabilities(object element, AdapterRegistry registry)
    {
        Element = element;
        IControlAdapter[] adapters = registry.Current;
        object? builtIn = BuiltIn.Adapt(element);
        if (adapters.Length == 0)
        {
            _sources = builtIn is null ? [element] : [element, builtIn];
            return;
        }
        List<object> sources = new(adapters.Length + 2);
        foreach (IControlAdapter adapter in adapters)
        {
            if (adapter.Adapt(element) is { } adapted)
                sources.Add(adapted);
        }
        sources.Add(element);
        if (builtIn is not null)
            sources.Add(builtIn);
        _sources = [.. sources];
    }

    public object Element { get; }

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
