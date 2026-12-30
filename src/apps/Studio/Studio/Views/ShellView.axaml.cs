using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>
/// The Studio's frame: title bar, navigation, the area shown, and the palette, help and sign-in over them. Only view
/// work is done here: the window's buttons, focus, and turning key presses into shortcuts for the view model.
/// </summary>
public partial class ShellView : UserControl
{
    private MainViewModel? _model;
    private StorageFilePicker? _picker;

    /// <summary>Makes the view.</summary>
    public ShellView()
    {
        AvaloniaXamlLoader.Load(this);
        WindowDecorationProperties.SetElementRole(
            this.FindControl<Border>("TitleBar")!,
            Avalonia.Input.WindowDecorationsElementRole.TitleBar
        );
        foreach (string name in new[] { "TitleSidebar", "TitleSearch", "TitleFind", "TitleServer", "TitleHelp", "TitleAccount" })
            WindowDecorationProperties.SetElementRole(this.FindControl<Control>(name)!, Avalonia.Input.WindowDecorationsElementRole.User);
        Button minimize = this.FindControl<Button>("MinimizeButton")!;
        Button maximize = this.FindControl<Button>("MaximizeButton")!;
        Button close = this.FindControl<Button>("CloseButton")!;
        WindowDecorationProperties.SetElementRole(minimize, Avalonia.Input.WindowDecorationsElementRole.MinimizeButton);
        WindowDecorationProperties.SetElementRole(maximize, Avalonia.Input.WindowDecorationsElementRole.MaximizeButton);
        WindowDecorationProperties.SetElementRole(close, Avalonia.Input.WindowDecorationsElementRole.CloseButton);
        minimize.Click += (_, _) => Window?.SetCurrentValue(Window.WindowStateProperty, WindowState.Minimized);
        maximize.Click += (_, _) => ToggleMaximized();
        close.Click += (_, _) => Window?.Close();
    }

    private Window? Window => TopLevel.GetTopLevel(this) as Window;

    private void ToggleMaximized()
    {
        if (Window is { } window)
            window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is { } top)
        {
            top.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
            top.AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);
            if (top is WindowBase frame)
                frame.Deactivated += (_, _) => HideModifier();
            _picker = new StorageFilePicker(top);
            if (_model is not null)
                _model.Files = _picker;
        }
        if (Window is { } window)
        {
            window.PropertyChanged += (_, change) =>
            {
                if (change.Property == Window.WindowStateProperty)
                    ShowWindowState(window.WindowState);
            };
            ShowWindowState(window.WindowState);
        }
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        TopLevel.GetTopLevel(this)?.RemoveHandler(KeyDownEvent, OnKey);
        TopLevel.GetTopLevel(this)?.RemoveHandler(KeyUpEvent, OnKeyUp);
        base.OnDetachedFromVisualTree(e);
    }

    private void ShowWindowState(WindowState state)
    {
        if (_model is not null)
            _model.Hidden = state == WindowState.Minimized;
        bool maximized = state == WindowState.Maximized;
        // Segoe Fluent Icons: ChromeRestore and ChromeMaximize.
        this.FindControl<TextBlock>("MaximizeGlyph")!.Text = maximized ? "\uE923" : "\uE922";
        ToolTip.SetTip(this.FindControl<Button>("MaximizeButton")!, maximized ? "Restore" : "Maximize");
    }

    /// <inheritdoc/>
    protected override void OnDataContextChanged(System.EventArgs e)
    {
        if (_model is not null)
            _model.PropertyChanged -= OnModelChanged;
        _model = DataContext as MainViewModel;
        if (_model is not null)
        {
            _model.PropertyChanged += OnModelChanged;
            _model.Files ??= _picker;
        }
        base.OnDataContextChanged(e);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.PaletteOpen) && _model?.PaletteOpen == true)
            Dispatcher.UIThread.Post(() => this.FindControl<TextBox>("PaletteBox")?.Focus(), DispatcherPriority.Input);
        else if (e.PropertyName == nameof(MainViewModel.PhoneSlot))
            _ = Arrive.RunAsync(this.FindControl<ContentControl>("PhoneSlot")!);
        else if (e.PropertyName == nameof(MainViewModel.MoreOpen) && _model?.MoreOpen == true)
        {
            _ = Rise.RunAsync(this.FindControl<Border>("MoreSheet")!);
            _ = FadeIn.RunAsync(this.FindControl<Button>("MoreScrim")!);
        }
    }

    /// <summary>The area that takes the bottom bar's last place comes in: a short rise and fade.</summary>
    private static readonly Animation Arrive = Move(8, TimeSpan.FromMilliseconds(220), fade: true);

    /// <summary>The More sheet rises from the bottom edge.</summary>
    private static readonly Animation Rise = Move(160, TimeSpan.FromMilliseconds(200), fade: false);

    /// <summary>The backdrop behind the More sheet darkens as it rises.</summary>
    private static readonly Animation FadeIn = new()
    {
        Duration = TimeSpan.FromMilliseconds(200),
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0.0) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1.0) } },
        },
    };

    private static Animation Move(double from, TimeSpan duration, bool fade)
    {
        KeyFrame start = new() { Cue = new Cue(0), Setters = { new Setter(TranslateTransform.YProperty, from) } };
        KeyFrame end = new() { Cue = new Cue(1), Setters = { new Setter(TranslateTransform.YProperty, 0.0) } };
        if (fade)
        {
            start.Setters.Add(new Setter(OpacityProperty, 0.0));
            end.Setters.Add(new Setter(OpacityProperty, 1.0));
        }
        return new Animation
        {
            Duration = duration,
            Easing = new CubicEaseOut(),
            Children = { start, end },
        };
    }

    /// <inheritdoc/>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _model?.SetWidth(e.NewSize.Width);
    }

    /// <summary>Whether a key is the shortcuts' modifier: Ctrl, or Cmd on macOS.</summary>
    private static bool IsModifier(Key key) =>
        OperatingSystem.IsMacOS() ? key is Key.LWin or Key.RWin : key is Key.LeftCtrl or Key.RightCtrl;

    /// <summary>How long the modifier is held alone before the sidebar shows its keys.</summary>
    private static readonly TimeSpan HintDelay = TimeSpan.FromSeconds(1);

    private DispatcherTimer? _hintTimer;

    /// <summary>
    /// The modifier pressed alone: its keys show once it has been held a moment, unless text is being typed, where it
    /// starts the box's own shortcuts.
    /// </summary>
    private void ModifierDown(KeyEventArgs e)
    {
        if (_model is null || _model.ModifierHeld || _hintTimer?.IsEnabled == true)
            return;
        if (e.Source is TextBox || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox)
            return;
        _hintTimer ??= new DispatcherTimer(
            HintDelay,
            DispatcherPriority.Input,
            (_, _) =>
            {
                _hintTimer!.Stop();
                if (_model is not null)
                    _model.ModifierHeld = true;
            }
        );
        _hintTimer.Start();
    }

    private void HideModifier()
    {
        _hintTimer?.Stop();
        if (_model is not null)
            _model.ModifierHeld = false;
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (IsModifier(e.Key))
            HideModifier();
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        bool shownBefore = _model?.ModifierHeld == true;
        if (IsModifier(e.Key))
            ModifierDown(e);
        else if (!shownBefore)
            HideModifier(); // A shortcut is being typed: no keys to show.
        // A computer's desktop under control gets every key, shortcuts included.
        if (
            _model is null
            || e.Handled
            || e.Source is DesktopView { Screen.InControl: true }
            || Shortcuts.FromKey(e.Key, e.KeyModifiers) is not { } gesture
        )
            return;
        // Typing in a box keeps its keys, except shortcuts that use a modifier or a function key.
        bool typing = e.Source is TextBox && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift && e.Key is < Key.F1 or > Key.F24;
        if ((!typing || _model.Settings.Recording is not null) && _model.Press(gesture))
            e.Handled = true;
    }
}
