using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Server;

/// <summary>
/// Holds authenticated desktop signaling, pointer updates and input for a Studio connection.
/// </summary>
internal sealed class ScreenView : IAsyncDisposable
{
    private readonly object _lock = new();
    private readonly List<ScreenUpdate> _pending = [];
    private readonly SemaphoreSlim _changed = new(0);
    public Task<string> Offer => _watch!.Offer;

    public Task AnswerAsync(string answer) => _watch!.AnswerAsync(answer);

    private AutomationSession? _session;
    private ScreenWatch? _watch;
    private ScreenControl? _control;

    private ScreenView(string id, string owner, string computer)
    {
        Id = id;
        Owner = owner;
        Computer = computer;
        LastAsked = DateTime.UtcNow;
    }

    /// <summary>Its name.</summary>
    public string Id { get; }

    /// <summary>The connection it belongs to.</summary>
    public string Owner { get; }

    /// <summary>The computer shown.</summary>
    public string Computer { get; }

    /// <summary>When the client last asked for updates.</summary>
    public DateTime LastAsked { get; private set; }

    /// <summary>Connects to the computer's host and starts the picture and the pointer.</summary>
    public static async Task<ScreenView> OpenAsync(
        string id,
        string owner,
        string computer,
        PreparedComputer host,
        ScreenRequest request,
        CancellationToken cancellation
    )
    {
        ScreenView view = new(id, owner, computer);
        try
        {
            view._session = new AutomationSession(
                new SessionOptions
                {
                    Recordings = ScreenRecordings.Never,
                    ScreenshotSteps = false,
                    ShowFrame = false,
                    PauseWhenControlled = false,
                    ObserveOnly = true,
                    ResultsFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unison-server-views"),
                }
            );
            Computer connected = await view
                ._session.ConnectAsync(host.Address, host.Key, cancellation, host.Fingerprint)
                .ConfigureAwait(false);
            view._control = await connected
                .OpenControlAsync(
                    request.Monitor,
                    control =>
                    {
                        control.CursorMoved += cursor => view.Add(new ScreenUpdate(Cursor: cursor), merge: true);
                        control.StateChanged += state => view.Add(new ScreenUpdate(Control: state));
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            view._watch = await connected
                .WatchScreenAsync(
                    request,
                    watch =>
                    {
                        watch.FormatChanged += format => view.Add(new ScreenUpdate(Format: format));
                        watch.WaitingChanged += why => view.Add(new ScreenUpdate(Waiting: why));
                        watch.Ended += why => view.Add(new ScreenUpdate(Ended: why ?? "The view ended."));
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            return view;
        }
        catch
        {
            await view.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void Add(ScreenUpdate update, bool merge = false)
    {
        lock (_lock)
        {
            // Only the pointer's last place matters.
            if (merge)
                _pending.RemoveAll(each => each.Cursor is not null);
            _pending.Add(update);
        }
        _changed.Release();
    }

    /// <summary>What changed since the last call, waiting up to so long.</summary>
    public async Task<IReadOnlyList<ScreenUpdate>> TakeAsync(int waitMs, CancellationToken cancellation)
    {
        LastAsked = DateTime.UtcNow;
        bool any;
        lock (_lock)
            any = _pending.Count > 0;
        if (!any)
            await _changed.WaitAsync(Math.Clamp(waitMs, 0, 10_000), cancellation).ConfigureAwait(false);
        List<ScreenUpdate> taken;
        lock (_lock)
        {
            taken = [.. _pending];
            _pending.Clear();
        }
        // Drain the signals of what was taken, so the next call waits for something new.
        while (_changed.CurrentCount > 0)
            _changed.Wait(0, CancellationToken.None);
        LastAsked = DateTime.UtcNow;
        return taken;
    }

    /// <summary>Asks for another monitor, size or rate.</summary>
    public Task ChangeAsync(ScreenRequest request) => _watch?.RequestAsync(request) ?? Task.CompletedTask;

    /// <summary>Takes control under a name, or gives it back.</summary>
    public Task ControlAsync(bool take, string name) =>
        _control is not { } control ? Task.CompletedTask
        : take ? control.TakeAsync(name)
        : control.ReleaseAsync();

    /// <summary>Whether this view holds control of the computer.</summary>
    public bool InControl => _control?.State.Mine == true;

    /// <summary>Sends input, in order.</summary>
    public void Send(IEnumerable<ScreenInput> inputs)
    {
        if (_control is not { } control)
            return;
        foreach (ScreenInput input in inputs)
            control.Send(input);
    }

    /// <summary>Closes the view; control held is given back as the host's connection ends.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_watch is not null)
            await _watch.DisposeAsync().ConfigureAwait(false);
        if (_control is not null)
            await _control.DisposeAsync().ConfigureAwait(false);
        if (_session is not null)
            await _session.DisposeAsync().ConfigureAwait(false);
        _changed.Dispose();
    }
}
