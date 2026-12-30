using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Protocol;

namespace Unison.Server;

/// <summary>
/// Collects what a run's sessions say as they run (the Driver's live feed, through a named pipe the run's program is
/// given) into <c>live.jsonl</c> in the run's folder, numbered, so that clients can follow the run and look back at it.
/// </summary>
internal sealed class LiveCollector : IAsyncDisposable
{
    /// <summary>The variable the Driver reads the pipe's name from.</summary>
    public const string Variable = "UNISON_LIVE";

    /// <summary>The file of a run's events, in its folder.</summary>
    public const string FileName = "live.jsonl";

    private static readonly ConcurrentDictionary<string, LiveCollector> Active = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _runFolder;
    private readonly string _pipe;
    private readonly StreamWriter _file;
    private readonly List<RunEvent> _events = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _readers = [];
    private readonly Task _accepting;
    private int _number;
    private bool _closed;

    /// <summary>Starts listening for a run's sessions.</summary>
    public LiveCollector(string runFolder, string run)
    {
        _runFolder = Path.GetFullPath(runFolder);
        _pipe = $"unison-run-{run}-{Guid.NewGuid():N}";
        _file = new StreamWriter(Path.Combine(_runFolder, FileName), true, new UTF8Encoding(false)) { AutoFlush = true };
        Active[_runFolder] = this;
        _accepting = Task.Run(AcceptAsync);
    }

    /// <summary>The pipe's name, for the run's program.</summary>
    public string Pipe => _pipe;

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe = new(
                _pipe,
                PipeDirection.In,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous
            );
            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return;
            }
            lock (_readers)
                _readers.Add(ReadAsync(pipe));
        }
    }

    private async Task ReadAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        {
            using StreamReader reader = new(pipe, Encoding.UTF8);
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (Convert(line) is not { } said)
                        continue;
                    lock (_file)
                    {
                        if (_closed)
                            return;
                        RunEvent numbered = said with { Number = ++_number };
                        _events.Add(numbered);
                        _file.WriteLine(JsonSerializer.Serialize(numbered, ServerJson.Default.RunEvent));
                    }
                }
            }
            catch (IOException)
            {
                // The session's program ended; what it said is kept.
            }
        }
    }

    /// <summary>A line of the Driver's feed as a run's event; null when it is not one.</summary>
    private RunEvent? Convert(string line)
    {
        JsonNode? message;
        try
        {
            message = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
        if (message?["kind"]?.GetValue<string>() is not { } kind)
            return null;
        JsonNode? test = message["test"];
        JsonNode? entry = message["entry"];
        JsonNode? app = message["app"];
        string? folder = Relative(test?["folder"]?.GetValue<string>());
        string? file = entry?["file"]?.GetValue<string>() is { } own && folder is not null ? $"{folder}/{own.Replace('\\', '/')}" : null;
        return new RunEvent(
            0,
            entry?["time"]?.GetValue<DateTimeOffset>() ?? message["time"]?.GetValue<DateTimeOffset>() ?? DateTimeOffset.Now,
            kind,
            message["session"]?.GetValue<string>() ?? "",
            Title: message["title"]?.GetValue<string>(),
            TestNumber: test?["number"]?.GetValue<int>() ?? 0,
            Test: test?["name"]?.GetValue<string>(),
            Folder: folder,
            Outcome: test?["outcome"]?.GetValue<string>(),
            DurationMs: entry?["durationMs"]?.GetValue<double?>() ?? test?["durationMs"]?.GetValue<double>() ?? 0,
            Error: entry?["error"]?.GetValue<string>() ?? test?["error"]?.GetValue<string>(),
            Line: entry?["kind"]?.GetValue<string>(),
            Text: entry?["text"]?.GetValue<string>(),
            App: entry?["app"]?.GetValue<string>() ?? app?["name"]?.GetValue<string>(),
            Computer: app?["computer"]?.GetValue<string>(),
            File: file
        );
    }

    /// <summary>A path of the run's computer as a path of the run's files, with '/'; null when it is not in the run.</summary>
    private string? Relative(string? path)
    {
        if (path is null)
            return null;
        string full = Path.GetFullPath(path);
        return full.StartsWith(_runFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? Path.GetRelativePath(_runFolder, full).Replace('\\', '/')
            : null;
    }

    /// <summary>A run's events after a number, at most so many; O(1) from memory while active, line-skipping on disk.</summary>
    public static IReadOnlyList<RunEvent> Read(string runFolder, int after, int most)
    {
        string full = Path.GetFullPath(runFolder);
        if (Active.TryGetValue(full, out LiveCollector? live))
        {
            lock (live._file)
            {
                int start = Math.Max(0, after);
                if (start >= live._events.Count)
                    return [];
                int take = Math.Min(most, live._events.Count - start);
                return live._events.GetRange(start, take);
            }
        }
        string path = Path.Combine(full, FileName);
        if (!File.Exists(path))
            return [];
        List<RunEvent> found = [];
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(stream, Encoding.UTF8);
        int seen = 0;
        while (found.Count < most && reader.ReadLine() is { } line)
        {
            // Events are numbered 1..N sequentially; skip lines already seen without JSON-parsing them.
            if (++seen <= after)
                continue;
            RunEvent? said;
            try
            {
                said = JsonSerializer.Deserialize(line, ServerJson.Default.RunEvent);
            }
            catch (JsonException)
            {
                // A line being written.
                continue;
            }
            if (said is not null && said.Number > after)
                found.Add(said);
        }
        return found;
    }

    /// <summary>Stops listening, and keeps what the sessions said until they closed their pipes.</summary>
    public async ValueTask DisposeAsync()
    {
        Active.TryRemove(_runFolder, out _);
        await _stop.CancelAsync().ConfigureAwait(false);
        await _accepting.ConfigureAwait(false);
        Task[] reading;
        lock (_readers)
            reading = [.. _readers];
        await Task.WhenAny(Task.WhenAll(reading), Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
        lock (_file)
        {
            _closed = true;
            _file.Dispose();
        }
        _stop.Dispose();
    }
}
