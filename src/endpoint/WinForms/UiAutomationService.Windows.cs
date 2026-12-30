using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Protocol;

namespace Unison.Endpoint.WinForms;

internal sealed partial class UiAutomationService
{
    // ---- Menus ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The context menu shown last, by <see cref="OpenMenuAsync"/> or by the app (a button's click showing one), until an
    /// item of a menu is clicked. On .NET Framework a menu shown while the app is not the active one closes at once; its
    /// items are still the ones to click.
    /// </summary>
    private ToolStripDropDown? _contextMenu;

    private Native.WinEventProc? _menuShown;

    /// <summary>Remembers each context menu shown from now on as <see cref="_contextMenu"/>. On the UI thread.</summary>
    private void WatchMenus()
    {
        if (_menuShown is not null)
            return;
        _menuShown = (_, _, window, objectId, _, _, _) =>
        {
            if (objectId == 0 && Control.FromHandle(window) is ToolStripDropDown { OwnerItem: null } menu)
                _contextMenu = menu;
        };
        Native.WhenShown(_menuShown);
    }

    public async Task<ActionResult> MenuAsync(string path, int timeoutMs = 0, CancellationToken cancellation = default)
    {
        List<string> parts = Paths.Split(path);
        await OpenMenusVisiblyAsync(parts, cancellation).ConfigureAwait(false);
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            (ToolStripItem? Item, ToolStripDropDown? Root, string? Missing) found = await _ui.InvokeAsync(
                    () => FindMenuItem(parts, _contextMenu),
                    cancellation
                )
                .ConfigureAwait(false);
            if (found.Item is { } item)
            {
                if (!item.Enabled)
                    throw AutomationException.NotReady($"The menu item \"{path}\" is disabled.");
                ToolStripDropDown? root = found.Root;
                Pace pace = Pace;
                Rectangle? at = pace.Shown ? await _ui.InvokeAsync(() => Elements.Screen(item), cancellation).ConfigureAwait(false) : null;
                return await PerformAsync(
                        () =>
                        {
                            // The menu it is in, from the top: a click on an item closes it; PerformClick leaves it open.
                            ToolStripDropDown? top = root;
                            for (ToolStrip? owner = item.Owner; owner is ToolStripDropDown dropDown; owner = dropDown.OwnerItem?.Owner)
                                top = dropDown;
                            _contextMenu = null;
                            item.PerformClick();
                            if (top is { Visible: true })
                                top.Close(ToolStripDropDownCloseReason.ItemClicked);
                            return null;
                        },
                        at,
                        cancellation,
                        pace.ItemMs
                    )
                    .ConfigureAwait(false);
            }
            if (clock.Elapsed >= Timeout(timeoutMs))
                throw AutomationException.NotFound(found.Missing ?? $"No menu item \"{path}\".");
            await Task.Delay(50, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// For people watching, the menus on the way to an item opened one by one, the cursor on each item that opens the
    /// next; nothing at full speed. A part not there yet is left to the search that follows, which waits for it.
    /// </summary>
    private async Task OpenMenusVisiblyAsync(List<string> parts, CancellationToken cancellation)
    {
        if (!Pace.Shown)
            return;
        for (int depth = 1; depth < parts.Count; depth++)
        {
            List<string> prefix = parts.GetRange(0, depth);
            if (
                (await _ui.InvokeAsync(() => FindMenuItem(prefix, _contextMenu), cancellation).ConfigureAwait(false)).Item
                is not ToolStripDropDownItem item
            )
                return;
            if (await _ui.InvokeAsync(() => Elements.Screen(item), cancellation).ConfigureAwait(false) is { } at)
                await _endpoint.Pointer.PointAtAsync(at, cancellation, Pace.ItemMs).ConfigureAwait(false);
            await _ui.InvokeAsync(
                    () =>
                    {
                        if (!item.DropDown.Visible)
                            item.ShowDropDown();
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            _endpoint.Pointer.Done();
            await Task.Delay(Pace.ItemMs, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A menu item by its path: the first part an item of a menu or tool bar of an open window (or a context menu, by
    /// its name), each next part an item of the one before it, opened as the user would (so menus filled on opening are
    /// filled), or of <paramref name="contextMenu"/>, shown before and maybe closed since. The root menu that was opened,
    /// to close after the click.
    /// </summary>
    private static (ToolStripItem? Item, ToolStripDropDown? Root, string? Missing) FindMenuItem(
        List<string> parts,
        ToolStripDropDown? contextMenu
    )
    {
        static bool Is(ToolStripItem item, string part) => item.Name == part || Elements.StripAccessKey(item.Text ?? "") == part;

        List<ToolStrip> strips = [];
        foreach (object root in Elements.Roots())
        {
            if (root is ToolStrip strip)
                strips.Add(strip);
            strips.AddRange(Elements.Descendants(root).OfType<ToolStrip>());
        }
        if (contextMenu is { IsDisposed: false } && !strips.Contains(contextMenu))
            strips.Add(contextMenu);
        ToolStripItem? current = null;
        ToolStripDropDown? opened = null;
        int start = 0;
        // A context menu by its name, opened over the control it belongs to.
        foreach (object root in Elements.Roots())
        {
            foreach (Control control in new[] { root }.Concat(Elements.Descendants(root)).OfType<Control>())
            {
                if (control.ContextMenuStrip is { } menu && menu.Name == parts[0] && control.Visible)
                {
                    if (!menu.Visible)
                        menu.Show(control, new Point(control.Width / 2, control.Height / 2));
                    opened = menu;
                    start = 1;
                    strips = [menu];
                    break;
                }
            }
            if (start == 1)
                break;
        }
        if (start >= parts.Count)
            return (null, null, $"\"{parts[0]}\" is a menu, not an item of one.");
        current = strips.SelectMany(strip => strip.Items.Cast<ToolStripItem>()).FirstOrDefault(item => Is(item, parts[start]));
        if (current is null)
            return (null, opened, $"No menu has an item \"{parts[start]}\".");
        for (int i = start + 1; i < parts.Count; i++)
        {
            if (current is not ToolStripDropDownItem drop)
                return (null, opened, $"\"{parts[i - 1]}\" has no items.");
            if (!drop.DropDown.Visible)
                drop.ShowDropDown();
            opened ??= drop.DropDown;
            string part = parts[i];
            current = drop.DropDownItems.Cast<ToolStripItem>().FirstOrDefault(item => Is(item, part));
            if (current is null)
                return (
                    null,
                    opened,
                    $"\"{parts[i - 1]}\" has no item \"{part}\"; it has: {string.Join(" | ", drop.DropDownItems.Cast<ToolStripItem>().Select(item => Elements.StripAccessKey(item.Text ?? "")))}."
                );
        }
        return (current, opened, null);
    }

    public Task<ActionResult> OpenMenuAsync(
        string target,
        string? item = null,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        RunOnPartAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                if (item is not null)
                {
                    IItemMenus menus = capabilities.Require<IItemMenus>("open its items' menus");
                    string key = Item(menus, item, capabilities.Element).Key;
                    return (
                        () =>
                        {
                            menus.ShowMenu(key);
                            _contextMenu =
                                Elements.Roots().OfType<ContextMenuStrip>().FirstOrDefault(each => each.Visible)
                                ?? (capabilities.Element as Control)?.ContextMenuStrip;
                        },
                        bounds => bounds.ItemBounds(key)
                    );
                }
                if (capabilities.Element is Control { ContextMenuStrip: { } menu } control)
                    return (
                        () =>
                        {
                            menu.Show(control, new Point(control.Width / 2, control.Height / 2));
                            _contextMenu = menu;
                        },
                        _ => null
                    );
                throw AutomationException.NotSupported($"{Elements.PathOf(capabilities.Element)} has no context menu.");
            },
            cancellation
        );

    // ---- Dialogs ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A dialog open now, with what answering and closing it do. <paramref name="Roles"/>: the standard roles of its
    /// buttons (OK, Cancel, Yes, No…) in English, which answer it too whatever the language of its buttons.
    /// </summary>
    private sealed record Dialog(
        IntPtr Handle,
        string Title,
        string Text,
        IReadOnlyList<string> Buttons,
        string Kind,
        Action<string> Answer,
        Action Close,
        IReadOnlyList<string>? Roles = null
    )
    {
        public bool Has(string button) =>
            Buttons.Concat(Roles ?? []).Any(each => string.Equals(each, button, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The dialogs open now, newest first: Windows' own (message boxes, file and other common dialogs), windows that say
    /// they are dialogs (<see cref="IDialog"/>), and any other modal form.
    /// </summary>
    private List<Dialog> DialogsNow()
    {
        List<Dialog> dialogs = [];
        foreach (IntPtr handle in Native.ProcessWindows())
        {
            if (Control.FromHandle(handle) is Form form)
            {
                if (CapabilitiesOf(form).Get<IDialog>() is { } said)
                {
                    dialogs.Add(new Dialog(handle, said.Title, said.Text, said.Buttons, "dialog", said.Answer, form.Close));
                }
                else if (form.Modal)
                {
                    List<Button> buttons = [.. Elements.Descendants(form).OfType<Button>().Where(button => button.Visible)];
                    string text = string.Join(
                        "\n",
                        Elements
                            .Descendants(form)
                            .OfType<Label>()
                            .Where(label => label.Visible)
                            .Select(label => label.Text)
                            .Where(each => each.Length > 0)
                    );
                    dialogs.Add(
                        new Dialog(
                            handle,
                            form.Text,
                            text,
                            [.. buttons.Select(Elements.Text)],
                            "form",
                            answer =>
                            {
                                Button button =
                                    buttons.FirstOrDefault(each =>
                                        string.Equals(Elements.Text(each), answer, StringComparison.OrdinalIgnoreCase)
                                    )
                                    ?? buttons.FirstOrDefault(each =>
                                        string.Equals(RoleOf(each), answer, StringComparison.OrdinalIgnoreCase)
                                    )
                                    ?? throw AutomationException.BadArgument($"\"{form.Text}\" has no button \"{answer}\".");
                                BuiltIn.Raise(button, "OnClick", EventArgs.Empty);
                            },
                            form.Close,
                            [.. buttons.Select(RoleOf).OfType<string>()]
                        )
                    );
                }
            }
            else if (Native.ClassOf(handle) == "#32770")
            {
                StringBuilder text = new();
                List<(IntPtr Handle, string Text, string? Role)> buttons = [];
                foreach (IntPtr child in Native.Children(handle))
                {
                    string type = Native.ClassOf(child);
                    if (!Native.IsWindowVisible(child))
                        continue;
                    if (Native.IsStatic(type) && Native.TextOf(child) is { Length: > 0 } line)
                        text.AppendLine(line);
                    else if (Native.IsButton(type) && Native.TextOf(child) is { Length: > 0 } label)
                        buttons.Add((child, Elements.StripAccessKey(label), Native.RoleOf(child)));
                }
                IntPtr owner = handle;
                dialogs.Add(
                    new Dialog(
                        handle,
                        Native.TextOf(handle),
                        text.ToString().Trim(),
                        [.. buttons.Select(button => button.Text)],
                        "native",
                        answer =>
                        {
                            IntPtr button = buttons
                                .FirstOrDefault(each => string.Equals(each.Text, answer, StringComparison.OrdinalIgnoreCase))
                                .Handle;
                            if (button == IntPtr.Zero)
                                button = buttons
                                    .FirstOrDefault(each => string.Equals(each.Role, answer, StringComparison.OrdinalIgnoreCase))
                                    .Handle;
                            if (button == IntPtr.Zero)
                                throw AutomationException.BadArgument($"\"{Native.TextOf(owner)}\" has no button \"{answer}\".");
                            Native.PostMessage(button, Native.BmClick, IntPtr.Zero, IntPtr.Zero);
                        },
                        () => Native.PostMessage(owner, Native.WmClose, IntPtr.Zero, IntPtr.Zero),
                        [.. buttons.Select(button => button.Role).OfType<string>()]
                    )
                );
            }
        }
        return dialogs;
    }

    /// <summary>
    /// The windows of <see cref="DialogsNow"/>, without what answering them needs: which of the app's windows are
    /// dialogs, found without going through their controls. On the UI thread.
    /// </summary>
    private HashSet<IntPtr> DialogHandles()
    {
        HashSet<IntPtr> handles = [];
        foreach (IntPtr handle in Native.ProcessWindows())
        {
            if (Control.FromHandle(handle) is Form form)
            {
                if (form.Modal || CapabilitiesOf(form).Get<IDialog>() is not null)
                    handles.Add(handle);
            }
            else if (Native.ClassOf(handle) == "#32770")
                handles.Add(handle);
        }
        return handles;
    }

    public Task<IReadOnlyList<DialogInfo>> DialogsAsync(CancellationToken cancellation = default) =>
        _ui.InvokeAsync(
            () =>
                (IReadOnlyList<DialogInfo>)
                    [
                        .. DialogsNow()
                            .Select(dialog => new DialogInfo(dialog.Title, dialog.Text, dialog.Buttons, dialog.Kind, dialog.Roles)),
                    ],
            cancellation
        );

    public Task<ActionResult> AnswerAsync(
        string button,
        string? dialog = null,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        RetryAsync(
            timeoutMs,
            () =>
                _ui.RunAsync(
                    () =>
                    {
                        List<Dialog> open = DialogsNow();
                        Dialog? found = open.FirstOrDefault(each =>
                            (dialog is null || each.Title.IndexOf(dialog, StringComparison.Ordinal) >= 0) && each.Has(button)
                        );
                        if (found is null)
                        {
                            string titles = string.Join(
                                " | ",
                                open.Select(each => $"\"{each.Title}\" [{string.Join(", ", each.Buttons)}]")
                            );
                            throw AutomationException.NotFound(
                                $"No dialog{(dialog is null ? "" : $" \"{dialog}\"")} with a \"{button}\" button; open: {(titles.Length > 0 ? titles : "none")}."
                            );
                        }
                        return Sync(() => found.Answer(button));
                    },
                    DialogHandles,
                    Native.TextOf,
                    cancellation
                ),
            cancellation
        );

    public Task<ActionResult> ChooseFileAsync(
        string path,
        string? dialog = null,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        RetryAsync(
            timeoutMs,
            () =>
                _ui.RunAsync(
                    () =>
                    {
                        List<Dialog> open = DialogsNow();
                        foreach (Dialog each in open)
                        {
                            if (each.Kind != "native" || (dialog is not null && each.Title.IndexOf(dialog, StringComparison.Ordinal) < 0))
                                continue;
                            if (Native.FileNameBox(each.Handle) is not { } box)
                                continue;
                            IntPtr owner = each.Handle;
                            return Sync(() =>
                            {
                                Native.SetText(box, path);
                                // The dialog's default button, Open or Save, has the id IDOK.
                                IntPtr ok = Native.GetDlgItem(owner, 1);
                                if (ok != IntPtr.Zero)
                                    Native.PostMessage(ok, Native.BmClick, IntPtr.Zero, IntPtr.Zero);
                                else
                                    Native.PostMessage(box, 0x0100, (IntPtr)0x0D, IntPtr.Zero);
                            });
                        }
                        throw AutomationException.NotFound(
                            $"No Open, Save or folder dialog{(dialog is null ? "" : $" \"{dialog}\"")} is open; open: {string.Join(", ", open.Select(each => $"\"{each.Title}\""))}."
                        );
                    },
                    DialogHandles,
                    Native.TextOf,
                    cancellation
                ),
            cancellation
        );

    public Task<int> DismissAsync(CancellationToken cancellation = default) =>
        _ui.InvokeAsync(
            () =>
            {
                List<Dialog> dialogs = DialogsNow();
                foreach (Dialog dialog in dialogs)
                    _ui.Post(dialog.Close);
                return dialogs.Count;
            },
            cancellation
        );

    /// <summary>The standard role of a form's button, by the dialog result it gives: OK, Cancel, Yes, No…</summary>
    private static string? RoleOf(Button button) =>
        button.DialogResult switch
        {
            DialogResult.None => null,
            DialogResult result => result.ToString(),
        };

    // ---- Waiting ----------------------------------------------------------------------------------------------------

    public async Task WaitAsync(WaitCondition condition, CancellationToken cancellation = default)
    {
        if (condition.State is not (WaitState.Dialog or WaitState.NoDialog) && string.IsNullOrEmpty(condition.Target))
            throw AutomationException.BadArgument($"Waiting for {condition.State} needs a target.");
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan timeout = Timeout(condition.TimeoutMs);
        Locator.Target? target = condition.Target is { Length: > 0 } text ? Locator.Parse(text) : null;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            bool expired = clock.Elapsed >= timeout;
            (bool done, string now) = await _ui.InvokeAsync(() => Check(condition, target, expired), cancellation).ConfigureAwait(false);
            if (done)
                return;
            if (expired)
                throw AutomationException.Timeout($"Timed out after {timeout.TotalSeconds:0.#} s waiting for {Say(condition)}; {now}.");
            await Task.Delay(50, cancellation).ConfigureAwait(false);
        }
    }

    internal static string Say(WaitCondition condition)
    {
        string not = condition.Negated ? "not " : "";
        return condition.State switch
        {
            WaitState.Dialog => $"{(condition.Negated ? "no" : "a")} dialog{(condition.Text is null ? "" : $" \"{condition.Text}\"")}",
            WaitState.NoDialog => condition.Negated ? "a dialog" : "no dialog",
            WaitState.TextContains => $"\"{condition.Target}\" {not}to show \"{condition.Text}\"",
            WaitState.TextIs => $"\"{condition.Target}\" {not}to say \"{condition.Text}\"",
            WaitState.ValueIs => $"\"{condition.Target}\" {not}to be \"{condition.Text}\"",
            _ => $"\"{condition.Target}\" {not}to be {condition.State.ToString().ToLowerInvariant()}",
        };
    }

    private const string NotThere = "it does not exist";

    /// <summary>What a control is when a state holds, for a wait for the state not to hold.</summary>
    private static string Is(WaitState state) =>
        state switch
        {
            WaitState.Exists => "it exists",
            WaitState.Gone => "it is gone",
            WaitState.Visible => "it is visible",
            WaitState.Enabled => "it is enabled",
            WaitState.Disabled => "it is disabled",
            WaitState.Focused => "it has the focus",
            WaitState.Checked => "it is checked",
            WaitState.Unchecked => "it is not checked",
            _ => "",
        };

    /// <summary>
    /// Whether the condition is met now, and, when <paramref name="describe"/>, what is there instead when not.
    /// </summary>
    private (bool Done, string Now) Check(WaitCondition condition, Locator.Target? target, bool describe)
    {
        (bool holds, string now) = Holds(condition, target, describe);
        if (!condition.Negated)
            return (holds, now);
        if (condition.OrGone && target is not null && (Locator.Find(target) is not { } shown || !Elements.IsVisible(shown)))
            return (true, "it is gone");
        bool absence = condition.State is WaitState.Exists or WaitState.Gone or WaitState.Dialog or WaitState.NoDialog;
        if (!absence && now == NotThere)
            return (false, now);
        return (!holds, Is(condition.State) is { Length: > 0 } phrase ? phrase : now);
    }

    /// <summary>Whether the state holds now, and, when <paramref name="describe"/>, what is there instead when not.</summary>
    private (bool Done, string Now) Holds(WaitCondition condition, Locator.Target? target, bool describe)
    {
        if (condition.State is WaitState.Dialog or WaitState.NoDialog)
        {
            List<Dialog> dialogs = DialogsNow();
            bool any = dialogs.Any(dialog => condition.Text is null || dialog.Title.IndexOf(condition.Text, StringComparison.Ordinal) >= 0);
            string open = describe ? string.Join(", ", dialogs.Select(dialog => dialog.Title)) : "";
            return condition.State == WaitState.Dialog
                ? (any, dialogs.Count == 0 ? "no dialog is open" : $"open: {open}")
                : (dialogs.Count == 0, $"open: {open}");
        }
        object? element = Locator.Find(target!);
        if (condition.State == WaitState.Gone)
            return (element is null || !Elements.IsVisible(element), "it is there");
        if (element is null)
            return (false, NotThere);
        Capabilities capabilities = CapabilitiesOf(element);
        switch (condition.State)
        {
            case WaitState.Exists:
                return (true, "");
            case WaitState.Visible:
                return (Elements.IsVisible(element), "it is hidden");
            case WaitState.Enabled:
                return (
                    Elements.IsVisible(element) && Elements.IsEnabled(element),
                    Elements.IsVisible(element) ? "it is disabled" : "it is hidden"
                );
            case WaitState.Disabled:
                return (!Elements.IsEnabled(element), "it is enabled");
            case WaitState.Focused:
                return (Elements.IsFocused(element), "it does not have the focus");
            case WaitState.TextContains:
            {
                bool shows = Shows(capabilities, condition.Text ?? "");
                return (shows, describe ? $"it shows \"{Shorten(TextOf(capabilities))}\"" : "");
            }
            case WaitState.TextIs:
            {
                string text = Elements.Text(element);
                return (text == (condition.Text ?? ""), describe ? $"it says \"{Shorten(text)}\"" : "");
            }
            case WaitState.ValueIs:
            {
                string? value =
                    capabilities.Get<IValue>()?.Value
                    ?? capabilities.Get<IRange>()?.Value.ToString(Invariant)
                    ?? capabilities.Get<IToggle>()?.IsChecked?.ToString();
                return (value == condition.Text, $"it is \"{value}\"");
            }
            case WaitState.Checked:
            {
                bool? on = capabilities.Require<IToggle>("be checked").IsChecked;
                return (on == true, on is null ? "it is neither checked nor unchecked" : "it is not checked");
            }
            case WaitState.Unchecked:
            {
                bool? on = capabilities.Require<IToggle>("be unchecked").IsChecked;
                return (on == false, on is null ? "it is neither checked nor unchecked" : "it is checked");
            }
            default:
                throw AutomationException.BadArgument($"Unknown state {condition.State}.");
        }
    }

    /// <summary>Text for a message: whole when short, else its start and its end (where a log's newest lines are).</summary>
    private static string Shorten(string text) =>
        (text.Length <= 400 ? text : text.Substring(0, 150) + " … " + text.Substring(text.Length - 250)).Replace("\n", " | ");

    public async Task WaitIdleAsync(int timeoutMs = 0, CancellationToken cancellation = default)
    {
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan timeout = Timeout(timeoutMs);
        int quiet = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            // Nothing waiting in the UI thread's queue but timers, and nothing the app said it is busy with: twice in a row.
            bool idle = await _ui.InvokeAsync(Native.QueueIsEmpty, cancellation).ConfigureAwait(false) && !_endpoint.IsBusy;
            quiet = idle ? quiet + 1 : 0;
            if (quiet >= 2)
                return;
            if (clock.Elapsed >= timeout)
                throw AutomationException.Timeout(
                    $"The app was still busy after {timeout.TotalSeconds:0.#} s{(_endpoint.IsBusy ? $" ({_endpoint.BusyWith})" : "")}."
                );
            await Task.Delay(30, cancellation).ConfigureAwait(false);
        }
    }

    // ---- Seeing -----------------------------------------------------------------------------------------------------

    public async Task<byte[]> ScreenshotAsync(string? target = null, int timeoutMs = 0, CancellationToken cancellation = default)
    {
        Bitmap captured = await CaptureAsync(target, timeoutMs, cancellation).ConfigureAwait(false);
        return await Task.Run(() => Png(captured), cancellation).ConfigureAwait(false);
    }

    public async Task<Picture> PictureAsync(
        string? target = null,
        int smallWidth = 480,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    )
    {
        Bitmap captured = await CaptureAsync(target, timeoutMs, cancellation).ConfigureAwait(false);
        return await Task.Run(
                () =>
                {
                    using (captured)
                        return new Picture(Png(captured, dispose: false), Small(captured, smallWidth));
                },
                cancellation
            )
            .ConfigureAwait(false);
    }

    /// <summary>The window, or the control <paramref name="target"/>, as drawn; encoding it is left to the caller.</summary>
    private Task<Bitmap> CaptureAsync(string? target, int timeoutMs, CancellationToken cancellation) =>
        target is null
            ? _ui.InvokeAsync(() => Capture(Main, null, _endpoint.Owns), cancellation)
            : OnTargetAsync(
                target,
                timeoutMs,
                false,
                capabilities =>
                {
                    object element = capabilities.Element;
                    Form form = element as Form ?? Elements.FormOf(element) ?? Main;
                    Rectangle? part = element is Form ? null : Elements.Screen(element);
                    return Capture(form, part, _endpoint.Owns);
                },
                cancellation
            );

    private static readonly ImageCodecInfo JpegCodec = ImageCodecInfo
        .GetImageEncoders()
        .First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);

    /// <summary>A JPEG of a picture at most <paramref name="width"/> pixels wide.</summary>
    private static byte[] Small(Bitmap bitmap, int width) => Jpeg(bitmap, width, report: true).Jpeg;

    // Windows creates input indicators inside the process near the taskbar, far outside the app.
    private static bool AppWindow(IntPtr window)
    {
        if (Native.IsIconic(window))
            return false;
        if (NativeWindow.FromHandle(window) is Overlay || Control.FromHandle(window) is Form or ToolStripDropDown)
            return true;
        // Native dialogs, menus, tooltips and drop-down lists may have no managed control.
        return Native.ClassOf(window) is "#32770" or "#32768" or "tooltips_class32" or "ComboLBox"
            || Control.FromHandle(Native.GetWindow(window, 4 /* GW_OWNER */)) is Form;
    }

    public async Task<VideoSurface> CaptureSurfaceAsync(Guid mapping, int capacity, bool external, CancellationToken cancellation = default)
    {
        VideoSurface? window = null;
        using Bitmap? image = await _ui.InvokeAsync(() =>
        {
            var form = Main;
            if (external && form.WindowState != FormWindowState.Minimized
                && Native.ProcessWindows().Where(w => !_endpoint.IsFrame(w) && AppWindow(w)).SequenceEqual(new[] { form.Handle }))
            {
                Native.GetWindowRect(form.Handle, out Native.Rect rect);
                window = new VideoSurface(rect.Right - rect.Left, rect.Bottom - rect.Top, form.Handle.ToInt64());
                return (Bitmap?)null;
            }
            return Capture(form, null, _endpoint.IsFrame, all: true);
        }, cancellation).ConfigureAwait(false);
        if (window != null)
            return window;
        var bitmap = image!;
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            return SharedVideo.Publish(mapping, capacity, data.Width, data.Height, data.Scan0, data.Stride);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private readonly VideoFrameCache _frames = new();

    public async Task<VideoFrame> VideoFrameAsync(int width = 1280, int quality = 80, long previous = 0, CancellationToken cancellation = default)
    {
        _ = new VideoSettings(width: width, quality: quality);
        using Bitmap bitmap = await _ui.InvokeAsync(() => Capture(Main, null, _endpoint.IsFrame, all: true), cancellation).ConfigureAwait(false);
        return await Task.Run(() => _frames.Send(Jpeg(bitmap, width, quality), previous), cancellation).ConfigureAwait(false);
    }

    private static VideoFrame Jpeg(Bitmap bitmap, int width, int jpegQuality = 80, bool report = false)
    {
        double scale = Math.Min(1.0, Math.Max(16, width) / (double)bitmap.Width);
        if (!report && scale == 1)
            return EncodeJpeg(bitmap, jpegQuality);
        using Bitmap small = new(Math.Max(1, (int)(bitmap.Width * scale)), Math.Max(1, (int)(bitmap.Height * scale)), report ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb);
        using (Graphics graphics = Graphics.FromImage(small))
        {
            graphics.InterpolationMode = report ? System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic : System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            graphics.DrawImage(bitmap, 0, 0, small.Width, small.Height);
        }
        return EncodeJpeg(small, jpegQuality);
    }

    private static VideoFrame EncodeJpeg(Bitmap small, int jpegQuality)
    {
        using EncoderParameters quality = new(1);
        quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)jpegQuality);
        using MemoryStream stream = new();
        small.Save(stream, JpegCodec, quality);
        return new VideoFrame(small.Width, small.Height, stream.ToArray());
    }

    public Task<WindowInfo> PlaceAsync(
        double left,
        double top,
        double width,
        double height,
        int screen = -1,
        CancellationToken cancellation = default
    ) =>
        _ui.InvokeAsync(
            () =>
            {
                Screen[] screens = Screen.AllScreens;
                Rectangle area = (screen >= 0 && screen < screens.Length ? screens[screen] : Screen.PrimaryScreen!).WorkingArea;
                Rectangle wanted = Rectangle.FromLTRB(
                    area.Left + (int)Math.Round(area.Width * left),
                    area.Top + (int)Math.Round(area.Height * top),
                    area.Left + (int)Math.Round(area.Width * (left + width)),
                    area.Top + (int)Math.Round(area.Height * (top + height))
                );
                Native.SetState(Main, FormWindowState.Normal);
                Main.Bounds = wanted;
                // Windows draws a window's resize border outside what shows: the bounds grow by it, so the visible
                // frames meet.
                Rectangle frame = Native.VisibleFrame(Main.Handle, Main.DeviceDpi / 96f);
                Rectangle window = Main.Bounds;
                Main.Bounds = Rectangle.FromLTRB(
                    wanted.Left - (frame.Left - window.Left),
                    wanted.Top - (frame.Top - window.Top),
                    wanted.Right + (window.Right - frame.Right),
                    wanted.Bottom + (window.Bottom - frame.Bottom)
                );
                return WindowInfoOf(Main);
            },
            cancellation
        );

    private static byte[] Png(Bitmap bitmap, bool dispose = true)
    {
        if (!dispose)
        {
            using MemoryStream kept = new();
            bitmap.Save(kept, ImageFormat.Png);
            return kept.ToArray();
        }
        using (bitmap)
        {
            using MemoryStream png = new();
            bitmap.Save(png, ImageFormat.Png);
            return png.ToArray();
        }
    }

    /// <summary>
    /// A window as drawn, at its size on screen, with the app's other windows over it (pop-ups, drop-down lists, menus,
    /// dialogs) drawn where they are; cut to <paramref name="part"/> (on the screen) when given.
    /// </summary>
    private static Bitmap Capture(Form form, Rectangle? part, Func<IntPtr, bool> leaveOut, bool all = false)
    {
        static void Print(IntPtr window, Graphics graphics)
        {
            IntPtr hdc = graphics.GetHdc();
            try
            {
                Native.PrintWindow(window, hdc, Native.PrintWindowRenderFullContent);
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
        }

        Native.GetWindowRect(form.Handle, out Native.Rect rect);
        Rectangle bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        // The process's windows from the bottom of the z-order up to this one's, then the ones above it.
        List<IntPtr> windows = [.. Native.ProcessWindows().Where(window => !leaveOut(window))];
        int at = windows.IndexOf(form.Handle);
        List<IntPtr> drawn = at < 0 ? [form.Handle] : [form.Handle, .. windows.Take(at).Reverse()];
        if (all)
        {
            drawn = [.. windows.Where(AppWindow).Reverse()];
            if (drawn.Count == 0)
                drawn.Add(form.Handle);
            bounds = Rectangle.Empty;
            foreach (IntPtr window in drawn)
            {
                Native.GetWindowRect(window, out Native.Rect area);
                Rectangle next = Rectangle.FromLTRB(area.Left, area.Top, area.Right, area.Bottom);
                if (next.Width > 0 && next.Height > 0)
                    bounds = bounds.IsEmpty ? next : Rectangle.Union(bounds, next);
            }
            if ((long)bounds.Width * bounds.Height > 32_000_000)
                throw new InvalidOperationException("The app windows span too large an area to record.");
        }
        Bitmap whole = new(Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));
        if (all && drawn.Count == 1 && drawn[0] == form.Handle)
        {
            // The common case needs no second full-size bitmap or composition pass.
            using Graphics surface = Graphics.FromImage(whole);
            Print(form.Handle, surface);
            return whole;
        }
        using (Graphics graphics = Graphics.FromImage(whole))
        {
            foreach (IntPtr window in drawn)
            {
                Native.GetWindowRect(window, out Native.Rect each);
                int width = each.Right - each.Left;
                int height = each.Bottom - each.Top;
                if (width <= 0 || height <= 0)
                    continue;
                if (all && NativeWindow.FromHandle(window) is Overlay overlay)
                {
                    overlay.PaintVideo(graphics, each.Left - bounds.Left, each.Top - bounds.Top);
                    continue;
                }
                using Bitmap layer = new(width, height);
                using (Graphics layerGraphics = Graphics.FromImage(layer))
                {
                    Print(window, layerGraphics);
                }
                graphics.DrawImageUnscaled(layer, each.Left - bounds.Left, each.Top - bounds.Top);
            }
        }
        if (part is not { } cut)
            return whole;
        Rectangle within = Rectangle.Intersect(
            new Rectangle(cut.X - bounds.Left, cut.Y - bounds.Top, cut.Width, cut.Height),
            new Rectangle(Point.Empty, whole.Size)
        );
        if (within.Width <= 0 || within.Height <= 0)
            return whole;
        using (whole)
            return whole.Clone(within, whole.PixelFormat);
    }

    public Task<WindowInfo> SetWindowAsync(int width, int height, Protocol.WindowState state, CancellationToken cancellation = default) =>
        _ui.InvokeAsync(
            () =>
            {
                Native.SetState(Main, FormWindowState.Normal);
                if (width > 0 && height > 0)
                    Main.Size = new Size(Main.LogicalToDeviceUnits(width), Main.LogicalToDeviceUnits(height));
                Native.SetState(
                    Main,
                    state switch
                    {
                        Protocol.WindowState.Maximized => FormWindowState.Maximized,
                        Protocol.WindowState.Minimized => FormWindowState.Minimized,
                        _ => FormWindowState.Normal,
                    }
                );
                return WindowInfoOf(Main);
            },
            cancellation
        );

    public Task<WindowInfo> EmulateDpiAsync(int dpi, CancellationToken cancellation = default) =>
        _ui.InvokeAsync(
            () =>
            {
                if (DpiEmulation.Dpi == 0)
                    throw AutomationException.NotSupported($"Start the app with {DpiEmulation.Option} to change its DPI.");
                DpiEmulation.Move(Main, dpi);
                return WindowInfoOf(Main);
            },
            cancellation
        );

    private static WindowInfo WindowInfoOf(Form form) =>
        new(
            form.Width,
            form.Height,
            form.DeviceDpi,
            form.WindowState switch
            {
                FormWindowState.Maximized => Protocol.WindowState.Maximized,
                FormWindowState.Minimized => Protocol.WindowState.Minimized,
                _ => Protocol.WindowState.Normal,
            }
        );

    // ---- Diagnostics -----------------------------------------------------------------------------------------------

    public Task<IReadOnlyList<ErrorInfo>> ErrorsAsync(long after = 0, CancellationToken cancellation = default) =>
        Task.FromResult(_endpoint.Errors(after));

    public Task<IReadOnlyList<AppEvent>> EventsAsync(int last = 0, CancellationToken cancellation = default) =>
        Task.FromResult(_endpoint.Events(last));

    public async Task<UiLoad> UiLoadAsync(int milliseconds = 5000, CancellationToken cancellation = default)
    {
        MessageCounter counter = new();
        await _ui.InvokeAsync(() => Application.AddMessageFilter(counter), cancellation).ConfigureAwait(false);
        List<double> waits = [];
        Stopwatch clock = Stopwatch.StartNew();
        try
        {
            while (clock.ElapsedMilliseconds < milliseconds)
            {
                long posted = Stopwatch.GetTimestamp();
                TaskCompletionSource<double> ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _ui.Post(() => ran.SetResult((Stopwatch.GetTimestamp() - posted) * 1000.0 / Stopwatch.Frequency));
                waits.Add(await ran.Task.ConfigureAwait(false));
                await Task.Delay(10, cancellation).ConfigureAwait(false);
            }
        }
        finally
        {
            _ui.Post(() => Application.RemoveMessageFilter(counter));
        }
        double seconds = clock.Elapsed.TotalSeconds;
        waits.Sort();
        double At(double share) => Math.Round(waits[Math.Min(waits.Count - 1, (int)(share * waits.Count))], 2);
        return new UiLoad(
            waits.Count,
            At(0.5),
            At(0.95),
            At(0.99),
            Math.Round(waits[waits.Count - 1], 2),
            Math.Round(counter.Paints / seconds, 1),
            Math.Round(counter.Timers / seconds, 1),
            Math.Round(counter.Others / seconds, 1)
        );
    }

    /// <summary>Counts the messages the UI thread takes from its queue, by kind.</summary>
    private sealed class MessageCounter : IMessageFilter
    {
        public int Paints;
        public int Timers;
        public int Others;

        public bool PreFilterMessage(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x000F:
                    Paints++;
                    break;
                case 0x0113:
                    Timers++;
                    break;
                default:
                    Others++;
                    break;
            }
            return false;
        }
    }

    public Task<IReadOnlyList<ProcessInfo>> ProcessesAsync(
        bool collect = false,
        long largeFrom = 0,
        CancellationToken cancellation = default
    )
    {
        if (collect)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        return Task.Run(() => ProcessStats.Family(largeFrom), cancellation);
    }
}
