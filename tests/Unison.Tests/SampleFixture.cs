using System;
using System.IO;
using System.Threading.Tasks;
using Unison.Driver;
using Xunit;

namespace Unison.Tests;

/// <summary>The sample app built for one framework, launched once for a collection of tests and closed after them.</summary>
public abstract class SampleFixture(string framework) : IAsyncLifetime
{
    private readonly string _results = Path.Combine(Path.GetTempPath(), $"unison-sample-{framework}-{Guid.NewGuid():N}");
    private AutomationSession _session = null!;

    public AutomatedApp App { get; private set; } = null!;

    public string Framework => framework;

    public AutomationSession Session => _session;

    /// <summary>The sample's executable for this framework.</summary>
    public string Executable => ExecutableFor(framework);

    /// <summary>The sample's executable for a framework, next to the tests' build (same configuration).</summary>
    public static string ExecutableFor(string framework)
    {
        // tests/Unison.Tests/bin/<configuration>/<framework>/
        DirectoryInfo output = new(AppContext.BaseDirectory);
        string configuration = output.Parent!.Name;
        DirectoryInfo root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
        return Path.Combine(root.FullName, "samples", "AutomationSample", "bin", configuration, framework, "AutomationSample.exe");
    }

    public async Task InitializeAsync()
    {
        _session = new AutomationSession(new SessionOptions { ResultsFolder = _results });
        App = await _session.ThisComputer.LaunchAsync(Executable);
    }

    public async Task DisposeAsync()
    {
        await _session.DisposeAsync();
        try
        {
            if (Directory.Exists(_results))
                Directory.Delete(_results, true);
        }
        catch (IOException)
        {
            // Left in the temporary folder.
        }
    }
}

public sealed class Net48Sample() : SampleFixture("net48");

public sealed class NetSample() : SampleFixture("net10.0-windows");

[CollectionDefinition(Name)]
public sealed class Net48SampleCollection : ICollectionFixture<Net48Sample>
{
    public const string Name = "Net48Sample";
}

[CollectionDefinition(Name)]
public sealed class NetSampleCollection : ICollectionFixture<NetSample>
{
    public const string Name = "NetSample";
}
