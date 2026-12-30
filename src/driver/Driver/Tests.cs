using System;
using System.Collections.Generic;
using System.Linq;

namespace Unison.Driver;

/// <summary>How an actor's instances are put on computers.</summary>
public enum ActorPlacement
{
    /// <summary>Each instance on a computer of its own.</summary>
    Apart,

    /// <summary>Every instance on one computer.</summary>
    Together,

    /// <summary>
    /// Each instance on a computer of its own when the run has enough; otherwise the instances take turns on the
    /// computers there are, down to all on one.
    /// </summary>
    Spread,
}

/// <summary>
/// A role a test needs computers for, such as <c>operator</c> or <c>supervisor</c>: how many of it, what a computer
/// for it must have, and how its instances are put on computers.
/// </summary>
/// <param name="Name">The role's name.</param>
/// <param name="Count">How many instances of it the test uses.</param>
/// <param name="Placement">How its instances are put on computers.</param>
/// <param name="Os">Text the computer's operating system must contain, such as "Windows 11"; null for any.</param>
/// <param name="Apps">The apps the computer's host must have in its catalogue.</param>
/// <param name="Elevated">Whether the computer's host must run as administrator, as faults on the network need.</param>
/// <param name="OwnComputer">
/// Whether each instance needs a computer to itself, as an app that cannot run twice on one computer does: a run that
/// puts every actor on one computer passes the test over.
/// </param>
public sealed record TestActor(
    string Name,
    int Count = 1,
    ActorPlacement Placement = ActorPlacement.Apart,
    string? Os = null,
    IReadOnlyList<string>? Apps = null,
    bool Elevated = false,
    bool OwnComputer = false
)
{
    /// <summary>The fewest computers it runs on.</summary>
    public int FewestComputers => Placement == ActorPlacement.Apart || OwnComputer ? Math.Max(1, Count) : 1;

    /// <summary>The most computers it runs on, when a run has them.</summary>
    public int MostComputers => Placement == ActorPlacement.Together && !OwnComputer ? 1 : Math.Max(1, Count);
}

/// <summary>
/// A value a test takes from its run, such as which of several settings it runs with: given when the run starts, its
/// default otherwise. Servers and clients pass it through without knowing what it means.
/// </summary>
/// <param name="Name">Its name.</param>
/// <param name="Default">Its value when the run gives none.</param>
/// <param name="Choices">The values it may take; any when null.</param>
/// <param name="Description">What it changes, in words.</param>
public sealed record TestParameter(string Name, string Default = "", IReadOnlyList<string>? Choices = null, string? Description = null)
{
    /// <summary>Why a value does not suit it; null when it does.</summary>
    public string? Problem(string value) =>
        (Choices ?? []).Count == 0 || Choices!.Contains(value, StringComparer.OrdinalIgnoreCase)
            ? null
            : $"{Name} takes {string.Join(", ", Choices!)}; not {value}.";
}

/// <summary>The values of a run's parameters: what a run is given, checked against what its tests declare.</summary>
public static class RunParameters
{
    /// <summary>The environment variable holding the values given to a run's program, as JSON: <c>{"name":"value"}</c>.</summary>
    public const string Variable = "UNISON_PARAMETERS";

    /// <summary>
    /// The parameters of several tests as one list, by name: the first test's declaration of each, its choices the
    /// ones every declaration allows, and its default empty when the tests' defaults differ: a run that gives no value
    /// leaves each test its own.
    /// </summary>
    public static IReadOnlyList<TestParameter> Of(IEnumerable<TestInfo> tests) =>
        [
            .. tests
                .SelectMany(test => test.Parameters ?? [])
                .GroupBy(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    TestParameter first = group.First();
                    if (group.Any(parameter => parameter.Default != first.Default))
                        first = first with { Default = "" };
                    return group.Any(parameter => (parameter.Choices ?? []).Count > 0)
                        ? first with
                        {
                            Choices =
                            [
                                .. group
                                    .Where(parameter => (parameter.Choices ?? []).Count > 0)
                                    .Select(parameter => (IEnumerable<string>)parameter.Choices!)
                                    .Aggregate((all, each) => all.Intersect(each, StringComparer.OrdinalIgnoreCase)),
                            ],
                        }
                        : first;
                }),
        ];

    /// <summary>
    /// What a run gives a parameter, in words: the value given, its default, or "each test's default" when the
    /// tests' defaults differ.
    /// </summary>
    public static string Describe(TestParameter parameter, IReadOnlyDictionary<string, string>? given) =>
        given?.FirstOrDefault(pair => string.Equals(pair.Key, parameter.Name, StringComparison.OrdinalIgnoreCase)).Value is { } value
            ? $"{parameter.Name}={value}"
        : parameter.Default.Length > 0 ? $"{parameter.Name}={parameter.Default}"
        : $"{parameter.Name}: each test's default";

    /// <summary>Why values given do not suit the parameters declared; null when they do.</summary>
    public static string? Problem(IReadOnlyList<TestParameter> declared, IReadOnlyDictionary<string, string>? given)
    {
        foreach (KeyValuePair<string, string> value in given ?? new Dictionary<string, string>())
        {
            TestParameter? parameter = declared.FirstOrDefault(each =>
                string.Equals(each.Name, value.Key, StringComparison.OrdinalIgnoreCase)
            );
            if (parameter is null)
                return declared.Count == 0
                    ? $"No test chosen takes the parameter {value.Key}."
                    : $"No test chosen takes the parameter {value.Key}; they take: {string.Join(", ", declared.Select(each => each.Name))}.";
            if (parameter.Problem(value.Value) is { } wrong)
                return wrong;
        }
        return null;
    }

    /// <summary>Reads <c>name=value</c> pairs, as command lines give them.</summary>
    public static IReadOnlyDictionary<string, string> Parse(IEnumerable<string> pairs)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in pairs)
        {
            int equals = pair.IndexOf('=');
            if (equals <= 0)
                throw new ArgumentException($"A parameter is name=value, not {pair}.");
            values[pair.Substring(0, equals).Trim()] = pair.Substring(equals + 1);
        }
        return values;
    }
}

/// <summary>A test of a suite, as its manifest lists it: known without running anything.</summary>
/// <param name="Id">What names it uniquely: the full name of its method, or of the program for a plain program.</param>
/// <param name="Name">Its name, in words.</param>
/// <param name="Description">What it checks.</param>
/// <param name="Scenario">The scenario it belongs to.</param>
/// <param name="Tags">Words to choose tests by.</param>
/// <param name="Actors">The roles it needs computers for.</param>
/// <param name="Parameters">The values it takes from its run.</param>
/// <param name="Code">For a declared test, its method's source: the whole method with its attributes, de-indented.</param>
/// <param name="File">For a declared test, the file its method is in, relative to its project's folder.</param>
/// <param name="Line">For a declared test, the line its method starts on in <paramref name="File"/>, from 1.</param>
/// <param name="Skip">Why it is not run, when it is marked so: it is recorded as skipped.</param>
/// <param name="Explicit">Whether it runs only when named: by its id or name, not by a tag, a scenario or a pattern.</param>
/// <param name="Retries">How many more times it runs when it fails, unless the run says otherwise.</param>
/// <param name="TimeoutSeconds">How long it may take before it fails, unless the run says otherwise.</param>
/// <param name="Case">For a case of a test (<c>[UnisonCase]</c>), its arguments as written.</param>
public sealed record TestInfo(
    string Id,
    string Name,
    string? Description = null,
    string? Scenario = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<TestActor>? Actors = null,
    IReadOnlyList<TestParameter>? Parameters = null,
    string? Code = null,
    string? File = null,
    int? Line = null,
    string? Skip = null,
    bool Explicit = false,
    int? Retries = null,
    int? TimeoutSeconds = null,
    string? Case = null
)
{
    /// <summary>How many computers it needs at least.</summary>
    public int ComputersNeeded => ActorPlan.Requirements(Actors ?? []).Minimum;

    /// <summary>How many computers it runs on when a run has them: more than it needs when an actor spreads.</summary>
    public int ComputersUsable => ActorPlan.Requirements(Actors ?? []).Maximum;
}

/// <summary>The kinds of test suite.</summary>
public static class SuiteKinds
{
    /// <summary>Declared Unison tests: a program that lists and runs its tests itself.</summary>
    public const string Declared = "declared";

    /// <summary>A plain program: one test, passed when it exits with 0.</summary>
    public const string Program = "program";
}

/// <summary>The tests of a suite: <c>tests.json</c> beside its <c>run.json</c>.</summary>
/// <param name="Kind">One of <see cref="SuiteKinds"/>.</param>
/// <param name="Tests">Its tests.</param>
public sealed record TestManifest(string Kind, IReadOnlyList<TestInfo> Tests);

/// <summary>
/// Which tests of a suite to run: those it names, those with any of its tags, those of any of its scenarios, all of them
/// when it gives none of these; less those with any of its excluded tags. A test marked explicit runs only when named by
/// its id or name.
/// </summary>
/// <param name="Tests">Tests by id or name, or by a pattern of either with <c>*</c> and <c>?</c>.</param>
/// <param name="Tags">Tests with any of these tags.</param>
/// <param name="ExcludeTags">Tests with none of these tags.</param>
/// <param name="Scenarios">Tests of any of these scenarios.</param>
public sealed record TestFilter(
    IReadOnlyList<string>? Tests = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? ExcludeTags = null,
    IReadOnlyList<string>? Scenarios = null
)
{
    /// <summary>Whether it selects every test that is not explicit.</summary>
    public bool All =>
        (Tests ?? []).Count == 0 && (Tags ?? []).Count == 0 && (ExcludeTags ?? []).Count == 0 && (Scenarios ?? []).Count == 0;

    /// <summary>Whether it selects a test.</summary>
    public bool Selects(TestInfo test)
    {
        if (Names(test))
            return true;
        if (test.Explicit)
            return false;
        if ((ExcludeTags ?? []).Any(tag => (test.Tags ?? []).Contains(tag, StringComparer.OrdinalIgnoreCase)))
            return false;
        bool chooses = (Tests ?? []).Count > 0 || (Tags ?? []).Count > 0 || (Scenarios ?? []).Count > 0;
        return !chooses
            || (Tests ?? []).Any(pattern => IsPattern(pattern) && (Matches(pattern, test.Id) || Matches(pattern, test.Name)))
            || (Tags ?? []).Any(tag => (test.Tags ?? []).Contains(tag, StringComparer.OrdinalIgnoreCase))
            || (Scenarios ?? []).Any(scenario => string.Equals(scenario, test.Scenario, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether it names a test by its id or name.</summary>
    public bool Names(TestInfo test) =>
        (Tests ?? []).Any(each =>
            string.Equals(each, test.Id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(each, test.Name, StringComparison.OrdinalIgnoreCase)
        );

    private static bool IsPattern(string text) => text.IndexOfAny(['*', '?']) >= 0;

    /// <summary>Whether text matches a pattern whose <c>*</c> stands for any characters and <c>?</c> for one, ignoring case.</summary>
    private static bool Matches(string pattern, string text)
    {
        int p = 0;
        int t = 0;
        int star = -1;
        int resume = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                resume = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++resume;
            }
            else
                return false;
        }
        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }
}

/// <summary>
/// Puts a test's actors on the computers of a run: each actor takes computers assigned to it first, then computers
/// assigned to no actor, then computers assigned to actors the test does not have; a computer serves one actor. Every
/// actor gets the fewest computers it needs before an actor that spreads takes more. A run with one computer puts every
/// actor on it (<see cref="Share"/>).
/// </summary>
public static class ActorPlan
{
    /// <summary>The environment variable naming the computers of each actor: <c>actor=address,address;actor=address</c>.</summary>
    public const string Variable = "UNISON_ACTORS";

    /// <summary>
    /// A single computer may host every instance. With several computers roles have separate slots.
    /// Without an inventory, assume OS filters can share when the most specific contains all the others.
    /// </summary>
    public static (int Minimum, int Maximum) Requirements(IReadOnlyList<TestActor> actors, Func<TestActor, bool>? fitsOne = null)
    {
        int maximum = actors.Sum(actor => actor.MostComputers);
        if (maximum < 2)
            return (maximum, maximum);
        string system = actors.Select(actor => actor.Os ?? "").MaxBy(os => os.Length)!;
        bool shared =
            ExclusiveActor(actors) == null
            && actors.All(fitsOne ?? (actor => actor.Os == null || system.Contains(actor.Os, StringComparison.OrdinalIgnoreCase)));
        return (shared ? 1 : actors.Sum(actor => actor.FewestComputers), maximum);
    }

    private static TestActor? ExclusiveActor(IReadOnlyList<TestActor> actors) =>
        actors.FirstOrDefault(actor => actor.OwnComputer && (actors.Count > 1 || actor.Count > 1));

    /// <summary>The computers of each actor, or why there are too few.</summary>
    /// <param name="actors">The actors to place.</param>
    /// <param name="computers">The computers, in order.</param>
    /// <param name="assigned">Computers given to actors by name; may hold actors the test does not have.</param>
    /// <param name="fits">
    /// Whether a computer suits an actor (has the system it needs); every computer suits every actor when null. Actors
    /// with needs are placed first, so that others do not take the only computers that suit them.
    /// </param>
    public static (IReadOnlyDictionary<string, IReadOnlyList<string>>? Placed, string? Problem) Assign(
        IReadOnlyList<TestActor> actors,
        IReadOnlyList<string> computers,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? assigned = null,
        Func<TestActor, string, bool>? fits = null
    )
    {
        if (computers.Count == 1)
        {
            string only = computers[0];
            if (fits is not null && actors.FirstOrDefault(actor => !fits(actor, only)) is { } unsuited)
                return (
                    null,
                    unsuited.Os is { } os
                        ? $"{unsuited.Name} needs a computer with {os}; 0 of the 1 given have it."
                        : $"{only} does not meet the requirements of {unsuited.Name}."
                );
            return Share(actors, only);
        }
        assigned ??= new Dictionary<string, IReadOnlyList<string>>();
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reserved = new(assigned.Values.SelectMany(each => each), StringComparer.OrdinalIgnoreCase);
        HashSet<string> mine = new(actors.Select(actor => actor.Name), StringComparer.OrdinalIgnoreCase);
        HashSet<string> others = new(
            assigned.Where(pair => !mine.Contains(pair.Key)).SelectMany(pair => pair.Value),
            StringComparer.OrdinalIgnoreCase
        );
        IEnumerable<string> Candidates(TestActor actor) =>
            (assigned.FirstOrDefault(pair => string.Equals(pair.Key, actor.Name, StringComparison.OrdinalIgnoreCase)).Value ?? [])
                .Concat(computers.Where(each => !reserved.Contains(each)))
                .Concat(computers.Where(others.Contains));
        void Take(TestActor actor, List<string> chosen, int upTo)
        {
            foreach (string computer in Candidates(actor))
            {
                if (chosen.Count >= upTo)
                    return;
                if (fits?.Invoke(actor, computer) != false && used.Add(computer))
                    chosen.Add(computer);
            }
        }

        List<TestActor> ordered = [.. actors.OrderBy(actor => actor.Os is null)];
        Dictionary<string, List<string>> taken = new(StringComparer.OrdinalIgnoreCase);
        foreach (TestActor actor in ordered)
        {
            List<string> chosen = [];
            Take(actor, chosen, actor.FewestComputers);
            if (chosen.Count < actor.FewestComputers && fits is not null && actor.Os is { } os)
            {
                int suit = computers.Count(computer => fits(actor, computer));
                return (
                    null,
                    $"{actor.Name} needs {(actor.FewestComputers == 1 ? "a computer" : $"{actor.FewestComputers} computers")} with {os}; "
                        + $"{suit} of the {computers.Count} given {(suit == 1 ? "has" : "have")} it."
                );
            }
            if (chosen.Count < actor.FewestComputers)
                return (
                    null,
                    $"It needs {DescribeDistributed(actors)}; {computers.Count} {(computers.Count == 1 ? "computer is" : "computers are")} given."
                );
            taken[actor.Name] = chosen;
        }
        // Every actor has the fewest it needs; actors that spread then take the computers left.
        foreach (TestActor actor in ordered.Where(actor => actor.MostComputers > actor.FewestComputers))
            Take(actor, taken[actor.Name], actor.MostComputers);

        // Instances take turns on their actor's computers: one each when it has as many computers as instances.
        Dictionary<string, IReadOnlyList<string>> placed = new(StringComparer.OrdinalIgnoreCase);
        foreach (TestActor actor in actors)
        {
            List<string> chosen = taken[actor.Name];
            placed[actor.Name] = [.. Enumerable.Range(0, Math.Max(1, actor.Count)).Select(i => chosen[i % chosen.Count])];
        }
        return (placed, null);
    }

    /// <summary>
    /// Puts every instance of a test's actors on one computer, or says why the test cannot share one: an actor needs a
    /// computer to itself (<see cref="TestActor.OwnComputer"/>) and the test has other instances.
    /// </summary>
    public static (IReadOnlyDictionary<string, IReadOnlyList<string>>? Placed, string? Problem) Share(
        IReadOnlyList<TestActor> actors,
        string computer
    )
    {
        int instances = actors.Sum(actor => Math.Max(1, actor.Count));
        if (ExclusiveActor(actors) is { } alone)
            return (null, $"{alone.Name} needs a computer to itself, and the test has {instances} instances on one computer.");
        Dictionary<string, IReadOnlyList<string>> placed = new(StringComparer.OrdinalIgnoreCase);
        foreach (TestActor actor in actors)
            placed[actor.Name] = [.. Enumerable.Repeat(computer, Math.Max(1, actor.Count))];
        return (placed, null);
    }

    /// <summary>
    /// What a test's actors take, in words: "1 to 3 computers: operator ×2, supervisor", or "1 to 3 computers: node ×3
    /// spread".
    /// </summary>
    public static string Describe(IReadOnlyList<TestActor> actors) => Describe(actors, Requirements(actors));

    internal static string DescribeDistributed(IReadOnlyList<TestActor> actors) =>
        Describe(actors, (actors.Sum(actor => actor.FewestComputers), actors.Sum(actor => actor.MostComputers)));

    private static string Describe(IReadOnlyList<TestActor> actors, (int Minimum, int Maximum) range)
    {
        string each = string.Join(
            ", ",
            actors.Select(actor =>
                actor.Count <= 1
                    ? actor.Name
                    : actor.Placement switch
                    {
                        ActorPlacement.Together => $"{actor.Name} ×{actor.Count} on one computer",
                        ActorPlacement.Spread => $"{actor.Name} ×{actor.Count} spread",
                        _ => $"{actor.Name} ×{actor.Count}",
                    }
            )
        );
        return $"{Computers(range.Minimum, range.Maximum)}" + (each.Length > 0 ? ": " + each : "");
    }

    /// <summary>A number of computers in words, or a range of them: "1 computer", "1 to 3 computers".</summary>
    public static string Computers(int fewest, int most) =>
        most > fewest ? $"{fewest} to {most} computers"
        : fewest == 1 ? "1 computer"
        : $"{fewest} computers";

    /// <summary>Writes computers per actor as <see cref="Variable"/> holds them.</summary>
    public static string Format(IReadOnlyDictionary<string, IReadOnlyList<string>> placed) =>
        string.Join(";", placed.Select(pair => $"{pair.Key}={string.Join(",", pair.Value)}"));

    /// <summary>Reads computers per actor as <see cref="Variable"/> holds them.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Parse(string? text)
    {
        Dictionary<string, IReadOnlyList<string>> placed = new(StringComparer.OrdinalIgnoreCase);
        foreach (string part in (text ?? "").Split([';'], StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = part.IndexOf('=');
            if (equals > 0)
                placed[part.Substring(0, equals).Trim()] =
                [
                    .. part.Substring(equals + 1).Split([','], StringSplitOptions.RemoveEmptyEntries).Select(each => each.Trim()),
                ];
        }
        return placed;
    }
}
