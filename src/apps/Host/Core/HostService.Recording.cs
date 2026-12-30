using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Host;

internal sealed partial class HostService
{
    // Private to the authenticated connection (or the reserved run). Never accept an arbitrary path for deletion.
    private readonly Dictionary<string, AppTrack> _tracks = [];
    private bool _tracksClosed;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RecordingQueue> _streams = shared?._streams ?? new();

    internal bool TryStream(string token, out RecordingQueue? queue) => _streams.TryGetValue(token, out queue);

    public Task<string> StartAppStreamAsync(int processId, int port, int fps, int bitrate, int width, int height,
        CancellationToken cancellation = default) =>
        StartRecording(processId, port, fps, bitrate, width, height, true, cancellation);

    public Task<string> StartAppMp4Async(int processId, int port, int fps, int bitrate, int width, int height,
        CancellationToken cancellation = default) =>
        StartRecording(processId, port, fps, bitrate, width, height, false, cancellation);

    private Task<string> StartRecording(
        int processId,
        int port,
        int fps,
        int bitrate,
        int width,
        int height,
        bool stream,
        CancellationToken cancellation
    )
    {
        ValidateCanvas(width, height);
        if (bitrate is < 250000 or > 8000000)
            throw new ArgumentOutOfRangeException(nameof(bitrate));
        if (desktop is not IVideoPlatform { SupportsVideo: true } platform)
            throw new PlatformNotSupportedException("MP4 unavailable.");
        return StartTrack(processId, port, new VideoSettings(fps, width, 90), platform, bitrate, height, stream, cancellation);
    }

    private Task<string> StartTrack(
        int processId,
        int port,
        VideoSettings limits,
        IVideoPlatform platform,
        int bitrate,
        int height,
        bool stream,
        CancellationToken cancellation
    )
    {
        CheckAvailable();
        cancellation.ThrowIfCancellationRequested();
        bool launched;
        lock (_launched)
            launched =
                _launched.Any(app => app.ProcessId == processId && app.Port == port)
                && _processes.TryGetValue(processId, out Process? process)
                && !process.HasExited;
        if (!launched && !EndpointRegistry.Running().Any(app => app.ProcessId == processId && app.Port == port))
            throw new InvalidOperationException("The selected application has no registered endpoint on this Host.");

        string path = stream ? Guid.NewGuid().ToString("N") : Full($"recordings/{Guid.NewGuid():N}.mp4");
        lock (_tracks)
        {
            if (_tracksClosed)
                throw new ObjectDisposedException(nameof(HostService));
            string file = stream ? path : HostPath.ForIO(path);
            RecordingQueue? queue = stream ? new RecordingQueue() : null;
            if (queue == null)
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            else if (!_streams.TryAdd(path, queue))
                throw new IOException("Duplicate recording token.");
            _tracks.Add(path, new AppTrack(file, processId, port, limits, platform, bitrate, height, queue));
        }
        HostLog.Write($"Recording application {processId} on this Host");
        return Task.FromResult(path);
    }

    private static void ValidateCanvas(int width, int height)
    {
        // NV12 uses 2x2 chroma samples.
        if (width is < 160 or > 3840 || height is < 96 or > 3840 || (width | height) % 2 != 0 || width * height > 3840 * 2160)
            throw new ArgumentException("Expected even dimensions up to 3840 by 2160 pixels or equivalent portrait size.");
    }

    public Task<AppRecordingInfo> StopAppRecordingAsync(string path, CancellationToken cancellation = default)
    {
        lock (_tracks)
            return _tracks.TryGetValue(path, out AppTrack? track)
                ? track.StopAsync()
                : throw new ArgumentException("Unknown application recording.");
    }

    public async Task ReleaseAppRecordingAsync(string path, bool retain, CancellationToken cancellation = default)
    {
        AppTrack? track;
        lock (_tracks)
        {
            if (!_tracks.TryGetValue(path, out track))
                return;
        }
        await track.StopAsync().ConfigureAwait(false);
        lock (_tracks)
        {
            if (!_tracks.ContainsKey(path))
                return;
            lock (OpenRecordings)
            {
                if (OpenRecordings.TryGetValue(path, out var cached))
                {
                    cached.Recording.Dispose();
                    OpenRecordings.Remove(path);
                }
            }
            if (!_streams.TryRemove(path, out _) && !retain)
                File.Delete(HostPath.ForIO(path));
            _tracks.Remove(path);
            track.Dispose();
        }
    }

    private void DisposeAppRecordings()
    {
        string[] paths;
        lock (_tracks)
        {
            _tracksClosed = true;
            paths = [.. _tracks.Keys];
        }

        foreach (string path in paths)
        {
            try
            {
                ReleaseAppRecordingAsync(path, false).GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                HostLog.Write($"Could not clean up application recording: {error.Message}");
            }
        }
    }

    private sealed class AppTrack : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task<AppRecordingInfo> _recording;

        internal AppTrack(string path, int processId, int port, VideoSettings limits, IVideoPlatform platform, int bitrate, int height, RecordingQueue? queue = null)
        {
            _recording = Task.Run(async () =>
            {
                try
                {
                    using var video = platform.CreateRecording(path, limits.Fps, bitrate, limits.Width, height, queue);
                    return await RecordAsync(platform, video, processId, port, limits, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    return new AppRecordingInfo(0, 0, 0, 0, e.Message);
                }
                finally
                {
                    queue?.Complete();
                }
            });
        }

        // Capture runs locally even when the driver is remote. The endpoint knows its own hidden windows
        // and popup ownership. No monitor capture or desktop fallback is allowed here.
        private async Task<AppRecordingInfo> RecordAsync(
            IVideoPlatform platform,
            IVideoFile video,
            int processId,
            int port,
            VideoSettings limits,
            CancellationToken stop
        )
        {
            using TcpClient client = new() { NoDelay = true };
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            using CancellationTokenRegistration close = deadline.Token.Register(client.Close);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
            NetworkStream stream = client.GetStream();
            using JsonRpc rpc = new(new HeaderDelimitedMessageHandler(stream, stream, Rpc.Formatter()));
            var ui = Rpc.Proxy<IUiAutomation>(
                rpc,
                new JsonRpcProxyOptions
                {
                    MethodNameTransform = CommonMethodNameTransforms.Prepend(ProtocolInfo.Prefix(ProtocolInfo.UiService)),
                }
            );
            rpc.StartListening();
            await rpc.InvokeWithCancellationAsync(ProtocolInfo.ObserveMethod, null, deadline.Token).ConfigureAwait(false);
            var info = await ui.HelloAsync(deadline.Token).ConfigureAwait(false);
            if (info.ProcessId != processId)
                throw new InvalidOperationException("Application identity changed before capture.");
            var mismatch = ProtocolInfo.CaptureSurfaceRange.Mismatch(info.Protocol, "The application endpoint", "the application endpoint", "the Host");
            if (mismatch != null)
                throw new InvalidOperationException($"Cannot capture application video. {mismatch}");
            deadline.CancelAfter(Timeout.Infinite);
            using var capture = platform.CreateCapture(processId);
            async Task<CapturedFrame> Capture(long previous, CancellationToken token)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var frame = await capture.ReadAsync(ui, previous, deadline.Token).ConfigureAwait(false);
                deadline.CancelAfter(Timeout.Infinite);
                return frame;
            }

            var result = await AppVideo
                .WriteAsync(limits, Capture, () => !rpc.Completion.IsCompleted, stop, video: video)
                .ConfigureAwait(false);
            if (result.Problem is { } problem)
                HostLog.Write($"Application capture for {processId} stopped: {problem}");
            return deadline.IsCancellationRequested && !stop.IsCancellationRequested
                ? result with
                {
                    Problem = "Application capture timed out.",
                }
                : result;
        }

        internal Task<AppRecordingInfo> StopAsync()
        {
            _stop.Cancel();
            return _recording;
        }

        public void Dispose() => _stop.Dispose();
    }
}
