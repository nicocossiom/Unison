using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>
/// The hosts of the server's computers, reached through the server's relay: TLS and the run's key are between the Studio
/// and each host, so the server only carries the bytes. One session for all of them, only looking: its apps show no
/// frame, and it records nothing.
/// </summary>
public sealed class Desktops(MainViewModel main) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, Computer> _computers = new(StringComparer.OrdinalIgnoreCase);
    private AutomationSession? _session;
    private ServerClient? _client;

    /// <summary>Whether this platform can reach hosts through the relay: not a browser, which has no plain sockets.</summary>
    public static bool Supported => !OperatingSystem.IsBrowser();

    /// <summary>A computer whose host is up, connected through the server; the same one again while it lasts.</summary>
    /// <param name="computer">Name of the computer registered with the server.</param>
    /// <param name="cancellation">Token that cancels the connection attempt.</param>
    /// <returns>The active connection to the requested computer.</returns>
    public async Task<Computer> ConnectAsync(string computer, CancellationToken cancellation = default)
    {
        if (!Supported)
            throw new PlatformNotSupportedException(UiText.ABrowserCannotReachAComputerS);
        ServerClient client = main.Client ?? throw new InvalidOperationException(UiText.NotConnectedLabel);
        await _lock.WaitAsync(cancellation);
        try
        {
            // Another server, or the same one connected again: its relays are new.
            if (_client != client)
            {
                await CloseAsync();
                _client = client;
            }
            if (_computers.TryGetValue(computer, out Computer? known))
                return known;
            LiveComputer live =
                (await client.Server.LiveComputersAsync(cancellation)).FirstOrDefault(each =>
                    string.Equals(each.Computer, computer, StringComparison.OrdinalIgnoreCase)
                ) ?? throw new InvalidOperationException($"{computer}'s host is not up.");
            _session ??= new AutomationSession(
                new SessionOptions
                {
                    Recordings = ScreenRecordings.Never,
                    ScreenshotSteps = false,
                    ShowFrame = false,
                    PauseWhenControlled = false,
                    ObserveOnly = true,
                    ResultsFolder = Path.Combine(Path.GetTempPath(), "unison-studio-desktops"),
                }
            );
            Computer connected = await _session.ConnectThroughAsync(
                live.Computer,
                opening => OpenRelayAsync(client, live.Computer, opening),
                live.Key,
                live.Fingerprint,
                cancellation
            );
            _computers[computer] = connected;
            return connected;
        }
        finally
        {
            _lock.Release();
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("browser")]
    private static Task<(Stream Stream, IDisposable Connection)> OpenRelayAsync(
        ServerClient client,
        string computer,
        CancellationToken cancellation
    ) => client.OpenRelayAsync(computer, cancellation);

    /// <summary>Forgets a computer, so that it is connected anew next time: its host stopped or restarted.</summary>
    /// <param name="computer">Name of the computer registered with the server.</param>
    /// <returns>A task that completes after releasing the cached connection.</returns>
    public async Task ForgetAsync(string computer)
    {
        await _lock.WaitAsync();
        try
        {
            if (_computers.Remove(computer, out Computer? gone))
                await gone.DisposeAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task CloseAsync()
    {
        foreach (Computer computer in _computers.Values)
            await computer.DisposeAsync();
        _computers.Clear();
        if (_session is not null)
            await _session.DisposeAsync();
        _session = null;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync();
        try
        {
            await CloseAsync();
        }
        finally
        {
            _lock.Release();
        }
    }
}
