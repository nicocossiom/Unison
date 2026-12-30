using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>What a session writes and reads, described at build time with the options of <see cref="Rpc.JsonOptions"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(RecordingEntry))]
[JsonSerializable(typeof(JournalLine))]
[JsonSerializable(typeof(LiveMessage))]
[JsonSerializable(typeof(ReportResults))]
[JsonSerializable(typeof(IReadOnlyList<ControlNode>))]
[JsonSerializable(typeof(List<ControlNode>))]
[JsonSerializable(typeof(TestManifest))]
[JsonSerializable(typeof(TestFilter))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class DriverJson : JsonSerializerContext;

/// <summary>A session's <c>results.json</c>.</summary>
internal sealed record ReportResults(
    DateTimeOffset? Started,
    string Computer,
    string? Title,
    int Passed,
    int Failed,
    int Skipped,
    int NotRun,
    IReadOnlyList<ReportTest> Tests
);

/// <summary>A test of <see cref="ReportResults"/>.</summary>
internal sealed record ReportTest(
    int Number,
    string? Id,
    string Name,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Actors,
    string Outcome,
    string? Error,
    double DurationMs,
    string Folder,
    IReadOnlyList<TimelineEntry> Timeline,
    IReadOnlyList<TestMetric> Metrics,
    bool Intervened,
    int Attempt = 1
);
