using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>What a session says as it runs, one per line of JSON, to a program watching it.</summary>
/// <param name="Kind"><c>session</c>, <c>app</c>, <c>test</c>, <c>tested</c>, <c>entry</c> or <c>ended</c>.</param>
/// <param name="Session">The session, unique on its computer: its process and a number.</param>
/// <param name="Time">When it was said.</param>
/// <param name="Title">The session's title, with <c>session</c>.</param>
/// <param name="Results">The session's results folder, with <c>session</c> and <c>ended</c>.</param>
/// <param name="App">The app it is about, with <c>app</c>.</param>
/// <param name="Test">The test it is about, with <c>test</c>, <c>tested</c> and <c>entry</c>.</param>
/// <param name="Entry">The line of the timeline, with <c>entry</c>.</param>
public sealed record LiveMessage(
    string Kind,
    string Session,
    DateTimeOffset Time,
    string? Title = null,
    string? Results = null,
    LiveApp? App = null,
    LiveTest? Test = null,
    TimelineEntry? Entry = null
);

/// <summary>An app of a watched session, enough to look at it too.</summary>
/// <param name="Name">Its name in the session.</param>
/// <param name="Computer">The computer it runs on.</param>
/// <param name="IsThisComputer">Whether that is the session's own computer.</param>
/// <param name="ProcessId">Its process.</param>
/// <param name="Port">Its endpoint's port on its computer.</param>
public sealed record LiveApp(string Name, string Computer, bool IsThisComputer, int ProcessId, int Port);

/// <summary>A test of a watched session.</summary>
/// <param name="Number">Its number in the session, from 1.</param>
/// <param name="Name">Its name.</param>
/// <param name="Folder">Its folder of results; a timeline entry's file is relative to it.</param>
/// <param name="Outcome">Running, Passed, Failed or Skipped.</param>
/// <param name="DurationMs">How long it took, once ended.</param>
/// <param name="Error">Why it failed or did not apply.</param>
/// <param name="Attempt">Which run of the test this is, from 1: more than 1 when it ran again after failing.</param>
public sealed record LiveTest(
    int Number,
    string Name,
    string Folder,
    string Outcome,
    double DurationMs = 0,
    string? Error = null,
    int Attempt = 1
);

/// <summary>
/// Sends what a session does to the named pipe in <c>UNISON_LIVE</c>, when set, for a program such as Studio to
/// show the run as it happens. It never holds a test up: without a reader, or behind one, messages are dropped.
/// </summary>
internal sealed class LiveFeed : IDisposable
{
    /// <summary>The variable naming the pipe.</summary>
    public const string Variable = "UNISON_LIVE";

    private const int MostWaiting = 5000;
    private static int _sessions;

    private readonly BlockingCollection<LiveMessage> _waiting = new(MostWaiting);
    private readonly string _pipe;
    private readonly Task _sender;

    private LiveFeed(string pipe)
    {
        _pipe = pipe;
        Session = $"{System.Diagnostics.Process.GetCurrentProcess().Id}-{System.Threading.Interlocked.Increment(ref _sessions)}";
        _sender = Task.Run(Send);
    }

    /// <summary>The session's identifier in its messages.</summary>
    public string Session { get; }

    /// <summary>A feed when the variable asks for one; null otherwise.</summary>
    public static LiveFeed? FromEnvironment() =>
        Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } pipe ? new LiveFeed(pipe) : null;

    public void Say(
        string kind,
        string? title = null,
        string? results = null,
        LiveApp? app = null,
        LiveTest? test = null,
        TimelineEntry? entry = null
    )
    {
        try
        {
            _waiting.TryAdd(new LiveMessage(kind, Session, DateTimeOffset.Now, title, results, app, test, entry));
        }
        catch (InvalidOperationException)
        {
            // Nobody is watching any more.
        }
    }

    private void Send()
    {
        try
        {
            using NamedPipeClientStream pipe = new(".", _pipe, PipeDirection.Out, PipeOptions.Asynchronous);
            pipe.Connect(2000);
            using StreamWriter writer = new(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            foreach (LiveMessage message in _waiting.GetConsumingEnumerable())
                writer.WriteLine(JsonSerializer.Serialize(message, DriverJson.Default.LiveMessage));
        }
        catch (Exception exception)
            when (exception is IOException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // Nobody is watching any more; the run goes on.
            _waiting.CompleteAdding();
        }
    }

    /// <summary>Sends what is waiting, for a moment at most, and ends.</summary>
    public void Dispose()
    {
        if (!_waiting.IsAddingCompleted)
            _waiting.CompleteAdding();
        _sender.Wait(TimeSpan.FromSeconds(2));
    }
}
