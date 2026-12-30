using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>
/// Declares a Unison test: a method taking a <see cref="UnisonTestContext"/> (or nothing) and returning a task, static or of a
/// class with a constructor without parameters. With <see cref="UnisonCaseAttribute"/> it takes each case's arguments
/// after the context. The build lists it in the project's manifest, so that servers and the Studio show it without
/// running anything; <see cref="UnisonTests.RunAsync(string[], SessionOptions)"/> runs it.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class UnisonTestAttribute(string? name = null) : Attribute
{
    /// <summary>Its name, in words; the method's name when null.</summary>
    public string? Name { get; } = name;

    /// <summary>What it checks.</summary>
    public string? Description { get; set; }

    /// <summary>The scenario it belongs to.</summary>
    public string? Scenario { get; set; }

    /// <summary>Words to choose tests by.</summary>
    public string[] Tags { get; set; } = [];

    /// <summary>
    /// Why it is not run: set, it is recorded as skipped with this reason. A test that finds out while it runs that it
    /// does not apply calls <see cref="AutomationSession.Skip"/> instead.
    /// </summary>
    public string? Skip { get; set; }

    /// <summary>Whether it runs only when a run names it by its id or name, never with all tests, a tag or a scenario.</summary>
    public bool Explicit { get; set; }

    /// <summary>How many more times it runs when it fails; a run's own retries count instead when it gives them.</summary>
    public int Retries { get; set; }

    /// <summary>How long it may take, in seconds, before it fails; none when 0, unless the run gives one.</summary>
    public int TimeoutSeconds { get; set; }
}

/// <summary>
/// A case of a test: the test runs once for each, with the case's arguments after its context. Arguments are constants:
/// text, numbers, true or false, characters and enum values.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class UnisonCaseAttribute(params object?[] arguments) : Attribute
{
    /// <summary>The arguments the test takes in this case.</summary>
    public IReadOnlyList<object?> Arguments { get; } = arguments ?? [null];

    /// <summary>The case's name, in words; the test's name and the arguments when null.</summary>
    public string? Name { get; set; }
}

/// <summary>
/// A static method of a test class run once before the first of its tests in a run: taking a
/// <see cref="UnisonTestContext"/>, an <see cref="AutomationSession"/> or nothing, and returning a task. When it fails, the
/// class's tests fail without running, with its error.
/// <para>
/// Taking a <see cref="UnisonTestContext"/>, it is given the actors declared on the class, placed once for all its tests:
/// the apps it starts (kept in static fields) are shared by the class's tests, which have the same computers, and close
/// after the class's last test and its tear-down. Its tests then go on from where the one before left the apps.
/// </para>
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class UnisonBeforeAllAttribute : Attribute;

/// <summary>
/// A static method of a test class run once after the last of its tests in a run, even when they failed: taking a
/// <see cref="UnisonTestContext"/> (the class's, as <see cref="UnisonBeforeAllAttribute"/> says), an
/// <see cref="AutomationSession"/> or nothing, and returning a task. Its failure goes into the session's timeline.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class UnisonAfterAllAttribute : Attribute;

/// <summary>
/// A role a test needs computers for, such as <c>operator</c>: on a test, or on its class for each test of it.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class ActorAttribute(string name) : Attribute
{
    /// <summary>The role's name.</summary>
    public string Name { get; } = name;

    /// <summary>How many instances of it the test uses; 1 by default.</summary>
    public int Count { get; set; } = 1;

    /// <summary>How its instances are put on computers: each on its own (the default), all on one, or spread.</summary>
    public ActorPlacement Placement { get; set; }

    /// <summary>Text the computer's operating system must contain, such as "Windows 11".</summary>
    public string? Os { get; set; }

    /// <summary>The apps the computer's host must have in its catalogue.</summary>
    public string[] Apps { get; set; } = [];

    /// <summary>
    /// Whether the computer's host must run as administrator: what it launches does too, and it can put faults on the
    /// computer's network. A run whose tests need it starts its computers' hosts so.
    /// </summary>
    public bool Elevated { get; set; }

    /// <summary>
    /// Whether each instance needs a computer to itself: its app cannot run twice on one computer (one instance at a
    /// time, a fixed port, shared settings). A run with one computer for the test skips it, saying why.
    /// </summary>
    public bool OwnComputer { get; set; }

    internal TestActor ToActor() => new(Name, Math.Max(1, Count), Placement, Os, Apps.Length > 0 ? Apps : null, Elevated, OwnComputer);
}

/// <summary>
/// A value a test takes from its run, such as which of several settings it runs with: on a test, or on its class for
/// each test of it. The manifest lists it, a run gives it (the Studio's Run page, <c>unison test --param
/// name=value</c>, <c>RunRequest.Parameters</c>), and the test reads it with <see cref="UnisonTestContext.Parameter"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class UnisonParameterAttribute(string name, string defaultValue = "") : Attribute
{
    /// <summary>Its name.</summary>
    public string Name { get; } = name;

    /// <summary>Its value when the run gives none.</summary>
    public string Default { get; } = defaultValue;

    /// <summary>The values it may take; any when empty.</summary>
    public string[] Choices { get; set; } = [];

    /// <summary>What it changes, in words.</summary>
    public string? Description { get; set; }

    internal TestParameter ToParameter() => new(Name, Default, Choices.Length > 0 ? Choices : null, Description);
}

/// <summary>The values a server gave a run's parameters.</summary>
internal static class UnisonParameters
{
    /// <summary>The parameters in <c>UNISON_PARAMETERS</c>' JSON, by name.</summary>
    internal static IReadOnlyDictionary<string, string> Read(string? json)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        if (json is { Length: > 0 })
        {
            foreach (
                KeyValuePair<string, string> pair in System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? []
            )
                values[pair.Key] = pair.Value;
        }
        return values;
    }
}

/// <summary>What a declared test is given: its session, the computers of its actors, and its parameters.</summary>
public sealed class UnisonTestContext
{
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _actors;
    private readonly Func<string, CancellationToken, Task<Computer>> _connect;
    private readonly IReadOnlyDictionary<string, string> _parameters;

    internal UnisonTestContext(
        AutomationSession session,
        TestInfo info,
        IReadOnlyDictionary<string, IReadOnlyList<string>> actors,
        Func<string, CancellationToken, Task<Computer>> connect,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken cancellation
    )
    {
        Session = session;
        Info = info;
        _actors = actors;
        _connect = connect;
        _parameters = parameters;
        Cancellation = cancellation;
    }

    /// <summary>
    /// A parameter's value: the one the run gave, else the default it declares. Only parameters the test declares
    /// (<see cref="UnisonParameterAttribute"/>) may be read.
    /// </summary>
    public string Parameter(string name)
    {
        TestParameter declared =
            (Info.Parameters ?? []).FirstOrDefault(each => string.Equals(each.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(
                $"The test declares no parameter \"{name}\"{((Info.Parameters ?? []).Count == 0 ? "" : "; it has: " + string.Join(", ", Info.Parameters!.Select(each => each.Name)))}."
            );
        return _parameters.TryGetValue(declared.Name, out string? given) ? given : declared.Default;
    }

    /// <summary>A parameter's value as a number, invariant culture.</summary>
    public double NumberParameter(string name) => double.Parse(Parameter(name), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The session: steps, notes, metrics, evidence.</summary>
    public AutomationSession Session { get; }

    /// <summary>The test, as its manifest lists it.</summary>
    public TestInfo Info { get; }

    /// <summary>Stops the test when the run is stopped.</summary>
    public CancellationToken Cancellation { get; }

    /// <summary>The addresses of an actor's instances, one per instance; instances that share a computer repeat its address.</summary>
    public IReadOnlyList<string> AddressesOf(string actor) =>
        _actors.TryGetValue(actor, out IReadOnlyList<string>? addresses)
            ? addresses
            : throw new ArgumentException($"The test declares no actor \"{actor}\"; it has: {string.Join(", ", _actors.Keys)}.");

    /// <summary>The computer of an actor's instance, from 0, connected once for the whole run.</summary>
    public Task<Computer> ComputerAsync(string actor, int instance = 0)
    {
        IReadOnlyList<string> addresses = AddressesOf(actor);
        if (instance < 0 || instance >= addresses.Count)
            throw new ArgumentOutOfRangeException(nameof(instance), $"{actor} has {addresses.Count} instances.");
        return _connect(addresses[instance], Cancellation);
    }

    private readonly Dictionary<(string, int), UnisonActor> _instances = [];

    public async Task<UnisonActor> ActorAsync(string name, int instance = 0)
    {
        Computer computer = await ComputerAsync(name, instance).ConfigureAwait(false);
        lock (_instances)
        {
            var key = (name.ToUpperInvariant(), instance);
            if (!_instances.TryGetValue(key, out UnisonActor? actor))
                _instances[key] = actor = new UnisonActor(computer, Cancellation);
            return actor;
        }
    }

    /// <summary>The computers of all of an actor's instances.</summary>
    public async Task<IReadOnlyList<Computer>> ComputersAsync(string actor)
    {
        List<Computer> computers = [];
        for (int i = 0; i < AddressesOf(actor).Count; i++)
            computers.Add(await ComputerAsync(actor, i).ConfigureAwait(false));
        return computers;
    }

    /// <summary>Begins a step of the test.</summary>
    public Task StepAsync(string name) => Session.StepAsync(name);

    /// <summary>
    /// Keeps an app the test started open for the later tests of its class (a user signed in on demand): it closes after
    /// the class's tear-down instead of when the test ends.
    /// </summary>
    public void KeepForClass(AutomatedApp app) => Session.KeepForClass(app);

    /// <summary>Writes a note into the test's timeline.</summary>
    public void Note(string text) => Session.Note(text);

    /// <summary>Waits until a condition holds: <see cref="AutomationSession.WaitUntilAsync(Func{Task{bool}}, string, TimeSpan?, CancellationToken)"/>.</summary>
    public Task WaitUntilAsync(Func<Task<bool>> condition, string what, TimeSpan? within = null) =>
        Session.WaitUntilAsync(condition, what, within, Cancellation);

    /// <summary>Runs checks until they all hold: <see cref="AutomationSession.WaitUntilAsync(Func{Task}, string, TimeSpan?, CancellationToken)"/>.</summary>
    public Task WaitUntilAsync(Func<Task> checks, string what, TimeSpan? within = null) =>
        Session.WaitUntilAsync(checks, what, within, Cancellation);

    /// <summary>Reads a value until it is as wanted: <see cref="AutomationSession.WaitForAsync{T}"/>.</summary>
    public Task<T> WaitForAsync<T>(Func<Task<T>> read, Func<T, bool> wanted, string what, TimeSpan? within = null) =>
        Session.WaitForAsync(read, wanted, what, within, Cancellation);

    /// <summary>Asks a condition for a while, failing as soon as it does not hold: <see cref="AutomationSession.StaysTrueAsync(Func{Task{bool}}, string, TimeSpan, CancellationToken)"/>.</summary>
    public Task StaysTrueAsync(Func<Task<bool>> condition, string what, TimeSpan during) =>
        Session.StaysTrueAsync(condition, what, during, Cancellation);

    /// <summary>Runs checks for a while, failing as soon as one fails: <see cref="AutomationSession.StaysTrueAsync(Func{Task}, string, TimeSpan, CancellationToken)"/>.</summary>
    public Task StaysTrueAsync(Func<Task> checks, string what, TimeSpan during) =>
        Session.StaysTrueAsync(checks, what, during, Cancellation);
}

/// <summary>
/// Runs a project's declared tests: its program's whole <c>Main</c> is <c>return await UnisonTests.RunAsync(args);</c>.
/// With <c>--list</c> it prints the manifest as JSON. Otherwise it runs the tests chosen (<c>--test</c> id, name or
/// pattern, <c>--tag</c>, <c>--exclude-tag</c>, <c>--scenario</c>, each repeatable, or <c>UNISON_FILTER</c> from
/// a server). Given no computer, every actor runs on the computer the program runs on, without a host, and a test that
/// cannot run there is skipped, saying why. Given computers (<c>--computer</c>, repeatable, or
/// <c>UNISON_COMPUTERS</c>, with actors assigned by <c>--actor name=address</c> or <c>UNISON_ACTORS</c>),
/// a test whose actors cannot be placed is recorded as not run. Parameters are given by <c>--param name=value</c> or
/// <c>UNISON_PARAMETERS</c>; <c>--retries</c>, <c>--test-timeout</c> (seconds) and <c>--fail-fast</c> are
/// described by <see cref="UnisonRunSettings"/>. 0 when no test failed or was not run.
/// </summary>
public static class UnisonTests
{
    /// <summary>The declared tests of an assembly, as its manifest lists them.</summary>
    public static IReadOnlyList<TestInfo> Discover(Assembly assembly) => [.. Find(assembly).Select(each => each.Info)];

    internal static IEnumerable<DeclaredTest> Find(Assembly assembly)
    {
        // Bind the same generated test descriptions that clients read to their executable methods.
        string? json = assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "Unison.Tests")
            ?.Value;
        var descriptions =
            json == null
                ? null
                : System
                    .Text.Json.JsonSerializer.Deserialize(json, DriverJson.Default.TestManifest)
                    ?.Tests.ToDictionary(info => info.Id, StringComparer.Ordinal);
        TestInfo Description(string id, Func<TestInfo> fallback)
        {
            if (descriptions == null)
                return fallback();
            if (!descriptions.TryGetValue(id, out TestInfo? info))
                throw new InvalidOperationException($"The generated test manifest lacks {id}. Rebuild the test project.");
            return info with { Code = null, File = null, Line = null };
        }
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException partial)
        {
            types = [.. partial.Types.Where(type => type is not null).Select(type => type!)];
        }
        foreach (Type type in types.OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            const BindingFlags all =
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (MethodInfo method in type.GetMethods(all).OrderBy(method => method.MetadataToken))
            {
                if (method.GetCustomAttribute<UnisonTestAttribute>() is not { } test)
                    continue;
                string id = $"{type.FullName}.{method.Name}";
                List<UnisonCaseAttribute> cases = [.. method.GetCustomAttributes<UnisonCaseAttribute>()];
                if (cases.Count == 0)
                {
                    yield return new DeclaredTest(Description(id, () => Describe(type, method, test)), method, []);
                    continue;
                }
                foreach (UnisonCaseAttribute each in cases)
                {
                    string text = TestCases.Text(each.Arguments);
                    string caseId = $"{id}({text})";
                    yield return new DeclaredTest(
                        Description(
                            caseId,
                            () =>
                            {
                                TestInfo info = Describe(type, method, test);
                                return info with { Id = caseId, Name = each.Name ?? $"{info.Name} ({text})", Case = text };
                            }
                        ),
                        method,
                        [.. each.Arguments]
                    );
                }
            }
        }
    }

    private static TestInfo Describe(Type type, MethodInfo method, UnisonTestAttribute test)
    {
        List<TestActor> actors = [.. method.GetCustomAttributes<ActorAttribute>().Select(actor => actor.ToActor())];
        foreach (ActorAttribute inherited in type.GetCustomAttributes<ActorAttribute>(true))
        {
            if (actors.All(actor => !string.Equals(actor.Name, inherited.Name, StringComparison.OrdinalIgnoreCase)))
                actors.Add(inherited.ToActor());
        }
        List<TestParameter> parameters = [.. method.GetCustomAttributes<UnisonParameterAttribute>().Select(each => each.ToParameter())];
        foreach (UnisonParameterAttribute inherited in type.GetCustomAttributes<UnisonParameterAttribute>(true))
        {
            if (parameters.All(each => !string.Equals(each.Name, inherited.Name, StringComparison.OrdinalIgnoreCase)))
                parameters.Add(inherited.ToParameter());
        }
        return new TestInfo(
            $"{type.FullName}.{method.Name}",
            test.Name ?? method.Name,
            test.Description,
            test.Scenario,
            test.Tags.Length > 0 ? test.Tags : null,
            actors.Count > 0 ? actors : null,
            Parameters: parameters.Count > 0 ? parameters : null,
            Skip: test.Skip,
            Explicit: test.Explicit,
            Retries: test.Retries > 0 ? test.Retries : null,
            TimeoutSeconds: test.TimeoutSeconds > 0 ? test.TimeoutSeconds : null
        );
    }

    /// <summary>Lists or runs the declared tests of the program calling it.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static Task<int> RunAsync(string[] args, SessionOptions? options = null) =>
        RunAsync(Assembly.GetCallingAssembly(), args, options);

    /// <summary>Lists or runs the declared tests of an assembly.</summary>
    public static async Task<int> RunAsync(
        Assembly assembly,
        string[] args,
        SessionOptions? options = null,
        CancellationToken cancellation = default
    )
    {
        List<DeclaredTest> tests = [.. Find(assembly)];
        if (args.Contains("--list"))
        {
            Console.WriteLine(
                System.Text.Json.JsonSerializer.Serialize(
                    new TestManifest(SuiteKinds.Declared, [.. tests.Select(each => each.Info)]),
                    DriverJson.Default.TestManifest
                )
            );
            return 0;
        }

        if (args is ["--prepare", _, ..] && args.Length <= 3)
        {
            try
            {
                await PreparedSuite.PrepareAsync(assembly, System.IO.Path.GetFullPath(args[1]), args.ElementAtOrDefault(2), cancellation);
                return 0;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Console.Error.WriteLine($"Preparation failed: {exception.GetBaseException().Message}");
                return 1;
            }
        }
        if (args.Contains("--prepare"))
            throw new ArgumentException("Usage: --prepare <empty directory> [runtime identifier]");
        if (UnisonTestSettings.Apply(args) is { } unusable)
        {
            Console.Error.WriteLine(unusable);
            return 2;
        }
        TestFilter filter = Filter(args);
        List<DeclaredTest> chosen = [.. tests.Where(each => filter.Selects(each.Info))];
        UnisonRunSettings settings;
        try
        {
            settings = UnisonRunSettings.Read(args);
        }
        catch (ArgumentException given)
        {
            Console.Error.WriteLine(given.Message);
            return 2;
        }
        if (chosen.Count == 0)
        {
            Console.Error.WriteLine(tests.Count == 0 ? "The program declares no tests ([UnisonTest])." : "No test matches the filter.");
            return 2;
        }
        if (RunParameters.Problem(RunParameters.Of(chosen.Select(each => each.Info)), settings.Parameters) is { } wrong)
        {
            Console.Error.WriteLine(wrong);
            return 2;
        }

        await using UnisonTestRunner runner = new(settings, Titled(options, assembly));
        int failed = 0;
        await runner
            .RunAllAsync(
                chosen,
                null,
                (test, result) =>
                {
                    if (result.Failed || result.NotRun)
                        failed++;
                    string outcome = result.NotRun ? "NOT RUN" : result.Outcome.ToUpperInvariant();
                    string attempts = result.Attempt > 1 ? $" (attempt {result.Attempt})" : "";
                    Console.WriteLine($"{outcome} {test.Info.Name}{attempts}{(result.Error is { } error ? ": " + error : "")}");
                    return Task.CompletedTask;
                },
                problem => Console.Error.WriteLine(problem),
                cancellation
            )
            .ConfigureAwait(false);
        return failed == 0 ? 0 : 1;
    }

    /// <summary>The options of a run of an assembly's tests: titled with the assembly's name unless they say.</summary>
    internal static SessionOptions Titled(SessionOptions? options, Assembly assembly)
    {
        options ??= new SessionOptions();
        if (options.Title == new SessionOptions().Title)
            options.Title = assembly.GetName().Name ?? options.Title;
        return options;
    }

    /// <summary>Calls a test, or a class's set-up, with what it takes: a context or a session, then a case's arguments.</summary>
    internal static async Task Invoke(
        MethodInfo method,
        UnisonTestContext? context,
        AutomationSession session,
        IReadOnlyList<object?> arguments
    )
    {
        object? target = method.IsStatic ? null : Activator.CreateInstance(method.DeclaringType!, true);
        try
        {
            ParameterInfo[] parameters = method.GetParameters();
            List<object?> given = [];
            int first = 0;
            if (parameters.Length > 0 && parameters[0].ParameterType == typeof(UnisonTestContext) && context is not null)
            {
                given.Add(context);
                first = 1;
            }
            else if (parameters.Length > 0 && parameters[0].ParameterType == typeof(AutomationSession))
            {
                given.Add(session);
                first = 1;
            }
            if (parameters.Length - first != arguments.Count)
                throw new InvalidOperationException(
                    $"{method.Name} must take {(context is null ? "an AutomationSession" : "a UnisonTestContext, an AutomationSession")} or nothing"
                        + (arguments.Count > 0 ? $", then the {arguments.Count} arguments of its cases." : ".")
                );
            for (int i = 0; i < arguments.Count; i++)
                given.Add(TestCases.Convert(arguments[i], parameters[first + i].ParameterType));
            object? returned;
            try
            {
                returned = method.Invoke(target, [.. given]);
            }
            catch (TargetInvocationException thrown) when (thrown.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(thrown.InnerException).Throw();
                throw;
            }
            if (returned is Task task)
                await task.ConfigureAwait(false);
            else if (returned is ValueTask valueTask)
                await valueTask.ConfigureAwait(false);
        }
        finally
        {
            if (target is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (target is IDisposable disposable)
                disposable.Dispose();
        }
    }

    private static TestFilter Filter(string[] args)
    {
        List<string> tests = [.. Values(args, "--test")];
        List<string> tags = [.. Values(args, "--tag")];
        List<string> excluded = [.. Values(args, "--exclude-tag")];
        List<string> scenarios = [.. Values(args, "--scenario")];
        if (
            tests.Count == 0
            && tags.Count == 0
            && excluded.Count == 0
            && scenarios.Count == 0
            && Environment.GetEnvironmentVariable("UNISON_FILTER") is { Length: > 0 } given
        )
            return System.Text.Json.JsonSerializer.Deserialize(given, DriverJson.Default.TestFilter) ?? new TestFilter();
        return new TestFilter(tests, tags, excluded, scenarios);
    }

    internal static IEnumerable<string> Values(string[] args, string name)
    {
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--")
                yield break;
            if (args[i] == name)
                yield return args[++i];
        }
    }

    /// <summary>Whether a flag without a value is given.</summary>
    internal static bool Has(string[] args, string name) => args.TakeWhile(each => each != "--").Contains(name);
}

/// <summary>
/// The cases of a test (<see cref="UnisonCaseAttribute"/>): their arguments as text, which a case's id and name end with,
/// written as the manifest's generator writes them.
/// </summary>
internal static class TestCases
{
    /// <summary>Arguments as C# writes them, separated by commas.</summary>
    public static string Text(IReadOnlyList<object?> arguments) => string.Join(", ", arguments.Select(Literal));

    private static string Literal(object? value) =>
        value switch
        {
            null => "null",
            string text => Quote(text, '"'),
            char one => Quote(one.ToString(), '\''),
            bool flag => flag ? "true" : "false",
            Enum named => named.ToString(),
            float single => single.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            double number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            IFormattable number => number.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };

    private static string Quote(string text, char mark)
    {
        System.Text.StringBuilder quoted = new();
        quoted.Append(mark);
        foreach (char each in text)
        {
            switch (each)
            {
                case '\\':
                    quoted.Append("\\\\");
                    break;
                case '\n':
                    quoted.Append("\\n");
                    break;
                case '\r':
                    quoted.Append("\\r");
                    break;
                case '\t':
                    quoted.Append("\\t");
                    break;
                case < ' ':
                    quoted.Append("\\u").Append(((int)each).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    break;
                default:
                    if (each == mark)
                        quoted.Append('\\');
                    quoted.Append(each);
                    break;
            }
        }
        return quoted.Append(mark).ToString();
    }

    /// <summary>An argument as the type of the parameter it goes to: an int constant to a long or an enum, for instance.</summary>
    public static object? Convert(object? value, Type type)
    {
        Type target = Nullable.GetUnderlyingType(type) ?? type;
        if (value is null || target.IsInstanceOfType(value))
            return value;
        if (target.IsEnum)
            return Enum.ToObject(target, value);
        return System.Convert.ChangeType(value, target, System.Globalization.CultureInfo.InvariantCulture);
    }
}
