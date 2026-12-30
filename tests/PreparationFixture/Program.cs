using Unison.Driver;
using Unison.Testing;

return await UnisonTestApp.RunAsync(args, new SessionOptions { ScreenshotSteps = false });

public static class Fixture
{
    private static int _setup;
    private const string Resource = "nested/Automation/resources/cs/Example.Desktop.Application.resources.dll";

    [UnisonPrepareApp("combined")]
    public static async Task Compose(UnisonAppContext app)
    {
        if (
            Environment.GetEnvironmentVariable("UNISON_PREPARED_SUITE") != null
            || Environment.GetEnvironmentVariable("FIXTURE_NO_BUILD") != null
        )
            throw new InvalidOperationException("Unexpected preparation.");
        app.CopyDirectory("input files");
        app.CopyFile("input files/nested/data.txt", Resource);
        if (Environment.GetEnvironmentVariable("FIXTURE_MANY_FILES") == "1")
            for (int i = 0; i < 300; i++)
                app.CopyFile("input files/nested/data.txt", $"nested/Automation/resources/cs/Example.Module.{i}.resources.dll");
        await app.BuildAsync("first project/first.csproj", "nested");
        await app.PublishAsync("second project/second.csproj", "nested");
        if (Environment.GetEnvironmentVariable("FIXTURE_LEGACY") == "1")
        {
            app.PackagesDirectory = "bin/packages";
            var legacy = await app.BuildAsync("legacy project/Legacy.csproj", "nested");
            if (Path.GetFileName(legacy.Executable) != "Legacy Tool.exe")
                throw new InvalidDataException("Incorrect legacy executable.");
        }
        app.Executable = "nested/data.txt";
        app.WorkingDirectory = ".";
    }

    [UnisonPrepareComputer("input files/nested/data.txt")]
    public static async Task Setup(UnisonComputerContext node)
    {
        using MemoryStream data = new();
        await node.Computer.ReadFileAsync(node.Dependency("data.txt"), data, node.Cancellation);
        if (System.Text.Encoding.UTF8.GetString(data.ToArray()).Trim() != "fixture")
            throw new InvalidDataException("Incorrect dependency.");
        node.Log("Read the fixture.");
        _setup++;
    }

    [UnisonTest("Independent copies")]
    [Actor("one", Apps = ["combined"], Placement = ActorPlacement.Spread)]
    [Actor("two", Apps = ["combined"], Placement = ActorPlacement.Spread)]
    public static async Task Copies(UnisonTestContext test)
    {
        if (_setup != 1)
            throw new InvalidOperationException("Expected one setup.");
        UnisonActor one = await test.ActorAsync("one");
        UnisonActor two = await test.ActorAsync("two");
        string a = await one.DirectoryAsync("combined");
        string b = await two.DirectoryAsync("combined");
        if (a == b || a != await (await test.ActorAsync("one")).DirectoryAsync("combined"))
            throw new InvalidOperationException("Incorrect instance reuse.");
        await one.Computer.WriteFileAsync(a + "/nested/data.txt", new MemoryStream([1]));
        await one.Computer.WriteFileAsync(a + "/" + Resource, new MemoryStream([1]));
        string fresh = await one.DirectoryAsync("combined", reset: true);
        string other = await two.DirectoryAsync("combined", reset: true);
        foreach (string root in new[] { b, fresh, other })
        {
            using MemoryStream content = new();
            await two.Computer.ReadFileAsync(root + "/nested/data.txt", content);
            if (content.Length < 2)
                throw new InvalidOperationException("Shared state.");
            using MemoryStream resource = new();
            await two.Computer.ReadFileAsync(root + "/" + Resource, resource);
            if (System.Text.Encoding.UTF8.GetString(resource.ToArray()).Trim() != "fixture")
                throw new InvalidDataException("Incorrect nested resource.");
            test.Note($"Nested resource path length: {root.Length + 1 + Resource.Length}");
            foreach (string file in new[] { "first output.dll", "second output.dll" })
                await two.Computer.ReadFileAsync(root + "/nested/" + file, Stream.Null);
            if ((await two.Computer.FilesAsync(root + "/nested", "stale.txt")).Count != 0)
                throw new InvalidOperationException("Stale build output.");
        }
        if (Environment.GetEnvironmentVariable("FIXTURE_TRACE") is { } trace)
            File.WriteAllLines(trace, [a, b, fresh, other]);
    }
}
