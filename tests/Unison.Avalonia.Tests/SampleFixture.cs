using System;
using System.IO;
using System.Threading.Tasks;
using Unison.Driver;
using Xunit;

namespace Unison.Avalonia.Tests;

/// <summary>The Avalonia sample built for one framework, launched once for a collection of tests and closed after them.</summary>
public abstract class SampleFixture(string framework) : IAsyncLifetime
{
    private readonly string _results = Path.Combine(Path.GetTempPath(), $"unison-avalonia-results-{Guid.NewGuid():N}");
    private AutomationSession _session = null!;

    public AutomatedApp App { get; private set; } = null!;

    public string Framework => framework;

    public AutomationSession Session => _session;

    /// <summary>The sample's executable for a framework, next to the tests' build (same configuration).</summary>
    public static string ExecutableFor(string framework)
    {
        // tests/Unison.Avalonia.Tests/bin/<configuration>/<framework>/
        DirectoryInfo output = new(AppContext.BaseDirectory);
        string configuration = output.Parent!.Name;
        DirectoryInfo root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
        return Path.Combine(
            root.FullName,
            "samples",
            "AutomationSample.Avalonia",
            "bin",
            configuration,
            framework,
            "AutomationSample.Avalonia.exe"
        );
    }

    public async Task InitializeAsync()
    {
        _session = new AutomationSession(new SessionOptions { ResultsFolder = _results });
        App = await _session.ThisComputer.LaunchAsync(ExecutableFor(framework));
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

public sealed class NetSample() : SampleFixture("net10.0");

[CollectionDefinition(Name)]
public sealed class NetSampleCollection : ICollectionFixture<NetSample>
{
    public const string Name = "AvaloniaNetSample";
}
