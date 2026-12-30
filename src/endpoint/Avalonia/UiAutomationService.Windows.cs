using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Unison.Protocol;
using SkiaSharp;

namespace Unison.Endpoint.Avalonia;

internal sealed partial class UiAutomationService
{
    // ---- Menus ------------------------------------------------------------------------------------------------------

    public async Task<ActionResult> MenuAsync(string path, int timeoutMs = 0, CancellationToken cancellation = default)
    {
        List<string> parts = Paths.Split(path);
        await OpenMenusVisiblyAsync(parts, cancellation).ConfigureAwait(false);
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            (MenuItem? Item, string? Missing) found = await _ui.InvokeAsync(() => FindMenuItem(parts), cancellation).ConfigureAwait(false);
            if (found.Item is { } item)
            {
                (bool enabled, Spot? at) = await _ui.InvokeAsync(() => (item.IsEffectivelyEnabled, Elements.SpotOf(item)), cancellation)
                    .ConfigureAwait(false);
                if (!enabled)
                    throw AutomationException.NotReady($"The menu item \"{path}\" is disabled.");
                return await PerformAsync(
                        Run(() =>
                        {
                            BuiltIn.ClickMenuItem(item);
                            BuiltIn.CloseMenus(item);
                        }),
                        at,
                        cancellation,
                        Pace.Shown ? Pace.ItemMs : null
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
            if ((await _ui.InvokeAsync(() => FindMenuItem(prefix), cancellation).ConfigureAwait(false)).Item is not { } item)
                return;
            Spot? at = await _ui.InvokeAsync(() => Elements.SpotOf(item), cancellation).ConfigureAwait(false);
            await PerformAsync(
                    Run(() =>
                    {
                        if (!item.IsSubMenuOpen)
                        {
                            item.Open();
                            item.UpdateLayout();
                        }
                    }),
                    at,
                    cancellation,
                    Pace.ItemMs
                )
                .ConfigureAwait(false);
            await Task.Delay(Pace.ItemMs, cancellation).ConfigureAwait(false);
        }
    }

    private static bool IsMenuPart(MenuItem item, string part) => Elements.Name(item) == part || Elements.OwnText(item) == part;

    private static IEnumerable<MenuItem> ItemsOf(ItemsControl menu)
    {
        for (int i = 0; i < menu.ItemCount; i++)
        {
            if ((menu.ContainerFromIndex(i) ?? menu.ItemsView[i] as Control) is MenuItem item)
                yield return item;
        }
    }

    /// <summary>
    /// A menu item by its path: the first part an item of an open context menu, of a window's menu, or a context menu's
    /// name; each next part an item of the one before it, opened as the user would, so menus filled on opening are.
    /// </summary>
    private static (MenuItem? Item, string? Missing) FindMenuItem(List<string> parts)
    {
        List<ItemsControl> menus = [];
        foreach (Control root in Elements.Roots())
        {
            if (root is ContextMenu { IsOpen: true } open)
                menus.Add(open);
            menus.AddRange(new[] { root }.Concat(Elements.VisualDescendants(root)).OfType<ContextMenu>().Where(each => each.IsOpen));
        }
        foreach (Window window in Elements.Windows())
            menus.AddRange(Elements.Descendants(window).OfType<Menu>().Where(Elements.IsVisible));

        int start = 0;
        // A context menu by its name, opened over the control it belongs to.
        foreach (Window window in Elements.Windows())
        {
            Control? owner = new[] { (Control)window }
                .Concat(Elements.Descendants(window))
                .FirstOrDefault(each => each.ContextMenu is { } menu && menu.Name == parts[0] && Elements.IsVisible(each));
            if (owner?.ContextMenu is { } named)
            {
                if (!named.IsOpen)
                    named.Open(owner);
                menus = [named];
                start = 1;
                break;
            }
        }
        if (start >= parts.Count)
            return (null, $"\"{parts[0]}\" is a menu, not an item of one.");
        MenuItem? current = menus.SelectMany(ItemsOf).FirstOrDefault(item => IsMenuPart(item, parts[start]));
        if (current is null)
            return (null, $"No menu has an item \"{parts[start]}\".");
        for (int i = start + 1; i < parts.Count; i++)
        {
            if (current.ItemCount == 0)
                return (null, $"\"{parts[i - 1]}\" has no items.");
            if (!current.IsSubMenuOpen)
            {
                current.Open();
                current.UpdateLayout();
            }
            string part = parts[i];
            MenuItem? next = ItemsOf(current).FirstOrDefault(item => IsMenuPart(item, part));
            if (next is null)
                return (
                    null,
                    $"\"{parts[i - 1]}\" has no item \"{part}\"; it has: {string.Join(" | ", ItemsOf(current).Select(Elements.OwnText))}."
                );
            current = next;
        }
        return (current, null);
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
                    return (() => menus.ShowMenu(key), part => part.ItemControl(key), bounds => bounds.ItemBounds(key));
                }
                Control control = capabilities.Element;
                if (control.ContextMenu is { } menu)
                    return (() => menu.Open(control), _ => null, _ => null);
                if (control.ContextFlyout is { } flyout)
                    return (() => flyout.ShowAt(control), _ => null, _ => null);
                throw AutomationException.NotSupported($"{Elements.PathOf(control)} has no context menu.");
            },
            cancellation
        );

    // ---- Dialogs ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A dialog open now, with what answering and closing it do. <paramref name="Roles"/>: the standard roles of its
    /// buttons (OK, Cancel, Yes, No…) in English, which answer it too whatever the language of its buttons.
    /// </summary>
    private sealed record Dialog(
        object Key,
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
    /// The dialogs open now, newest first: windows that say they are dialogs (<see cref="IDialog"/>), windows shown as
    /// dialogs, and the system's Open, Save and folder dialogs.
    /// </summary>
    private List<Dialog> DialogsNow()
    {
        List<Dialog> dialogs = [];
        foreach (Window window in Elements.Windows())
        {
            if (CapabilitiesOf(window).Get<IDialog>() is { } said)
            {
                dialogs.Add(new Dialog(window, said.Title, said.Text, said.Buttons, "dialog", said.Answer, window.Close));
            }
            else if (window.IsDialog)
            {
                List<Button> buttons = [.. Elements.Descendants(window).OfType<Button>().Where(Elements.IsVisible)];
                string text = string.Join(
                    "\n",
                    Elements
                        .Descendants(window)
                        .OfType<TextBlock>()
                        .Where(block => block.TemplatedParent is null && Elements.IsVisible(block))
                        .Select(block => block.Text ?? "")
                        .Where(each => each.Length > 0)
                );
                dialogs.Add(
                    new Dialog(
                        window,
                        window.Title ?? "",
                        text,
                        [.. buttons.Select(Elements.Text)],
                        "form",
                        answer =>
                        {
                            Button button =
                                buttons.FirstOrDefault(each =>
                                    string.Equals(Elements.Text(each), answer, StringComparison.OrdinalIgnoreCase)
                                ) ?? throw AutomationException.BadArgument($"\"{window.Title}\" has no button \"{answer}\".");
                            BuiltIn.Click(button);
                        },
                        window.Close
                    )
                );
            }
        }
        foreach (IntPtr handle in NativeDialogs.Open())
        {
            List<(IntPtr Handle, string Text, string? Role)> buttons = NativeDialogs.Buttons(handle);
            dialogs.Add(
                new Dialog(
                    handle,
                    NativeDialogs.Title(handle),
                    "",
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
                            throw AutomationException.BadArgument($"\"{NativeDialogs.Title(handle)}\" has no button \"{answer}\".");
                        NativeDialogs.Click(button);
                    },
                    () => NativeDialogs.Close(handle),
                    [.. buttons.Select(button => button.Role).OfType<string>()]
                )
            );
        }
        return dialogs;
    }

    private HashSet<object> DialogKeys() => [.. DialogsNow().Select(dialog => dialog.Key)];

    private static string TitleOf(object key) =>
        key switch
        {
            Window window => window.Title ?? "",
            IntPtr handle => NativeDialogs.Title(handle),
            _ => "",
        };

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

    public async Task<ActionResult> AnswerAsync(
        string button,
        string? dialog = null,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    )
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            Action? answer = await _ui.InvokeAsync<Action?>(
                    () =>
                    {
                        Dialog? found = DialogsNow()
                            .FirstOrDefault(each =>
                                (dialog is null || each.Title.Contains(dialog, StringComparison.Ordinal)) && each.Has(button)
                            );
                        return found is null ? null : () => found.Answer(button);
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            if (answer is not null)
                return await _ui.RunAsync(Run(answer), DialogKeys, TitleOf, cancellation).ConfigureAwait(false);
            if (clock.Elapsed >= Timeout(timeoutMs))
            {
                string open = await _ui.InvokeAsync(
                        () => string.Join(" | ", DialogsNow().Select(each => $"\"{each.Title}\" [{string.Join(", ", each.Buttons)}]")),
                        cancellation
                    )
                    .ConfigureAwait(false);
                throw AutomationException.NotFound(
                    $"No dialog{(dialog is null ? "" : $" \"{dialog}\"")} with a \"{button}\" button; open: {(open.Length > 0 ? open : "none")}."
                );
            }
            await Task.Delay(50, cancellation).ConfigureAwait(false);
        }
    }

    public async Task<ActionResult> ChooseFileAsync(
        string path,
        string? dialog = null,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    )
    {
        if (!OperatingSystem.IsWindows())
            throw AutomationException.NotSupported("The system's file dialogs can be answered on Windows only.");
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            IntPtr found = NativeDialogs
                .Open()
                .FirstOrDefault(each =>
                    NativeDialogs.IsFileDialog(each)
                    && (dialog is null || NativeDialogs.Title(each).Contains(dialog, StringComparison.Ordinal))
                );
            if (found != IntPtr.Zero)
                return await _ui.RunAsync(Run(() => NativeDialogs.Choose(found, path)), DialogKeys, TitleOf, cancellation)
                    .ConfigureAwait(false);
            if (clock.Elapsed >= Timeout(timeoutMs))
            {
                List<string> open = await _ui.InvokeAsync(() => DialogsNow().Select(each => $"\"{each.Title}\"").ToList(), cancellation)
                    .ConfigureAwait(false);
                throw AutomationException.NotFound(
                    $"No Open, Save or folder dialog{(dialog is null ? "" : $" \"{dialog}\"")} is open; open: {string.Join(", ", open)}."
                );
            }
            await Task.Delay(50, cancellation).ConfigureAwait(false);
        }
    }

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
            bool any = dialogs.Any(dialog => condition.Text is null || dialog.Title.Contains(condition.Text, StringComparison.Ordinal));
            string open = describe ? $"open: {string.Join(", ", dialogs.Select(dialog => dialog.Title))}" : "";
            return condition.State == WaitState.Dialog
                ? (any, dialogs.Count == 0 ? "no dialog is open" : open)
                : (dialogs.Count == 0, open);
        }
        Control? element = Locator.Find(target!);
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
            // The dispatcher reaching idle priority means nothing above it was queued: twice in a row, and nothing the
            // app said it is busy with.
            Task reached = _ui.SettleAsync();
            bool idle =
                await Task.WhenAny(reached, Task.Delay(timeout, cancellation)).ConfigureAwait(false) == reached && !_endpoint.IsBusy;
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
        if (target is null)
            return await _ui.InvokeAsync(() => CaptureWindow(Main, null), cancellation).ConfigureAwait(false);
        return await OnTargetAsync(target, timeoutMs, false, capabilities => CaptureOf(capabilities.Element), cancellation)
            .ConfigureAwait(false);
    }

    public async Task<Picture> PictureAsync(
        string? target = null,
        int smallWidth = 480,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    )
    {
        byte[] png = target is null
            ? await _ui.InvokeAsync(() => CaptureWindow(Main, null), cancellation).ConfigureAwait(false)
            : await OnTargetAsync(target, timeoutMs, false, capabilities => CaptureOf(capabilities.Element), cancellation)
                .ConfigureAwait(false);
        byte[] small = await Task.Run(() => SmallJpeg(png, smallWidth), cancellation).ConfigureAwait(false);
        return new Picture(png, small);
    }

    private byte[] CaptureOf(Control element)
    {
        if (element is Window window)
            return CaptureWindow(window, null);
        Spot spot = Elements.SpotOf(element) ?? throw AutomationException.NotReady($"{Elements.PathOf(element)} is not shown.");
        return spot.Top is Window owner ? CaptureWindow(owner, spot.Rect) : CaptureTop(spot.Top, spot.Rect);
    }

    /// <summary>
    /// A window as drawn, as a PNG, with its open pop-ups over it where they are; cut to <paramref name="part"/> when
    /// given. The pop-ups are laid over it pixel for pixel, where each is on the screen, so that scaling applies once.
    /// </summary>
    private byte[] CaptureWindow(Window window, Rect? part) =>
        _endpoint.Visuals.WithoutLayers(() =>
        {
            double scale = window.RenderScaling;
            using RenderTargetBitmap whole = Render(window, scale);
            List<PopupRoot> popups =
            [
                .. Elements
                    .OpenPopups(window)
                    .Reverse()
                    .Select(popup => popup.Child is { } child ? TopLevel.GetTopLevel(child) : null)
                    .OfType<PopupRoot>()
                    .Distinct(),
            ];
            if (popups.Count == 0 && part is null)
                return Encode(whole);
            using SKBitmap picture = Decode(whole);
            using (SKCanvas canvas = new(picture))
            {
                PixelPoint origin = window.PointToScreen(default);
                foreach (PopupRoot popup in popups)
                {
                    if (DrawnPopup(popup) is not { } drawn)
                        continue;
                    using (drawn.Picture)
                        canvas.DrawBitmap(drawn.Picture, drawn.At.X - origin.X, drawn.At.Y - origin.Y);
                }
            }
            return Png(picture, part, scale);
        });

    private byte[] CaptureTop(TopLevel top, Rect part) =>
        _endpoint.Visuals.WithoutLayers(() =>
        {
            double scale = top.RenderScaling;
            if (top is PopupRoot popup && DrawnPopup(popup) is { } drawn)
            {
                // Cut relative to the pop-up's own content, which is what the picture holds.
                using (drawn.Picture)
                    return Png(drawn.Picture, part, scale);
            }
            using RenderTargetBitmap whole = Render(top, scale);
            using SKBitmap picture = Decode(whole);
            return Png(picture, part, scale);
        });

    /// <summary>
    /// A pop-up's content as on the screen, in its pixels, and where on the screen it is. Drawn into a bitmap, a pop-up
    /// is scaled by the bitmap's DPI more than once at high scaling: it is drawn at 96 DPI, one pixel per unit, and
    /// scaled to the screen's pixels.
    /// </summary>
    private static (SKBitmap Picture, PixelPoint At)? DrawnPopup(PopupRoot popup)
    {
        if (popup.Content is not Visual content || content.Bounds.Width <= 0 || content.Bounds.Height <= 0)
            return null;
        PixelSize size = PixelSize.FromSize(content.Bounds.Size, 1);
        using RenderTargetBitmap layer = new(new PixelSize(Math.Max(1, size.Width), Math.Max(1, size.Height)), new Vector(96, 96));
        layer.Render(content);
        using SKBitmap drawn = Decode(layer);
        PixelSize onScreen = PixelSize.FromSize(content.Bounds.Size, popup.RenderScaling);
        SKBitmap scaled = new(Math.Max(1, onScreen.Width), Math.Max(1, onScreen.Height));
        using (SKCanvas canvas = new(scaled))
        using (SKImage image = SKImage.FromBitmap(drawn))
            canvas.DrawImage(image, new SKRect(0, 0, scaled.Width, scaled.Height), new SKSamplingOptions(SKCubicResampler.Mitchell));
        return (scaled, content.PointToScreen(default));
    }

    /// <summary>A top level drawn at its scaling: one pixel of the bitmap for each of the screen.</summary>
    private static RenderTargetBitmap Render(TopLevel top, double scale)
    {
        PixelSize size = PixelSize.FromSize(top.ClientSize, scale);
        RenderTargetBitmap bitmap = new(
            new PixelSize(Math.Max(1, size.Width), Math.Max(1, size.Height)),
            new Vector(96 * scale, 96 * scale)
        );
        bitmap.Render(top);
        return bitmap;
    }

    private static SKBitmap Decode(RenderTargetBitmap bitmap)
    {
        var size = bitmap.PixelSize;
        var pixels = new SKBitmap(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        try
        {
            using var target = new LockedFramebuffer(pixels.GetPixels(), size, pixels.RowBytes, bitmap.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul, null);
            bitmap.CopyPixels(target);
            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    /// <summary>A PNG of a picture, cut to a part given in device-independent units when one is.</summary>
    private static byte[] Png(SKBitmap picture, Rect? part, double scale)
    {
        if (part is not { } cut)
            return Encoded(picture);
        SKRectI within = SKRectI.Intersect(
            new SKRectI(
                (int)Math.Floor(cut.X * scale),
                (int)Math.Floor(cut.Y * scale),
                (int)Math.Ceiling(cut.Right * scale),
                (int)Math.Ceiling(cut.Bottom * scale)
            ),
            new SKRectI(0, 0, picture.Width, picture.Height)
        );
        if (within.Width <= 0 || within.Height <= 0)
            return Encoded(picture);
        using SKBitmap cropped = new(within.Width, within.Height);
        using (SKCanvas canvas = new(cropped))
            canvas.DrawBitmap(picture, within, new SKRect(0, 0, within.Width, within.Height));
        return Encoded(cropped);
    }

    private static byte[] Encoded(SKBitmap picture)
    {
        using SKData data = picture.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] Encode(RenderTargetBitmap bitmap)
    {
        using MemoryStream png = new();
        bitmap.Save(png, PngBitmapEncoderOptions.Default);
        return png.ToArray();
    }

    /// <summary>A JPEG of a PNG at most <paramref name="width"/> pixels wide.</summary>
    private static byte[] SmallJpeg(byte[] png, int width)
    {
        using SKBitmap source = SKBitmap.Decode(png);
        return Jpeg(source, width).Jpeg;
    }

    public async Task<VideoSurface> CaptureSurfaceAsync(Guid mapping, int capacity, bool external, CancellationToken cancellation = default)
    {
        using SKBitmap picture = await _ui.InvokeAsync(VideoPicture, cancellation).ConfigureAwait(false);
        return SharedVideo.Publish(mapping, capacity, picture.Width, picture.Height, picture.GetPixels(), picture.RowBytes);
    }

    private readonly VideoFrameCache _frames = new();

    public async Task<VideoFrame> VideoFrameAsync(int width = 1280, int quality = 80, long previous = 0, CancellationToken cancellation = default)
    {
        _ = new VideoSettings(width: width, quality: quality);
        using SKBitmap picture = await _ui.InvokeAsync(() => VideoPicture(), cancellation).ConfigureAwait(false);
        return await Task.Run(() => _frames.Send(Jpeg(picture, width, quality), previous), cancellation).ConfigureAwait(false);
    }

    private static SKBitmap VideoPicture()
    {
        List<(SKBitmap Picture, PixelPoint At)> layers = [];
        try
        {
            foreach (Window window in Elements.Windows().Where(w => w.IsVisible).Reverse().OrderBy(w => w.IsActive))
            {
                using RenderTargetBitmap rendered = Render(window, window.RenderScaling);
                PixelPoint at = window.PointToScreen(default);
                layers.Add((Decode(rendered), at));
                foreach (PopupRoot popup in Elements.OpenPopups(window).Reverse()
                    .Select(p => p.Child is { } child ? TopLevel.GetTopLevel(child) : null).OfType<PopupRoot>().Distinct())
                    if (DrawnPopup(popup) is { } drawn)
                        layers.Add(drawn);
            }
            if (layers.Count == 0)
                throw new InvalidOperationException("No visible app windows.");
            int left = layers.Min(l => l.At.X);
            int top = layers.Min(l => l.At.Y);
            int width = layers.Max(l => l.At.X + l.Picture.Width) - left;
            int height = layers.Max(l => l.At.Y + l.Picture.Height) - top;
            if ((long)width * height > 32_000_000)
                throw new InvalidOperationException("The app windows span too large an area to record.");
            SKBitmap picture = new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using SKCanvas canvas = new(picture);
            canvas.Clear(SKColors.Black);
            foreach (var layer in layers)
                canvas.DrawBitmap(layer.Picture, layer.At.X - left, layer.At.Y - top);
            return picture;
        }
        finally
        {
            foreach (var layer in layers)
                layer.Picture.Dispose();
        }
    }

    private static VideoFrame Jpeg(SKBitmap source, int width, int jpegQuality = 80)
    {
        double scale = Math.Min(1.0, Math.Max(16, width) / (double)source.Width);
        SKImageInfo info = new(
            Math.Max(1, (int)(source.Width * scale)),
            Math.Max(1, (int)(source.Height * scale)),
            SKColorType.Rgba8888,
            SKAlphaType.Opaque
        );
        using SKBitmap small = new(info);
        using (SKCanvas canvas = new(small))
        {
            canvas.Clear(SKColors.White);
            using SKImage image = SKImage.FromBitmap(source);
            canvas.DrawImage(image, new SKRect(0, 0, info.Width, info.Height), new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
        using SKData data = small.Encode(SKEncodedImageFormat.Jpeg, jpegQuality);
        return new VideoFrame(info.Width, info.Height, data.ToArray());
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
                IReadOnlyList<Screen> screens = Main.Screens.All;
                Screen on =
                    (screen >= 0 && screen < screens.Count ? screens[screen] : Main.Screens.Primary ?? screens.FirstOrDefault())
                    ?? throw AutomationException.NotSupported("This platform says nothing of its screens.");
                PixelRect area = on.WorkingArea;
                Main.WindowState = global::Avalonia.Controls.WindowState.Normal;
                PixelPoint at = new(area.X + (int)Math.Round(area.Width * left), area.Y + (int)Math.Round(area.Height * top));
                double scale = on.Scaling;
                Size frame = Main.FrameSize ?? Main.ClientSize;
                Main.Position = at;
                Main.Width = Math.Max(1, (area.Width * width / scale) - Math.Max(0, frame.Width - Main.ClientSize.Width));
                Main.Height = Math.Max(1, (area.Height * height / scale) - Math.Max(0, frame.Height - Main.ClientSize.Height));
                Main.UpdateLayout();
                return WindowInfoOf(Main);
            },
            cancellation
        );

    public Task<WindowInfo> SetWindowAsync(int width, int height, Protocol.WindowState state, CancellationToken cancellation = default) =>
        _ui.InvokeAsync(
            () =>
            {
                Main.WindowState = global::Avalonia.Controls.WindowState.Normal;
                if (width > 0 && height > 0)
                {
                    Main.Width = width;
                    Main.Height = height;
                }
                Main.WindowState = state switch
                {
                    Protocol.WindowState.Maximized => global::Avalonia.Controls.WindowState.Maximized,
                    Protocol.WindowState.Minimized => global::Avalonia.Controls.WindowState.Minimized,
                    _ => global::Avalonia.Controls.WindowState.Normal,
                };
                Main.UpdateLayout();
                return WindowInfoOf(Main);
            },
            cancellation
        );

    public Task<WindowInfo> EmulateDpiAsync(int dpi, CancellationToken cancellation = default) =>
        throw AutomationException.NotSupported("Avalonia takes its scale from the system: DPI cannot be emulated.");

    private static WindowInfo WindowInfoOf(Window window)
    {
        double scale = window.RenderScaling;
        Size size = window.FrameSize ?? window.ClientSize;
        return new WindowInfo(
            (int)Math.Round(size.Width * scale),
            (int)Math.Round(size.Height * scale),
            (int)Math.Round(96 * scale),
            window.WindowState switch
            {
                global::Avalonia.Controls.WindowState.Maximized or global::Avalonia.Controls.WindowState.FullScreen => Protocol
                    .WindowState
                    .Maximized,
                global::Avalonia.Controls.WindowState.Minimized => Protocol.WindowState.Minimized,
                _ => Protocol.WindowState.Normal,
            }
        );
    }

    // ---- Diagnostics -----------------------------------------------------------------------------------------------

    public Task<IReadOnlyList<ErrorInfo>> ErrorsAsync(long after = 0, CancellationToken cancellation = default) =>
        Task.FromResult(_endpoint.Errors(after));

    public Task<IReadOnlyList<AppEvent>> EventsAsync(int last = 0, CancellationToken cancellation = default) =>
        Task.FromResult(_endpoint.Events(last));

    /// <summary>
    /// How long a call posted to the UI thread waits. Avalonia has no message queue to count, so the counts of paints,
    /// timers and other messages are -1: not measured.
    /// </summary>
    public async Task<UiLoad> UiLoadAsync(int milliseconds = 5000, CancellationToken cancellation = default)
    {
        List<double> waits = [];
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            long posted = Stopwatch.GetTimestamp();
            TaskCompletionSource<double> ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ui.Post(() => ran.SetResult((Stopwatch.GetTimestamp() - posted) * 1000.0 / Stopwatch.Frequency));
            waits.Add(await ran.Task.ConfigureAwait(false));
            await Task.Delay(10, cancellation).ConfigureAwait(false);
        }
        if (waits.Count == 0)
            waits.Add(0);
        waits.Sort();
        double At(double share) => Math.Round(waits[Math.Min(waits.Count - 1, (int)(share * waits.Count))], 2);
        return new UiLoad(waits.Count, At(0.5), At(0.95), At(0.99), Math.Round(waits[^1], 2), -1, -1, -1);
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
        if (OperatingSystem.IsWindows())
            return Task.Run(() => ProcessStats.Family(largeFrom), cancellation);
        using Process self = Process.GetCurrentProcess();
        ProcessInfo own = new(
            self.Id,
            0,
            self.ProcessName,
            self.WorkingSet64,
            null,
            self.PrivateMemorySize64,
            self.Threads.Count,
            self.HandleCount,
            0,
            0,
            Math.Round(self.TotalProcessorTime.TotalSeconds, 2),
            GC.GetTotalMemory(false),
            GC.GetGCMemoryInfo().TotalCommittedBytes,
            []
        );
        return Task.FromResult<IReadOnlyList<ProcessInfo>>([own]);
    }
}
