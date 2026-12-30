using System.Collections.Generic;
using System.Text.Json.Serialization;
using Unison.Driver;
using Unison.Studio.ViewModels;

namespace Unison.Studio;

/// <summary>What the Studio reads of runs, described at build time with the options of the protocol's.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(SessionResults))]
[JsonSerializable(typeof(RecordingEntry))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<TestDraft>))]
internal sealed partial class StudioJson : JsonSerializerContext;

/// <summary>The Studio's settings, described at build time: names as written in C#.</summary>
[JsonSerializable(typeof(SavedServer[]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class SettingsJson : JsonSerializerContext;
