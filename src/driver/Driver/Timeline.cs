using System;

namespace Unison.Driver;

/// <summary>What a line of the timeline is.</summary>
public enum TimelineKind
{
    /// <summary>A test began or ended.</summary>
    Test,

    /// <summary>A step of a test began: its name, in words.</summary>
    Step,

    /// <summary>A call that acts on an app: a click, a value set, keys.</summary>
    Action,

    /// <summary>A call that reads an app or waits for it.</summary>
    Read,

    /// <summary>Something an app said happened: a window opened, an error, an event of its own.</summary>
    Event,

    /// <summary>A note of the test's own, a screenshot, a file of evidence, or what the session collected.</summary>
    Note,

    /// <summary>A chart of figures the test measured: its title, and its data as a CSV file.</summary>
    Chart,
}

/// <summary>A figure a test measured, shown as such in its results and compared across runs.</summary>
/// <param name="Name">What it is, in words.</param>
/// <param name="Value">Its value.</param>
/// <param name="Unit">Its unit; empty when it has none.</param>
/// <param name="Good">Whether it met what the test expects; null when the test does not judge it.</param>
public sealed record TestMetric(string Name, double Value, string Unit = "", bool? Good = null);

/// <summary>A line of a run's journal (<c>journal.jsonl</c>): an entry of the timeline and the test it belongs to.</summary>
/// <param name="Test">The test's number.</param>
/// <param name="Name">The test's name.</param>
/// <param name="Outcome">How the test stands: Running, Passed, Failed or Skipped.</param>
/// <param name="Entry">What happened.</param>
public sealed record JournalLine(int Test, string Name, string Outcome, TimelineEntry Entry);

/// <summary>Where a computer's recording of a run is.</summary>
/// <param name="Computer">The computer.</param>
/// <param name="RemotePath">The file on that computer, or empty for a streamed recording.</param>
/// <param name="LocalFile">The file in the run's <c>recordings</c> folder, or null for Host retention.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="Frames">How many frames it holds.</param>
/// <param name="ClockOffsetMs">How far that computer's clock is ahead of the driver's.</param>
/// <param name="Problem">Why it stopped early; null when it did not.</param>
public sealed record RecordingEntry(
    string Computer,
    string RemotePath,
    string? LocalFile,
    long Bytes,
    long Frames,
    double ClockOffsetMs,
    string? Problem
)
{
    /// <summary>Application identity while this track is being recorded.</summary>
    public int ProcessId { get; init; }
    public int EndpointPort { get; init; }

    /// <summary>Certificate of the recording Host.</summary>
    public string? HostFingerprint { get; init; }

    /// <summary>Time sampled, including unchanged frames.</summary>
    public double DurationSeconds { get; init; }

    /// <summary>Bytes of changed BGRA frames before encoding.</summary>
    public long PixelBytes { get; init; }

    /// <summary>Observed file growth in decimal MB per minute.</summary>
    public double? MegabytesPerMinute => DurationSeconds > 0 ? Bytes * 60d / DurationSeconds / 1e6 : null;

    /// <summary>Changed source pixels in Mbit/s before encoding.</summary>
    public double? PixelMbps => DurationSeconds > 0 ? PixelBytes * 8d / DurationSeconds / 1e6 : null;
}

/// <summary>A line of the session's timeline: what happened, when, in which app, how long it took, how it ended.</summary>
/// <param name="Time">When it began, on this computer's clock.</param>
/// <param name="App">The app it is about; empty when it is about none.</param>
/// <param name="Kind">What it is.</param>
/// <param name="Text">What, in words.</param>
/// <param name="DurationMs">
/// How long it took: for calls, and for a step from its start to the next step or the end of its test (null while it runs).
/// </param>
/// <param name="Error">Why it failed, when it did.</param>
/// <param name="File">A file it left in the results folder (a screenshot), relative to the test's folder.</param>
public sealed record TimelineEntry(
    DateTimeOffset Time,
    string App,
    TimelineKind Kind,
    string Text,
    double? DurationMs = null,
    string? Error = null,
    string? File = null
);
