using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;

namespace Unison.Server;

public sealed partial class AutomationServer
{
    private sealed class PreparedHost(AutomationSession session, Computer computer)
    {
        private AutomationSession? _session = session;
        private Computer? _computer = computer;

        internal (AutomationSession Session, Computer Computer)? Take()
        {
            var s = Interlocked.Exchange(ref _session, null);
            var c = Interlocked.Exchange(ref _computer, null);
            return s != null && c != null ? (s, c) : null;
        }

        internal void DisposeAsyncInBackground()
        {
            if (Take() is { } pair)
                _ = DisposeQuietlyAsync(pair.Session);
        }

        private static async Task DisposeQuietlyAsync(AutomationSession session)
        {
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }
    }

    private sealed record Subscription(
        Connection Owner,
        Source Source,
        PreparedComputer Target,
        bool Recording,
        int Height,
        DateTime Until,
        PreparedHost? Connected = null
    )
    {
        internal (AutomationSession Session, Computer Computer)? TakeConnection() => Connected?.Take();
        internal void ReleaseConnection() => Connected?.DisposeAsyncInBackground();
    }

    private readonly Dictionary<string, Subscription> _subscriptions = [];

    private sealed partial class Connection
    {
        public Task PrewarmPreviewAsync(string run, CancellationToken cancellation = default)
        {
            _ = User;
            cancellation.ThrowIfCancellationRequested();
            lock (server._lock)
            {
                if (!server._orders.ContainsKey(run) || !server._live.Values.Any(live => live.Run == run))
                    return Task.CompletedTask;
            }
            server._worker.Prewarm();
            return Task.CompletedTask;
        }

        public Task<string?> OpenRecordedVideoAsync(string run, string computer, int processId, int port,
            CancellationToken cancellation = default) =>
            OpenPreviewAsync(run, computer, processId, port, 0, cancellation);

        public async Task<string?> OpenPreviewAsync(string run, string computer, int processId, int port, int height,
            CancellationToken cancellation = default)
        {
            _ = User;
            if (height is not (-1 or 0 or 480 or 720))
                throw new ArgumentOutOfRangeException(nameof(height));
            if (height != 0 && server._worker.Capacity == 0)
                throw new InvalidOperationException("Reduced video is unavailable on this Server. Choose Original.");
            PreparedComputer target;
            bool recorded;
            lock (server._lock)
            {
                target = server._live.TryGetValue(computer, out var current) && current.Run == run
                    ? current.Computer
                    : throw new InvalidOperationException("Computer is no longer in this run.");
                if (!server._orders.TryGetValue(run, out var order))
                    throw new InvalidOperationException("Run is no longer active.");
                recorded = order.Recordings != ScreenRecordings.Never;
            }
            var source = new Source(run, computer.ToUpperInvariant(), processId, port);
            if (processId <= 0 || port <= 0)
                return null;
            PreparedHost? connected = null;
            if (!recorded)
            {
                var session = AppView.Session();
                try
                {
                    var reached = await AppView.ReachAsync(session, target, cancellation).ConfigureAwait(false);
                    var apps = await reached.AppsAsync(null, cancellation).ConfigureAwait(false);
                    if (!apps.Any(app => app.Launched && app.ProcessId == processId && app.Port == port))
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                        return null;
                    }
                    connected = new PreparedHost(session, reached);
                }
                catch
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            else if (server.FindTrack(source, target, cancellation) == null)
                return null;
            string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var subscription = new Subscription(this, source, target, recorded, height, DateTime.UtcNow.AddSeconds(15), connected);
            lock (server._lock)
            {
                var tickets = server._subscriptions;
                foreach (var id in tickets.Where(t => t.Value.Until <= DateTime.UtcNow).Select(t => t.Key).ToArray())
                {
                    if (tickets.Remove(id, out var expired))
                        expired.ReleaseConnection();
                }
                // Each unclaimed live ticket holds a TLS session. Bound this per client,
                // including concurrent requests that finished authentication together.
                if (tickets.Values.Count(t => t.Owner == this) >= 8)
                {
                    subscription.ReleaseConnection();
                    return null;
                }
                tickets.Add(ticket, subscription);
            }
            if (connected != null)
            {
                _ = Task.Delay(TimeSpan.FromSeconds(16), server._stop.Token).ContinueWith(_ =>
                {
                    Subscription? stale = null;
                    lock (server._lock)
                    {
                        if (server._subscriptions.TryGetValue(ticket, out var current) && ReferenceEquals(current, subscription))
                        {
                            server._subscriptions.Remove(ticket);
                            stale = current;
                        }
                    }
                    stale?.ReleaseConnection();
                }, TaskScheduler.Default);
            }
            return ticket;
        }
    }

    private static RecordingEntry? ReadEntry(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return file.Length > 65536 ? null : JsonSerializer.Deserialize(file, ServerJson.Default.RecordingEntry);
    }

    private sealed record Track(string Entry, string Path);

    private Track? FindTrack(Source source, PreparedComputer target, CancellationToken cancellation)
    {
        string results = Path.Combine(RunFolder(source.Run), "results");
        if (string.IsNullOrEmpty(target.Fingerprint) || !Directory.Exists(results))
            return null;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string file in Directory.EnumerateFiles(results, "*.json", options))
        {
            cancellation.ThrowIfCancellationRequested();
            if (Path.GetFileName(Path.GetDirectoryName(file)) != "recordings")
                continue;
            try
            {
                var entry = ReadEntry(file);
                if (entry?.LocalFile is not string local || entry.ProcessId != source.ProcessId || entry.EndpointPort != source.Port ||
                    !target.Fingerprint.Equals(entry.HostFingerprint, StringComparison.OrdinalIgnoreCase))
                    continue;
                string path = RunRecordings.LocalTrack(file, local);
                if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    continue;
                return new Track(file, path);
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
                // A recording may be finalized or removed during discovery.
            }
        }
        return null;
    }

    private bool Active(Subscription view)
    {
        lock (_lock)
            return _clients.Contains(view.Owner) && _live.TryGetValue(view.Source.Computer, out var live)
                && live.Run == view.Source.Run && live.Computer == view.Target;
    }

    private bool LiveComputer(Source source, PreparedComputer target)
    {
        lock (_lock)
            return _live.TryGetValue(source.Computer, out var live)
                && live.Run == source.Run && live.Computer == target;
    }

    private static async Task WaitOrTimeoutAsync(Task signal, int timeoutMs, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (signal.IsCompleted)
            return;
        using var delay = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var timer = Task.Delay(timeoutMs, delay.Token);
        if (await Task.WhenAny(signal, timer).ConfigureAwait(false) == signal)
            delay.Cancel();
        else
            stop.ThrowIfCancellationRequested();
    }

    private async Task ServeRecordedVideoAsync(WebSocket socket, CancellationToken handshake)
    {
        byte[] ticket = new byte[48];
        var message = await socket.ReceiveAsync(ticket.AsMemory(), handshake).ConfigureAwait(false);
        if (!message.EndOfMessage || message.Count != ticket.Length || message.MessageType != WebSocketMessageType.Binary)
            return;
        Subscription? view;
        lock (_lock)
            if (!_subscriptions.Remove(Encoding.ASCII.GetString(ticket), out view))
                return;
        if (view.Until <= DateTime.UtcNow || !Active(view))
        {
            view.ReleaseConnection();
            return;
        }
        Preview preview;
        bool releaseExtra = false;
        lock (_lock)
        {
            if (!_previews.TryGetValue(view.Source, out preview!))
            {
                _previews.Add(view.Source, preview = new Preview());
                preview.Pump = Task.Run(() => view.Recording
                    ? PumpRecordedAsync(view, preview)
                    : PumpPreviewAsync(view, preview));
            }
            else
                releaseExtra = true;
            preview.Viewers++;
        }
        if (releaseExtra)
            view.ReleaseConnection();
        try
        {
            var adaptive = view.Height == -1 ? new PreviewQuality() : null;
            while (true)
            {
                var current = adaptive == null ? view : view with { Height = adaptive.Height };
                bool change = current.Height == 0
                    ? await SendVideoAsync(socket, current, preview, adaptive).ConfigureAwait(false)
                    : await ServeReducedAsync(socket, current, preview, adaptive).ConfigureAwait(false);
                if (!change) break;
            }
        }
        finally
        {
            bool last;
            lock (_lock)
            {
                last = --preview.Viewers == 0;
                if (last)
                    _previews.Remove(view.Source);
            }
            if (last)
            {
                preview.Stop.Cancel();
                await preview.Pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                preview.Stop.Dispose();
            }
        }
    }

    private async Task<bool> SendVideoAsync(WebSocket socket, Subscription view, Preview preview, PreviewQuality? adaptive)
    {
        long shown = 0;
        long heartbeat = Environment.TickCount64 + 1000;
        byte[] countBuf = new byte[4];
        byte[] ack = new byte[1];
        using var timeout = new CancellationTokenSource();
        using var stopReg = _stop.Token.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), timeout);
        while (Active(view))
        {
            var (batch, wait) = preview.ReadOrWait(shown);
            if (batch.Count == 0)
            {
                if (wait == null)
                {
                    await preview.Pump.ConfigureAwait(false);
                    break;
                }
                long remaining = heartbeat - Environment.TickCount64;
                if (remaining > 0)
                {
                    await WaitOrTimeoutAsync(wait, (int)Math.Min(remaining, 250), _stop.Token).ConfigureAwait(false);
                    continue;
                }
            }
            heartbeat = Environment.TickCount64 + 1000;
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            long sent = Environment.TickCount64;
            BinaryPrimitives.WriteInt32LittleEndian(countBuf, batch.Count);
            await socket.SendAsync(countBuf, WebSocketMessageType.Binary, true, token).ConfigureAwait(false);
            for (int i = 0; i < batch.Count; i++)
            {
                var frame = batch[i];
                int total = 16 + frame.AnnexB.Length;
                byte[] packet = ArrayPool<byte>.Shared.Rent(total);
                try
                {
                    BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(0, 8), frame.Id);
                    BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(8, 8), frame.UtcTicks);
                    Buffer.BlockCopy(frame.AnnexB, 0, packet, 16, frame.AnnexB.Length);
                    await socket.SendAsync(packet.AsMemory(0, total), WebSocketMessageType.Binary, true, token).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(packet);
                }
                shown = frame.Id;
            }
            var message = await socket.ReceiveAsync(ack.AsMemory(), token).ConfigureAwait(false);
            timeout.CancelAfter(Timeout.Infinite);
            if (!message.EndOfMessage || message.MessageType != WebSocketMessageType.Binary || message.Count != 1 || ack[0] != 1)
                return false;
            if (batch.Count > 0 && adaptive?.Observe(Environment.TickCount64 - sent, sent) == true)
                return true;
        }
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Recording ended", _stop.Token).ConfigureAwait(false);
        return false;
    }

    private sealed class RecordedWatcher : IDisposable
    {
        private readonly object _sync = new();
        private readonly FileSystemWatcher? _fsw;
        private EventWaitHandle? _event;
        private RegisteredWaitHandle? _registration;
        private TaskCompletionSource? _waiter;
        private long _version;
        private long _metaVersion;
        private volatile bool _signaled;

        internal RecordedWatcher(string resultsFolder)
        {
            if (!Directory.Exists(resultsFolder))
                return;
            try
            {
                var fsw = new FileSystemWatcher(resultsFolder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
                };
                fsw.Created += OnFile;
                fsw.Changed += OnFile;
                fsw.Deleted += OnFile;
                fsw.Renamed += OnRenamed;
                fsw.Error += (_, _) => Notify(meta: true);
                fsw.EnableRaisingEvents = true;
                _fsw = fsw;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Fall back to bounded checks when OS file watching is unavailable.
            }
        }

        internal bool HasFileWatcher => _fsw != null;
        internal bool Signaled => _signaled;

        internal (long Version, long Meta) Snapshot()
        {
            lock (_sync)
                return (_version, _metaVersion);
        }

        internal void AttachTrack(string path)
        {
            DetachTrack();
            var handle = RecordingSignal.TryOpen(path);
            if (handle == null)
                return;
            _event = handle;
            _registration = ThreadPool.RegisterWaitForSingleObject(
                handle,
                static (state, _) => ((RecordedWatcher)state!).OnKernelSignal(),
                this,
                Timeout.Infinite,
                executeOnlyOnce: false
            );
        }

        internal void DetachTrack()
        {
            if (_registration != null)
            {
                using var done = new ManualResetEvent(false);
                if (_registration.Unregister(done))
                    done.WaitOne(1000);
                _registration = null;
            }
            _event?.Dispose();
            _event = null;
            _signaled = false;
        }

        private void OnKernelSignal()
        {
            _signaled = true;
            Notify(meta: false);
        }

        private static bool IsRelevant(string? name, out bool isMeta)
        {
            if (name == null)
            {
                isMeta = true;
                return true;
            }
            if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                isMeta = true;
                return true;
            }
            isMeta = false;
            return name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
        }

        private void OnFile(object sender, FileSystemEventArgs e)
        {
            if (IsRelevant(e.Name, out bool isMeta))
                Notify(isMeta);
        }

        private void OnRenamed(object sender, RenamedEventArgs e)
        {
            bool relevant = IsRelevant(e.Name, out bool metaNew);
            if (IsRelevant(e.OldName, out bool metaOld))
            {
                relevant = true;
                metaNew |= metaOld;
            }
            if (relevant)
                Notify(metaNew);
        }

        private void Notify(bool meta)
        {
            TaskCompletionSource? pending;
            lock (_sync)
            {
                _version++;
                if (meta)
                    _metaVersion++;
                pending = _waiter;
                _waiter = null;
            }
            pending?.TrySetResult();
        }

        internal Task WaitAsync(long seenVersion, int timeoutMs, CancellationToken stop)
        {
            Task wait;
            lock (_sync)
            {
                if (_version != seenVersion)
                    return Task.CompletedTask;
                _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _waiter.Task;
            }
            return WaitOrTimeoutAsync(wait, timeoutMs, stop);
        }

        public void Dispose()
        {
            _fsw?.Dispose();
            DetachTrack();
        }
    }

    private async Task PumpRecordedAsync(Subscription view, Preview preview)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, preview.Stop.Token);
        var stop = lifetime.Token;
        string results = Path.Combine(RunFolder(view.Source.Run), "results");
        using var watcher = new RecordedWatcher(results);
        ScreenRecording? reader = null;
        void Detach()
        {
            reader?.Dispose();
            reader = null;
            watcher.DetachTrack();
        }
        try
        {
            Track? track = null;
            bool hadTrack = false;
            long shown = 0, check = 0, missing = 0, lastMeta = -1;
            while (!stop.IsCancellationRequested && LiveComputer(view.Source, view.Target))
            {
                var (version, meta) = watcher.Snapshot();
                bool published = false;
                if (track != null)
                {
                    try
                    {
                        // The shared pump owns one index for the current segment. A
                        // live-only Server may never touch the timeline cache.
                        reader ??= new ScreenRecording(track.Path);
                        var frames = reader.LiveFramesAfter(shown);
                        if (frames.Length > 0)
                        {
                            preview.Publish(frames);
                            shown = frames[^1].Frame.Id;
                            published = true;
                        }
                    }
                    catch (IOException)
                    {
                        track = null;
                        Detach();
                    }
                }
                if (track == null || meta != lastMeta || Environment.TickCount64 >= check)
                {
                    lastMeta = meta;
                    check = Environment.TickCount64 + (watcher.HasFileWatcher ? 500 : 150);
                    if (track != null)
                    {
                        try
                        {
                            var entry = ReadEntry(track.Entry);
                            if (entry?.ProcessId != view.Source.ProcessId || !File.Exists(track.Path))
                            {
                                track = null;
                                Detach();
                            }
                        }
                        catch (Exception e) when (e is IOException or JsonException)
                        {
                            track = null;
                            Detach();
                        }
                    }
                    if (track == null)
                    {
                        track = FindTrack(view.Source, view.Target, stop);
                        if (track != null)
                        {
                            if (hadTrack)
                                preview.Reset();
                            hadTrack = true;
                            shown = 0;
                            missing = 0;
                            watcher.AttachTrack(track.Path);
                            continue;
                        }
                        if (missing == 0)
                            missing = Environment.TickCount64 + 5000;
                        else if (Environment.TickCount64 >= missing)
                            return;
                    }
                }
                if (published)
                    continue;
                int fallback = track == null ? 50 : watcher.Signaled ? 150 : 25;
                await watcher.WaitAsync(version, fallback, stop).ConfigureAwait(false);
            }
        }
        finally
        {
            reader?.Dispose();
            preview.Complete();
        }
    }

    private readonly VideoWorker _worker;
    private readonly Dictionary<(Source, int), Preview> _reduced = [];

    private async Task<bool> ServeReducedAsync(WebSocket socket, Subscription view, Preview original, PreviewQuality? adaptive)
    {
        var key = (view.Source, view.Height);
        Preview output;
        lock (_lock)
        {
            if (!_reduced.TryGetValue(key, out output!))
            {
                _reduced.Add(key, output = new Preview());
                output.Pump = Task.Run(() => TranscodeAsync(view, original, output));
            }
            output.Viewers++;
        }
        try
        {
            return await SendVideoAsync(socket, view, output, adaptive).ConfigureAwait(false);
        }
        catch (Exception) when (output.Pump.IsFaulted)
        {
            if (adaptive != null && socket.State == WebSocketState.Open)
            {
                adaptive.Disable();
                return true;
            }
            await socket.CloseOutputAsync(WebSocketCloseStatus.InternalServerError,
                "Reduced video unavailable. Choose Original.", _stop.Token).ConfigureAwait(false);
            return false;
        }
        finally
        {
            bool last;
            lock (_lock)
            {
                last = --output.Viewers == 0;
                if (last)
                    _reduced.Remove(key);
            }
            if (last)
            {
                output.Stop.Cancel();
                await output.Pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                output.Stop.Dispose();
            }
        }
    }

    private async Task TranscodeAsync(Subscription view, Preview original, Preview output)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, output.Stop.Token);
        var stop = lifetime.Token;
        try
        {
            await using var encoder = await _worker.OpenAsync(view.Height, stop).ConfigureAwait(false);
            long shown = 0;
            while (!stop.IsCancellationRequested)
            {
                var (frames, wait) = original.ReadOrWait(shown);
                if (frames.Count == 0)
                {
                    if (wait == null)
                    {
                        await original.Pump.ConfigureAwait(false);
                        return;
                    }
                    await wait.WaitAsync(stop).ConfigureAwait(false);
                    continue;
                }
                for (int i = 0; i < frames.Count; i++)
                {
                    var frame = frames[i];
                    bool discontinuous = shown == 0 || frame.Id != shown + 1;
                    var (data, key) = await encoder.EncodeAsync(frame.AnnexB, discontinuous, stop)
                        .ConfigureAwait(false);
                    output.Publish(frame with { AnnexB = data }, key);
                    shown = frame.Id;
                }
            }
        }
        catch (Exception error) when (!stop.IsCancellationRequested)
        {
            Log($"Reduced video for {view.Source.Run} stopped: {error.Message}");
            throw;
        }
        finally
        {
            output.Complete();
        }
    }
}
