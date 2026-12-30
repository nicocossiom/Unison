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
using Unison.Server;
using Xunit;

namespace Unison.Tests;

/// <summary>What a run's timeline shows of each step: the recorded screens, read a moment at a time, and the choice of which recordings a run keeps.</summary>
[Trait("Speed", "Fast")]
public sealed class TimelineTests
{
    private static readonly ScreenFormat Format = new(0, 64, 48, 64, 48, 1);

    /// <summary>A recording of two key points, ten seconds apart, each with two frames.</summary>
    private static async Task<string> RecordingAsync(string folder)
    {
        string path = Path.Combine(folder, "pc.mp4");
        await File.WriteAllBytesAsync(path, Fragments(4));
        return path;
    }

    private static byte[] Fragments(int count)
    {
        using MemoryStream stream = new();
        var writer = new Unison.Machine.FragmentedMp4(stream, 64, 48, 10);
        for (int i = 0; i < count; i++)
            writer.Append(i % 2 == 0 ? [0, 0, 1, 103, 66, 1, 30, 0, 0, 1, 104, 1, 0, 0, 1, 101, 1] : [0, 0, 1, 65, 1], i * 100, 100);
        writer.Extend((count - 1) * 100 + 10);
        return stream.ToArray();
    }

    [Fact]
    public void Shared_preview_waits_for_complete_fragments_and_resumes_at_the_latest_keyframe()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            var data = Fragments(4);
            file.Write(data.AsSpan(0, data.Length - 1));
            file.Flush();
            using var reader = new ScreenRecording(path);
            var first = Assert.Single(reader.LiveFramesAfter(0));
            Assert.True(first.Key);
            Assert.Equal(3, first.Frame.Id);
            Assert.Empty(reader.LiveFramesAfter(3));
            file.WriteByte(data[^1]);
            file.Flush();
            var next = Assert.Single(reader.LiveFramesAfter(3));
            Assert.False(next.Key);
            Assert.Equal(4, next.Frame.Id);
            Assert.Empty(reader.LiveFramesAfter(4));
            Assert.Equal(new long[] { 3, 4 }, reader.LiveFramesAfter(1).Select(item => item.Frame.Id));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Live_reader_retries_an_unfinished_mp4_header()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            var data = Fragments(4);
            file.Write(new byte[4]);
            file.Write(data.AsSpan(4, 20));
            file.Flush();
            using var reader = new ScreenRecording(path);
            Assert.Empty(reader.LiveAfter(0));
            file.Position = 0;
            file.Write(data);
            file.Flush();
            reader.Refresh();
            Assert.Equal(4, reader.Count);
            Assert.NotEmpty(reader.LiveAfter(0));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Recording_reconnect_resumes_in_the_middle_of_a_batch_without_duplicating_frames()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new RecordingQueue();
        byte[] key = [0, 0, 1, 103, 66, 1, 30, 0, 0, 1, 104, 1, 0, 0, 1, 101, 1];
        queue.Append(key, 0, 100, 64, 48);
        queue.Append([0, 0, 1, 65, 1], 100, 100, 64, 48);
        queue.Complete(110);
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int attempts = 0;
        async Task<(Stream, IDisposable)> Connect(CancellationToken token)
        {
            var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint, token);
            return (client.GetStream(), client);
        }
        async Task Serve()
        {
            using (var first = await listener.AcceptTcpClientAsync(limit.Token))
            {
                var socket = first.GetStream();
                await socket.ReadExactlyAsync(new byte[8], limit.Token);
                // Send the first frame and only two bytes of the second.
                using var output = new BinaryWriter(socket);
                output.Write(2);
                output.Write(key.Length);
                output.Write(0L);
                output.Write(100L);
                output.Write(64);
                output.Write(48);
                output.Write(key);
                output.Write(5);
                output.Write(100L);
                output.Write(100L);
                output.Write(64);
                output.Write(48);
                output.Write((short)0);
                attempts++;
            }
            using var second = await listener.AcceptTcpClientAsync(limit.Token);
            await queue.SendAsync(second.GetStream(), limit.Token);
            attempts++;
        }
        using var file = new MemoryStream();
        var receiver = new RecordingReceiver(10);
        await Task.WhenAll(Serve(), receiver.RunAsync(Connect, file, limit.Token));
        Assert.Equal(2, attempts);
        Assert.Equal(2, receiver.Frames);
        Assert.Equal(Fragments(2), file.ToArray());
    }

    [Fact]
    public void Recording_backlog_is_bounded_even_for_tiny_frames()
    {
        var queue = new RecordingQueue();
        for (int i = 0; i < 4096; i++)
            queue.Append([1], i, 100, 64, 48);
        Assert.Throws<IOException>(() => queue.Append([1], 4096, 100, 64, 48));
        Assert.Equal(4096, queue.Bytes);
    }

    [Fact]
    public async Task Live_viewer_rejoins_at_latest_keyframe_and_advances_by_frame_id()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var recording = new ScreenRecording(await RecordingAsync(folder.FullName));
            Assert.Equal(new long[] { 3, 4 }, recording.LiveAfter(0).Select(frame => frame.Id));
            Assert.Equal(new long[] { 3, 4 }, recording.LiveAfter(1).Select(frame => frame.Id));
            Assert.Equal(4, Assert.Single(recording.LiveAfter(3)).Id);
            Assert.Empty(recording.LiveAfter(4));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private static IEnumerable<long> Ticks(ScreenMoment moment) => moment.Frames.Select(frame => frame.UtcTicks);

    [Fact]
    public async Task A_recording_sends_only_what_the_moment_asked_needs()
    {
        string folder = Directory.CreateTempSubdirectory("unison-recording-").FullName;
        try
        {
            using ScreenRecording recording = new(await RecordingAsync(folder));
            Assert.Equal(4, recording.Count);

            // Nothing shown: from the key point before the moment.
            ScreenMoment first = recording.Since(0, 250);
            Assert.Equal(Format, first.Format);
            Assert.Equal([100, 200], Ticks(first));
            Assert.Equal((100, 410), (first.FirstTicks, first.LastTicks));

            // Going on within a key point: only the frames between, no format.
            ScreenMoment on = recording.Since(150, 250);
            Assert.Null(on.Format);
            Assert.Equal([200], Ticks(on));
            Assert.Empty(recording.Since(200, 250).Frames);

            // Past a key point: the picture starts anew there.
            ScreenMoment next = recording.Since(250, 350);
            Assert.Equal(Format, next.Format);
            Assert.Equal([300], Ticks(next));
            Assert.Equal([400], Ticks(recording.Since(350, 450)));

            // Back in time: from the key point before, as if nothing were shown.
            ScreenMoment back = recording.Since(450, 150);
            Assert.Equal(Format, back.Format);
            Assert.Equal([100], Ticks(back));

            // Before the recording began: nothing to paint.
            ScreenMoment before = recording.Since(0, 50);
            Assert.Null(before.Format);
            Assert.Empty(before.Frames);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Rejected_recording_token_ends_the_receiver_immediately()
    {
        int attempts = 0;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<AutomationFailedException>(() => new RecordingReceiver(10).RunAsync(_ =>
        {
            attempts++;
            throw new AutomationFailedException(ErrorCodes.NotReady, "Recording no longer exists.");
        }, null, limit.Token));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void Interrupted_run_discards_only_its_unfinished_recording()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            AutomationServer.WriteConfig(root.FullName, new ServerConfig(0, null, Local: true));
            string run = Path.Combine(root.FullName, "runs", "example");
            string folder = Directory.CreateDirectory(Path.Combine(run, "results", "sample", "recordings")).FullName;
            File.WriteAllText(Path.Combine(run, "run-state.json"), JsonSerializer.Serialize(
                new Client.ServerRun("example", "test", "", "me", "Running", DateTimeOffset.UtcNow), Rpc.JsonOptions()));
            var active = new RecordingEntry("pc", "", "part.mp4", 0, 0, 0, null) { ProcessId = 42, EndpointPort = 1234 };
            File.WriteAllText(Path.Combine(folder, "part.json"), JsonSerializer.Serialize(active, Rpc.JsonOptions()));
            File.WriteAllBytes(Path.Combine(folder, "part.mp4"), [1, 2]);
            var complete = new RecordingEntry("pc", "", "app.mp4", 3, 1, 0, null);
            File.WriteAllText(Path.Combine(folder, "app.json"), JsonSerializer.Serialize(complete, Rpc.JsonOptions()));
            File.WriteAllBytes(Path.Combine(folder, "app.mp4"), [1, 2, 3]);
            using AutomationServer server = new(root.FullName);
            Assert.False(File.Exists(Path.Combine(folder, "part.json")));
            Assert.False(File.Exists(Path.Combine(folder, "part.mp4")));
            Assert.True(File.Exists(Path.Combine(folder, "app.json")));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(folder, "app.mp4")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Local_recording_resolves_without_copy_and_binary_download_is_exact()
    {
        string root = Directory.CreateTempSubdirectory("unison-local-track-").FullName;
        try
        {
            AutomationServer.WriteConfig(root, new ServerConfig(0, null, Local: true));
            string run = Path.Combine(root, "runs", "example");
            string folder = Directory.CreateDirectory(Path.Combine(run, "recordings")).FullName;
            File.WriteAllText(
                Path.Combine(run, "run-state.json"),
                JsonSerializer.Serialize(
                    new Client.ServerRun("example", "test", "", "me", "Failed", DateTimeOffset.UtcNow),
                    Rpc.JsonOptions()
                )
            );
            byte[] data = new byte[2 * 1024 * 1024 + 17];
            new Random(12).NextBytes(data);
            string video = Path.Combine(folder, "app.mp4");
            File.WriteAllBytes(video, data);
            const string track = "recordings/app.json";
            var entry = new RecordingEntry("pc", "", "app.mp4", data.Length, 2, 0, null);
            File.WriteAllText(Path.Combine(run, track), JsonSerializer.Serialize(entry, Rpc.JsonOptions()));
            using AutomationServer server = new(root);
            using var client = await Client.ServerClient.ConnectAsync($"127.0.0.1:{server.Port}", fingerprint: server.Fingerprint);
            Assert.Equal(video, await client.Server.LocalRecordingAsync("example", track));
            using MemoryStream download = new();
            await client.DownloadRecordingAsync("example", track, download);
            Assert.Equal(data, download.ToArray());
            File.WriteAllText(Path.Combine(run, track), JsonSerializer.Serialize(
                entry with { ProcessId = 42, EndpointPort = 1234, Bytes = 0, Frames = 0 }, Rpc.JsonOptions()));
            foreach (string path in new[] { track, "recordings/app.mp4" })
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    client.Server.OpenRecordingDownloadAsync("example", path));
            File.WriteAllText(
                Path.Combine(run, track),
                JsonSerializer.Serialize(entry with { LocalFile = "../outside.mp4" }, Rpc.JsonOptions())
            );
            await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                client.Server.OpenRecordingDownloadAsync("example", track)
            );
            await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                client.Server.OpenRecordingDownloadAsync("example", "../outside.mp4")
            );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RunRecordings_reads_kept_and_local_recordings_on_run_clock_and_reports_gone_computers()
    {
        string folder = Directory.CreateTempSubdirectory("unison-recording-").FullName;
        try
        {
            string recording = await RecordingAsync(folder);
            await using RunRecordings recordings = new();

            // Kept recording adjusted for clock offset (10 ticks ahead of the run's clock).
            string keptEntry = Path.Combine(folder, "pc.json");
            File.WriteAllText(
                keptEntry,
                JsonSerializer.Serialize(new RecordingEntry("pc", "C:/far/pc.mp4", "pc.mp4", 1, 4, 0.001, null), Rpc.JsonOptions())
            );
            ScreenMoment moment = await recordings.MomentAsync(keptEntry, "run", _ => [], 0, 240, CancellationToken.None);
            Assert.Equal(Format, moment.Format);
            Assert.Equal([90, 190], Ticks(moment));
            Assert.Equal((90, 400), (moment.FirstTicks, moment.LastTicks));
            ScreenMoment on = await recordings.MomentAsync(keptEntry, "run", _ => [], 240, 345, CancellationToken.None);
            Assert.Equal([290], Ticks(on));

            // A live application track grows on the driver after the server has cached its first index.
            await using (FileStream append = new(recording, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                await append.WriteAsync(Fragments(5).AsMemory((int)append.Length));
            }
            ScreenMoment live = await recordings.MomentAsync(keptEntry, "run", _ => [], 390, long.MaxValue, CancellationToken.None);
            Assert.Equal([490], Ticks(live));
            Assert.Empty((await recordings.MomentAsync(keptEntry, "run", _ => [], 490, long.MaxValue, CancellationToken.None)).Frames);

            // Recording left on a remote computer that is gone reports it clearly.
            string goneEntry = Path.Combine(folder, "lab-1.json");
            File.WriteAllText(
                goneEntry,
                JsonSerializer.Serialize(new RecordingEntry("lab-1", "C:/far/lab.mp4", null, 1, 4, 0, null), Rpc.JsonOptions())
            );
            InvalidOperationException gone = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                recordings.MomentAsync(goneEntry, "run", _ => [], 0, 100, CancellationToken.None)
            );
            Assert.Contains("stayed on that computer", gone.Message);

            // Recording left inside the run's folder is read once its host is gone, but not outside it.
            string localEntry = Path.Combine(folder, "local.json");
            File.WriteAllText(
                localEntry,
                JsonSerializer.Serialize(new RecordingEntry("pc", recording, null, 1, 4, 0.001, null), Rpc.JsonOptions())
            );
            ScreenMoment localMoment = await recordings.MomentAsync(localEntry, "run", _ => [], 0, 240, CancellationToken.None, folder);
            Assert.Equal([90, 190], Ticks(localMoment));
            ScreenMoment raw = await recordings.MomentAsync(recording, "run", _ => [], 0, 240, CancellationToken.None, folder);
            Assert.Equal([100, 200], Ticks(raw));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                recordings.MomentAsync(localEntry, "run", _ => [], 0, 240, CancellationToken.None, Path.Combine(folder, "other"))
            );
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Video_profiles_validate_limits_and_estimate_shared_memory_writes()
    {
        Assert.Equal(new VideoSettings(), VideoSettings.Parse("BALANCED"));
        VideoSettings custom = VideoSettings.Parse("15,1440,75");
        Assert.Equal("15,1440,75", custom.ToString());
        Assert.Equal(86.4, custom.SurfaceMegabytesPerSecond(new VideoSize(1600, 900)), 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoSettings.Parse("0,1440,75"));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoSettings.Parse("15,0,75"));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoSettings.Parse("15,1440,101"));
        Assert.Throws<ArgumentException>(() => VideoSettings.Parse("fast"));
    }

    [Fact]
    public void Video_cache_sends_each_viewer_the_first_image_and_suppresses_identical_repeats()
    {
        VideoFrameCache cache = new();
        VideoFrame image = new(1, 1, [1]);
        VideoFrame first = cache.Send(image, 0);
        Assert.NotEmpty(first.Jpeg);
        Assert.Empty(cache.Send(image, first.Id).Jpeg);
        Assert.NotEmpty(cache.Send(image, 0).Jpeg);
        Assert.NotEmpty(cache.Send(image with { Jpeg = [2] }, first.Id).Jpeg);
    }

    [Fact]
    public void Recording_options_parse_from_variable_and_default_to_never()
    {
        (string? Value, ScreenRecordings Expected)[] cases =
        [
            ("Always", ScreenRecordings.Always),
            ("never", ScreenRecordings.Never),
            ("OnFailure", ScreenRecordings.OnFailure),
            (null, ScreenRecordings.Never),
            ("", ScreenRecordings.Never),
            ("sometimes", ScreenRecordings.Never),
            ("7", ScreenRecordings.Never),
        ];
        foreach ((string? value, ScreenRecordings expected) in cases)
            Assert.Equal(expected, SessionOptions.RecordingsFrom(value));

        Assert.Equal(ScreenRecordings.Never, new Unison.Client.RunRequest("Suite").Recordings);
        string json = JsonSerializer.Serialize(
            new Unison.Client.RunRequest("Suite", Recordings: ScreenRecordings.Always, Video: "Balanced"),
            Rpc.JsonOptions()
        );
        Assert.Contains("\"video\":\"Balanced\"", json);
        Assert.Contains("\"recordings\":\"Always\"", json);
    }
}
