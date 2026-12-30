using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Server;

/// <summary>
/// Reads moments of the screen recordings of runs for clients, so that they never fetch a whole recording: from the run's
/// files once a recording was brought there, else from the host of the computer that is writing it while the run uses
/// it. Times go in and out on the clock of the run's events; each computer's own clock is set right with the offset its
/// recording's entry gives. Recordings and hosts opened stay open for a minute after their last use.
/// </summary>
public sealed class RunRecordings : IAsyncDisposable
{
    private static readonly TimeSpan KeptOpen = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private readonly Dictionary<string, (ScreenRecording Recording, DateTime Used)> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PreparedComputer, (AutomationSession Session, Computer Computer, DateTime Used)> _hosts = [];

    /// <summary>
    /// What to paint to show a moment of a recording, after the moment shown, both in UTC ticks of the run's clock.
    /// </summary>
    /// <param name="entryPath">
    /// The recording's entry (<see cref="RecordingEntry"/>) in the run's files, or a recording file (<c>.mp4</c>) there,
    /// read as it is, on its own clock.
    /// </param>
    /// <param name="run">The run.</param>
    /// <param name="hostsOf">The hosts of a run's computers up now, by the computers' names.</param>
    /// <param name="shownTicks">The moment shown, 0 for none.</param>
    /// <param name="ticks">The moment to show.</param>
    /// <param name="cancellation">Stops waiting.</param>
    /// <param name="runFolder">
    /// The run's folder: a recording left on a computer whose files are in it is read from there once its host is gone.
    /// </param>
    public async Task<ScreenMoment> MomentAsync(
        string entryPath,
        string run,
        Func<string, IReadOnlyList<(string Name, PreparedComputer Host)>> hostsOf,
        long shownTicks,
        long ticks,
        CancellationToken cancellation,
        string? runFolder = null
    )
    {
        await SweepAsync().ConfigureAwait(false);
        if (IsVideo(entryPath))
            return Local(entryPath).Since(shownTicks, ticks);
        RecordingEntry entry =
            JsonSerializer.Deserialize(File.ReadAllText(entryPath), ServerJson.Default.RecordingEntry)
            ?? throw new InvalidDataException("The recording's entry is empty.");
        long offset = (long)Math.Round(entry.ClockOffsetMs * TimeSpan.TicksPerMillisecond);
        long shown = shownTicks > 0 ? shownTicks + offset : 0;
        long at = ticks == long.MaxValue ? long.MaxValue : ticks + offset;
        ScreenMoment moment;
        if (entry.LocalFile is { } local)
            moment = Local(LocalTrack(entryPath, local)).Since(shown, at);
        else if (InFolder(runFolder, entry.RemotePath) && File.Exists(entry.RemotePath))
            moment = Local(entry.RemotePath).Since(shown, at);
        else
            moment = await RemoteAsync(entry, hostsOf(run), shown, at, cancellation).ConfigureAwait(false);
        return new ScreenMoment(
            moment.Format,
            [.. moment.Frames.Select(frame => frame with { UtcTicks = frame.UtcTicks - offset })],
            moment.FirstTicks == 0 ? 0 : moment.FirstTicks - offset,
            moment.LastTicks == 0 ? 0 : moment.LastTicks - offset
        );
    }

    internal static bool IsVideo(string path) => path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    internal static string LocalTrack(string entryPath, string local)
    {
        if (local.IndexOfAny(['/', '\\', ':']) >= 0 || !IsVideo(local))
            throw new InvalidDataException("Invalid local recording name.");
        return Path.Combine(Path.GetDirectoryName(entryPath)!, local);
    }

    internal static string RemoteTrack(RecordingEntry entry)
    {
        string name = Path.GetFileName(entry.RemotePath.Replace('\\', '/'));
        if (
            !IsVideo(name)
            || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _)
        )
            throw new InvalidDataException("Invalid Host recording name.");
        return "recordings/" + name;
    }

    private static bool InFolder(string? folder, string path)
    {
        if (folder is null || !Path.IsPathRooted(path))
            return false;
        string within = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path)
            .StartsWith(within, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    internal ScreenRecording Local(string path)
    {
        ScreenRecording recording = OpenLocal(path);
        recording.Refresh();
        return recording;
    }

    internal ScreenRecording OpenLocal(string path)
    {
        lock (_lock)
        {
            ScreenRecording recording = _files.TryGetValue(path, out (ScreenRecording Recording, DateTime Used) open)
                ? open.Recording
                : new ScreenRecording(path);
            _files[path] = (recording, DateTime.UtcNow);
            return recording;
        }
    }

    /// <summary>
    /// Asks the host of the computer writing the recording: the one of the run's computers named as the entry says, else
    /// each of them in turn, since a computer's own name may not be the one the run gave it.
    /// </summary>
    private async Task<ScreenMoment> RemoteAsync(
        RecordingEntry entry,
        IReadOnlyList<(string Name, PreparedComputer Host)> hosts,
        long shown,
        long ticks,
        CancellationToken cancellation
    )
    {
        if (hosts.Count == 0)
            throw new InvalidOperationException(
                $"The recording of {entry.Computer} stayed on that computer, which is no longer available. Check the lab Host configuration."
            );
        Exception? last = null;
        foreach (
            (string _, PreparedComputer host) in hosts.OrderBy(each =>
                string.Equals(each.Name, entry.Computer, StringComparison.OrdinalIgnoreCase) ? 0 : 1
            )
        )
        {
            if (entry.HostFingerprint is { Length: > 0 } pin && !pin.Equals(host.Fingerprint, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                Computer computer = await HostAsync(host, cancellation).ConfigureAwait(false);
                return await computer.RecordingMomentAsync(RemoteTrack(entry), shown, ticks, cancellation).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is RemoteInvocationException or ConnectionLostException or IOException)
            {
                last = exception;
                await ForgetAsync(host).ConfigureAwait(false);
            }
        }
        throw new InvalidOperationException(
            $"The recording of {entry.Computer} could not be read: {last?.Message ?? "No matching Host certificate."}",
            last
        );
    }

    /// <summary>Closes the recordings and hosts unused for a while.</summary>
    private async Task SweepAsync()
    {
        List<AutomationSession> unused = [];
        lock (_lock)
        {
            foreach (string path in _files.Where(each => DateTime.UtcNow - each.Value.Used > KeptOpen).Select(each => each.Key).ToList())
            {
                _files[path].Recording.Dispose();
                _files.Remove(path);
            }
            foreach (
                PreparedComputer host in _hosts
                    .Where(each => DateTime.UtcNow - each.Value.Used > KeptOpen)
                    .Select(each => each.Key)
                    .ToList()
            )
            {
                unused.Add(_hosts[host].Session);
                _hosts.Remove(host);
            }
        }
        foreach (AutomationSession session in unused)
            await session.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<Computer> HostAsync(PreparedComputer host, CancellationToken cancellation)
    {
        lock (_lock)
        {
            if (_hosts.TryGetValue(host, out (AutomationSession Session, Computer Computer, DateTime Used) open))
            {
                _hosts[host] = (open.Session, open.Computer, DateTime.UtcNow);
                return open.Computer;
            }
        }
        AutomationSession made = new(
            new SessionOptions
            {
                Recordings = ScreenRecordings.Never,
                ScreenshotSteps = false,
                TreeSteps = false,
                ShowFrame = false,
                PauseWhenControlled = false,
                ObserveOnly = true,
                ResultsFolder = Path.Combine(Path.GetTempPath(), "unison-server-recordings"),
            }
        );
        Computer connected;
        try
        {
            connected = await made.ConnectAsync(host.Address, host.Key, cancellation, host.Fingerprint).ConfigureAwait(false);
        }
        catch
        {
            await made.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        lock (_lock)
        {
            if (!_hosts.TryGetValue(host, out var existing))
            {
                _hosts.Add(host, (made, connected, DateTime.UtcNow));
                return connected;
            }
            connected = existing.Computer;
            _hosts[host] = (existing.Session, connected, DateTime.UtcNow);
        }
        await made.DisposeAsync().ConfigureAwait(false);
        return connected;
    }

    private async Task ForgetAsync(PreparedComputer host)
    {
        AutomationSession? gone = null;
        lock (_lock)
        {
            if (_hosts.Remove(host, out (AutomationSession Session, Computer Computer, DateTime Used) open))
                gone = open.Session;
        }
        if (gone is not null)
            await gone.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        List<AutomationSession> sessions;
        lock (_lock)
        {
            foreach ((ScreenRecording recording, DateTime _) in _files.Values)
                recording.Dispose();
            _files.Clear();
            sessions = [.. _hosts.Values.Select(each => each.Session)];
            _hosts.Clear();
        }
        foreach (AutomationSession session in sessions)
            await session.DisposeAsync().ConfigureAwait(false);
    }
}
