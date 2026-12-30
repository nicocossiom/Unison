using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>
/// Authenticated signaling and input for one monitor. Video flows between WebRTC peers.
/// </summary>
public interface IDesktopLink : IAsyncDisposable
{
    /// <summary>The picture starts anew, at this size.</summary>
    event Action<ScreenFormat>? FormatChanged;

    /// <summary>Negotiates video on this same authenticated view.</summary>
    Task<string> Offer { get; }

    /// <summary>Completes the viewer side of video negotiation.</summary>
    /// <param name="answer">The session description returned by the viewer.</param>
    /// <returns>A task that completes once the answer has been submitted.</returns>
    Task AnswerAsync(string answer);

    /// <summary>Starts receiving desktop events for the negotiated view.</summary>
    void Start();

    /// <summary>The pointer moved.</summary>
    event Action<ScreenCursor>? CursorMoved;

    /// <summary>Who controls the computer changed, or taking it was refused.</summary>
    event Action<ScreenControlState>? ControlChanged;

    /// <summary>Why there is no picture now; an empty text when there is again.</summary>
    event Action<string>? Waiting;

    /// <summary>Whether this link holds control.</summary>
    bool InControl { get; }

    /// <summary>Asks for another monitor, size or rate.</summary>
    /// <param name="request">The desired display, size and frame rate.</param>
    /// <returns>A task representing the change request.</returns>
    Task RequestAsync(ScreenRequest request);

    /// <summary>Takes control under a name, or gives it back.</summary>
    /// <param name="take">True to acquire control, false to release it.</param>
    /// <param name="name">Name identifying the operator on a direct connection.</param>
    /// <returns>A task representing the control request. The control event reports its outcome.</returns>
    Task ControlAsync(bool take, string name);

    /// <summary>Sends an input event, in order.</summary>
    /// <param name="input">Keyboard or pointer event to forward to the Host.</param>
    void Send(ScreenInput input);
}

/// <summary>Straight from the computer's host, through the server's relay: TLS end to end between the Studio and the host.</summary>
internal sealed class RelayLink : IDesktopLink
{
    private ScreenWatch? _watch;
    private ScreenControl? _control;

    public event Action<ScreenFormat>? FormatChanged;
    public Task<string> Offer => _watch!.Offer;

    /// <inheritdoc/>
    public Task AnswerAsync(string answer) => _watch!.AnswerAsync(answer);

    public void Start() { }

    public event Action<ScreenCursor>? CursorMoved;
    public event Action<ScreenControlState>? ControlChanged;
    public event Action<string>? Waiting;

    public bool InControl => _control?.State.Mine == true;

    /// <summary>Opens a desktop link for a single viewer.</summary>
    /// <param name="computer">Connected Host providing the desktop.</param>
    /// <param name="request">Monitor, resolution and frame rate requested by the viewer.</param>
    /// <param name="cancellation">Token that cancels the connection attempt.</param>
    /// <returns>The direct desktop link through the authenticated relay.</returns>
    public static async Task<RelayLink> OpenAsync(Computer computer, ScreenRequest request, CancellationToken cancellation)
    {
        RelayLink link = new();
        try
        {
            link._control = await computer.OpenControlAsync(
                request.Monitor,
                control =>
                {
                    control.CursorMoved += cursor => link.CursorMoved?.Invoke(cursor);
                    control.StateChanged += state => link.ControlChanged?.Invoke(state);
                },
                cancellation
            );
            link._watch = await computer.WatchScreenAsync(
                request,
                watch =>
                {
                    watch.FormatChanged += format => link.FormatChanged?.Invoke(format);
                    watch.WaitingChanged += why => link.Waiting?.Invoke(why);
                    watch.Ended += why =>
                    {
                        if (why is not null)
                            link.Waiting?.Invoke((UiText.Spanish ? "Se ha interrumpido la vista del escritorio remoto: " : "The computer is no longer shown: ") + why);
                    };
                },
                cancellation
            );
            return link;
        }
        catch
        {
            await link.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc/>
    public Task RequestAsync(ScreenRequest request) => _watch?.RequestAsync(request) ?? Task.CompletedTask;

    /// <inheritdoc/>
    public Task ControlAsync(bool take, string name) =>
        _control is not { } control ? Task.CompletedTask
        : take ? control.TakeAsync(name)
        : control.ReleaseAsync();

    /// <inheritdoc/>
    public void Send(ScreenInput input) => _control?.Send(input);

    public async ValueTask DisposeAsync()
    {
        if (_watch is not null)
            await _watch.DisposeAsync();
        if (_control is not null)
            await _control.DisposeAsync();
    }
}

/// <summary>
/// The Server holds the Host connections for this Studio viewer and checks input permissions.
/// </summary>
internal sealed class ServerLink : IDesktopLink
{
    private readonly ServerClient _client;
    private readonly string _view;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<ScreenInput> _input = [];
    private readonly SemaphoreSlim _inputWaiting = new(0);
    private Task _polling = Task.CompletedTask;
    private Task _sending = Task.CompletedTask;

    private ServerLink(ServerClient client, string view)
    {
        _client = client;
        _view = view;
    }

    public event Action<ScreenFormat>? FormatChanged;
    public Task<string> Offer => _client.Server.DesktopOfferAsync(_view, _stop.Token);

    /// <inheritdoc/>
    public Task AnswerAsync(string answer) => _client.Server.AnswerDesktopAsync(_view, answer, _stop.Token);

    public void Start() => _polling = Task.Run(PollAsync);

    public event Action<ScreenCursor>? CursorMoved;
    public event Action<ScreenControlState>? ControlChanged;
    public event Action<string>? Waiting;

    public bool InControl { get; private set; }

    /// <summary>Opens a desktop link for a single viewer.</summary>
    /// <param name="client">Authenticated client for the selected server.</param>
    /// <param name="computer">Name of the computer registered with the server.</param>
    /// <param name="request">Monitor, resolution and frame rate requested by the viewer.</param>
    /// <param name="cancellation">Token that cancels the connection attempt.</param>
    /// <returns>The server-managed desktop link.</returns>
    public static async Task<ServerLink> OpenAsync(
        ServerClient client,
        string computer,
        ScreenRequest request,
        CancellationToken cancellation
    )
    {
        string view = await client.Server.OpenScreenAsync(computer, request, cancellation);
        ServerLink link = new(client, view);
        link._sending = Task.Run(link.SendQueuedAsync);
        return link;
    }

    private async Task PollAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                foreach (ScreenUpdate update in await _client.Server.ScreenUpdatesAsync(_view, 2000, _stop.Token))
                {
                    if (update.Format is { } format)
                        FormatChanged?.Invoke(format);
                    if (update.Cursor is { } cursor)
                        CursorMoved?.Invoke(cursor);
                    if (update.Control is { } control)
                    {
                        InControl = control.Mine;
                        ControlChanged?.Invoke(control);
                    }
                    if (update.Waiting is { } why)
                        Waiting?.Invoke(why);
                    if (update.Ended is { } ended)
                    {
                        Waiting?.Invoke((UiText.Spanish ? "Se ha interrumpido la vista del escritorio remoto: " : "The computer is no longer shown: ") + ended);
                        return;
                    }
                }
            }
        }
#pragma warning disable CA1031 // The view ends, saying why.
        catch (Exception exception) when (!_stop.IsCancellationRequested)
#pragma warning restore CA1031
        {
            Waiting?.Invoke((UiText.Spanish ? "Se ha interrumpido la vista del escritorio remoto: " : "The computer is no longer shown: ") + exception.Message);
        }
        catch (OperationCanceledException)
        {
            // Closed from here.
        }
    }

    /// <inheritdoc/>
    public Task RequestAsync(ScreenRequest request) => _client.Server.ChangeScreenAsync(_view, request);

    /// <inheritdoc/>
    public Task ControlAsync(bool take, string name) => _client.Server.ControlScreenAsync(_view, take);

    /// <inheritdoc/>
    public void Send(ScreenInput input)
    {
        lock (_input)
        {
            // Only the pointer's last place matters among moves not yet sent.
            if (input.Kind == ScreenInputKind.Move && _input.Count > 0 && _input[^1].Kind == ScreenInputKind.Move)
                _input[^1] = input;
            else
                _input.Add(input);
        }
        _inputWaiting.Release();
    }

    private async Task SendQueuedAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await _inputWaiting.WaitAsync(_stop.Token);
                List<ScreenInput> batch;
                lock (_input)
                {
                    batch = [.. _input];
                    _input.Clear();
                }
                if (batch.Count > 0)
                    await _client.Server.SendScreenInputAsync(_view, batch, _stop.Token);
            }
        }
#pragma warning disable CA1031 // Input stops with the view.
        catch (Exception)
#pragma warning restore CA1031
        {
            // The view or the connection ended.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await Task.WhenAll(_polling, _sending);
            await _client.Server.CloseScreenAsync(_view);
        }
#pragma warning disable CA1031 // Closing is best effort: the server closes forgotten views itself.
        catch (Exception)
#pragma warning restore CA1031
        {
            // The connection ended.
        }
        _stop.Dispose();
    }
}
