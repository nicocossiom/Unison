using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.ViewModels;
using Unison.Studio.Localization;

namespace Unison.Studio.Views;

/// <summary>
/// A computer's monitor, streamed live from its host and scaled to fit; with control taken, its mouse and keyboard too.
/// It follows its <see cref="ScreenViewModel"/>: shown large it asks for more frames, and it takes
/// or gives back control as the view model asks.
/// </summary>
public sealed class DesktopView : DesktopSurface
{
    /// <summary>The desktop shown.</summary>
    public static readonly StyledProperty<ScreenViewModel?> ScreenProperty = AvaloniaProperty.Register<DesktopView, ScreenViewModel?>(
        nameof(Screen)
    );

    private readonly HashSet<PhysicalKey> _held = [];
    private ScreenFormat? _format;
    private ScreenCursor? _cursor;
    private IDesktopLink? _link;
    private ScreenViewModel? _model;
    private CancellationTokenSource? _starting;
    private int _redrawQueued;
    private volatile string _waiting = UiText.ConnectingPrompt;

    /// <summary>Makes the view.</summary>
    public DesktopView()
    {
        Focusable = true;
        _resize.Tick += (_, _) =>
        {
            _resize.Stop();
            if (_model is { } model && _link is { } link)
            {
                var request = RequestFor(model);
                if (request != _requested)
                {
                    _requested = request;
                    _ = ChangeAsync(link, request);
                }
            }
        };
    }

    private readonly DispatcherTimer _resize = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private ScreenRequest? _requested;

    private void ScheduleResize()
    {
        _resize.Stop();
        if (_link != null)
            _resize.Start();
    }

    private void ScalingChanged(object? sender, EventArgs args)
    {
        InvalidateArrange();
        ScheduleResize();
    }

    /// <summary>The desktop shown.</summary>
    public ScreenViewModel? Screen
    {
        get => GetValue(ScreenProperty);
        set => SetValue(ScreenProperty, value);
    }

    private bool InControl => _link?.InControl == true;

    private ScreenRequest RequestFor(ScreenViewModel model)
    {
        int fps = InControl ? 30 : model.Large ? 15 : 3;
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        return model.Resolution switch
        {
            "Native" => new(0, 0, fps),
            "720p" => new(0, 1280, fps, 720),
            "1080p" => new(0, 1920, fps, 1080),
            "1440p" => new(0, 2560, fps, 1440),
            "4K" => new(0, 3840, fps, 2160),
            _ => new(
                0,
                Math.Max(320, (int)Math.Ceiling(Bounds.Width * scale)),
                fps,
                Math.Max(192, (int)Math.Ceiling(Bounds.Height * scale)),
                true
            ),
        };
    }

    /// <inheritdoc/>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty && _model?.Resolution == "Auto")
            ScheduleResize();
        if (change.Property == ScreenProperty && IsAttachedToVisualTree())
            _ = RebindAsync();
        else if (change.Property == IsVisibleProperty && IsAttachedToVisualTree())
            _ = SyncStreamAsync();
    }

    private bool IsAttachedToVisualTree() => TopLevel.GetTopLevel(this) is not null;

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (e.RootVisual is TopLevel top)
            top.ScalingChanged += ScalingChanged;
        _ = RebindAsync();
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _resize.Stop();
        if (e.RootVisual is TopLevel top)
            top.ScalingChanged -= ScalingChanged;
        base.OnDetachedFromVisualTree(e);
        DetachModel();
        _ = StopLinkAsync();
    }

    private async Task RebindAsync()
    {
        DetachModel();
        await StopLinkAsync();
        if (Screen is { } model)
        {
            _model = model;
            model.PropertyChanged += OnModelChanged;
        }
        await SyncStreamAsync();
    }

    private void DetachModel()
    {
        if (_model is { } model)
            model.PropertyChanged -= OnModelChanged;
        _model = null;
    }

    private async Task SyncStreamAsync()
    {
        if (!IsAttachedToVisualTree() || !IsVisible || _model is not { Live: true, Watching: true } model)
        {
            await StopLinkAsync();
            return;
        }
        if (_link is not null || _starting is not null)
            return;
        CancellationTokenSource starting = new();
        _starting = starting;
        SetWaiting(UiText.ConnectingPrompt);
        try
        {
            var player =
                RunViewModel.DesktopPlayer
                ?? throw new PlatformNotSupportedException(UiText.RemoteDesktopRequiresWindowsX64StudioWith);
            IDesktopLink link = await model.OpenLinkAsync(_requested = RequestFor(model), starting.Token);
            if (starting.IsCancellationRequested || !ReferenceEquals(_starting, starting))
            {
                await link.DisposeAsync();
                return;
            }
            link.CursorMoved += cursor =>
            {
                if (_link != link)
                    return;
                _cursor = cursor;
                Redraw();
            };
            link.ControlChanged += state =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (_link == link)
                        ShowControl(model, state);
                });
            link.FormatChanged += format =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (_link != link) return;
                    _format = format;
                    Redraw();
                });
            _hostWaiting = false;
            link.Waiting += why =>
            {
                if (_link == link)
                {
                    _hostWaiting = why.Length != 0;
                    SetWaiting(why);
                }
            };
            _link = link;
            link.Start();
            _ = PlayAsync(link, player, _video = new CancellationTokenSource());
            ScheduleResize();
            _starting = null;
        }
#pragma warning disable CA1031 // Shown on the view.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            if (ReferenceEquals(_starting, starting))
                _starting = null;
            if (!starting.IsCancellationRequested)
            {
                SetWaiting(exception.Message);
                await model.ForgetAsync();
            }
        }
    }

    private async Task StopLinkAsync()
    {
        _starting?.Cancel();
        _starting = null;
        if (_model is { } model)
        {
            if (InControl)
                model.WantControl = false;
            model.InControl = false;
        }
        IDesktopLink? link = _link;
        _link = null;
        _video?.Cancel();
        _video = null;
        _held.Clear();
        _cursor = null;
        _format = null;
        ShowPicture(null);
        Redraw();
        if (link is not null)
            await link.DisposeAsync();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ScreenViewModel model)
            return;
        if (e.PropertyName == nameof(ScreenViewModel.Watching))
            _ = SyncStreamAsync();
        else if (e.PropertyName is nameof(ScreenViewModel.Large) or nameof(ScreenViewModel.Resolution))
            ScheduleResize();
        else if (e.PropertyName == nameof(ScreenViewModel.WantControl))
            _ = ControlAsync(model);
    }

    private async Task ChangeAsync(IDesktopLink link, ScreenRequest request)
    {
        try
        {
            await link.RequestAsync(request);
        }
#pragma warning disable CA1031 // Shown on the view.
        catch (Exception)
#pragma warning restore CA1031
        {
            SetWaiting(UiText.Spanish ? "Se ha cerrado la vista del escritorio remoto." : "The computer is no longer shown.");
        }
    }

    /// <summary>Takes control under the person's name, or gives it back, as the view model asks.</summary>
    private async Task ControlAsync(ScreenViewModel model)
    {
        if (_link is not { } link || model.WantControl == link.InControl)
            return;
        try
        {
            if (model.WantControl)
            {
                await link.ControlAsync(true, model.Person);
                Focus();
            }
            else
            {
                ReleaseHeld();
                await link.ControlAsync(false, model.Person);
            }
        }
#pragma warning disable CA1031 // Shown on the view.
        catch (Exception)
#pragma warning restore CA1031
        {
            model.WantControl = false;
            model.ControlText = UiText.Spanish ? "Se ha perdido la conexión con el equipo." : "The computer is no longer reachable.";
        }
    }

    private void ShowControl(ScreenViewModel model, ScreenControlState state)
    {
        model.InControl = state.Mine;
        ScheduleResize();
        if (!state.Mine && model.WantControl && state.Refused is null && state.Holder is null)
            model.WantControl = false;
        if (state.Refused is { } refused)
            model.WantControl = false;
        model.ControlText =
            state.Refused is { } why ? why
            : state.Mine ? UiText.YouHaveControlTheRunWaitsUntil
            : state.Holder is { } holder ? (UiText.Spanish ? $"{holder} tiene el control." : $"{holder} has control.")
            : "";
        Redraw();
    }

    private void SetWaiting(string why)
    {
        _waiting = why;
        Redraw();
    }

    private CancellationTokenSource? _video;
    private volatile bool _hostWaiting;

    private async Task PlayAsync(IDesktopLink link, IRunVideoPlayer player, CancellationTokenSource lifetime)
    {
        var stop = lifetime.Token;
        try
        {
            var offer = await link.Offer.WaitAsync(TimeSpan.FromSeconds(35), stop);
            Avalonia.Rendering.Composition.CompositionDrawingSurface? shownSurface = null;
            PixelSize shownSize = default;
            await Task.Run(
                () =>
                    player.PlayAsync(
                        offer,
                        link.AnswerAsync,
                        async picture =>
                        {
                            // Steady-state GPU frames reuse the attached compositor surface; avoid
                            // a redundant UI-thread round-trip once the view is bound and active.
                            if (picture.Surface != null
                                && ReferenceEquals(picture.Surface, shownSurface)
                                && picture.PixelSize == shownSize
                                && _waiting.Length == 0
                                && link == _link
                                && !stop.IsCancellationRequested)
                                return;
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                if (link != _link || stop.IsCancellationRequested)
                                {
                                    picture.Dispose();
                                    return;
                                }
                                ShowPicture(picture);
                                shownSurface = picture.Surface;
                                shownSize = picture.PixelSize;
                                if (_waiting.Length != 0) SetWaiting("");
                            }, DispatcherPriority.Render);
                        },
                        stop, () => _hostWaiting
                    ),
                stop
            );
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (link == _link)
            {
                SetWaiting(e.Message);
                await StopLinkAsync();
            }
        }
        finally
        {
            if (_video == lifetime)
                _video = null;
            lifetime.Dispose();
        }
    }

    private void Redraw()
    {
        if (Interlocked.Exchange(ref _redrawQueued, 1) == 0)
            Dispatcher.UIThread.Post(
                () =>
                {
                    Volatile.Write(ref _redrawQueued, 0);
                    ShowOverlay(_format, _cursor, InControl, _waiting);
                },
                DispatcherPriority.Render
            );
    }

    // ---- Input --------------------------------------------------------------------------------------------------------

    /// <inheritdoc/>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (InControl && ToMonitor(e.GetPosition(this)) is { } at)
        {
            _link?.Send(new ScreenInput(ScreenInputKind.Move, at.X, at.Y));
            e.Handled = true;
        }
    }

    private static int ButtonOf(PointerUpdateKind kind) =>
        kind switch
        {
            PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => 0,
            PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => 1,
            PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => 2,
            _ => -1,
        };

    /// <inheritdoc/>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!InControl)
            return;
        Focus();
        e.Handled = true;
        int button = ButtonOf(e.GetCurrentPoint(this).Properties.PointerUpdateKind);
        if (button >= 0 && ToMonitor(e.GetPosition(this)) is { } at)
        {
            e.Pointer.Capture(this);
            _link?.Send(new ScreenInput(ScreenInputKind.ButtonDown, at.X, at.Y, button));
        }
    }

    /// <inheritdoc/>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!InControl)
            return;
        e.Handled = true;
        int button = ButtonOf(e.GetCurrentPoint(this).Properties.PointerUpdateKind);
        if (button >= 0)
        {
            (int x, int y) = ToMonitor(e.GetPosition(this)) ?? (0, 0);
            _link?.Send(new ScreenInput(ScreenInputKind.ButtonUp, x, y, button));
            e.Pointer.Capture(null);
        }
    }

    /// <inheritdoc/>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (InControl && ToMonitor(e.GetPosition(this)) is { } at)
        {
            _link?.Send(new ScreenInput(ScreenInputKind.Wheel, at.X, at.Y, (int)(e.Delta.Y * 120)));
            e.Handled = true;
        }
    }

    /// <inheritdoc/>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!InControl)
            return;
        e.Handled = true;
        if (ScanCodes.Of(e.PhysicalKey) is { } code)
        {
            _held.Add(e.PhysicalKey);
            _link?.Send(new ScreenInput(ScreenInputKind.KeyDown, Value: code.Scan, Extended: code.Extended));
        }
    }

    /// <inheritdoc/>
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (!InControl)
            return;
        e.Handled = true;
        if (_held.Remove(e.PhysicalKey) && ScanCodes.Of(e.PhysicalKey) is { } code)
            _link?.Send(new ScreenInput(ScreenInputKind.KeyUp, Value: code.Scan, Extended: code.Extended));
    }

    /// <inheritdoc/>
    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        ReleaseHeld();
    }

    private void ReleaseHeld()
    {
        foreach (PhysicalKey key in _held.ToList())
        {
            if (ScanCodes.Of(key) is { } code)
                _link?.Send(new ScreenInput(ScreenInputKind.KeyUp, Value: code.Scan, Extended: code.Extended));
        }
        _held.Clear();
    }

}

/// <summary>The PC scan codes of the keys of a keyboard.</summary>
internal static class ScanCodes
{
    private static readonly Dictionary<PhysicalKey, (int Scan, bool Extended)> Codes = new()
    {
        [PhysicalKey.Escape] = (0x01, false),
        [PhysicalKey.Digit1] = (0x02, false),
        [PhysicalKey.Digit2] = (0x03, false),
        [PhysicalKey.Digit3] = (0x04, false),
        [PhysicalKey.Digit4] = (0x05, false),
        [PhysicalKey.Digit5] = (0x06, false),
        [PhysicalKey.Digit6] = (0x07, false),
        [PhysicalKey.Digit7] = (0x08, false),
        [PhysicalKey.Digit8] = (0x09, false),
        [PhysicalKey.Digit9] = (0x0A, false),
        [PhysicalKey.Digit0] = (0x0B, false),
        [PhysicalKey.Minus] = (0x0C, false),
        [PhysicalKey.Equal] = (0x0D, false),
        [PhysicalKey.Backspace] = (0x0E, false),
        [PhysicalKey.Tab] = (0x0F, false),
        [PhysicalKey.Q] = (0x10, false),
        [PhysicalKey.W] = (0x11, false),
        [PhysicalKey.E] = (0x12, false),
        [PhysicalKey.R] = (0x13, false),
        [PhysicalKey.T] = (0x14, false),
        [PhysicalKey.Y] = (0x15, false),
        [PhysicalKey.U] = (0x16, false),
        [PhysicalKey.I] = (0x17, false),
        [PhysicalKey.O] = (0x18, false),
        [PhysicalKey.P] = (0x19, false),
        [PhysicalKey.BracketLeft] = (0x1A, false),
        [PhysicalKey.BracketRight] = (0x1B, false),
        [PhysicalKey.Enter] = (0x1C, false),
        [PhysicalKey.ControlLeft] = (0x1D, false),
        [PhysicalKey.A] = (0x1E, false),
        [PhysicalKey.S] = (0x1F, false),
        [PhysicalKey.D] = (0x20, false),
        [PhysicalKey.F] = (0x21, false),
        [PhysicalKey.G] = (0x22, false),
        [PhysicalKey.H] = (0x23, false),
        [PhysicalKey.J] = (0x24, false),
        [PhysicalKey.K] = (0x25, false),
        [PhysicalKey.L] = (0x26, false),
        [PhysicalKey.Semicolon] = (0x27, false),
        [PhysicalKey.Quote] = (0x28, false),
        [PhysicalKey.Backquote] = (0x29, false),
        [PhysicalKey.ShiftLeft] = (0x2A, false),
        [PhysicalKey.Backslash] = (0x2B, false),
        [PhysicalKey.Z] = (0x2C, false),
        [PhysicalKey.X] = (0x2D, false),
        [PhysicalKey.C] = (0x2E, false),
        [PhysicalKey.V] = (0x2F, false),
        [PhysicalKey.B] = (0x30, false),
        [PhysicalKey.N] = (0x31, false),
        [PhysicalKey.M] = (0x32, false),
        [PhysicalKey.Comma] = (0x33, false),
        [PhysicalKey.Period] = (0x34, false),
        [PhysicalKey.Slash] = (0x35, false),
        [PhysicalKey.ShiftRight] = (0x36, false),
        [PhysicalKey.AltLeft] = (0x38, false),
        [PhysicalKey.Space] = (0x39, false),
        [PhysicalKey.CapsLock] = (0x3A, false),
        [PhysicalKey.F1] = (0x3B, false),
        [PhysicalKey.F2] = (0x3C, false),
        [PhysicalKey.F3] = (0x3D, false),
        [PhysicalKey.F4] = (0x3E, false),
        [PhysicalKey.F5] = (0x3F, false),
        [PhysicalKey.F6] = (0x40, false),
        [PhysicalKey.F7] = (0x41, false),
        [PhysicalKey.F8] = (0x42, false),
        [PhysicalKey.F9] = (0x43, false),
        [PhysicalKey.F10] = (0x44, false),
        [PhysicalKey.F11] = (0x57, false),
        [PhysicalKey.F12] = (0x58, false),
        [PhysicalKey.IntlBackslash] = (0x56, false),
        [PhysicalKey.ControlRight] = (0x1D, true),
        [PhysicalKey.AltRight] = (0x38, true),
        [PhysicalKey.Insert] = (0x52, true),
        [PhysicalKey.Delete] = (0x53, true),
        [PhysicalKey.Home] = (0x47, true),
        [PhysicalKey.End] = (0x4F, true),
        [PhysicalKey.PageUp] = (0x49, true),
        [PhysicalKey.PageDown] = (0x51, true),
        [PhysicalKey.ArrowUp] = (0x48, true),
        [PhysicalKey.ArrowDown] = (0x50, true),
        [PhysicalKey.ArrowLeft] = (0x4B, true),
        [PhysicalKey.ArrowRight] = (0x4D, true),
        [PhysicalKey.MetaLeft] = (0x5B, true),
        [PhysicalKey.MetaRight] = (0x5C, true),
    };

    public static (int Scan, bool Extended)? Of(PhysicalKey key) => Codes.TryGetValue(key, out (int, bool) code) ? code : null;
}
