using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Protocol;
using Microsoft.Testing.Extensions.TrxReport.Abstractions;
using Microsoft.Testing.Platform.CommandLine;
using Microsoft.Testing.Platform.Configurations;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Extensions.TestFramework;
using Microsoft.Testing.Platform.Requests;
using Microsoft.Testing.Platform.Services;
using Microsoft.Testing.Platform.TestHost;

namespace Unison.Testing;

/// <summary>
/// The declared tests of an assembly as a test framework of the platform: lists them, with where each is written, and
/// runs those asked for in one session, whose results folder is the platform's.
/// </summary>
internal sealed class UnisonTestFramework(Assembly assembly, SessionOptions? options, IServiceProvider services)
    : ITestFramework,
        IDataProducer
{
    private const string ManifestKey = "Unison.Tests";
    private const string ProjectFolderKey = "Unison.ProjectFolder";

    public string Uid => "UnisonTest";

    public string Version => typeof(UnisonTestFramework).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    public string DisplayName => "Unison UI tests";

    public string Description => "Declared Unison UI tests ([UnisonTest]).";

    public Type[] DataTypesProduced => [typeof(TestNodeUpdateMessage), typeof(SessionFileArtifact)];

    public Task<bool> IsEnabledAsync() => Task.FromResult(true);

    public Task<CreateTestSessionResult> CreateTestSessionAsync(CreateTestSessionContext context) =>
        Task.FromResult(new CreateTestSessionResult { IsSuccess = true });

    public Task<CloseTestSessionResult> CloseTestSessionAsync(CloseTestSessionContext context) =>
        Task.FromResult(new CloseTestSessionResult { IsSuccess = true });

    public async Task ExecuteRequestAsync(ExecuteRequestContext context)
    {
        try
        {
            switch (context.Request)
            {
                case DiscoverTestExecutionRequest discover:
                    foreach (DeclaredTest test in Tests())
                        await PublishAsync(context, discover.Session.SessionUid, Node(test, DiscoveredTestNodeStateProperty.CachedInstance))
                            .ConfigureAwait(false);
                    break;
                case RunTestExecutionRequest run:
                    await RunAsync(context, run.Session.SessionUid, Asked(run.Filter), context.CancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        finally
        {
            context.Complete();
        }
    }

    private async Task RunAsync(
        ExecuteRequestContext context,
        SessionUid session,
        IReadOnlyList<DeclaredTest> tests,
        CancellationToken cancellation
    )
    {
        if (tests.Count == 0)
            return;
        UnisonRunSettings settings = UnisonRunSettings.Read(UnisonCommandLine.Arguments(services.GetCommandLineOptions()));
        if (RunParameters.Problem(RunParameters.Of(tests.Select(test => test.Info)), settings.Parameters) is { } wrong)
        {
            foreach (DeclaredTest test in tests)
                await PublishAsync(context, session, Node(test, new FailedTestNodeStateProperty(wrong))).ConfigureAwait(false);
            return;
        }

        SessionOptions sessionOptions = UnisonTests.Titled(options, assembly);
        sessionOptions.ResultsFolder ??= services.GetConfiguration().GetTestResultDirectory();
        UnisonTestRunner runner = new(settings, sessionOptions);
        try
        {
            await runner
                .RunAllAsync(
                    tests,
                    test => PublishAsync(context, session, Node(test, InProgressTestNodeStateProperty.CachedInstance)),
                    (test, result) => PublishAsync(context, session, Ended(test, result)),
                    problem => Console.Error.WriteLine(problem),
                    cancellation
                )
                .ConfigureAwait(false);
        }
        finally
        {
            await runner.DisposeAsync().ConfigureAwait(false);
        }
        string report = Path.Combine(runner.Session.ResultsFolder, "report.html");
        if (File.Exists(report))
            await context
                .MessageBus.PublishAsync(this, new SessionFileArtifact(session, new FileInfo(report), "report.html", "The run's report"))
                .ConfigureAwait(false);
    }

    /// <summary>
    /// The tests a request asks for: those it names, or all of them. A test marked explicit runs only when named, and
    /// only with other explicit tests: running everything names every test.
    /// </summary>
    private IReadOnlyList<DeclaredTest> Asked(ITestExecutionFilter? filter)
    {
        if (filter is not TestNodeUidListFilter asked)
            return [.. Tests().Where(test => !test.Info.Explicit)];
        HashSet<string> named = new(asked.TestNodeUids.Select(uid => uid.Value), StringComparer.Ordinal);
        List<DeclaredTest> tests = [.. Tests().Where(test => named.Contains(test.Info.Id))];
        return tests.All(test => test.Info.Explicit) ? tests : [.. tests.Where(test => !test.Info.Explicit)];
    }

    private TestNode Ended(DeclaredTest test, TestResult result)
    {
        IProperty state =
            result.Passed ? PassedTestNodeStateProperty.CachedInstance
            : result.Skipped ? new SkippedTestNodeStateProperty(result.Error)
            : result.NotRun ? new FailedTestNodeStateProperty("Not run: " + result.Error)
            : new FailedTestNodeStateProperty(result.Error ?? "Failed.");
        TestNode node = Node(test, state);
        if (result.Attempt > 1)
            node.Properties.Add(new TestMetadataProperty("Attempt", result.Attempt.ToString(CultureInfo.InvariantCulture)));
        node.Properties.Add(new TimingProperty(new TimingInfo(result.Started, result.Started + result.Duration, result.Duration)));
        if (Output(result) is { Length: > 0 } output)
            node.Properties.Add(new StandardOutputProperty(output));
        if (Directory.Exists(result.Folder))
        {
            foreach (
                string file in Directory
                    .EnumerateFiles(result.Folder, "*", SearchOption.AllDirectories)
                    .OrderBy(file => file, StringComparer.Ordinal)
            )
                node.Properties.Add(new FileArtifactProperty(new FileInfo(file), Path.GetRelativePath(result.Folder, file)));
        }
        return node;
    }

    private static string Output(TestResult result)
    {
        StringBuilder text = new();
        foreach (TimelineEntry entry in result.Entries.Where(entry => entry.Kind != TimelineKind.Test))
        {
            text.Append(entry.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
                .Append(' ')
                .Append(entry.Kind.ToString().ToLowerInvariant());
            if (entry.App is { Length: > 0 } app)
                text.Append(" [").Append(app).Append(']');
            text.Append(' ').Append(entry.Text);
            // A step's duration, and a call's when it is long: where the test's time went.
            if (entry.DurationMs is { } ms && (entry.Kind == TimelineKind.Step || ms >= 2000))
                text.Append(" (").Append((ms / 1000).ToString("0.0", CultureInfo.InvariantCulture)).Append(" s)");
            if (entry.Error is { } error)
                text.Append(": ").Append(error);
            text.AppendLine();
        }
        return text.ToString();
    }

    private TestNode Node(DeclaredTest test, IProperty state)
    {
        TestNode node = new()
        {
            Uid = test.Info.Id,
            DisplayName = test.Info.Name,
            Properties = new PropertyBag(state),
        };
        MethodInfo method = test.Method;
        Type type = method.DeclaringType!;
        node.Properties.Add(
            new TestMethodIdentifierProperty(
                assembly.FullName ?? "",
                type.Namespace ?? "",
                type.FullName is { } full && type.Namespace is { Length: > 0 } space ? full.Substring(space.Length + 1) : type.Name,
                method.Name,
                0,
                [.. method.GetParameters().Select(parameter => parameter.ParameterType.FullName ?? parameter.ParameterType.Name)],
                method.ReturnType.FullName ?? method.ReturnType.Name
            )
        );
        if (Written().TryGetValue(test.Info.Id, out (string File, int Line) written))
            node.Properties.Add(new TestFileLocationProperty(written.File, new(new(written.Line, 0), new(written.Line, 0))));
        if (test.Info.Scenario is { } scenario)
            node.Properties.Add(new TestMetadataProperty("Scenario", scenario));
        foreach (string tag in test.Info.Tags ?? [])
            node.Properties.Add(new TestMetadataProperty(tag));
        return node;
    }

    private IReadOnlyList<DeclaredTest>? _tests;

    private IReadOnlyList<DeclaredTest> Tests() => _tests ??= [.. UnisonTests.Find(assembly)];

    private Dictionary<string, (string File, int Line)>? _written;

    /// <summary>Where each test is written, as the build's manifest says: its file and line.</summary>
    private Dictionary<string, (string File, int Line)> Written()
    {
        if (_written is not null)
            return _written;
        _written = new(StringComparer.Ordinal);
        Dictionary<string, string> metadata = assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(each => each.Value is not null)
            .GroupBy(each => each.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Value!, StringComparer.Ordinal);
        if (!metadata.TryGetValue(ManifestKey, out string? json) || !metadata.TryGetValue(ProjectFolderKey, out string? folder))
            return _written;
        TestManifest? manifest = JsonSerializer.Deserialize(json, DriverJson.Default.TestManifest);
        foreach (TestInfo info in manifest?.Tests ?? [])
        {
            if (info is { File: { } file, Line: { } line })
                _written[info.Id] = (Path.GetFullPath(Path.Combine(folder, file)), line);
        }
        return _written;
    }

    private Task PublishAsync(ExecuteRequestContext context, SessionUid session, TestNode node) =>
        context.MessageBus.PublishAsync(this, new TestNodeUpdateMessage(session, node));
}

/// <summary>The tests' results go into the platform's TRX report when it asks for one.</summary>
internal sealed class UnisonTrxCapability : ITrxReportCapability
{
    public bool IsSupported => true;

    public void Enable() { }
}
