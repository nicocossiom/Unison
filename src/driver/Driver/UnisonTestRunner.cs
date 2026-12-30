using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>A declared test: as its manifest lists it, the method that runs it, and its case's arguments.</summary>
internal sealed record DeclaredTest(TestInfo Info, MethodInfo Method, IReadOnlyList<object?> Arguments);

/// <summary>
/// What a run of declared tests is given: its computers, the computers of actors by name, the values of its parameters,
/// how many more times a failed test runs, how long a test may take, and whether the run stops at the first failure;
/// from the program's arguments (<c>--computer</c>, <c>--actor name=address</c>, <c>--param name=value</c>,
/// <c>--retries</c>, <c>--test-timeout</c> in seconds, <c>--fail-fast</c>) and the variables a server sets. A run given
/// no computer is local: every actor runs on the computer the program runs on, without a host. Retries and a timeout
/// given count instead of the tests' own.
/// </summary>
internal sealed record UnisonRunSettings(
    IReadOnlyList<string> Computers,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Assigned,
    IReadOnlyDictionary<string, string> Parameters,
    int? Retries = null,
    TimeSpan? TestTimeout = null,
    bool FailFast = false
)
{
    /// <summary>Whether the run is local: no computer given, every actor on the computer the program runs on.</summary>
    public bool Local => Computers.Count == 0 && Assigned.Count == 0;

    /// <summary>The settings a program's arguments and its environment give.</summary>
    public static UnisonRunSettings Read(string[] args)
    {
        List<string> computers = [.. UnisonTests.Values(args, "--computer")];
        if (computers.Count == 0)
            computers.AddRange(
                (Environment.GetEnvironmentVariable("UNISON_COMPUTERS") ?? "").Split([','], StringSplitOptions.RemoveEmptyEntries)
            );
        Dictionary<string, IReadOnlyList<string>> assigned = new(StringComparer.OrdinalIgnoreCase);
        foreach (
            KeyValuePair<string, IReadOnlyList<string>> given in ActorPlan.Parse(Environment.GetEnvironmentVariable(ActorPlan.Variable))
        )
            assigned[given.Key] = given.Value;
        foreach (string given in UnisonTests.Values(args, "--actor"))
        {
            int equals = given.IndexOf('=');
            if (equals <= 0)
                throw new ArgumentException($"--actor takes name=address: {given}");
            string name = given.Substring(0, equals);
            string address = given.Substring(equals + 1);
            assigned[name] = [.. (assigned.TryGetValue(name, out IReadOnlyList<string>? already) ? already : []), address];
            if (!computers.Contains(address, StringComparer.OrdinalIgnoreCase))
                computers.Add(address);
        }
        Dictionary<string, string> parameters = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> given in UnisonParameters.Read(Environment.GetEnvironmentVariable(RunParameters.Variable)))
            parameters[given.Key] = given.Value;
        foreach (KeyValuePair<string, string> given in RunParameters.Parse(UnisonTests.Values(args, "--param")))
            parameters[given.Key] = given.Value;
        int? retries = Number(args, "--retries", "UNISON_RETRIES");
        int? timeout = Number(args, "--test-timeout", "UNISON_TEST_TIMEOUT");
        bool failFast =
            UnisonTests.Has(args, "--fail-fast") || Environment.GetEnvironmentVariable("UNISON_FAIL_FAST") is "1" or "true" or "True";
        return new UnisonRunSettings(
            computers,
            assigned,
            parameters,
            retries,
            timeout is > 0 ? TimeSpan.FromSeconds(timeout.Value) : null,
            failFast
        );
    }

    private static int? Number(string[] args, string option, string variable)
    {
        string? given = UnisonTests.Values(args, option).LastOrDefault() ?? Environment.GetEnvironmentVariable(variable);
        if (given is not { Length: > 0 })
            return null;
        return int.TryParse(given, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int value)
            ? value
            : throw new ArgumentException($"{option} takes a whole number: {given}");
    }
}

/// <summary>
/// Runs declared tests one at a time in one session: puts each test's actors on computers, checks that they have what
/// the actors need, and runs the test. A test that cannot run is recorded as not run, or as skipped in a local run,
/// where the computer is the developer's own and a test that needs another is not a failure.
/// </summary>
internal sealed class UnisonTestRunner : IAsyncDisposable
{
    /// <summary>The address actors have in a local run: the computer the program runs on, reached without a host.</summary>
    internal const string ThisComputer = "this computer";

    private readonly UnisonRunSettings _settings;
    private readonly Dictionary<string, Task<Computer>> _connected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _systems = new(StringComparer.OrdinalIgnoreCase);

    public UnisonTestRunner(UnisonRunSettings settings, SessionOptions options)
    {
        _settings = settings;
        Session = new AutomationSession(options);
    }

    /// <summary>The session the tests run in.</summary>
    public AutomationSession Session { get; }

    /// <summary>
    /// Learns the system of every computer given when a test's actor needs one, so that actors go to computers that suit
    /// them.
    /// </summary>
    public async Task LearnSystemsAsync(IEnumerable<DeclaredTest> tests, CancellationToken cancellation)
    {
        if (_settings.Local || !tests.Any(test => (test.Info.Actors ?? []).Any(actor => actor.Os is not null)))
            return;
        foreach (string address in _settings.Computers)
        {
            try
            {
                if ((await ConnectAsync(address, cancellation).ConfigureAwait(false)).Info?.Os is { } system)
                    _systems[address] = system;
            }
#pragma warning disable CA1031 // A computer not reached is placed as any other; its test says why it did not run.
            catch (Exception) { }
#pragma warning restore CA1031
        }
    }

    /// <summary>
    /// Runs tests in order: each class's set-up (<see cref="UnisonBeforeAllAttribute"/>) before its first test and its
    /// tear-down (<see cref="UnisonAfterAllAttribute"/>) after its last, stopping at the first failure when the run fails
    /// fast. Says when each test starts and how it ended, and what went wrong outside the tests.
    /// </summary>
    public async Task RunAllAsync(
        IReadOnlyList<DeclaredTest> tests,
        Func<DeclaredTest, Task>? started,
        Func<DeclaredTest, TestResult, Task> ended,
        Action<string> problem,
        CancellationToken cancellation
    )
    {
        if (tests.Count == 0)
            return;
        Assembly assembly = tests[0].Method.Module.Assembly;
        try
        {
            string? deployed = Environment.GetEnvironmentVariable("UNISON_PREPARED_SUITE");
            if (deployed != null)
                PreparedSuite.Current.Value = PreparedSuite.Read(deployed);
            else if (_settings.Local && Environment.GetEnvironmentVariable("UNISON_SUITE_RUN") == null)
            {
                _stage = new TemporaryFolder();
                PreparedSuite.Current.Value = await PreparedSuite.PrepareAsync(assembly, _stage.Path, null, cancellation);
            }
            await LearnSystemsAsync(tests, cancellation).ConfigureAwait(false);
            await UnisonComputerContext.InitializeAsync(
                assembly,
                _settings.Local ? [ThisComputer] : _settings.Computers,
                ConnectAsync,
                Session,
                cancellation
            );
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            string message = "Preparation failed: " + exception.GetBaseException().Message;
            problem(message);
            foreach (DeclaredTest test in tests)
                await ended(test, Session.FailedBefore(test.Info, message)).ConfigureAwait(false);
            return;
        }
        bool stopped = false;
        int index = 0;
        while (index < tests.Count && !stopped && !cancellation.IsCancellationRequested)
        {
            Type? type = tests[index].Method.DeclaringType;
            List<DeclaredTest> group = [];
            while (index < tests.Count && tests[index].Method.DeclaringType == type)
                group.Add(tests[index++]);
            bool setUp = type is not null && group.Any(test => test.Info.Skip is null);
            ClassRun? shared = null;
            string? failedSetUp = null;
            if (setUp)
            {
                (shared, failedSetUp) = await PlaceClassAsync(type!, cancellation).ConfigureAwait(false);
                failedSetUp ??= await ClassStepAsync<UnisonBeforeAllAttribute>(type!, shared, cancellation).ConfigureAwait(false);
            }
            foreach (DeclaredTest test in group)
            {
                if (stopped || cancellation.IsCancellationRequested)
                    break;
                if (started is not null)
                    await started(test).ConfigureAwait(false);
                TestResult result = failedSetUp is null
                    ? await RunAsync(test, cancellation, shared).ConfigureAwait(false)
                    : Session.FailedBefore(test.Info, failedSetUp);
                await ended(test, result).ConfigureAwait(false);
                stopped = _settings.FailFast && (result.Failed || result.NotRun);
            }
            if (
                setUp && await ClassStepAsync<UnisonAfterAllAttribute>(type!, shared, cancellation).ConfigureAwait(false) is { } failedTearDown
            )
            {
                Session.Note(failedTearDown);
                problem(failedTearDown);
            }
            List<AutomatedApp> classApps = [.. shared?.Apps ?? [], .. Session.TakeKeptForClass()];
            await CloseAsync(classApps, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A class whose set-up takes a <see cref="UnisonTestContext"/>: its actors (those declared on the class) placed once,
    /// the context its set-up and tear-down are given, and the apps its set-up started, which its tests share and which
    /// close after its tear-down.
    /// </summary>
    internal sealed class ClassRun(TestInfo info, IReadOnlyDictionary<string, IReadOnlyList<string>> placed)
    {
        public TestInfo Info { get; } = info;

        public IReadOnlyDictionary<string, IReadOnlyList<string>> Placed { get; } = placed;

        public List<AutomatedApp> Apps { get; } = [];
    }

    private static MethodInfo? ClassStep<TStep>(Type type)
        where TStep : Attribute
    {
        const BindingFlags statics = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
        return type.GetMethods(statics).FirstOrDefault(each => each.GetCustomAttribute<TStep>() is not null);
    }

    /// <summary>
    /// Places a class's actors when its set-up or tear-down takes a <see cref="UnisonTestContext"/>; null when neither does.
    /// What went wrong, when they cannot be placed.
    /// </summary>
    private async Task<(ClassRun? Run, string? Problem)> PlaceClassAsync(Type type, CancellationToken cancellation)
    {
        bool takesContext = new[] { ClassStep<UnisonBeforeAllAttribute>(type), ClassStep<UnisonAfterAllAttribute>(type) }.Any(method =>
            method?.GetParameters() is [{ } first, ..] && first.ParameterType == typeof(UnisonTestContext)
        );
        if (!takesContext)
            return (null, null);
        TestInfo info = new(
            type.FullName ?? type.Name,
            $"{type.Name} set-up",
            null,
            null,
            null,
            [.. type.GetCustomAttributes<ActorAttribute>(true).Select(actor => actor.ToActor())],
            Parameters: [.. type.GetCustomAttributes<UnisonParameterAttribute>(true).Select(each => each.ToParameter())]
        );
        IReadOnlyList<TestActor> actors = info.Actors ?? [];
        (IReadOnlyDictionary<string, IReadOnlyList<string>>? placed, string? problem) = _settings.Local
            ? ActorPlan.Share(actors, ThisComputer)
            : ActorPlan.Assign(actors, _settings.Computers, _settings.Assigned, Fits);
        if (placed is null)
            return (null, $"The actors of {type.Name} could not be placed: {problem}");
        if (await RequirementProblemAsync(actors, placed, cancellation).ConfigureAwait(false) is { } unmet)
            return (null, $"{type.Name} cannot run: {unmet}");
        return (new ClassRun(info, placed), null);
    }

    /// <summary>Closes apps, those that do not close being killed with the session.</summary>
    private static async Task CloseAsync(IEnumerable<AutomatedApp> apps, CancellationToken cancellation)
    {
        foreach (AutomatedApp app in apps)
        {
            try
            {
                await app.CloseAsync(cancellation).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // An app that does not close is killed with the session.
            catch (Exception) { }
#pragma warning restore CA1031
        }
    }

    /// <summary>Runs a class's set-up or tear-down, if it has one; what went wrong, or null.</summary>
    private async Task<string?> ClassStepAsync<TStep>(Type type, ClassRun? shared, CancellationToken cancellation)
        where TStep : Attribute
    {
        MethodInfo? method = ClassStep<TStep>(type);
        if (method is null)
            return null;
        string what = typeof(TStep) == typeof(UnisonBeforeAllAttribute) ? "set-up" : "tear-down";
        cancellation.ThrowIfCancellationRequested();
        HashSet<AutomatedApp> before = [.. Session.Apps];
        try
        {
            UnisonTestContext? context = shared is null
                ? null
                : new UnisonTestContext(Session, shared.Info, shared.Placed, ConnectAsync, _settings.Parameters, cancellation);
            await UnisonTests.Invoke(method, context, Session, []).ConfigureAwait(false);
            return null;
        }
#pragma warning disable CA1031 // A class's set-up that fails fails its tests, with its error.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            string error = exception is AutomationFailedException or CheckFailedException
                ? exception.Message
                : $"{exception.GetType().Name}: {exception.Message}";
            return $"The {what} of {type.Name} ({method.Name}) failed: {error}";
        }
        finally
        {
            if (shared is not null && typeof(TStep) == typeof(UnisonBeforeAllAttribute))
                shared.Apps.AddRange(Session.Apps.Where(app => !before.Contains(app)));
        }
    }

    /// <summary>
    /// Runs a test, again when it fails and has retries left, or records why it cannot run; how it ended last. The apps
    /// an attempt started are closed when it ends: before the next attempt, and after the last unless it failed and the
    /// session keeps apps on failure (<see cref="SessionOptions.KeepOnFailure"/>). A test of a class run with <paramref name="shared"/> actors
    /// whose actors are all the class's has them on the class's computers, with the apps its set-up started.
    /// </summary>
    public async Task<TestResult> RunAsync(DeclaredTest test, CancellationToken cancellation, ClassRun? shared = null)
    {
        TestInfo info = test.Info;
        if (info.Skip is { } reason)
            return Session.Skipped(info, reason);
        IReadOnlyList<TestActor> actors = info.Actors ?? [];
        (IReadOnlyDictionary<string, IReadOnlyList<string>>? placed, string? problem) =
            shared is not null && actors.All(actor => shared.Placed.ContainsKey(actor.Name)) ? (shared.Placed, null)
            : _settings.Local ? ActorPlan.Share(actors, ThisComputer)
            : ActorPlan.Assign(actors, _settings.Computers, _settings.Assigned, Fits);
        if (placed is null)
            return CannotRun(info, problem ?? "Its actors could not be placed.", null);
        if (await RequirementProblemAsync(actors, placed, cancellation).ConfigureAwait(false) is { } unmet)
            return CannotRun(info, unmet, placed);

        int attempts = 1 + Math.Max(0, _settings.Retries ?? info.Retries ?? 0);
        TimeSpan? limit = System.Diagnostics.Debugger.IsAttached
            ? null
            : _settings.TestTimeout ?? (info.TimeoutSeconds is > 0 ? TimeSpan.FromSeconds(info.TimeoutSeconds.Value) : null);
        for (int attempt = 1; ; attempt++)
        {
            HashSet<AutomatedApp> before = [.. Session.Apps];
            TestResult result = await AttemptAsync(test, placed, limit, cancellation).ConfigureAwait(false);
            result.Attempt = attempt;
            bool last = !result.Failed || attempt >= attempts || cancellation.IsCancellationRequested;
            // The apps a test started close with it, unless it failed and the session keeps them for a look, or it kept
            // them for its class's later tests.
            if (!last || !(result.Failed && Session.Options.KeepOnFailure))
                await CloseAsync(
                        [.. Session.Apps.Where(app => !before.Contains(app) && (!last || !Session.IsKeptForClass(app)))],
                        cancellation
                    )
                    .ConfigureAwait(false);
            if (last)
                return result;
        }
    }

    private async Task<TestResult> AttemptAsync(
        DeclaredTest test,
        IReadOnlyDictionary<string, IReadOnlyList<string>> placed,
        TimeSpan? limit,
        CancellationToken cancellation
    )
    {
        TestInfo info = test.Info;
        using CancellationTokenSource running = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        UnisonTestContext context = new(Session, info, placed, ConnectAsync, _settings.Parameters, running.Token);
        try
        {
            await Session
                .TestAsync(
                    info,
                    placed,
                    async () =>
                    {
                        if ((info.Parameters ?? []).Count > 0)
                            context.Note(
                                "Parameters: "
                                    + string.Join(", ", info.Parameters!.Select(each => $"{each.Name}={context.Parameter(each.Name)}"))
                            );
                        Task body = UnisonTests.Invoke(test.Method, context, Session, test.Arguments);
                        if (limit is not { } most)
                        {
                            await body.ConfigureAwait(false);
                            return;
                        }
                        if (await Task.WhenAny(body, Task.Delay(most, cancellation)).ConfigureAwait(false) != body)
                        {
                            running.Cancel();
                            _ = body.ContinueWith(late => late.Exception, TaskScheduler.Default);
                            cancellation.ThrowIfCancellationRequested();
                            throw new TimeoutException($"The test took longer than {most.TotalSeconds:0.#} s.");
                        }
                        await body.ConfigureAwait(false);
                    }
                )
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A test's failure is its result; the next test runs.
        catch (Exception) { }
#pragma warning restore CA1031
        return Session.Tests[Session.Tests.Count - 1];
    }

    /// <summary>The computer at an address, connected once for the whole run; the session's own in a local run.</summary>
    public Task<Computer> ConnectAsync(string address, CancellationToken cancellation)
    {
        if (address == ThisComputer)
            return Task.FromResult(Session.ThisComputer);
        lock (_connected)
        {
            if (!_connected.TryGetValue(address, out Task<Computer>? computer) || computer.IsFaulted || computer.IsCanceled)
                _connected[address] = computer = Session.ConnectAsync(address, null, cancellation);
            return computer;
        }
    }

    private TemporaryFolder? _stage;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            foreach (TemporaryFolder copy in Session.ThisComputer.Instances)
                copy.Dispose();
            _stage?.Dispose();
        }
    }

    private TestResult CannotRun(TestInfo info, string reason, IReadOnlyDictionary<string, IReadOnlyList<string>>? placed) =>
        _settings.Local ? Session.Skipped(info, reason, placed) : Session.NotRun(info, reason, placed);

    private bool Fits(TestActor actor, string address) =>
        actor.Os is not { } needed
        || !_systems.TryGetValue(address, out string? system)
        || system.IndexOf(needed, StringComparison.OrdinalIgnoreCase) >= 0;

    private async Task<string?> RequirementProblemAsync(
        IReadOnlyList<TestActor> actors,
        IReadOnlyDictionary<string, IReadOnlyList<string>> placed,
        CancellationToken cancellation
    )
    {
        foreach (TestActor actor in actors.Where(actor => actor.Os is not null || (actor.Apps ?? []).Count > 0 || actor.Elevated))
        {
            foreach (string address in placed[actor.Name].Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Computer computer;
                try
                {
                    computer = await ConnectAsync(address, cancellation).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // A computer that cannot be reached is why the test did not run.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    return $"{actor.Name}'s computer {address} cannot be reached: {exception.Message}";
                }
                string? system = computer.IsThisComputer ? MachineMonitor.System() : computer.Info?.Os;
                if (actor.Os is { } os && system is { } has && has.IndexOf(os, StringComparison.OrdinalIgnoreCase) < 0)
                    return $"{actor.Name} needs {os}; {address} has {has}.";
                if (actor.Elevated && !computer.Elevated)
                    return computer.IsThisComputer
                        ? $"{actor.Name} needs administrator rights; the tests do not run as administrator."
                        : $"{actor.Name} needs a host running as administrator; {address}'s is not.";
                if ((actor.Apps ?? []).Count > 0 && !computer.IsThisComputer)
                {
                    IReadOnlyList<CatalogueApp> catalogue = await computer.CatalogueAsync(cancellation).ConfigureAwait(false);
                    if (
                        actor.Apps!.FirstOrDefault(app =>
                            catalogue.All(each => !string.Equals(each.Name, app, StringComparison.OrdinalIgnoreCase))
                        ) is
                        { } missing
                    )
                        return $"{actor.Name} needs the app {missing}; {address} does not have it.";
                }
            }
        }
        return null;
    }
}
