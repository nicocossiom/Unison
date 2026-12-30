using System.Collections.Generic;
using System.Text.Json.Serialization;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Client;

/// <summary>The server's records, described at build time with the options of <see cref="Rpc.JsonOptions"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(IReadOnlyList<ServerSetup>))]
[JsonSerializable(typeof(List<ServerSetup>))]
[JsonSerializable(typeof(ServerSetup))]
[JsonSerializable(typeof(IReadOnlyList<ServerSuite>))]
[JsonSerializable(typeof(ServerSuite))]
[JsonSerializable(typeof(IReadOnlyList<TestInfo>))]
[JsonSerializable(typeof(RecordingEntry))]
[JsonSerializable(typeof(RunRequest))]
[JsonSerializable(typeof(RunPlan))]
[JsonSerializable(typeof(ServerRun))]
[JsonSerializable(typeof(IReadOnlyList<ServerRun>))]
[JsonSerializable(typeof(IReadOnlyList<RunTest>))]
[JsonSerializable(typeof(RunEvent))]
[JsonSerializable(typeof(IReadOnlyList<RunEvent>))]
[JsonSerializable(typeof(RunSpeed))]
[JsonSerializable(typeof(IReadOnlyList<LiveComputer>))]
[JsonSerializable(typeof(IReadOnlyList<HostFile>))]
[JsonSerializable(typeof(ScreenMoment))]
[JsonSerializable(typeof(ServerInfo))]
[JsonSerializable(typeof(ProtocolRange))]
[JsonSerializable(typeof(ServerComputer))]
[JsonSerializable(typeof(IReadOnlyList<ServerComputer>))]
[JsonSerializable(typeof(IReadOnlyList<PoolCheck>))]
[JsonSerializable(typeof(LabComputer))]
[JsonSerializable(typeof(IReadOnlyList<LabComputer>))]
[JsonSerializable(typeof(List<LabComputer>))]
[JsonSerializable(typeof(HostConnectionFile))]
[JsonSerializable(typeof(LabComputerCheck))]
[JsonSerializable(typeof(IReadOnlyList<MachineSample>))]
[JsonSerializable(typeof(ScreenRequest))]
[JsonSerializable(typeof(IReadOnlyList<ScreenUpdate>))]
[JsonSerializable(typeof(IReadOnlyList<ScreenInput>))]
[JsonSerializable(typeof(IReadOnlyList<RunningApp>))]
[JsonSerializable(typeof(RunningApp))]
[JsonSerializable(typeof(AppLaunch))]
[JsonSerializable(typeof(IReadOnlyList<ControlNode>))]
[JsonSerializable(typeof(ControlInfo))]
[JsonSerializable(typeof(Picture))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(RecordedTestCode))]
[JsonSerializable(typeof(IReadOnlyList<ServerUser>))]
[JsonSerializable(typeof(ServerAnnouncement))]
[JsonSerializable(typeof(BundleManifest))]
[JsonSerializable(typeof(TestManifest))]
[JsonSerializable(typeof(TestFilter))]
[JsonSerializable(typeof(PushSetup))]
[JsonSerializable(typeof(PushRegistration))]
[JsonSerializable(typeof(PushNotice))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
public sealed partial class ClientJson : JsonSerializerContext;
