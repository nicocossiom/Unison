using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using Unison.Protocol;

namespace Unison.Endpoint.Avalonia;

/// <summary>
/// <see cref="IUiAutomation"/> for one Avalonia app: what JSON-RPC calls. Its methods run on the connection's threads and
/// do their work on the UI thread.
/// </summary>
internal sealed partial class UiAutomationService : IUiAutomation, IDisposable
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private readonly AvaloniaAutomationEndpoint _endpoint;
    private readonly UiThread _ui;
    private readonly InputWatch _watch;

    public UiAutomationService(AvaloniaAutomationEndpoint endpoint, UiThread ui)
    {
        _endpoint = endpoint;
        _ui = ui;
        _watch = new InputWatch(endpoint, ui, CapabilitiesOf, element => Describe(element, true));
    }

    public void Dispose() => _watch.Dispose();

    private Window Main => _endpoint.CurrentWindow ?? throw AutomationException.NotReady("There is no open application window.");

    public Task<ControlInfo?> PickAsync(int timeoutMs = 0, CancellationToken cancellation = default) =>
        _watch.PickAsync(timeoutMs, cancellation);

    public Task StartRecordingAsync(CancellationToken cancellation = default) => _watch.StartRecordingAsync(cancellation);

    public Task<IReadOnlyList<RecordedAction>> StopRecordingAsync(CancellationToken cancellation = default) =>
        _watch.StopRecordingAsync(cancellation);

    private RawInput Raw => BuiltIn.Raw;

    private TimeSpan Timeout(int timeoutMs) => timeoutMs > 0 ? TimeSpan.FromMilliseconds(timeoutMs) : _endpoint.Options.DefaultTimeout;

    private Capabilities CapabilitiesOf(Control element) => new(element, _endpoint.Adapters);

    // ---- Targets ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs <paramref name="work"/> on the UI thread with the target's control once it exists (and, for actions, is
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
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan timeout = Timeout(timeoutMs);
        Locator.Target parsed = Locator.Parse(target);
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                return await _ui.InvokeAsync(
                        () =>
                        {
                            Control element = Locator.Find(parsed) ?? throw AutomationException.NotFound($"No control \"{target}\".");
                            if (act && !Elements.IsVisible(element))
                                throw AutomationException.NotReady($"\"{target}\" is not visible{ShowPanelAround(element)}.");
                            if (act && !Elements.IsEnabled(element))
                                throw AutomationException.NotReady($"\"{target}\" is disabled.");
                            return work(CapabilitiesOf(element));
                        },
                        cancellation
                    )
                    .ConfigureAwait(false);
            }
            catch (AutomationException exception)
                when (exception.Code is ErrorCodes.NotFound or ErrorCodes.NotReady && clock.Elapsed < timeout)
            {
                await Task.Delay(50, cancellation).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// For an action on a control that is not shown because the docking panel it is in is behind another tab or
    /// collapsed to its window's edge: that panel brought to the front, as a user would before acting, so the next try
    /// finds the control shown. A closed panel stays closed. What is said about it, after "is not visible".
    /// </summary>
    private string ShowPanelAround(Control element)
    {
        for (Control? at = Elements.Parent(element); at is not null; at = Elements.Parent(at))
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

    /// <summary>
    /// Shows the cursor on the spot, when shown, holding there <paramref name="holdMs"/> (else the pace's hold), then runs
    /// the action and says what it did.
    /// </summary>
    private async Task<ActionResult> PerformAsync(Func<Task?> action, Spot? at, CancellationToken cancellation, int? holdMs = null)
    {
        if (at is { } where)
            await _endpoint.Visuals.PointAtAsync(where, cancellation, holdMs).ConfigureAwait(false);
        try
        {
            return await _ui.RunAsync(action, DialogKeys, TitleOf, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _endpoint.Visuals.Done();
        }
    }

    private async Task<ActionResult> InputOnTargetAsync(
        string target,
        int timeoutMs,
        Func<Capabilities, Func<Task?>> prepare,
        CancellationToken cancellation,
        Point? point = null
    )
    {
        (Func<Task?> action, Spot? at) = await OnTargetAsync(
                target,
                timeoutMs,
                true,
                capabilities =>
                {
                    Func<Task?> prepared = prepare(capabilities);
                    Spot? spot = Elements.SpotOf(capabilities.Element);
                    if (point is { } inside && spot is { } whole)
                        spot = new Spot(whole.Top, new Rect(whole.Rect.TopLeft + inside, new Size(1, 1)));
                    return (prepared, spot);
                },
                cancellation
            )
            .ConfigureAwait(false);
        return await PerformAsync(action, at, cancellation).ConfigureAwait(false);
    }

    private static Func<Task?> Run(Action action) =>
        () =>
        {
            action();
            return null;
        };

    /// <summary>
    /// An action on a part of the target (an item, a row, a cell, a node): the cursor goes to that part when it is shown,
    /// and holds on it a moment longer than on a control, so that people see what is chosen.
    /// </summary>
    private Task<ActionResult> RunOnPartAsync(
        string target,
        int timeoutMs,
        Func<
            Capabilities,
            (Action Action, Func<IPartControls, Control?> Control, Func<IPartBounds, System.Drawing.Rectangle?> Bounds)
        > prepare,
        CancellationToken cancellation
    ) =>
        ActOnPartAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                (Action action, Func<IPartControls, Control?> control, Func<IPartBounds, System.Drawing.Rectangle?> bounds) = prepare(
                    capabilities
                );
                return (Run(action), control, bounds);
            },
            cancellation
        );

    /// <summary>As <see cref="RunOnPartAsync"/>, for an action that ends when its task does.</summary>
    private async Task<ActionResult> ActOnPartAsync(
        string target,
        int timeoutMs,
        Func<
            Capabilities,
            (Func<Task?> Action, Func<IPartControls, Control?> Control, Func<IPartBounds, System.Drawing.Rectangle?> Bounds)
        > prepare,
        CancellationToken cancellation
    )
    {
        (Func<Task?> action, Spot? at) = await OnTargetAsync(
                target,
                timeoutMs,
                true,
                capabilities =>
                {
                    (Func<Task?> action, Func<IPartControls, Control?> control, Func<IPartBounds, System.Drawing.Rectangle?> bounds) =
                        prepare(capabilities);
                    return (action, PartSpot(capabilities, control, bounds) ?? Elements.SpotOf(capabilities.Element));
                },
                cancellation
            )
            .ConfigureAwait(false);
        Pace pace = Pace;
        return await PerformAsync(action, at, cancellation, pace.Shown ? pace.ItemMs : null).ConfigureAwait(false);
    }

    private static Spot? PartSpot(
        Capabilities capabilities,
        Func<IPartControls, Control?> control,
        Func<IPartBounds, System.Drawing.Rectangle?> bounds
    )
    {
        foreach (IPartBounds source in capabilities.All<IPartBounds>())
        {
            try
            {
                if (bounds(source) is { Width: > 0, Height: > 0 } inside && Elements.SpotOf(capabilities.Element) is { } whole)
                    return new Spot(whole.Top, new Rect(whole.Rect.X + inside.X, whole.Rect.Y + inside.Y, inside.Width, inside.Height));
            }
            catch (Exception exception) when (exception is AutomationException or ArgumentException or InvalidOperationException)
            {
                // That source does not know the part: the next, or the whole control.
            }
        }
        foreach (IPartControls source in capabilities.All<IPartControls>())
        {
            try
            {
                if (control(source) is { } part && Elements.SpotOf(part) is { } spot)
                    return spot;
            }
            catch (Exception exception) when (exception is AutomationException or ArgumentException or InvalidOperationException)
            {
                // Not shown now: the whole control.
            }
        }
        return null;
    }

    /// <summary>An item of a control by its reference: its text (whole, or else part of it), <c>key:…</c> or <c>#n</c>.</summary>
    private static AutomationItem Item(IItems items, string reference, Control owner)
    {
        IReadOnlyList<AutomationItem> all = items.Items;
        AutomationItem? found;
        if (reference.StartsWith('#') && int.TryParse(reference.AsSpan(1), NumberStyles.None, Invariant, out int position))
            found = position >= 1 && position <= all.Count ? all[position - 1] : null;
        else if (reference.StartsWith("key:", StringComparison.Ordinal))
            found = all.FirstOrDefault(item => item.Key == reference.Substring(4));
        else
            found =
                all.FirstOrDefault(item => item.Text == reference)
                ?? all.FirstOrDefault(item => item.Text.Contains(reference, StringComparison.Ordinal));
        return found
            ?? throw AutomationException.NotFound(
                $"{Elements.PathOf(owner)} has no item \"{reference}\"; it has: {string.Join(" | ", all.Select(item => item.Text).Take(50))}."
            );
    }

    /// <summary>A grid's column by its header (whole, or else part of it) or <c>#n</c>.</summary>
    private static int Column(IGrid grid, string reference, Control owner)
    {
        IReadOnlyList<string> columns = grid.Columns;
        if (reference.StartsWith('#') && int.TryParse(reference.AsSpan(1), NumberStyles.None, Invariant, out int position))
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
                if (columns[i].Contains(reference, StringComparison.Ordinal))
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
        Assembly? entry = Assembly.GetEntryAssembly();
        return Task.FromResult(
            new EndpointInfo(
                ProtocolInfo.Range,
                _endpoint.AppName,
                entry?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? entry?.GetName().Version?.ToString()
                    ?? "",
                self.Id,
                self.MainModule?.FileName ?? "",
                RuntimeInformation.FrameworkDescription,
                Environment.Is64BitProcess,
                _endpoint.ServiceNames()
            )
        );
    }

    public Task<IReadOnlyList<ControlInfo>> FormsAsync(CancellationToken cancellation = default) =>
        _ui.InvokeAsync(() => (IReadOnlyList<ControlInfo>)[.. Elements.Windows().Select(window => Describe(window, false))], cancellation);

    /// <summary>The logical tree; a target written <c>visual:…</c> gives its visual tree, template parts included.</summary>
    public async Task<IReadOnlyList<ControlNode>> TreeAsync(string? target = null, int depth = 0, CancellationToken cancellation = default)
    {
        if (target is null)
            return await _ui.InvokeAsync(
                    () => (IReadOnlyList<ControlNode>)[.. Elements.Roots().Select(root => Node(root, depth, 1, false))],
                    cancellation
                )
                .ConfigureAwait(false);
        bool visual = target.StartsWith("visual:", StringComparison.Ordinal);
        string path = visual ? target.Substring(7) : target;
        return await OnTargetAsync(
                path,
                0,
                false,
                capabilities => (IReadOnlyList<ControlNode>)[Node(capabilities.Element, depth, 1, visual)],
                cancellation
            )
            .ConfigureAwait(false);
    }

    private ControlNode Node(Control element, int depth, int level, bool visual)
    {
        IEnumerable<Control> children = visual ? element.GetVisualChildren().OfType<Control>() : Elements.Children(element);
        return new(
            Describe(element, false),
            depth > 0 && level >= depth ? [] : [.. children.Select(child => Node(child, depth, level + 1, visual))]
        );
    }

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

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Any property of any control, by name: compiled ahead of time, those whose metadata the compiler kept."
    )]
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
                    PropertyInfo? found = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                        .Where(each => each.Name == name && each.GetIndexParameters().Length == 0)
                        .OrderByDescending(each => Depth(each.DeclaringType))
                        .FirstOrDefault();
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

    private static int Depth(Type? type)
    {
        int depth = 0;
        for (; type is not null; type = type.BaseType)
            depth++;
        return depth;
    }

    public Task CloseAsync(CancellationToken cancellation = default)
    {
        _ui.Post(() => Main.Close());
        return Task.CompletedTask;
    }

    public Task<AutomationSettings> SettingsAsync(AutomationSettings change, CancellationToken cancellation = default) =>
        Task.FromResult(_endpoint.Configure(change));

    public Task CaptionAsync(string? text, CancellationToken cancellation = default)
    {
        _endpoint.Caption(text);
        return Task.CompletedTask;
    }

    // ---- Describing -------------------------------------------------------------------------------------------------

    private ControlInfo Describe(Control element, bool full)
    {
        Capabilities capabilities = CapabilitiesOf(element);
        Dictionary<string, string> properties = [];
        if (element is TemplatedControl templated)
            properties["font"] = $"{templated.FontFamily.Name} {templated.FontSize.ToString(Invariant)}px";
        else if (element is TextBlock block)
            properties["font"] = $"{block.FontFamily.Name} {block.FontSize.ToString(Invariant)}px";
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
        if (full && TopLevel.GetTopLevel(element) is { } top && _endpoint.Visuals.Describe(top) is { Length: > 0 } shown)
        {
            properties["automationUi"] = shown;
            if (_endpoint.Visuals.FrameTag(top) is { } tag)
                properties["frameTag"] = tag;
        }
        foreach (IDescribe describe in capabilities.All<IDescribe>().Reverse())
            describe.Describe(properties);

        string? value = capabilities.Get<IValue>()?.Value ?? capabilities.Get<IRange>()?.Value.ToString(Invariant);
        System.Drawing.Rectangle bounds = Elements.Bounds(element);
        System.Drawing.Rectangle? screen = Elements.Screen(element);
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
            RectText(bounds),
            screen is { } on ? RectText(on) : null,
            capabilities.Names(),
            value,
            capabilities.Get<IToggle>()?.IsChecked,
            properties,
            targets
        );
    }

    /// <summary>A control's tool tip and validation error.</summary>
    private static void Hints(Control element, Dictionary<string, string> properties)
    {
        if (ToolTip.GetTip(element) is { } tip && Elements.TextOfValue(tip) is { Length: > 0 } text)
            properties["tooltip"] = text;
        if (DataValidationErrors.GetErrors(element)?.Cast<object?>().FirstOrDefault() is { } error)
            properties["error"] = error.ToString() ?? "";
    }

    private static string RectText(System.Drawing.Rectangle rectangle) =>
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
        text.Contains('\n', StringComparison.Ordinal)
            ? TextOf(capabilities).Contains(text, StringComparison.Ordinal)
            : TextParts(capabilities).Any(part => part.Contains(text, StringComparison.Ordinal));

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
                if (Mode != InputMode.Direct && Elements.SpotOf(capabilities.Element) is { } spot && capabilities.Element is not MenuItem)
                    return ClickAt(spot.Top, spot.Rect.Center, Protocol.MouseButton.Left, Protocol.MouseAction.Click);
                return Run(invokable.Invoke);
            },
            cancellation
        );

    public Task<ActionResult> SetCheckedAsync(string target, bool value, int timeoutMs = 0, CancellationToken cancellation = default) =>
        InputOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                IToggle toggle = capabilities.Require<IToggle>("be checked");
                return Run(() => toggle.SetChecked(value));
            },
            cancellation
        );

    public Task<ActionResult> SetValueAsync(string target, string value, int timeoutMs = 0, CancellationToken cancellation = default) =>
        InputOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                bool writable = capabilities.Get<IValue>() is { IsReadOnly: false } || capabilities.Get<IRange>() is { IsReadOnly: false };
                if (writable && TypeValue(capabilities.Element, value) is { } typed)
                    return typed;
                if (capabilities.Get<IValue>() is { IsReadOnly: false } text)
                    return Run(() => text.SetValue(value));
                if (capabilities.Get<IRange>() is { IsReadOnly: false } range)
                {
                    double number = BuiltIn.Number(value);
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
        Func<
            Capabilities,
            (Action Action, Func<IPartControls, Control?> Control, Func<IPartBounds, System.Drawing.Rectangle?> Bounds)
        > choose = capabilities =>
        {
            IItems items = capabilities.Require<IItems>("select items");
            string key = Item(items, item, capabilities.Element).Key;
            return (() => items.Select(key), part => part.ItemControl(key), bounds => bounds.ItemBounds(key));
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
            await InputOnTargetAsync(target, timeoutMs, _ => Run(() => opens.SetExpanded(true)), cancellation).ConfigureAwait(false);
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
                return (() => items.ActivateAsync(key), part => part.ItemControl(key), bounds => bounds.ItemBounds(key));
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
                return (() => items.Act(found.Key, action), part => part.ItemControl(found.Key), bounds => bounds.ItemBounds(found.Key));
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
                return (() => items.SetChecked(key, value), part => part.ItemControl(key), bounds => bounds.ItemBounds(key));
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
                TopLevel? top = TopLevel.GetTopLevel(capabilities.Element);
                return (
                    () =>
                    {
                        // For people watching, the value shows as if typed (nothing at full speed).
                        if (top is not null)
                            _endpoint.Visuals.Wrote(top, value, false);
                        grid.SetCell(row, at, value);
                    },
                    part => part.CellControl(row, at),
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
                return (() => grid.SelectRow(row), part => part.CellControl(row, -1), bounds => bounds.CellBounds(row, -1));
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
                return (() => grid.Sort(at, descending), part => part.CellControl(-1, at), bounds => bounds.CellBounds(-1, at));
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
        string path = Paths.Join(parent, node.Text);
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
                    return (() => tree.Select(path), part => part.ItemControl(path), bounds => bounds.ItemBounds(path));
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
            bool collapsed = await OnTargetAsync(
                    target,
                    timeoutMs,
                    true,
                    capabilities => capabilities.Get<ITree>() is { } tree && NodeAt(tree.Nodes, parts, depth) is { IsExpanded: false },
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
                        return (() => tree.SetExpanded(here, true), part => part.ItemControl(here), bounds => bounds.ItemBounds(here));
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
                        return (() => tree.SetExpanded(path, expanded), part => part.ItemControl(path), bounds => bounds.ItemBounds(path));
                    }
                    IExpand expand = capabilities.Require<IExpand>("open");
                    return (() => expand.SetExpanded(expanded), _ => null, _ => null);
                },
                cancellation
            )
            .ConfigureAwait(false);
    }

    // ---- Docking ----------------------------------------------------------------------------------------------------

    /// <summary>The docking panels of a window and the windows it owns; of every window when none is given.</summary>
    private List<(IDockable Panel, Control Element)> DockablesNow(Window? window = null) =>
        [
            .. Elements
                .Roots()
                .Where(root => window is null || Elements.RootWindowOf(root) == window)
                .SelectMany(root => new[] { root }.Concat(Elements.Descendants(root)))
                .Distinct()
                .Select(element => (Panel: CapabilitiesOf(element).Get<IDockable>(), Element: element))
                .Where(each => each.Panel is not null)
                .Select(each => (each.Panel!, each.Element)),
        ];

    private static AutomationException NoDocking() =>
        AutomationException.NotSupported(
            "Avalonia has no docking panels of its own, and no control of this app says it is one (IDockable)."
        );

    /// <summary>The window panels are looked for in: the one a target names, else the active one (the main one when the app is not).</summary>
    private Window PanelWindow(string? window)
    {
        if (window is null)
        {
            Window? active = Elements.Windows().FirstOrDefault(each => each.IsActive) ?? _endpoint.CurrentWindow;
            return (active is null ? null : Elements.RootWindowOf(active))
                ?? throw AutomationException.NotReady("There is no open application window.");
        }
        Control element = Locator.Find(window) ?? throw AutomationException.NotFound($"No window \"{window}\".");
        return Elements.RootWindowOf(element) ?? throw AutomationException.NotFound($"\"{window}\" is not in a window.");
    }

    public Task<IReadOnlyList<PanelInfo>> PanelsAsync(string? window = null, CancellationToken cancellation = default) =>
        _ui.InvokeAsync(
            () =>
            {
                List<(IDockable Panel, Control Element)> all = DockablesNow(window is null ? null : PanelWindow(window));
                if (all.Count == 0 && DockablesNow().Count == 0)
                    throw NoDocking();
                return (IReadOnlyList<PanelInfo>)
                    [
                        .. all.Select(each => new PanelInfo(
                            each.Panel.Title,
                            each.Panel.Key,
                            each.Panel.State,
                            Elements.PathOf(each.Element),
                            Elements.IsVisible(each.Element)
                        )),
                    ];
            },
            cancellation
        );

    public async Task<ActionResult> PanelAsync(
        string panel,
        PanelAction action,
        string? area = null,
        int timeoutMs = 0,
        string? window = null,
        CancellationToken cancellation = default
    )
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            Action? run = await _ui.InvokeAsync<Action?>(
                    () =>
                    {
                        List<(IDockable Panel, Control Element)> all = DockablesNow(PanelWindow(window));
                        if (all.Count == 0 && DockablesNow().Count == 0)
                            throw NoDocking();
                        IDockable? found =
                            all.FirstOrDefault(each =>
                                each.Panel.Title == panel || each.Panel.Key == panel || Elements.Name(each.Element) == panel
                            ).Panel
                            ?? all.FirstOrDefault(each => each.Panel.Title.Contains(panel, StringComparison.Ordinal)).Panel;
                        if (found is null)
                            return null;
                        return action switch
                        {
                            PanelAction.Show => found.Show,
                            PanelAction.Close => found.Close,
                            PanelAction.Float => found.Float,
                            PanelAction.AutoHide => found.AutoHide,
                            PanelAction.Dock => () => found.DockTo(area ?? "Right"),
                            _ => throw AutomationException.BadArgument($"Unknown panel action {action}."),
                        };
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            if (run is not null)
                return await PerformAsync(Run(run), null, cancellation).ConfigureAwait(false);
            if (clock.Elapsed >= Timeout(timeoutMs))
                throw AutomationException.NotFound($"No panel \"{panel}\".");
            await Task.Delay(50, cancellation).ConfigureAwait(false);
        }
    }
}
