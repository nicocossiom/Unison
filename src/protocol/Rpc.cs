using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using StreamJsonRpc;

namespace Unison.Protocol;

/// <summary>How both ends write the JSON: the same options on each side.</summary>
public static class Rpc
{
    private static readonly JsonSerializerOptions DefaultOptions = CreateJsonOptions([]);

    /// <summary>
    /// The serializer options for the JSON-RPC messages: names as written in C#, enums by name, no null properties. The records are described
    /// by contexts generated at build time: the protocol's own and those given; where reflection is allowed, any other
    /// type too (an app's own services).
    /// </summary>
    public static JsonSerializerOptions JsonOptions(params IJsonTypeInfoResolver[] types) =>
        types.Length == 0 ? DefaultOptions : CreateJsonOptions(types);

    private static JsonSerializerOptions CreateJsonOptions(IJsonTypeInfoResolver[] types)
    {
        JsonSerializerOptions options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        List<IJsonTypeInfoResolver> resolvers = [.. types, ProtocolJson.Default];
        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            options.Converters.Add(new JsonStringEnumConverter());
            resolvers.Add(new DefaultJsonTypeInfoResolver());
        }
        options.TypeInfoResolver = JsonTypeInfoResolver.Combine([.. resolvers]);
        return options;
    }

    /// <summary>The JSON-RPC formatter of both ends, with <see cref="JsonOptions"/>.</summary>
    /// <remarks>
    /// StreamJsonRpc marks this formatter as needing reflection, as it cannot know the serializer's options. With every
    /// type described by contexts generated at build time it needs none, and works compiled ahead of time.
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The types are described by generated contexts.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The types are described by generated contexts.")]
    public static SystemTextJsonFormatter Formatter(params IJsonTypeInfoResolver[] types) =>
        new() { JsonSerializerOptions = JsonOptions(types) };

    /// <summary>
    /// The client of a contract marked <see cref="JsonRpcContractAttribute"/>, generated at build time. An app's own
    /// services, which have none, are attached by <see cref="JsonRpc.Attach{T}(JsonRpcProxyOptions)"/> as before.
    /// </summary>
    public static T Proxy<T>(JsonRpc rpc, JsonRpcProxyOptions? options = null)
        where T : class
    {
        StreamJsonRpc.Reflection.ProxyInputs inputs = new() { ContractInterface = typeof(T), Options = options };
        return StreamJsonRpc.Reflection.ProxyBase.TryCreateProxy(rpc, inputs, out IJsonRpcClientProxy? proxy)
            ? (T)proxy
            : throw new System.InvalidOperationException($"{typeof(T).Name} has no client generated at build time.");
    }
}

/// <summary>The protocol's records, described at build time with the options of <see cref="Rpc.JsonOptions"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(EndpointInfo))]
[JsonSerializable(typeof(IReadOnlyList<ControlInfo>))]
[JsonSerializable(typeof(IReadOnlyList<ControlNode>))]
[JsonSerializable(typeof(List<ControlNode>))]
[JsonSerializable(typeof(ControlInfo))]
[JsonSerializable(typeof(AutomationSettings))]
[JsonSerializable(typeof(ActionResult))]
[JsonSerializable(typeof(IReadOnlyList<ItemInfo>))]
[JsonSerializable(typeof(GridData))]
[JsonSerializable(typeof(IReadOnlyList<NodeInfo>))]
[JsonSerializable(typeof(IReadOnlyList<PanelInfo>))]
[JsonSerializable(typeof(IReadOnlyList<DialogInfo>))]
[JsonSerializable(typeof(WaitCondition))]
[JsonSerializable(typeof(DropData))]
[JsonSerializable(typeof(MouseButton))]
[JsonSerializable(typeof(MouseAction))]
[JsonSerializable(typeof(PanelAction))]
[JsonSerializable(typeof(WindowState))]
[JsonSerializable(typeof(WindowInfo))]
[JsonSerializable(typeof(Picture))]
[JsonSerializable(typeof(System.Guid))]
[JsonSerializable(typeof(VideoSurface))]
[JsonSerializable(typeof(VideoFrame))]
[JsonSerializable(typeof(AppEvent))]
[JsonSerializable(typeof(IReadOnlyList<AppEvent>))]
[JsonSerializable(typeof(IReadOnlyList<RecordedAction>))]
[JsonSerializable(typeof(IReadOnlyList<ErrorInfo>))]
[JsonSerializable(typeof(UiLoad))]
[JsonSerializable(typeof(IReadOnlyList<ProcessInfo>))]
[JsonSerializable(typeof(RunningApp))]
[JsonSerializable(typeof(IReadOnlyList<RunningApp>))]
[JsonSerializable(typeof(RunSpeed))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(System.Text.Json.JsonElement))]
[JsonSerializable(typeof(Dictionary<string, System.Text.Json.JsonElement>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
// The data of the errors StreamJsonRpc answers itself (a call whose arguments do not fit, an exception of the app's): an
// end without reflection that cannot read it drops the connection.
[JsonSerializable(typeof(StreamJsonRpc.Protocol.CommonErrorData))]
public sealed partial class ProtocolJson : JsonSerializerContext;
