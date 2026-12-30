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
/// An app of a computer that the server passes on to a client: its controls to inspect, what is done in it to record as
/// test steps. It holds a Driver session attached to the app's endpoint, through the computer's host or, on the server's
/// own computer, directly; it reads the app and listens, and acts in it only when a tester calls it.
/// </summary>
internal sealed class AppView : IAsyncDisposable
{
    private readonly AutomationSession _session;
    private readonly AutomatedApp _app;
    private readonly object _lock = new();
    private readonly List<string> _recorded = [];

    private AppView(string id, string owner, string computer, AutomationSession session, AutomatedApp app)
    {
        Id = id;
        Owner = owner;
        Computer = computer;
        _session = session;
        _app = app;
        _app.Happened += (_, happened) =>
        {
            if (happened.Kind == "recorded")
                lock (_lock)
                    _recorded.Add(happened.Text);
        };
    }

    /// <summary>Its name, for the client's calls.</summary>
    public string Id { get; }

    /// <summary>The connection of the client that opened it.</summary>
    public string Owner { get; }

    /// <summary>The computer the app runs on.</summary>
    public string Computer { get; }

    /// <summary>When its client last used it.</summary>
    public DateTime LastUsed { get; private set; } = DateTime.UtcNow;

    /// <summary>Whether what is done in the app is being recorded.</summary>
    public bool Recording { get; private set; }

    /// <summary>The app attached.</summary>
    public AutomatedApp App
    {
        get
        {
            LastUsed = DateTime.UtcNow;
            return _app;
        }
    }

    /// <summary>
    /// A session for the server's own work on a computer: it shows nothing and records nothing, and the apps it starts
    /// write their console nowhere, so that they can outlive it.
    /// </summary>
    public static AutomationSession Session() =>
        new(
            new SessionOptions
            {
                ObserveOnly = true,
                KeepAppOutput = false,
                Recordings = ScreenRecordings.Never,
                ScreenshotSteps = false,
                ShowFrame = false,
                PauseWhenControlled = false,
            }
        );

    /// <summary>The computer, reached through its host or, being the server's own, directly.</summary>
    public static async Task<Computer> ReachAsync(AutomationSession session, PreparedComputer? host, CancellationToken cancellation) =>
        host is null
            ? session.ThisComputer
            : await session.ConnectAsync(host.Address, host.Key, cancellation, host.Fingerprint).ConfigureAwait(false);

    /// <summary>Attaches to the app whose endpoint listens on a port of the computer.</summary>
    public static async Task<AppView> OpenAsync(
        string id,
        string owner,
        string computer,
        PreparedComputer? host,
        int port,
        CancellationToken cancellation
    )
    {
        AutomationSession session = Session();
        try
        {
            Computer reached = await ReachAsync(session, host, cancellation).ConfigureAwait(false);
            AutomatedApp app = await reached.AttachAsync(port, null, cancellation).ConfigureAwait(false);
            return new AppView(id, owner, computer, session, app);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Starts recording what is done in the app; the lines of code come as it goes.</summary>
    public async Task StartRecordingAsync(CancellationToken cancellation)
    {
        lock (_lock)
            _recorded.Clear();
        await App.Raw.StartRecordingAsync(cancellation).ConfigureAwait(false);
        Recording = true;
    }

    /// <summary>The lines recorded after the first <paramref name="after"/>.</summary>
    public IReadOnlyList<string> RecordedAfter(int after)
    {
        LastUsed = DateTime.UtcNow;
        lock (_lock)
            return [.. _recorded.Skip(Math.Max(0, after))];
    }

    /// <summary>Stops recording: the actions, and a test method that repeats them.</summary>
    public async Task<RecordedTestCode> StopRecordingAsync(string name, CancellationToken cancellation)
    {
        IReadOnlyList<RecordedAction> actions = await App.Raw.StopRecordingAsync(cancellation).ConfigureAwait(false);
        Recording = false;
        return new RecordedTestCode(RecordedTest.ToCode(name, actions, _app.Name), actions);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Recording)
        {
            try
            {
                await _app.Raw.StopRecordingAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The app may be gone; the recording ends with it.
            }
        }
        await _app.DisposeAsync().ConfigureAwait(false);
        await _session.DisposeAsync().ConfigureAwait(false);
    }
}
