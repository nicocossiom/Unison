using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Server;

/// <summary>The saved setups of a server: <c>setups.json</c> in its folder.</summary>
public sealed class SetupStore(string folder)
{
    private readonly object _lock = new();

    private string File_ => Path.Combine(folder, "setups.json");

    /// <summary>Whether any setup was ever saved.</summary>
    public bool Exists => File.Exists(File_);

    /// <summary>Every setup, by name.</summary>
    public IReadOnlyList<ServerSetup> List()
    {
        lock (_lock)
            return Load();
    }

    private List<ServerSetup> Load() =>
        File.Exists(File_) ? JsonSerializer.Deserialize(File.ReadAllText(File_), ServerJson.Default.ListServerSetup) ?? [] : [];

    /// <summary>A setup by name.</summary>
    public ServerSetup Get(string name)
    {
        List<ServerSetup> all = [.. List()];
        return all.FirstOrDefault(each => string.Equals(each.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(
                $"The server has no setup \"{name}\"{(all.Count == 0 ? "; it has none yet" : "; it has: " + string.Join(", ", all.Select(each => each.Name)))}."
            );
    }

    /// <summary>Saves a setup, new or in place of the one of its name.</summary>
    public ServerSetup Save(ServerSetup setup)
    {
        if (setup.Name.Trim().Length == 0)
            throw new ArgumentException("A setup needs a name.");
        ServerSetup clean = setup with { Name = setup.Name.Trim(), ReservedBy = null };
        lock (_lock)
        {
            List<ServerSetup> all = Load();
            all.RemoveAll(each => string.Equals(each.Name, clean.Name, StringComparison.OrdinalIgnoreCase));
            all.Add(clean);
            Directory.CreateDirectory(folder);
            File.WriteAllText(
                File_,
                JsonSerializer.Serialize(
                    all.OrderBy(each => each.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                    ServerJson.Default.ListServerSetup
                )
            );
        }
        return clean;
    }

    /// <summary>Deletes a setup.</summary>
    public void Delete(string name)
    {
        lock (_lock)
        {
            List<ServerSetup> all = Load();
            if (all.RemoveAll(each => string.Equals(each.Name, name, StringComparison.OrdinalIgnoreCase)) == 0)
                throw new ArgumentException($"The server has no setup \"{name}\".");
            File.WriteAllText(File_, JsonSerializer.Serialize(all, ServerJson.Default.ListServerSetup));
        }
    }
}

/// <summary>
/// A run as the server keeps it until it ends: <c>order.json</c> in its folder. What to run, on which of a setup's
/// computers, and the apps to copy to them.
/// </summary>
/// <param name="Suite">The suite.</param>
/// <param name="Version">Its version.</param>
/// <param name="Kind">What runs its tests (<see cref="SuiteKinds"/>).</param>
/// <param name="Filter">The tests chosen.</param>
/// <param name="Tests">The tests chosen, as the suite's manifest lists them.</param>
/// <param name="Setup">The setup, resolved: a saved one as it was when the run was queued.</param>
/// <param name="Computers">The setup's computers the run uses (<see cref="ServerSetup.Slots"/>).</param>
/// <param name="Apps">The apps to copy to each computer.</param>
/// <param name="TimeoutMinutes">How long it may run.</param>
/// <param name="Recordings">Which recordings of the computers' screens it keeps.</param>
/// <param name="Parameters">The values given to its tests' parameters.</param>
/// <param name="Speed">How fast it starts going, for people watching it.</param>
/// <param name="AppWindows">How the apps are shown on every computer; null for each computer's usual (<see cref="RunRequest.AppWindows"/>).</param>
/// <param name="Retries">How many more times a failed test runs; null for each test's own.</param>
/// <param name="TestTimeoutSeconds">How long a test may take; null for each test's own.</param>
/// <param name="FailFast">Whether the run stops at the first test that fails.</param>
/// <param name="Video">Application recording profile or fps,width,quality.</param>
public sealed record RunOrder(
    string Suite,
    string Version,
    string Kind,
    TestFilter Filter,
    IReadOnlyList<TestInfo> Tests,
    ServerSetup Setup,
    IReadOnlyList<string> Computers,
    IReadOnlyList<AppDeployment> Apps,
    int TimeoutMinutes,
    ScreenRecordings Recordings = ScreenRecordings.Never,
    IReadOnlyDictionary<string, string>? Parameters = null,
    RunSpeed Speed = RunSpeed.Full,
    AppWindows? AppWindows = null,
    int? Retries = null,
    int? TestTimeoutSeconds = null,
    bool FailFast = false,
    string? Video = null
);

/// <summary>Works out what a run would be: the tests chosen, the computers they need, those it uses, and why it cannot run.</summary>
public static class RunPlanner
{
    /// <summary>The plan, and the order to queue when it can run.</summary>
    /// <param name="request">What was asked.</param>
    /// <param name="suites">The suites.</param>
    /// <param name="setups">The saved setups.</param>
    /// <param name="config">The server's configuration.</param>
    /// <param name="thisComputer">Whether runs may use the server's own desktop.</param>
    /// <param name="systemOf">
    /// The operating system of a computer of a setup, by its name there (<c>this</c>, a lab computer, <c>pool:1</c>), or
    /// null when not known before it is reached: such a computer is taken to suit any actor, and checked once reached.
    /// </param>
    public static (RunPlan Plan, RunOrder? Order) Plan(
        RunRequest request,
        SuiteStore suites,
        SetupStore setups,
        ServerConfig config,
        bool thisComputer,
        Func<string, string?>? systemOf = null
    )
    {
        bool fits(TestActor actor, string slot) =>
            actor.Os is not { } needed
            || systemOf?.Invoke(slot) is not { Length: > 0 } system
            || system.Contains(needed, StringComparison.OrdinalIgnoreCase);
        (SuiteVersion version, TestManifest manifest, BundleManifest run, string _) = suites.Get(request.Suite, request.Version);
        TestFilter filter = request.Filter ?? new TestFilter();
        List<TestInfo> tests = [.. manifest.Tests.Where(filter.Selects)];
        ServerSetup setup =
            request.Computers is { } given ? given with { Name = "" }
            : request.Setup is { Length: > 0 } name ? setups.Get(name)
            : throw new ArgumentException("Give a setup, or computers for the run.");
        string setupText = setup.Name.Length > 0 ? setup.Name : setup.Describe();
        IReadOnlyList<string> slots = setup.Slots();
        IReadOnlyList<TestParameter> parameters = RunParameters.Of(tests);
        RunPlan Refuse(string problem, int needed = 0) =>
            new(request.Suite, version.Version, tests, needed, [], setupText, problem, parameters);

        if (tests.Count == 0)
            return (Refuse($"No test of {request.Suite} matches the filter."), null);
        if (RunParameters.Problem(parameters, request.Parameters) is { } wrongValue)
            return (Refuse(wrongValue), null);
        if (setup.ThisComputer && !thisComputer)
            return (Refuse("This server does not run tests on its own desktop."), null);
        List<string> known = [.. (config.Computers ?? []).Select(each => each.Name)];
        if ((setup.Computers ?? []).FirstOrDefault(each => !known.Contains(each, StringComparer.OrdinalIgnoreCase)) is { } stranger)
            return (
                Refuse($"{stranger} is not a computer of the server; it has: {(known.Count == 0 ? "none" : string.Join(", ", known))}."),
                null
            );
        foreach (SetupVms vms in setup.Vms ?? [])
        {
            VirtualMachines.VmPoolConfig? pool = config.Vms?.FirstOrDefault(each =>
                string.Equals(each.Name, vms.Pool, StringComparison.OrdinalIgnoreCase)
            );
            if (pool is null)
                return (Refuse($"The server has no virtual machine pool \"{vms.Pool}\"."), null);
            if (vms.Count > pool.Max)
                return (Refuse($"The pool {pool.Name} starts at most {pool.Max} machines; the setup asks for {vms.Count}."), null);
        }

        Dictionary<string, IReadOnlyList<string>> assigned = new(StringComparer.OrdinalIgnoreCase);
        foreach (ActorAssignment actor in setup.Actors ?? [])
        {
            if (actor.Computers.FirstOrDefault(each => !slots.Contains(each, StringComparer.OrdinalIgnoreCase)) is { } missing)
                return (
                    Refuse($"The setup puts {actor.Actor} on {missing}, which it does not hold; it holds: {string.Join(", ", slots)}."),
                    null
                );
            assigned[actor.Actor] = actor.Computers;
        }

        // The apps the tests' actors need must be copied.
        List<AppDeployment> apps =
        [
            .. setup.Apps is null
                ? config.Apps ?? []
                : (config.Apps ?? []).Where(app => setup.Apps.Contains(app.Name, StringComparer.OrdinalIgnoreCase)),
        ];
        if (
            (setup.Apps ?? []).FirstOrDefault(name =>
                apps.All(app => !string.Equals(app.Name, name, StringComparison.OrdinalIgnoreCase))
            ) is
            { } unknownApp
        )
            return (Refuse($"The server has no app \"{unknownApp}\" to copy."), null);
        // The suite's own apps go with it; the server's are for what the suite does not carry.
        List<string> carried = [.. (run.Apps ?? []).Select(app => app.Name)];
        apps.RemoveAll(app => carried.Contains(app.Name, StringComparer.OrdinalIgnoreCase));
        foreach (TestInfo test in tests)
        {
            foreach (TestActor actor in test.Actors ?? [])
            {
                if (
                    (actor.Apps ?? []).FirstOrDefault(app =>
                        !carried.Contains(app, StringComparer.OrdinalIgnoreCase)
                        && apps.All(each => !string.Equals(each.Name, app, StringComparison.OrdinalIgnoreCase))
                    ) is
                    { } needed
                )
                    return (
                        Refuse(
                            $"{test.Name} needs the app {needed} for {actor.Name}: the suite does not carry it, nor does the server have it."
                        ),
                        null
                    );
            }
        }

        List<string> used;
        int computersNeeded;
        if (manifest.Kind == SuiteKinds.Program)
        {
            // A plain program uses every computer it is given.
            used = [.. slots];
            computersNeeded = 0;
        }
        else
        {
            IReadOnlyList<IReadOnlyList<TestActor>> needs = [.. tests.Select(test => test.Actors ?? [])];
            computersNeeded = tests.Max(test => test.ComputersNeeded);
            int computersUsable = tests.Max(test => test.ComputersUsable);
            // Computers put on the tests' actors first, then the others in order, as many as the tests can use.
            HashSet<string> actorsOfTests = new(
                needs.SelectMany(each => each).Select(actor => actor.Name),
                StringComparer.OrdinalIgnoreCase
            );
            used =
            [
                .. assigned
                    .Where(pair => actorsOfTests.Contains(pair.Key))
                    .SelectMany(pair => pair.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase),
            ];
            // If every instance has an explicit place on one PC, adding a spare VM would
            // switch Assign to distributed placement and override that shared desktop.
            if (
                used.Count == 1
                && needs
                    .SelectMany(roles => roles)
                    .All(actor => assigned.TryGetValue(actor.Name, out var pins) && pins.Count >= actor.MostComputers)
                && needs.All(roles => ActorPlan.Assign(roles, used, assigned, fits).Problem == null)
            )
                computersUsable = 1;
            foreach (string slot in slots)
            {
                if (used.Count >= computersUsable)
                    break;
                if (!used.Contains(slot, StringComparer.OrdinalIgnoreCase))
                    used.Add(slot);
            }
            used = [.. slots.Where(slot => used.Contains(slot, StringComparer.OrdinalIgnoreCase))];
            if (used.Count == 1)
            {
                // Use the same inventory predicate as assignment, including systems unknown until connection.
                computersNeeded = needs.Max(actors => ActorPlan.Requirements(actors, actor => fits(actor, used[0])).Minimum);
            }
            for (int i = 0; i < needs.Count; i++)
            {
                if (ActorPlan.Assign(needs[i], used, assigned, fits).Problem is null)
                    continue;
                // Enough computers, but too few with the system an actor needs.
                if (
                    ActorPlan.Assign(needs[i], slots, assigned).Problem is null
                    && ActorPlan.Assign(needs[i], slots, assigned, fits).Problem is { } system
                )
                {
                    string who = $"\"{tests[i].Name}\"";
                    return (Refuse($"{who}: {system} The setup has {setup.Describe()}.", computersNeeded), null);
                }
                if (ActorPlan.Assign(needs[i], slots, assigned).Problem is not null)
                {
                    string who = $"\"{tests[i].Name}\" needs";
                    string has = slots.Count == 0 ? "no computers" : $"{slots.Count} ({setup.Describe()})";
                    return (
                        Refuse(
                            $"{who} {(slots.Count > 1 ? ActorPlan.DescribeDistributed(needs[i]) : ActorPlan.Describe(needs[i]))}; the setup {(setup.Name.Length > 0 ? $"\"{setup.Name}\" " : "")}has {has}.",
                            computersNeeded
                        ),
                        null
                    );
                }
                // Assigned actors leave too few of the computers chosen: use them all.
                used = [.. slots];
            }
        }
        RunPlan plan = new(request.Suite, version.Version, tests, computersNeeded, used, setupText, null, parameters);
        RunOrder order = new(
            request.Suite,
            version.Version,
            manifest.Kind,
            filter,
            tests,
            setup,
            used,
            apps,
            request.TimeoutMinutes ?? run.TimeoutMinutes,
            request.Recordings,
            request.Parameters is { Count: > 0 } values ? values : null,
            request.Speed,
            request.AppWindows,
            request.Retries,
            request.TestTimeoutSeconds,
            request.FailFast,
            request.Video is null ? null : VideoSettings.Parse(request.Video).ToString()
        );
        return (plan, order);
    }
}
