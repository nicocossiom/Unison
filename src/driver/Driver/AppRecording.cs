using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>A session track. The runner writes directly into the results unless Host retention is explicit.</summary>
internal sealed class AppRecording
{
    private readonly AutomationSession _session;
    private readonly AutomatedApp _app;
    private string _name;
    private readonly System.Collections.Generic.List<(string Entry, string Video)> _parts = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly IAutomationHost _host;
    private readonly Task<AppRecordingInfo> _running;
    private string? _remote;
    private bool _created;
    private bool _entryActive;
    private readonly bool _keepOnHost;

    public AppRecording(AutomationSession session, AutomatedApp app, string name)
    {
        _session = session;
        _app = app;
        _name = name;
        _host = app.Computer.Host!;
        _keepOnHost = session.Options.RetainOn(app.Computer);
        _running = RecordAsync();
    }

    private string Folder => Path.Combine(_session.ResultsFolder, "recordings");
    private string Video => Path.Combine(Folder, _name + ".mp4");
    private string Entry => Path.Combine(Folder, _name + ".json");

    public void Stop(AutomatedApp app)
    {
        if (ReferenceEquals(app, _app))
            _stop.Cancel();
    }

    private void Publish(AppRecordingInfo info, bool local)
    {
        RecordingEntry entry = new(
            _app.Computer.Name,
            _keepOnHost ? _remote ?? "" : "",
            local ? Path.GetFileName(Video) : null,
            info.Bytes,
            info.Frames,
            _remote is null ? 0 : _app.Computer.ClockOffset.TotalMilliseconds,
            info.Problem
        )
        {
            HostFingerprint = _app.Computer.Fingerprint,
            ProcessId = info.Frames == 0 ? _app.ProcessId : 0,
            EndpointPort = info.Frames == 0 ? _app.Port : 0,
            DurationSeconds = info.DurationSeconds,
            PixelBytes = info.PixelBytes,
        };
        File.WriteAllText(Entry + ".tmp", JsonSerializer.Serialize(entry, DriverJson.Default.RecordingEntry));
        File.Move(Entry + ".tmp", Entry, true);
        _entryActive = true;
    }

    internal static VideoSettings ReadProfile(string path)
    {
        // Allow the Server to atomically replace the control file while we read it.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return VideoSettings.Parse(reader.ReadLine());
    }

    private async Task<AppRecordingInfo> RecordAsync()
    {
        var options = _session.Options;
        var limits = options.Video;
        string original = _name;
        int part = 1;
        var stopping = Task.Delay(Timeout.Infinite, _stop.Token);
        VideoSettings Current()
        {
            if (options.VideoFile is not string path)
                return limits;
            try { return ReadProfile(path); }
            catch (Exception e) when (e is IOException or ArgumentException) { return limits; }
        }

        while (true)
        {
            limits = Current();
            using var rotate = new CancellationTokenSource();
            var recording = RecordOnHostAsync(_host, limits, rotate.Token);
            if (_keepOnHost || options.VideoFile == null)
                return await recording.ConfigureAwait(false);
            while (!recording.IsCompleted && !_stop.IsCancellationRequested && Current() == limits)
                await Task.WhenAny(recording, stopping, Task.Delay(150)).ConfigureAwait(false);
            if (recording.IsCompleted || _stop.IsCancellationRequested)
                return await recording.ConfigureAwait(false);
            rotate.Cancel();
            var info = await recording.ConfigureAwait(false);
            if (info.Problem != null || _stop.IsCancellationRequested)
                return info;

            // Each MP4 has its own decoder configuration and absolute start time.
            if (info.Frames > 0)
            {
                Publish(info, true);
                _parts.Add((Entry, Video));
            }
            else
            {
                File.Delete(Entry);
                File.Delete(Video);
            }
            // The committed part now belongs to _parts. A failed release must
            // only retry Host cleanup, never remove the published segment.
            _created = false;
            _entryActive = false;
            await Limit.RunAsync(token => _host.ReleaseAppRecordingAsync(_remote!, false, token),
                options.TeardownTimeout).ConfigureAwait(false);
            _remote = null;
            _name = $"{original}-part{++part:D3}";
        }
    }

    private async Task<AppRecordingInfo> RecordOnHostAsync(IAutomationHost host, VideoSettings limits, CancellationToken rotate)
    {
        Directory.CreateDirectory(Folder);
        var (limit, bitrate) = limits.RecordingTarget();
        _remote = await Limit
            .RunAsync(
                token => _keepOnHost
                    ? host.StartAppMp4Async(_app.ProcessId, _app.Port, limits.Fps, bitrate, limit.Width, limit.Height, token)
                    : host.StartAppStreamAsync(_app.ProcessId, _app.Port, limits.Fps, bitrate, limit.Width, limit.Height, token),
                _session.Options.TeardownTimeout
            )
            .ConfigureAwait(false);
        using var drain = new CancellationTokenSource();
        var receiver = new RecordingReceiver(limits.Fps);
        using var file = _keepOnHost ? null : new FileStream(Video, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        using var signal = file == null ? null : RecordingSignal.TryOpen(Video);
        _created = file != null;
        Task? transfer = file == null ? null : receiver.RunAsync(
            token => _app.Computer.HandshakeAsync("RECORDING " + _remote, token), file, drain.Token,
            onFrame: signal == null ? null : () => RecordingSignal.TrySet(signal));
        try
        {
            Publish(new AppRecordingInfo(0, 0, 0, 0, null), local: _created);
            using var end = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, rotate);
            var stopping = Task.Delay(Timeout.Infinite, end.Token);
            await Task.WhenAny(stopping, transfer ?? stopping).ConfigureAwait(false);
            var info = await Limit
                .RunAsync(token => host.StopAppRecordingAsync(_remote, token), _session.Options.TeardownTimeout)
                .ConfigureAwait(false);
            if (transfer == null)
                return info;
            drain.CancelAfter(_session.Options.TransferTimeout);
            await transfer.ConfigureAwait(false);
            if (receiver.Frames != info.Frames)
                throw new IOException("Incomplete Host recording.");
            return info with { Bytes = receiver.Bytes };
        }
        finally
        {
            drain.Cancel();
            if (transfer != null)
                await transfer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public async Task FinishAsync(bool keep)
    {
        bool published = false;
        bool retain = false;
        try
        {
            _stop.Cancel();
            AppRecordingInfo info = await _running.ConfigureAwait(false);
            if (info.Problem is not null)
                _session.Note($"Video of {_app.Name} stopped: {info.Problem}");
            if (keep && info.Frames > 0)
            {
                retain = _keepOnHost;
                Publish(info, local: !retain);
                published = true;
            }
        }
        catch (Exception error)
        {
            _session.Note($"Could not finalize video of {_app.Name}: {error.Message}");
        }
        finally
        {
            _stop.Dispose();
            if (!keep)
                foreach (var part in _parts)
                {
                    try { File.Delete(part.Entry); File.Delete(part.Video); }
                    catch (IOException e) { _session.Note($"Could not remove video segment: {e.Message}"); }
                }
            try
            {
                if (!published && (_created || _entryActive))
                {
                    if (_entryActive)
                        File.Delete(Entry);
                    if (_created)
                        File.Delete(Video);
                }
                if (_remote is not null)
                    await Limit
                        .RunAsync(token => _host!.ReleaseAppRecordingAsync(_remote, retain, token), _session.Options.TeardownTimeout)
                        .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _session.Note($"Could not clean up video of {_app.Name}: {error.Message}");
            }
        }
    }
}
