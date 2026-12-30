using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Unison.Machine;

/// <summary>The host's records, described at build time; given to <c>Rpc.Formatter</c> beside the protocol's own.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(HostInfo))]
[JsonSerializable(typeof(IReadOnlyList<CatalogueApp>))]
[JsonSerializable(typeof(List<CatalogueApp>))]
[JsonSerializable(typeof(LaunchRequest))]
[JsonSerializable(typeof(ProgramRequest))]
[JsonSerializable(typeof(RunningProgram))]
[JsonSerializable(typeof(NetworkFault))]
[JsonSerializable(typeof(IReadOnlyList<NetworkFault>))]
[JsonSerializable(typeof(IReadOnlyList<HostFile>))]
[JsonSerializable(typeof(MachineSample))]
[JsonSerializable(typeof(ScreenRequest))]
[JsonSerializable(typeof(AppRecordingInfo))]
[JsonSerializable(typeof(ScreenMoment))]
[JsonSerializable(typeof(DebuggerInfo))]
[JsonSerializable(typeof(IReadOnlyList<ScreenInput>))]
[JsonSerializable(typeof(ScreenControlState))]
[JsonSerializable(typeof(ScreenCursor))]
public sealed partial class MachineJson : JsonSerializerContext;
