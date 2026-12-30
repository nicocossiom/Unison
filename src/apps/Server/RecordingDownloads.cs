using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;

namespace Unison.Server;

public sealed partial class AutomationServer
{
    // Store only the configured computer name and pinned certificate with the run.
    // Addresses and credentials always come from current Server configuration.
    private List<(string Name, PreparedComputer Host)> RetainedHosts(string run)
    {
        string path = Path.Combine(RunFolder(run), "recording-hosts.json");
        if (!File.Exists(path))
            return [];
        var pins = JsonSerializer.Deserialize(File.ReadAllText(path), ServerJson.Default.DictionaryStringString);
        List<(string, PreparedComputer)> result = [];
        foreach (var lab in _config.Computers ?? [])
        {
            if (pins == null || !pins.TryGetValue(lab.Name, out var pin) || string.IsNullOrEmpty(pin))
                continue;
            if (
                lab.DirectHost
                && lab.HostFingerprint is { Length: > 0 } configured
                && !pin.Equals(configured, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            string key = (lab.DirectHost ? lab.HostKey : null) ?? _config.HostKey ?? "";
            result.Add((lab.Name, new PreparedComputer(lab.Name, ComputerSetup.DirectAddress(lab), key, pin, true, null, true)));
        }
        return result;
    }

    private static string RecordingPath(string folder, string recording)
    {
        string path = Path.GetFullPath(Path.Combine(folder, recording));
        string relative = Path.GetRelativePath(folder, path);
        if (
            Path.IsPathRooted(relative)
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !(RunRecordings.IsVideo(path) || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        )
            throw new UnauthorizedAccessException("That recording is not in the run.");
        return path;
    }

    private sealed record Download(string Path, PreparedComputer? Host, long Bytes, DateTime Until);

    // A killed runner cannot finalize its active part. Keep earlier finalized
    // segments and remove only the active manifest and its same-stem MP4.
    private void RemoveIncompleteRecordings(string folder)
    {
        string results = Path.Combine(folder, "results");
        if (!Directory.Exists(results)) return;
        try
        {
            if (File.GetAttributes(results).HasFlag(FileAttributes.ReparsePoint)) return;
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string path in Directory.EnumerateFiles(results, "*.json", options))
            {
                if (Path.GetFileName(Path.GetDirectoryName(path)) != "recordings") continue;
                try
                {
                    if (ReadEntry(path) is not { ProcessId: > 0, EndpointPort: > 0, Frames: 0 } entry) continue;
                    string video = Path.ChangeExtension(path, ".mp4");
                    if (entry.LocalFile == Path.GetFileName(video)) File.Delete(video);
                    else if (entry.LocalFile != null) continue;
                    File.Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    Log($"Could not clean unfinished recording {path}: {e.Message}");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"Could not inspect unfinished recordings in {results}: {e.Message}");
        }
    }

    private readonly Dictionary<string, Download> _downloads = [];

    private sealed partial class Connection
    {
        private Download ResolveDownload(string run, string recording)
        {
            string path = RecordingPath(Folder(run), recording);
            lock (server._lock)
                if (!server._runs.Any(r => r.Id == run && r.Finished))
                    throw new InvalidOperationException("Download recordings after the run finishes.");
            DateTime expires = DateTime.UtcNow.AddSeconds(30);
            if (RunRecordings.IsVideo(path))
            {
                string manifest = Path.ChangeExtension(path, ".json");
                if (File.Exists(manifest) && ReadEntry(manifest) is { ProcessId: > 0 })
                    throw new InvalidDataException("Recording was not finalized.");
                return new(path, null, new FileInfo(path).Length, expires);
            }
            var entry =
                JsonSerializer.Deserialize(File.ReadAllText(path), ServerJson.Default.RecordingEntry)
                ?? throw new InvalidDataException("Missing recording entry.");
            if (entry.ProcessId > 0 || entry.Bytes <= 0 || entry.Frames <= 0)
                throw new InvalidDataException("Recording was not finalized.");
            if (entry.LocalFile is { } file)
            {
                string local = RunRecordings.LocalTrack(path, file);
                return new(local, null, new FileInfo(local).Length, expires);
            }
            var owner =
                server
                    .RetainedHosts(run)
                    .FirstOrDefault(h => h.Host.Fingerprint.Equals(entry.HostFingerprint, StringComparison.OrdinalIgnoreCase))
                    .Host
                ?? throw new InvalidOperationException("The recording Host is no longer configured for this run.");
            return new(RunRecordings.RemoteTrack(entry), owner, entry.Bytes, expires);
        }

        public Task<string?> LocalRecordingAsync(string run, string recording, CancellationToken cancellation = default)
        {
            _ = User;
            return Task.FromResult(server.Local && ResolveDownload(run, recording) is { Host: null } local ? local.Path : null);
        }

        public Task<string> OpenRecordingDownloadAsync(string run, string recording, CancellationToken cancellation = default)
        {
            var source = ResolveDownload(run, recording);
            string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            lock (server._lock)
            {
                foreach (var id in server._downloads.Where(pair => pair.Value.Until <= DateTime.UtcNow).Select(pair => pair.Key).ToList())
                    server._downloads.Remove(id);
                server._downloads.Add(ticket, source);
            }
            return Task.FromResult(ticket);
        }
    }

    private async Task SendRecordingAsync(Stream stream, string ticket)
    {
        Download? source;
        lock (_lock)
            if (!_downloads.Remove(ticket, out source) || source.Until <= DateTime.UtcNow)
                return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(TimeSpan.FromMinutes(30));
        var stop = limit.Token;
        await HostProtocol.WriteLineAsync(stream, "OK", stop).ConfigureAwait(false);
        await HostProtocol
            .WriteLineAsync(stream, source.Bytes.ToString(System.Globalization.CultureInfo.InvariantCulture), stop)
            .ConfigureAwait(false);
        if (source.Host == null)
        {
            await using var file = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await file.CopyToAsync(stream, stop).ConfigureAwait(false);
            return;
        }
        // Long downloads must not depend on the replay cache's one-minute idle timeout.
        await using var session = AppView.Session();
        var computer = await AppView.ReachAsync(session, source.Host, stop).ConfigureAwait(false);
        for (long offset = 0; offset < source.Bytes; )
        {
            int length = (int)Math.Min(1024 * 1024, source.Bytes - offset);
            var part = await computer.ReadFilePartAsync(source.Path, offset, length, stop).ConfigureAwait(false);
            if (part.Length != length)
                throw new EndOfStreamException("Incomplete Host recording.");
            await stream.WriteAsync(part, stop).ConfigureAwait(false);
            offset += part.Length;
        }
    }
}
