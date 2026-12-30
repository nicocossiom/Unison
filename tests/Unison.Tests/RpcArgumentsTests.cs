using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Protocol;
using Nerdbank.Streams;
using StreamJsonRpc;
using Xunit;

namespace Unison.Tests;

/// <summary>A call whose argument is of another JSON type than its parameter.</summary>
public sealed class RpcArgumentsTests
{
    public interface IEcho
    {
        Task<string> EchoAsync(string value);
    }

    private sealed class Echo : IEcho
    {
        public Task<string> EchoAsync(string value) => Task.FromResult(value);
    }

    [Fact]
    public async Task A_driver_without_reflection_reads_the_refusal_and_keeps_the_connection()
    {
        (Stream appSide, Stream driverSide) = FullDuplexStream.CreatePair();
        using JsonRpc app = new(new HeaderDelimitedMessageHandler(appSide, appSide, Rpc.Formatter()));
        app.AddLocalRpcTarget(typeof(IEcho), new Echo(), null);
        app.StartListening();
        // As the command line and the Studio, compiled ahead of time, have it: only the generated contexts.
        SystemTextJsonFormatter withoutReflection = new()
        {
            JsonSerializerOptions = new JsonSerializerOptions(Rpc.JsonOptions())
            {
                TypeInfoResolver = JsonTypeInfoResolver.Combine(ProtocolJson.Default),
            },
        };
        using JsonRpc driver = new(new HeaderDelimitedMessageHandler(driverSide, driverSide, withoutReflection));
        driver.StartListening();

        Dictionary<string, JsonElement> number = new() { ["value"] = JsonSerializer.SerializeToElement(9002) };
        RemoteMethodNotFoundException refused = await Assert.ThrowsAsync<RemoteMethodNotFoundException>(() =>
            driver.InvokeWithParameterObjectAsync<string>("EchoAsync", number)
        );
        Assert.Contains("System.String", refused.Message);

        Dictionary<string, JsonElement> text = new() { ["value"] = JsonSerializer.SerializeToElement("9002") };
        Assert.Equal("9002", await driver.InvokeWithParameterObjectAsync<string>("EchoAsync", text));
    }

    [Fact]
    public void Text_parameters_of_UI_calls_take_what_is_written_as_text()
    {
        Command set = Commands.Parse(["setValue", "target=FrmAssoc/txtId", "value=9002", "timeoutMs=500"])[0];
        Assert.Equal("9002", set.Parameters["value"]);
        Assert.Equal(500, ((JsonElement)set.Parameters["timeoutMs"]!).GetInt32());

        Assert.Equal("true", Commands.Parse(["type", "target=box", "text=true"])[0].Parameters["text"]);
        Assert.Equal("say \"hi\"", Commands.Parse(["type", "target=box", "text=\"say \\\"hi\\\"\""])[0].Parameters["text"]);
        Assert.Equal("{\"a\":1}", Commands.Parse(["type", "target=box", "text={\"a\":1}"])[0].Parameters["text"]);
        Assert.Null(Commands.Parse(["type", "target=null", "text=x"])[0].Parameters["target"]);

        // Calls of an app's own services keep JSON as JSON: their types are not known here.
        Assert.IsType<JsonElement>(Commands.Parse(["sample.Video", "id=3"])[0].Parameters["id"]);
    }
}
