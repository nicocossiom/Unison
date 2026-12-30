using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Server;

public sealed partial class AutomationServer
{
    private string VideoFile(string run) => Path.Combine(RunFolder(run), "video.txt");

    private TaskCompletionSource _videoQuality = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed partial class Connection
    {
        public Task SetRunVideoQualityAsync(string run, string profile, CancellationToken cancellation = default)
        {
            string user = Tester;
            var settings = VideoSettings.Parse(profile);
            TaskCompletionSource changed;
            lock (server._lock)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!server._runs.Any(item => item.Id == run && !item.Finished))
                    throw new InvalidOperationException("Run is no longer active.");
                string file = server.VideoFile(run);
                File.WriteAllText(file + ".tmp", settings.ToString());
                File.Move(file + ".tmp", file, true);
                server.Update(run, item => item with { Video = settings.ToString() });
                server.Log($"{user} changed original video quality for {run} to {settings}");
                changed = server._videoQuality;
                server._videoQuality = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            changed.TrySetResult();
            return Task.CompletedTask;
        }

        internal void EndVideos(string? run)
        {
            List<Subscription> removed = [];
            lock (server._lock)
            {
                var pending = server._subscriptions.Where(pair => pair.Value.Owner == this && (run == null || pair.Value.Source.Run == run));
                foreach (var ticket in pending.Select(pair => pair.Key).ToArray())
                    if (server._subscriptions.Remove(ticket, out var sub))
                        removed.Add(sub);
            }
            foreach (var sub in removed)
                sub.ReleaseConnection();
        }
    }

    private sealed record Source(string Run, string Computer, int ProcessId, int Port);
    private readonly Dictionary<Source, Preview> _previews = [];

    // Live views keep only the current group of pictures, shared by every viewer and transcoder.
    private sealed class Preview
    {
        internal readonly CancellationTokenSource Stop = new();
        internal int Viewers;
        internal Task Pump = Task.CompletedTask;
        private readonly List<ScreenFrame> pictures = [];
        private TaskCompletionSource? waiter;
        private int bytes;
        private long sequence;
        private bool ended;

        internal void Publish(ScreenFrame frame, bool key)
        {
            TaskCompletionSource? wakeup = null;
            lock (pictures)
            {
                if (AppendLocked(frame, key))
                {
                    wakeup = waiter;
                    waiter = null;
                }
            }
            wakeup?.TrySetResult();
        }

        internal void Publish(ReadOnlySpan<(ScreenFrame Frame, bool Key)> batch)
        {
            if (batch.IsEmpty)
                return;
            TaskCompletionSource? wakeup = null;
            lock (pictures)
            {
                bool added = false;
                for (int i = 0; i < batch.Length; i++)
                    added |= AppendLocked(batch[i].Frame, batch[i].Key);
                if (added)
                {
                    wakeup = waiter;
                    waiter = null;
                }
            }
            wakeup?.TrySetResult();
        }

        private bool AppendLocked(ScreenFrame frame, bool key)
        {
            if (key)
            {
                pictures.Clear();
                bytes = 0;
            }
            if (!key && pictures.Count == 0)
                return false;
            bytes += frame.AnnexB.Length;
            if (bytes > 16 * 1024 * 1024 || pictures.Count >= 60)
            {
                pictures.Clear();
                bytes = 0;
                return false;
            }
            pictures.Add(frame with { Id = ++sequence });
            return true;
        }

        // Advance sequence without publishing so transcoders reset cleanly across segment rotations.
        internal void Reset()
        {
            lock (pictures)
            {
                pictures.Clear();
                bytes = 0;
                sequence++;
            }
        }

        internal void Complete()
        {
            TaskCompletionSource? wakeup;
            lock (pictures)
            {
                ended = true;
                wakeup = waiter;
                waiter = null;
            }
            wakeup?.TrySetResult();
        }

        internal (IReadOnlyList<ScreenFrame> Frames, Task? Wait) ReadOrWait(long shown)
        {
            lock (pictures)
            {
                int count = pictures.Count;
                if (count > 0 && pictures[count - 1].Id > shown)
                {
                    int first = count - 1;
                    while (first > 0 && pictures[first - 1].Id > shown)
                        first--;
                    int take = count - first;
                    if (take == 1)
                        return ([pictures[first]], null);
                    var result = new ScreenFrame[take];
                    for (int i = 0; i < take; i++)
                        result[i] = pictures[first + i];
                    return (result, null);
                }
                if (ended)
                    return ([], null);
                waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return ([], waiter.Task);
            }
        }
    }

    private async Task PumpPreviewAsync(Subscription view, Preview preview)
    {
        using var outer = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, preview.Stop.Token);
        var stop = outer.Token;
        try
        {
            AutomationSession session;
            Computer computer;
            if (view.TakeConnection() is { } existing)
                (session, computer) = existing;
            else
            {
                session = AppView.Session();
                try
                {
                    computer = await AppView.ReachAsync(session, view.Target, stop).ConfigureAwait(false);
                }
                catch
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            await using (session)
            {
                var host = computer.Host ?? throw new InvalidOperationException("A video Host is required.");
                string path = VideoFile(view.Source.Run);
                VideoSettings Current() => File.Exists(path) ? AppRecording.ReadProfile(path) : new();
                while (!stop.IsCancellationRequested)
                {
                    var profile = Current();
                    var (limit, bitrate) = profile.RecordingTarget();
                    string track = await host.StartAppStreamAsync(view.Source.ProcessId, view.Source.Port,
                        profile.Fps, bitrate, limit.Width, limit.Height, stop).ConfigureAwait(false);
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var receive = new RecordingReceiver(profile.Fps).RunAsync(
                        token => computer.HandshakeAsync("RECORDING " + track, token), null, lifetime.Token, preview.Publish);
                    try
                    {
                        while (!receive.IsCompleted && Current() == profile)
                        {
                            Task qualityChanged;
                            lock (_lock)
                                qualityChanged = _videoQuality.Task;
                            if (Current() != profile)
                                break;
                            using var delay = CancellationTokenSource.CreateLinkedTokenSource(stop);
                            var timer = Task.Delay(500, delay.Token);
                            if (await Task.WhenAny(receive, qualityChanged, timer).ConfigureAwait(false) != timer)
                                delay.Cancel();
                            else
                                stop.ThrowIfCancellationRequested();
                        }
                        if (receive.IsCompleted)
                        {
                            await receive.ConfigureAwait(false);
                            return;
                        }
                    }
                    finally
                    {
                        lifetime.Cancel();
                        await receive.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await host.ReleaseAppRecordingAsync(track, false, timeout.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            view.ReleaseConnection();
            preview.Complete();
        }
    }
}
