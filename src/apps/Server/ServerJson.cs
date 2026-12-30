using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Server.VirtualMachines;

namespace Unison.Server;

/// <summary>
/// The server's files and what it hands to hosts and test programs, described at build time with the options of
/// <see cref="Rpc.JsonOptions"/>.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(ServerConfig))]
[JsonSerializable(typeof(List<ServerUsers.Entry>))]
[JsonSerializable(typeof(List<PushSender.PushEntry>), TypeInfoPropertyName = "PushEntries")]
[JsonSerializable(typeof(ServerRun))]
[JsonSerializable(typeof(RunOrder))]
[JsonSerializable(typeof(List<ServerSetup>))]
[JsonSerializable(typeof(List<LabComputer>))]
[JsonSerializable(typeof(ServerAnnouncement))]
[JsonSerializable(typeof(RunEvent))]
[JsonSerializable(typeof(BundleManifest))]
[JsonSerializable(typeof(TestManifest))]
[JsonSerializable(typeof(TestFilter))]
[JsonSerializable(typeof(SuiteStore.Stored))]
[JsonSerializable(typeof(List<CatalogueApp>))]
[JsonSerializable(typeof(HostStart))]
[JsonSerializable(typeof(ProgramResults))]
[JsonSerializable(typeof(VmTemplate))]
[JsonSerializable(typeof(HyperVProvider.SlotState))]
[JsonSerializable(typeof(Driver.RecordingEntry))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, IReadOnlyList<string>>))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
internal sealed partial class ServerJson : JsonSerializerContext
{
    /// <summary>A type as <paramref name="options"/> write it: options made from <see cref="Rpc.JsonOptions"/> with this context.</summary>
    internal static JsonTypeInfo<T> Info<T>(JsonSerializerOptions options) => (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
}

/// <summary>What a host started for a run reads first: its key, its port, where it keeps files, and the apps it may launch.</summary>
internal sealed record HostStart(
    string Key,
    int Port,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Files,
    IEnumerable<CatalogueApp> Catalogue
);

/// <summary>The results of a test program that is not a test library of the driver's: as the driver's report writes them.</summary>
internal sealed record ProgramResults(string Title, string Computer, int Passed, int Failed, IReadOnlyList<ProgramTest> Tests);

/// <summary>A test of <see cref="ProgramResults"/>.</summary>
internal sealed record ProgramTest(int Number, string Id, string Name, string Outcome, string? Error, double DurationMs);
