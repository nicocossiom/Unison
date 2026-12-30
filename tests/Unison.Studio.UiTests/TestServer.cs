using System.Diagnostics;
using System.Text.Json.Nodes;
using Unison.Driver;

namespace Unison.Studio.UiTests;

/// <summary>An automation server the tests start themselves, on the loopback address and a port of its own.</summary>
internal sealed class TestServer : IAsyncDisposable
{
    private readonly Process _process;

    private TestServer(Process process, string folder, string address, string fingerprint)
    {
        _process = process;
        Folder = folder;
        Address = address;
        Fingerprint = fingerprint;
    }

    public string Folder { get; }

    /// <summary>Where it listens: <c>127.0.0.1:port</c>.</summary>
    public string Address { get; }

    /// <summary>Its certificate's fingerprint.</summary>
    public string Fingerprint { get; }

    public static async Task<TestServer> StartAsync(UnisonTestContext test, string name)
    {
        string folder = Path.Combine(Path.GetTempPath(), "unison-studio-uitests", $"server-{Guid.NewGuid():N}"[..15]);
        Directory.CreateDirectory(folder);
        JsonObject config = new()
        {
            ["port"] = 0,
            ["local"] = true,
            ["name"] = name,
            ["computers"] = new JsonArray(),
        };
        File.WriteAllText(Path.Combine(folder, "server.json"), config.ToJsonString());
        ProcessStartInfo start = new(Programs.ServerProgram) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "server", "--folder", folder, "--exit-when-idle", "5" })
            start.ArgumentList.Add(argument);
        Process process = Process.Start(start)!;
        ServerAddress? listening = await test.WaitForAsync(
            () => Task.FromResult(ServerAddress.Read(folder)),
            written => written is not null,
            $"{name} to listen",
            within: TimeSpan.FromSeconds(30)
        );
        return new TestServer(process, folder, listening!.Address, listening.Fingerprint);
    }

    /// <summary>Stops it, as when its computer goes away.</summary>
    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        _process.Dispose();
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Left in the temporary folder.
        }
    }
}
