using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Protocol;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// <see cref="IUiAutomation"/> for one app: what JSON-RPC calls. Its methods run on the connection's threads and do
/// their work on the UI thread.
/// </summary>
internal sealed partial class UiAutomationService : IUiAutomation, IDisposable
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private readonly AutomationEndpoint _endpoint;
    private readonly UiThread _ui;
    private readonly Input _input;
    private readonly InputWatch _watch;

    /// <summary>Created on the UI thread.</summary>
    public UiAutomationService(AutomationEndpoint endpoint, UiThread ui)
    {
        _endpoint = endpoint;
        _ui = ui;
        _input = new Input();
        _watch = new InputWatch(endpoint, ui, _input, CapabilitiesOf, element => Describe(element, true));
    }

    public void Dispose() => _watch.Dispose();

    /// <summary>The keyboard and mouse input it posts.</summary>
    internal Input Input => _input;

    private Form Main => _endpoint.CurrentWindow ?? throw AutomationException.NotReady("There is no open application window.");

    public Task<ControlInfo?> PickAsync(int timeoutMs = 0, CancellationToken cancellation = default) =>
        _watch.PickAsync(timeoutMs, cancellation);

    public Task StartRecordingAsync(CancellationToken cancellation = default) => _watch.StartRecordingAsync(cancellation);

    public Task<IReadOnlyList<RecordedAction>> StopRecordingAsync(CancellationToken cancellation = default) =>
        _watch.StopRecordingAsync(cancellation);

    private TimeSpan Timeout(int timeoutMs) => timeoutMs > 0 ? TimeSpan.FromMilliseconds(timeoutMs) : _endpoint.Options.DefaultTimeout;

    private Capabilities CapabilitiesOf(object element) => new(element, _endpoint.Adapters);

    // ---- Targets ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs <paramref name="work"/> on the UI thread with the target's element once it exists (and, for actions, is
    /// visible and enabled), retrying while it is missing or not ready, until the time runs out.
    /// </summary>
    private async Task<T> OnTargetAsync<T>(
        string target,
        int timeoutMs,
        bool act,
        Func<Capabilities, T> work,
        CancellationToken cancellation
    )
    {
        // The target is read once, not for each try.
        Locator.Target parsed = Locator.Parse(target);
        return await RetryAsync(timeoutMs, () => _ui.InvokeAsync(() => OnElement(target, parsed, act, work), cancellation), cancellation)
            .ConfigureAwait(false);
    }

    /// <summary>On the UI thread: the target's element, checked for an action when <paramref name="act"/>, given to the work.</summary>
    private T OnElement<T>(string target, Locator.Target parsed, bool act, Func<Capabilities, T> work)
    {
        object element = Locator.Find(parsed) ?? throw AutomationException.NotFound($"No control \"{target}\".");
        if (act && !Elements.IsVisible(element))
            throw AutomationException.NotReady($"\"{target}\" is not visible{ShowPanelAround(element)}.");
        if (act && !Elements.IsEnabled(element))
            throw AutomationException.NotReady($"\"{target}\" is disabled.");
        return work(CapabilitiesOf(element));
    }

    /// <summary>
    /// For an action on a control that is not shown because the docking panel it is in is behind another tab or
    /// collapsed to its window's edge: that panel brought to the front, as a user would before acting, so the next try
    /// finds the control shown. A closed panel stays closed. What is said about it, after "is not visible".
    /// </summary>
    private string ShowPanelAround(object element)
    {
        for (object? at = Elements.Parent(element); at is not null; at = Elements.Parent(at))
        {
            if (CapabilitiesOf(at).Get<IDockable>() is not { } panel)
                continue;
            if (Elements.IsVisible(at))
                return "";
            if (panel.State == "Hidden")
                return $": it is in the panel \"{panel.Title}\", which is closed";
            string was = panel.State;
            panel.Show();
            return $": its panel \"{panel.Title}\" was {was}, and is shown now";
        }
        return "";
    }

    /// <summary>Tries again every 50 ms while it fails because something is not there or not ready yet, until the time runs out.</summary>
    private async Task<T> RetryAsync<T>(int timeoutMs, Func<Task<T>> attempt, CancellationToken cancellation)
    {
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan timeout = Timeout(timeoutMs);
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                return await attempt().ConfigureAwait(false);
            }
            catch (AutomationException exception)
                when (exception.Code is ErrorCodes.NotFound or ErrorCodes.NotReady && clock.Elapsed < timeout)
            {
                await Task.Delay(50, cancellation).ConfigureAwait(false);
            }
        }
    }

    private static Func<Task?> Sync(Action action) =>
        () =>
        {
            action();
            return null;
        };

    /// <summary>
    /// Acts on a target once it is ready. At full speed the target is found, its dialogs noted and the action run in one
    /// turn of the UI thread; for people watching the cursor goes to the target first, as <see cref="PerformAsync"/> does.
    /// </summary>
    /// <param name="target">The target's name.</param>
    /// <param name="timeoutMs">How long to wait for the target to be ready.</param>
    /// <param name="prepare">On the UI thread: the action, and where on the screen the cursor shows (asked only when shown).</param>
    /// <param name="holdFor">How long the cursor holds on the target at the pace; the pace's own hold when null.</param>
    /// <param name="cancellation">Cancels the wait.</param>
    private async Task<ActionResult> ActOnTargetAsync(
        string target,
        int timeoutMs,
        Func<Capabilities, (Func<Task?> Action, Func<Rectangle?> At)> prepare,
        Func<Pace, int?> holdFor,
        CancellationToken cancellation
    )
    {
        Pace pace = Pace;
        if (pace.Shown)
        {
            (Func<Task?> action, Rectangle? at) = await OnTargetAsync(
                    target,
                    timeoutMs,
                    true,
                    capabilities =>
                    {
                        (Func<Task?> prepared, Func<Rectangle?> where) = prepare(capabilities);
                        return (prepared, where());
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            return await PerformAsync(action, at, cancellation, holdFor(pace)).ConfigureAwait(false);
        }
        Locator.Target parsed = Locator.Parse(target);
        return await RetryAsync(
                timeoutMs,
                () =>
                    _ui.RunAsync(
                        () => OnElement(target, parsed, true, capabilities => prepare(capabilities).Action),
                        DialogHandles,
                        Native.TextOf,
                        cancellation
                    ),
                cancellation
            )
            .ConfigureAwait(false);
    }

    /// <summary>Prepares an action on the target once it is ready, then runs it as <c>UiThread.RunAsync</c> does.</summary>
    private Task<ActionResult> RunOnTargetAsync(
        string target,
        int timeoutMs,
        Func<Capabilities, Action> prepare,
        CancellationToken cancellation
    ) =>
        ActOnTargetAsync(
            target,
            timeoutMs,
            capabilities => (Sync(prepare(capabilities)), () => Elements.Screen(capabilities.Element)),
            _ => null,
            cancellation
        );

    /// <summary>
    /// As <see cref="RunOnTargetAsync"/>, for an action on a part of the target (an item, a row, a cell, a node): the
    /// cursor shown goes to that part when the control says where it is (<see cref="IPartBounds"/>), else to the control,
    /// and holds on it a moment longer than on a control, so that people see what is chosen.
    /// </summary>
    private Task<ActionResult> RunOnPartAsync(
        string target,
        int timeoutMs,
        Func<Capabilities, (Action Action, Func<IPartBounds, Rectangle?> Part)> prepare,
        CancellationToken cancellation
    ) =>
        ActOnPartAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                (Action action, Func<IPartBounds, Rectangle?> part) = prepare(capabilities);
                return (Sync(action), part);
            },
            cancellation
        );

    /// <summary>As <see cref="RunOnPartAsync"/>, for an action that ends when its task does.</summary>
    private Task<ActionResult> ActOnPartAsync(
        string target,
        int timeoutMs,
        Func<Capabilities, (Func<Task?> Action, Func<IPartBounds, Rectangle?> Part)> prepare,
        CancellationToken cancellation
    ) =>
        ActOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                (Func<Task?> action, Func<IPartBounds, Rectangle?> part) = prepare(capabilities);
                return (action, () => PartOnScreen(capabilities, part) ?? Elements.Screen(capabilities.Element));
            },
            pace => pace.Shown ? pace.ItemMs : null,
            cancellation
        );

    /// <summary>Where a part of a control is on the screen, as the first of its capabilities that knows says; null if none.</summary>
    private static Rectangle? PartOnScreen(Capabilities capabilities, Func<IPartBounds, Rectangle?> part)
    {
        if (capabilities.Element is not Control control)
            return null;
        foreach (IPartBounds bounds in capabilities.All<IPartBounds>())
        {
            try
            {
                if (part(bounds) is { Width: > 0, Height: > 0 } inside)
                    return control.RectangleToScreen(inside);
            }
            catch (Exception exception) when (exception is AutomationException or ArgumentException or InvalidOperationException)
            {
                // That source does not know the part: the next, or the whole control.
            }
        }
        return null;
    }

    /// <summary>An item of a control by its reference: its text (whole, or else part of it), <c>key:…</c> or <c>#n</c>.</summary>
    private static AutomationItem Item(IItems items, string reference, object owner)
    {
        IReadOnlyList<AutomationItem> all = items.Items;
        AutomationItem? found;
        if (
            reference.StartsWith("#", StringComparison.Ordinal)
            && int.TryParse(reference.Substring(1), NumberStyles.None, Invariant, out int position)
        )
            found = position >= 1 && position <= all.Count ? all[position - 1] : null;
        else if (reference.StartsWith("key:", StringComparison.Ordinal))
            found = all.FirstOrDefault(item => item.Key == reference.Substring(4));
        else
            found =
                all.FirstOrDefault(item => item.Text == reference)
                ?? all.FirstOrDefault(item => item.Text.IndexOf(reference, StringComparison.Ordinal) >= 0);
        return found
            ?? throw AutomationException.NotFound(
                $"{Elements.PathOf(owner)} has no item \"{reference}\"; it has: {string.Join(" | ", all.Select(item => item.Text).Take(50))}."
            );
    }

    /// <summary>A grid's column by its header (whole, or else part of it) or <c>#n</c>.</summary>
    private static int Column(IGrid grid, string reference, object owner)
    {
        IReadOnlyList<string> columns = grid.Columns;
        if (
            reference.StartsWith("#", StringComparison.Ordinal)
            && int.TryParse(reference.Substring(1), NumberStyles.None, Invariant, out int position)
        )
        {
            if (position >= 1 && position <= columns.Count)
                return position - 1;
        }
        else
        {
            for (int i = 0; i < columns.Count; i++)
            {
                if (columns[i] == reference)
                    return i;
            }
            for (int i = 0; i < columns.Count; i++)
            {
                if (columns[i].IndexOf(reference, StringComparison.Ordinal) >= 0)
                    return i;
            }
        }
        throw AutomationException.BadArgument(
            $"{Elements.PathOf(owner)} has no column \"{reference}\"; it has: {string.Join(" | ", columns)}."
        );
    }

    // ---- The app ----------------------------------------------------------------------------------------------------

    public Task<EndpointInfo> HelloAsync(CancellationToken cancellation = default)
    {
        using Process self = Process.GetCurrentProcess();
        return Task.FromResult(
            new EndpointInfo(
                ProtocolInfo.Range,
                _endpoint.Options.AppName ?? Application.ProductName,
                Application.ProductVersion,
                self.Id,
                self.MainModule?.FileName ?? "",
                RuntimeInformation.FrameworkDescription,
                Environment.Is64BitProcess,
                _endpoint.ServiceNames()
            )
        );
    }

    public Task<IReadOnlyList<ControlInfo>> FormsAsync(CancellationToken cancellation = default) =>
        _ui.InvokeAsync(
            () => (IReadOnlyList<ControlInfo>)[.. Application.OpenForms.Cast<Form>().Reverse().Select(form => Describe(form, false))],
            cancellation
        );

    public async Task<IReadOnlyList<ControlNode>> TreeAsync(string? target = null, int depth = 0, CancellationToken cancellation = default)
    {
        if (target is null)
            return await _ui.InvokeAsync(
                    () => (IReadOnlyList<ControlNode>)[.. Elements.Roots().Select(root => Node(root, depth, 1))],
                    cancellation
                )
                .ConfigureAwait(false);
        return await OnTargetAsync(
                target,
                0,
                false,
                capabilities => (IReadOnlyList<ControlNode>)[Node(capabilities.Element, depth, 1)],
                cancellation
            )
            .ConfigureAwait(false);
    }

    private ControlNode Node(object element, int depth, int level) =>
        new(
            Describe(element, false),
            depth > 0 && level >= depth ? [] : [.. Elements.Children(element).Select(child => Node(child, depth, level + 1))]
        );

    public Task<ControlInfo> DescribeAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default) =>
        OnTargetAsync(target, timeoutMs, false, capabilities => Describe(capabilities.Element, true), cancellation);

    public Task<string> TextAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default) =>
        OnTargetAsync(target, timeoutMs, false, capabilities => Elements.Text(capabilities.Element), cancellation);

    public Task<string?> ValueAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default) =>
        OnTargetAsync(
            target,
            timeoutMs,
            false,
            capabilities => capabilities.Get<IValue>()?.Value ?? capabilities.Get<IRange>()?.Value.ToString(Invariant),
            cancellation
        );

    public Task<bool> ExistsAsync(string target, CancellationToken cancellation = default) =>
        _ui.InvokeAsync(() => Locator.Find(target) is not null, cancellation);

    public Task<string?> GetAsync(string target, string property, int timeoutMs = 0, CancellationToken cancellation = default) =>
        OnTargetAsync(
            target,
            timeoutMs,
            false,
            capabilities =>
            {
                object? value = capabilities.Element;
                foreach (string name in property.Split('.'))
                {
                    if (value is null)
                        return null;
                    Type type = value.GetType();
                    PropertyInfo? found = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
                    FieldInfo? field = found is null ? type.GetField(name, BindingFlags.Instance | BindingFlags.Public) : null;
                    if (found is null && field is null)
                        throw AutomationException.BadArgument($"{type.Name} has no property \"{name}\".");
                    value = found is not null ? found.GetValue(value) : field!.GetValue(value);
                }
                return value switch
                {
                    null => null,
                    IFormattable formattable => formattable.ToString(null, Invariant),
                    _ => value.ToString(),
                };
            },
            cancellation
        );

    public Task CloseAsync(CancellationToken cancellation = default)
    {
        _ui.Post(() => _endpoint.CurrentWindow?.Close());
        return Task.CompletedTask;
    }

    // ---- Describing -------------------------------------------------------------------------------------------------

    private ControlInfo Describe(object element, bool full)
    {
        Capabilities capabilities = CapabilitiesOf(element);
        Dictionary<string, string> properties = [];
        if (element is Control control)
            properties["font"] =
                $"{control.Font.Name} {control.Font.SizeInPoints.ToString(Invariant)}pt @{control.DeviceDpi.ToString(Invariant)}";
        if (full)
            Hints(element, properties);
        if (full && capabilities.Get<IItems>() is { } items && capabilities.Get<IGrid>() is null)
        {
            List<AutomationItem> selected = [.. items.Items.Where(item => item.IsSelected)];
            if (selected.Count > 0)
                properties["selected"] = string.Join(" | ", selected.Select(item => item.Text));
        }
        if (full && capabilities.Get<ITree>() is { SelectedPath: { } path })
            properties["selected"] = path;
        if (capabilities.Get<IDockable>() is { } dockable)
            properties["dock"] = dockable.State;
        if (capabilities.Get<IExpand>() is { } expand)
            properties["expanded"] = expand.IsExpanded ? "true" : "false";
        foreach (IDescribe describe in capabilities.All<IDescribe>().Reverse())
            describe.Describe(properties);

        string? value = capabilities.Get<IValue>()?.Value ?? capabilities.Get<IRange>()?.Value.ToString(Invariant);
        Rectangle bounds = Elements.Bounds(element);
        Rectangle? screen = Elements.Screen(element);
        // Every target is checked against the whole tree: only for one control described, not for each of a tree's.
        List<TargetChoice>? targets = full ? Elements.TargetsOf(element) : null;
        return new ControlInfo(
            targets is not null ? targets[0].Target : Elements.PathOf(element),
            Elements.Name(element),
            Elements.TypeName(element),
            Elements.Text(element),
            Elements.IsEnabled(element),
            Elements.IsVisible(element),
            Elements.IsFocused(element),
            Rect(bounds),
            screen is { } on ? Rect(on) : null,
            capabilities.Names(),
            value,
            capabilities.Get<IToggle>()?.IsChecked,
            properties,
            targets
        );
    }

    /// <summary>A control's tool tip and error texts, as its tool tips and error providers give them.</summary>
    private static void Hints(object element, Dictionary<string, string> properties)
    {
        if (element is ToolStripItem { ToolTipText: { Length: > 0 } itemTip })
            properties["tooltip"] = itemTip;
        if (element is not Control control)
            return;
        foreach (ToolTip tip in Elements.Components<ToolTip>(control))
        {
            if (tip.GetToolTip(control) is { Length: > 0 } text)
            {
                properties["tooltip"] = text;
                break;
            }
        }
        foreach (ErrorProvider provider in Elements.Components<ErrorProvider>(control))
        {
            if (provider.GetError(control) is { Length: > 0 } error)
            {
                properties["error"] = error;
                break;
            }
        }
    }

    private static string Rect(System.Drawing.Rectangle rectangle) =>
        string.Join(
            ",",
            rectangle.X.ToString(Invariant),
            rectangle.Y.ToString(Invariant),
            rectangle.Width.ToString(Invariant),
            rectangle.Height.ToString(Invariant)
        );

    /// <summary>All the text a control shows: its own, its value's, its items', cells' and nodes'.</summary>
    private static string TextOf(Capabilities capabilities) => string.Join("\n", TextParts(capabilities).Where(part => part.Length > 0));

    /// <summary>Whether <see cref="TextOf"/> contains the text, without building all of it when a part has it.</summary>
    private static bool Shows(Capabilities capabilities, string text) =>
        text.IndexOf('\n') >= 0
            ? TextOf(capabilities).IndexOf(text, StringComparison.Ordinal) >= 0
            : TextParts(capabilities).Any(part => part.IndexOf(text, StringComparison.Ordinal) >= 0);

    private static IEnumerable<string> TextParts(Capabilities capabilities)
    {
        yield return Elements.Text(capabilities.Element);
        if (capabilities.Get<IValue>() is { } value)
            yield return value.Value;
        if (capabilities.Get<IGrid>() is { } grid)
        {
            for (int row = 0; row < grid.RowCount; row++)
            {
                List<string> cells = [];
                for (int column = 0; column < grid.Columns.Count; column++)
                {
                    if (grid.Cell(row, column) is { } cell)
                        cells.Add(cell);
                }
                yield return string.Join(" ", cells);
            }
        }
        else if (capabilities.Get<IItems>() is { } items)
        {
            foreach (AutomationItem item in items.Items)
                yield return item.Text;
        }
        if (capabilities.Get<ITree>() is { } tree)
        {
            foreach (AutomationNode node in Flatten(tree.Nodes))
                yield return node.Text;
        }
    }

    private static IEnumerable<AutomationNode> Flatten(IEnumerable<AutomationNode> nodes) =>
        nodes.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));

    // ---- Acting -----------------------------------------------------------------------------------------------------

    public Task<ActionResult> InvokeAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default) =>
        InputOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                IInvokable invokable = capabilities.Require<IInvokable>("be clicked");
                if (Mode != InputMode.Direct && ClickPoint(capabilities.Element) is { } click)
                    return Click(click.Control, click.At, MouseButton.Left, MouseAction.Click);
                return () =>
                {
                    invokable.Invoke();
                    return null;
                };
            },
            cancellation
        );

    public Task<ActionResult> SetCheckedAsync(string target, bool value, int timeoutMs = 0, CancellationToken cancellation = default) =>
        RunOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                IToggle toggle = capabilities.Require<IToggle>("be checked");
                return () => toggle.SetChecked(value);
            },
            cancellation
        );

    public Task<ActionResult> SetValueAsync(string target, string value, int timeoutMs = 0, CancellationToken cancellation = default) =>
        InputOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                Func<Task?> Run(Action action) =>
                    () =>
                    {
                        action();
                        return null;
                    };
                bool writable = capabilities.Get<IValue>() is { IsReadOnly: false } || capabilities.Get<IRange>() is { IsReadOnly: false };
                if (writable && TypeValue(capabilities.Element, value) is { } typed)
                    return typed;
                if (capabilities.Get<IValue>() is { IsReadOnly: false } text)
                    return Run(() => text.SetValue(value));
                if (capabilities.Get<IRange>() is { IsReadOnly: false } range)
                {
                    if (!double.TryParse(value, NumberStyles.Float, Invariant, out double number))
                        throw AutomationException.BadArgument($"\"{value}\" is not a number (invariant culture).");
                    return Run(() => range.SetValue(number));
                }
                if (capabilities.Get<IToggle>() is { } toggle && bool.TryParse(value, out bool on))
                    return Run(() => toggle.SetChecked(on));
                if (capabilities.Get<IValue>() is { IsReadOnly: true } || capabilities.Get<IRange>() is { IsReadOnly: true })
                    throw AutomationException.NotSupported($"\"{target}\" is read-only.");
                throw AutomationException.NotSupported(
                    $"{Elements.PathOf(capabilities.Element)} ({Elements.TypeName(capabilities.Element)}) takes no value; it can: {string.Join(", ", capabilities.Names())}."
                );
            },
            cancellation
        );

    public Task<IReadOnlyList<ItemInfo>> ItemsAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default) =>
        OnTargetAsync(
            target,
            timeoutMs,
            false,
            capabilities =>
                (IReadOnlyList<ItemInfo>)
                    [
                        .. capabilities
                            .Require<IItems>("list items")
                            .Items.Select(
                                (item, i) => new ItemInfo(i + 1, item.Key, item.Text, item.IsSelected, item.IsChecked, item.Actions)
                            ),
                    ],
            cancellation
        );

    public async Task<ActionResult> SelectAsync(string target, string item, int timeoutMs = 0, CancellationToken cancellation = default)
    {
        Func<Capabilities, (Action Action, Func<IPartBounds, Rectangle?> Part)> choose = capabilities =>
        {
            IItems items = capabilities.Require<IItems>("select items");
            string key = Item(items, item, capabilities.Element).Key;
            return (() => items.Select(key), bounds => bounds.ItemBounds(key));
        };
        if (!Pace.Shown)
            return await RunOnPartAsync(target, timeoutMs, choose, cancellation).ConfigureAwait(false);
        // For people watching, a list that opens (a combo box) opens first, then its item is chosen, then it closes.
        IExpand? opens = await OnTargetAsync(
                target,
                timeoutMs,
                true,
                capabilities => capabilities.Get<IExpand>() is { IsExpanded: false } expand ? expand : null,
                cancellation
            )
            .ConfigureAwait(false);
        if (opens is not null)
        {
            await RunOnTargetAsync(target, timeoutMs, _ => () => opens.SetExpanded(true), cancellation).ConfigureAwait(false);
            await Task.Delay(Pace.ItemMs, cancellation).ConfigureAwait(false);
        }
        ActionResult chosen = await RunOnPartAsync(target, timeoutMs, choose, cancellation).ConfigureAwait(false);
        if (opens is not null && chosen.Completed)
            await _ui.InvokeAsync(
                    () =>
                    {
                        if (opens.IsExpanded)
                            opens.SetExpanded(false);
                    },
                    cancellation
                )
                .ConfigureAwait(false);
        return chosen;
    }

    public Task<ActionResult> ActivateAsync(string target, string item, int timeoutMs = 0, CancellationToken cancellation = default) =>
        ActOnPartAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                IActivatableItems items = capabilities.Require<IActivatableItems>("open items");
                string key = Item(items, item, capabilities.Element).Key;
                return (() => items.ActivateAsync(key), bounds => bounds.ItemBounds(key));
            },
            cancellation
        );

    public Task<ActionResult> ActAsync(
        string target,
        string item,
        string action,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        RunOnPartAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                IItemActions items = capabilities.Require<IItemActions>("act on items");
                AutomationItem found = Item(items, item, capabilities.Element);
                if (found.Actions.Count > 0 && !found.Actions.Contains(action))
                    throw AutomationException.BadArgument(
                        $"\"{found.Text}\" has no button \"{action}\"; it has: {string.Join(", ", found.Actions)}."
                    );
                return (() => items.Act(found.Key, action), bounds => bounds.ItemBounds(found.Key));
            },
            cancellation
        );

    public Task<ActionResult> CheckItemAsync(
        string target,
        string item,
        bool value,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        RunOnPartAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                ICheckableItems items = capabilities.Require<ICheckableItems>("check items");
                string key = Item(items, item, capabilities.Element).Key;
                return (() => items.SetChecked(key, value), bounds => bounds.ItemBounds(key));
            },
            cancellation
        );

    public Task<GridData> GridAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default) =>
        OnTargetAsync(
            target,
            timeoutMs,
            false,
            capabilities =>
            {
                IGrid grid = capabilities.Require<IGrid>("show a grid");
                IReadOnlyList<string> columns = grid.Columns;
                List<IReadOnlyList<string?>> rows = [];
                for (int row = 0; row < grid.RowCount; row++)
                    rows.Add([.. Enumerable.Range(0, columns.Count).Select(column => grid.Cell(row, column))]);
                return new GridData(columns, rows, grid.SelectedRows);
            },
            cancellation
        );

    public Task<ActionResult> SetCellAsync(
        string target,
        int row,
        string column,
        string value,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        RunOnPartAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                IGrid grid = capabilities.Require<IGrid>("edit cells");
                int at = Column(grid, column, capabilities.Element);
                Control? control = capabilities.Element as Control;
                return (
                    () =>
                    {
                        // For people watching, the value shows as if typed (nothing at full speed).
                        if (control is not null)
                            _endpoint.KeyCast.Wrote(control, value, false);
                        grid.SetCell(row, at, value);
                    },
                    bounds => bounds.CellBounds(row, at)
                );
            },
            cancellation
        );

    public Task<ActionResult> SelectRowAsync(string target, int row, int timeoutMs = 0, CancellationToken cancellation = default) =>
        RunOnPartAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                IGrid grid = capabilities.Require<IGrid>("select rows");
                return (() => grid.SelectRow(row), bounds => bounds.CellBounds(row, -1));
            },
            cancellation
        );

    public Task<ActionResult> SortAsync(
        string target,
        string column,
        bool descending,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        RunOnPartAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                IGrid grid = capabilities.Require<IGrid>("sort");
                int at = Column(grid, column, capabilities.Element);
                return (() => grid.Sort(at, descending), bounds => bounds.CellBounds(-1, at));
            },
            cancellation
        );

    public Task<IReadOnlyList<NodeInfo>> NodesAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default) =>
        OnTargetAsync(
            target,
            timeoutMs,
            false,
            capabilities =>
                (IReadOnlyList<NodeInfo>)[.. capabilities.Require<ITree>("show a tree").Nodes.Select(node => NodeInfoOf(node, ""))],
            cancellation
        );

    private static NodeInfo NodeInfoOf(AutomationNode node, string parent)
    {
        string path = (parent.Length > 0 ? parent + "/" : "") + node.Text.Replace("\\", "\\\\").Replace("/", "\\/");
        return new NodeInfo(node.Text, path, node.IsExpanded, node.IsSelected, [.. node.Children.Select(child => NodeInfoOf(child, path))]);
    }

    public async Task<ActionResult> SelectNodeAsync(string target, string path, int timeoutMs = 0, CancellationToken cancellation = default)
    {
        await ExpandAncestorsAsync(target, path, timeoutMs, cancellation).ConfigureAwait(false);
        return await RunOnPartAsync(
                target,
                timeoutMs,
                capabilities =>
                {
                    ITree tree = capabilities.Require<ITree>("select nodes");
                    return (() => tree.Select(path), bounds => bounds.ItemBounds(path));
                },
                cancellation
            )
            .ConfigureAwait(false);
    }

    public async Task<ActionResult> ExpandAsync(
        string target,
        string? path,
        bool expanded,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    )
    {
        await ExpandAncestorsAsync(target, path, timeoutMs, cancellation).ConfigureAwait(false);
        return await RunOnPartAsync(
                target,
                timeoutMs,
                capabilities =>
                {
                    if (path is not null)
                    {
                        ITree tree = capabilities.Require<ITree>("expand nodes");
                        return (() => tree.SetExpanded(path, expanded), bounds => bounds.ItemBounds(path));
                    }
                    IExpand expand = capabilities.Require<IExpand>("open");
                    return (() => expand.SetExpanded(expanded), _ => null);
                },
                cancellation
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// For people watching, the collapsed nodes above a node expanded one by one, as a person opens them on the way to
    /// it; nothing at full speed.
    /// </summary>
    private async Task ExpandAncestorsAsync(string target, string? path, int timeoutMs, CancellationToken cancellation)
    {
        if (path is null || !Pace.Shown)
            return;
        List<string> parts = Paths.Split(path);
        string ancestor = "";
        for (int depth = 0; depth < parts.Count - 1; depth++)
        {
            ancestor = Paths.Join(ancestor, parts[depth]);
            string here = ancestor;
            int level = depth;
            bool collapsed = await OnTargetAsync(
                    target,
                    timeoutMs,
                    true,
                    capabilities => capabilities.Get<ITree>() is { } tree && NodeAt(tree.Nodes, parts, level) is { IsExpanded: false },
                    cancellation
                )
                .ConfigureAwait(false);
            if (!collapsed)
                continue;
            await RunOnPartAsync(
                    target,
                    timeoutMs,
                    capabilities =>
                    {
                        ITree tree = capabilities.Require<ITree>("expand nodes");
                        return (() => tree.SetExpanded(here, true), bounds => bounds.ItemBounds(here));
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            await Task.Delay(Pace.ItemMs, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>The node at a path's parts up to <paramref name="depth"/>, by their texts; null when there is none.</summary>
    private static AutomationNode? NodeAt(IReadOnlyList<AutomationNode> nodes, List<string> parts, int depth)
    {
        AutomationNode? node = null;
        for (int i = 0; i <= depth; i++)
        {
            node = nodes.FirstOrDefault(each => each.Text == parts[i]);
            if (node is null)
                return null;
            nodes = node.Children;
        }
        return node;
    }

    // ---- Docking ----------------------------------------------------------------------------------------------------

    /// <summary>The docking panels of a window and the windows it owns; of every window when none is given.</summary>
    private List<(IDockable Panel, object Element)> DockablesNow(Form? window = null) =>
        [
            .. Elements
                .Roots()
                .Where(root => window is null || Elements.WindowOf(root) == window)
                .SelectMany(root => new[] { root }.Concat(Elements.Descendants(root)))
                .Distinct()
                .Select(element => (Panel: CapabilitiesOf(element).Get<IDockable>(), Element: element))
                .Where(each => each.Panel is not null)
                .Select(each => (each.Panel!, each.Element)),
        ];

    /// <summary>The window panels are looked for in: the one a target names, else the active one (the main one when the app is not).</summary>
    private Form PanelWindow(string? window)
    {
        if (window is null)
        {
            object? active = Form.ActiveForm ?? _endpoint.CurrentWindow;
            return (active is null ? null : Elements.WindowOf(active))
                ?? throw AutomationException.NotReady("There is no open application window.");
        }
        object element = Locator.Find(window) ?? throw AutomationException.NotFound($"No window \"{window}\".");
        return Elements.WindowOf(element) ?? throw AutomationException.NotFound($"\"{window}\" is not in a window.");
    }

    public Task<IReadOnlyList<PanelInfo>> PanelsAsync(string? window = null, CancellationToken cancellation = default) =>
        _ui.InvokeAsync(
            () =>
                (IReadOnlyList<PanelInfo>)
                    [
                        .. DockablesNow(window is null ? null : PanelWindow(window))
                            .Select(each => new PanelInfo(
                                each.Panel.Title,
                                each.Panel.Key,
                                each.Panel.State,
                                Elements.PathOf(each.Element),
                                Elements.IsVisible(each.Element)
                            )),
                    ],
            cancellation
        );

    public Task<ActionResult> PanelAsync(
        string panel,
        PanelAction action,
        string? area = null,
        int timeoutMs = 0,
        string? window = null,
        CancellationToken cancellation = default
    ) =>
        RetryAsync(
            timeoutMs,
            () =>
                _ui.RunAsync(
                    () =>
                    {
                        Form where = PanelWindow(window);
                        List<(IDockable Panel, object Element)> all = DockablesNow(where);
                        IDockable found =
                            all.FirstOrDefault(each =>
                                each.Panel.Title == panel || each.Panel.Key == panel || Elements.Name(each.Element) == panel
                            ).Panel
                            ?? all.FirstOrDefault(each => each.Panel.Title.IndexOf(panel, StringComparison.Ordinal) >= 0).Panel
                            ?? throw AutomationException.NotFound($"No panel \"{panel}\" in the window \"{Elements.Text(where)}\".");
                        Action run = action switch
                        {
                            PanelAction.Show => found.Show,
                            PanelAction.Close => found.Close,
                            PanelAction.Float => found.Float,
                            PanelAction.AutoHide => found.AutoHide,
                            PanelAction.Dock => () => found.DockTo(area ?? "Right"),
                            _ => throw AutomationException.BadArgument($"Unknown panel action {action}."),
                        };
                        return Sync(run);
                    },
                    DialogHandles,
                    Native.TextOf,
                    cancellation
                ),
            cancellation
        );
}
