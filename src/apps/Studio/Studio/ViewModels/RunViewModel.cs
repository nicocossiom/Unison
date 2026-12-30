using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A test to tick for a run.</summary>
public sealed partial class TestChoice(RunViewModel run, TestInfo test) : ObservableObject
{
    /// <summary>The test.</summary>
    public TestInfo Test { get; } = test;

    /// <summary>Its name.</summary>
    public string Name => Test.Name;

    /// <summary>Its actors and how many computers they need, in words.</summary>
    public string Needs =>
        TestWords.Actors(Test.Actors) is { Length: > 0 } actors ? $"{actors} · {TestWords.Computers(Test)}" : TestWords.Computers(Test);

    /// <summary>Whether it runs.</summary>
    [ObservableProperty]
    public partial bool Picked { get; set; } = true;

    /// <summary>Live outcome for the currently watched run ("Pending", "Running", "Passed", "Failed", or "").</summary>
    [ObservableProperty]
    public partial string LiveOutcome { get; set; } = "";

    /// <summary>Live elapsed/final duration for the currently watched run.</summary>
    [ObservableProperty]
    public partial string LiveTook { get; set; } = "";

    public bool IsLivePassed => LiveOutcome == "Passed";
    public bool IsLiveFailed => LiveOutcome is "Failed" or "NotRun";
    public bool IsLiveRunning => LiveOutcome == "Running";
    public bool IsLivePending => LiveOutcome == "Pending";

    partial void OnLiveOutcomeChanged(string value)
    {
        OnPropertyChanged(nameof(IsLivePassed));
        OnPropertyChanged(nameof(IsLiveFailed));
        OnPropertyChanged(nameof(IsLiveRunning));
        OnPropertyChanged(nameof(IsLivePending));
    }

    partial void OnPickedChanged(bool value) => run.TestSelectionChanged();
}

/// <summary>A test start marker on the live timeline scrubber.</summary>
public sealed record TimelineMarker(string Test, string Elapsed, int StepIndex, string Outcome)
{
    public bool Passed => Outcome == "Passed";
    public bool Failed => Outcome is "Failed" or "NotRun";
    public bool Running => Outcome == "Running";
    public bool Pending => Outcome == "Pending";
    public bool CanJump => StepIndex >= 0;
}

/// <summary>A parameter of the tests picked, with the value the run gives it.</summary>
public sealed partial class ParameterChoice(RunViewModel run, TestParameter parameter) : ObservableObject
{
    /// <summary>The parameter, as the tests declare it.</summary>
    public TestParameter Parameter { get; private set; } = parameter;

    /// <summary>Its name.</summary>
    public string Name => Parameter.Name;

    /// <summary>The values it may take; empty when it takes any.</summary>
    public IReadOnlyList<string> Choices => Parameter.Choices ?? [];

    /// <summary>Whether it takes only some values, chosen from a list.</summary>
    public bool HasChoices => Choices.Count > 0;

    /// <summary>What it changes, as the tests say.</summary>
    public string Description => Parameter.Description ?? "";

    /// <summary>Whether the tests say what it changes.</summary>
    public bool HasDescription => Description.Length > 0;

    /// <summary>Its default and the values it may take, in words.</summary>
    public string Values =>
        (Parameter.Default.Length > 0 ? (UiText.Spanish ? $"predeterminado: {Parameter.Default}" : $"default {Parameter.Default}") : UiText.NoDefault)
        + (HasChoices ? $" · one of {string.Join(", ", Choices)}" : "");

    /// <summary>Whether it has no default, so the run should give it a value.</summary>
    public bool NoDefault => Parameter.Default.Length == 0;

    /// <summary>The value the run gives it.</summary>
    [ObservableProperty]
    public partial string Value { get; set; } = parameter.Default;

    partial void OnValueChanged(string value) => run.ChoicesChanged();

    /// <summary>Takes the parameter as the tests picked now declare it, keeping the value when it still suits.</summary>
    internal void Redeclare(TestParameter declared)
    {
        bool fromDefault = Value == Parameter.Default;
        Parameter = declared;
        OnPropertyChanged(nameof(Choices));
        OnPropertyChanged(nameof(HasChoices));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(Values));
        OnPropertyChanged(nameof(NoDefault));
        if (fromDefault || declared.Problem(Value) is not null)
            Value = declared.Default;
    }
}

/// <summary>A tag that picks the tests that have it.</summary>
public sealed partial class TagChoice(RunViewModel run, string tag) : ObservableObject
{
    /// <summary>The tag.</summary>
    public string Tag { get; } = tag;

    /// <summary>Whether every test with it is picked.</summary>
    [ObservableProperty]
    public partial bool Picked { get; set; }

    partial void OnPickedChanged(bool value)
    {
        run.ApplyTags();
        run.ShowTags();
    }
}

/// <summary>How many virtual machines of a pool a run uses.</summary>
public sealed partial class PoolCount(RunViewModel run, ServerPool pool) : ObservableObject
{
    /// <summary>The pool.</summary>
    public string Name { get; } = pool.Name;

    /// <summary>What its machines run, as people know it: "Windows 11".</summary>
    public string Os { get; } = pool.Os.Length > 0 ? pool.Family : pool.Name;

    /// <summary>The system in full and the size of its machines.</summary>
    public string Details { get; } = PoolWords.Details(pool);

    /// <summary>How many it may run at once.</summary>
    public int Max { get; } = Math.Max(1, pool.Max);

    /// <summary>How many the run uses.</summary>
    [ObservableProperty]
    public partial decimal Count { get; set; }

    partial void OnCountChanged(decimal value) => run.ChoicesChanged();
}

/// <summary>A connected computer to tick for a run.</summary>
public sealed partial class LabChoice(RunViewModel run, string name) : ObservableObject
{
    /// <summary>Its name.</summary>
    public string Name { get; } = name;

    /// <summary>Whether the run uses it.</summary>
    [ObservableProperty]
    public partial bool Picked { get; set; }

    partial void OnPickedChanged(bool value) => run.ChoicesChanged();
}

/// <summary>A test of a run, as the server last said how it went.</summary>
public sealed record RunTestRow(RunTest Test)
{
    /// <summary>Its name.</summary>
    public string Name => Test.Name;

    /// <summary>How it went, in a word.</summary>
    public string Outcome => Test.Outcome == "NotRun" ? UiText.NotRun : UiText.State(Test.Outcome);

    /// <summary>Its name and how it went, as the row is read aloud or by an automation endpoint.</summary>
    public override string ToString() => Outcome.Length > 0 ? $"{Name}: {Outcome}" : Name;

    /// <summary>Whether it passed.</summary>
    public bool Passed => Test.Outcome == "Passed";

    /// <summary>Whether it failed or could not run.</summary>
    public bool Failed => Test.Outcome is "Failed" or "NotRun";

    /// <summary>Whether it is running now.</summary>
    public bool Running => Test.Outcome == "Running";

    /// <summary>Whether it was skipped.</summary>
    public bool Skipped => Test.Outcome == "Skipped";

    /// <summary>Whether it waits its turn.</summary>
    public bool Waiting => !Passed && !Failed && !Running && !Skipped;

    /// <summary>How long it took.</summary>
    public string Took => Test.DurationMs > 0 ? TestWords.Duration(Test.DurationMs) : "";

    /// <summary>Whether a person took control while it ran.</summary>
    public bool Intervened => Test.Intervened;

    /// <summary>Which computers played which actor.</summary>
    public string Actors =>
        Test.Actors is { Count: > 0 } actors
            ? string.Join(" · ", actors.Select(actor => $"{actor.Actor}: {string.Join(", ", actor.Computers)}"))
            : "";

    /// <summary>The same test in the same state.</summary>
    /// <param name="other">Value to compare with the current row.</param>
    /// <returns>True when the displayed test and its state are unchanged.</returns>
    public bool Equals(RunTestRow? other) =>
        other is not null
        && Test.Id == other.Test.Id
        && Test.Name == other.Test.Name
        && Test.Outcome == other.Test.Outcome
        && Test.DurationMs == other.Test.DurationMs
        && Test.Error == other.Test.Error
        && Test.Intervened == other.Test.Intervened;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Test.Id, Test.Name);
}

/// <summary>A step of a test of a run followed live: what it did and the pictures it took, as they come.</summary>
public sealed partial class LiveStep(string test, string? folder, int number, string title, DateTimeOffset time) : ObservableObject
{
    /// <summary>The test it belongs to.</summary>
    public string Test { get; } = test;

    /// <summary>The test's folder in the run's files; its session's folder holds the screen recordings.</summary>
    public string? Folder { get; } = folder;

    /// <summary>Its number in the test.</summary>
    public int Number { get; } = number;

    /// <summary>What it does, in words.</summary>
    public string Title { get; } = title;

    /// <summary>When it began.</summary>
    public DateTimeOffset Time { get; } = time;

    /// <summary>When it ended, or the last thing it did so far: the moment its screen and controls are shown at.</summary>
    public DateTimeOffset End { get; set; } = time;

    /// <summary>When it began, as a clock shows it.</summary>
    public string At => Time.LocalDateTime.ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>How long it took, once it ended; empty while it runs.</summary>
    [ObservableProperty]
    public partial string Took { get; private set; } = "";

    /// <summary>Ends it at <paramref name="end"/>, or at the last thing it did when that was later.</summary>
    /// <param name="end">End time of the operation.</param>
    public void Finish(DateTimeOffset end)
    {
        Current = false;
        if (end > End)
            End = end;
        Took = TestWords.Duration((End - Time).TotalMilliseconds);
    }

    /// <summary>What it did; of its reads and waits, only the long ones.</summary>
    public ObservableCollection<StepLine> Lines { get; } = [];

    /// <summary>The pictures it took, in the run's files.</summary>
    public List<string> Shots { get; } = [];

    /// <summary>Whether something in it failed.</summary>
    [ObservableProperty]
    public partial bool Failed { get; set; }

    /// <summary>Whether it is the one going on now.</summary>
    [ObservableProperty]
    public partial bool Current { get; set; }

    /// <summary>Whether it is the one shown.</summary>
    [ObservableProperty]
    public partial bool Shown { get; set; }
}

/// <summary>Run: choose a suite and its tests, the computers to run them on, start, and watch runs live.</summary>
public sealed partial class RunViewModel : PageViewModel
{
    private readonly DispatcherTimer _plan = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private (string Suite, string? Version, string? Test)? _prepared;
    private string? _testsOf;
    private bool _loading;

    /// <summary>Makes the page.</summary>
    public RunViewModel(MainViewModel main)
        : base(main)
    {
        _plan.Tick += async (_, _) =>
        {
            _plan.Stop();
            await Main.TryAsync(PlanAsync);
        };
    }

    // ---- What -------------------------------------------------------------------------------------------------------

    /// <summary>The suites the server keeps.</summary>
    public ObservableCollection<string> Suites { get; } = [];

    /// <summary>The suite chosen.</summary>
    [ObservableProperty]
    public partial string? Suite { get; set; }

    /// <summary>Its versions, newest first.</summary>
    public ObservableCollection<string> Versions { get; } = [];

    /// <summary>The version chosen.</summary>
    [ObservableProperty]
    public partial string? Version { get; set; }

    /// <summary>The tests of the version chosen.</summary>
    public ObservableCollection<TestChoice> Tests { get; } = [];

    /// <summary>The tags of those tests.</summary>
    public ObservableCollection<TagChoice> Tags { get; } = [];

    /// <summary>The tags shown: the first few and those picked, or all of them when opened.</summary>
    public ObservableCollection<TagChoice> ShownTags { get; } = [];

    /// <summary>How many tags show before the rest are opened.</summary>
    private const int FewTags = 8;

    /// <summary>Whether every tag is shown.</summary>
    [ObservableProperty]
    public partial bool TagsOpen { get; set; }

    /// <summary>Whether some tags are hidden until opened.</summary>
    public bool HasMoreTags => Tags.Count > FewTags;

    /// <summary>What the button that shows or hides the other tags says: "+32", "Fewer".</summary>
    public string MoreTagsText => TagsOpen ? "Fewer" : $"+{Tags.Count - ShownTags.Count}";

    /// <summary>Shows or hides the tags past the first few.</summary>
    [RelayCommand]
    public void ToggleTags() => TagsOpen = !TagsOpen;

    partial void OnTagsOpenChanged(bool value) => ShowTags();

    /// <summary>Takes the tags shown again: all when opened, else the first few and every one picked.</summary>
    public void ShowTags()
    {
        ShownTags.Set(TagsOpen ? Tags : Tags.Where((tag, index) => index < FewTags || tag.Picked));
        OnPropertyChanged(nameof(HasMoreTags));
        OnPropertyChanged(nameof(MoreTagsText));
    }

    /// <summary>The parameters the tests picked declare, with the values the run gives them.</summary>
    public ObservableCollection<ParameterChoice> Parameters { get; } = [];

    /// <summary>Whether the parameters are shown: at first only when one of them has no default.</summary>
    [ObservableProperty]
    public partial bool ParametersOpen { get; set; }

    /// <summary>How many tests are picked, in words.</summary>
    public string Picked =>
        Tests.Count == 0 ? ""
        : Tests.All(test => test.Picked) ? (Tests.Count == 1 ? UiText.TheOneTest : (UiText.Spanish ? $"Todas las pruebas ({Tests.Count})" : $"All {Tests.Count} tests"))
        : UiText.Spanish ? $"Pruebas seleccionadas: {Tests.Count(test => test.Picked)} de {Tests.Count}"
        : $"{Tests.Count(test => test.Picked)} of {Tests.Count} tests";

    /// <summary>Whether the server keeps no suites.</summary>
    public bool NoSuites => Suites.Count == 0;

    partial void OnSuiteChanged(string? value)
    {
        if (_loading)
            return;
        InvalidatePlan();
        Versions.Clear();
        Version = null;
        if (value is not null)
            _ = Main.TryAsync(LoadVersionsAsync);
    }

    partial void OnVersionChanged(string? value)
    {
        if (!_loading)
            _ = Main.TryAsync(LoadTestsAsync);
    }

    private async Task LoadVersionsAsync(ServerClient client)
    {
        if (Suite is not { } suite)
            return;
        ServerSuite? found = (await client.Server.SuitesAsync()).FirstOrDefault(each => each.Name == suite);
        if (Suite != suite)
            return;
        Versions.Set((found?.Versions ?? []).Reverse().Select(version => version.Version));
        Version =
            _prepared is { } prepared && prepared.Suite == suite && prepared.Version is { } wanted && Versions.Contains(wanted)
                ? wanted
                : Versions.FirstOrDefault();
    }

    private async Task LoadTestsAsync(ServerClient client)
    {
        if (Suite is not { } suite || Version is not { } version)
        {
            _testsOf = null;
            Tests.Clear();
            Tags.Clear();
            ShowTags();
            ChoicesChanged();
            return;
        }
        string key = suite + "\n" + version;
        if (_testsOf == key && _prepared is null)
            return;
        InvalidatePlan();
        _testsOf = null;
        IReadOnlyList<TestInfo> tests = await client.Server.TestsAsync(suite, version);
        if (Suite != suite || Version != version || Main.Client != client)
            return;
        _testsOf = key;
        _loading = true;
        string? only = _prepared is { } prepared && prepared.Suite == suite ? prepared.Test : null;
        _prepared = null;
        Tests.Set(tests.Select(test => new TestChoice(this, test) { Picked = only is null || test.Id == only }));
        Tags.Set(
            tests
                .SelectMany(test => test.Tags ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(tag => new TagChoice(this, tag))
        );
        ShowTags();
        _loading = false;
        ChoicesChanged();
    }

    /// <summary>Invalidates the launch plan when individual tests change.</summary>
    internal void TestSelectionChanged()
    {
        if (_loading)
            return;
        _loading = true;
        foreach (TagChoice tag in Tags)
            tag.Picked = false;
        _loading = false;
        ChoicesChanged();
    }

    /// <summary>Selects the tests matching at least one active tag.</summary>
    internal void ApplyTags()
    {
        if (_loading)
            return;
        _loading = true;
        var active = Tags.Where(tag => tag.Picked).Select(tag => tag.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (TestChoice test in Tests)
            test.Picked = (test.Test.Tags ?? []).Any(active.Contains);
        _loading = false;
        ChoicesChanged();
    }

    /// <summary>Picks every test.</summary>
    [RelayCommand]
    public void PickAll() => SetAll(true);

    /// <summary>Drops every test.</summary>
    [RelayCommand]
    public void PickNone() => SetAll(false);

    private void SetAll(bool picked)
    {
        _loading = true;
        foreach (TestChoice test in Tests)
            test.Picked = picked;
        foreach (TagChoice tag in Tags)
            tag.Picked = false;
        _loading = false;
        ShowTags();
        ChoicesChanged();
    }

    /// <summary>Shows Run with a suite, a version and, if given, only one of its tests picked.</summary>
    /// <param name="suite">Name of the suite to open.</param>
    /// <param name="version">Requested version, or null to use the latest.</param>
    /// <param name="test">Name of the test to select, or null for all tests.</param>
    public void Prepare(string suite, string? version, string? test)
    {
        SetMobileTab("config");
        ReviewRequested = true;
        _prepared = (suite, version, test);
        _testsOf = null;
        Main.Go("run");
        if (Suite == suite)
        {
            if (version is not null && Version != version && Versions.Contains(version))
                Version = version;
            else
                _ = Main.TryAsync(LoadTestsAsync);
        }
        else
            Suite = suite;
    }

    /// <summary>Sends a built suite (.zip) a person picks, and chooses it.</summary>
    /// <returns>A task representing selection and upload of a suite.</returns>
    [RelayCommand]
    public async Task AddSuiteAsync()
    {
        if (await Main.PickSuiteAsync() is not { } file || Main.AddProject(file))
            return;
        Busy = true;
        Main.Say((UiText.Spanish ? $"Enviando {file.Name}…" : $"Sending {file.Name}…"));
        await Main.TryAsync(async client =>
        {
            await using Stream stream = await file.ReadAsync();
            ServerSuite suite = await client.AddSuiteAsync(stream);
            Main.Say(UiText.Spanish ? $"Se ha añadido la suite «{suite.Name}» (v{suite.Latest?.Version})." : $"{suite.Name} v{suite.Latest?.Version} added.", NoticeKind.Success);
            Suites.Set((await client.Server.SuitesAsync()).Select(each => each.Name).Order(StringComparer.OrdinalIgnoreCase));
            OnPropertyChanged(nameof(NoSuites));
            Prepare(suite.Name, suite.Latest?.Version, null);
        });
        Busy = false;
    }

    // ---- Where ------------------------------------------------------------------------------------------------------

    /// <summary>Whether runs may use the server's own desktop.</summary>
    public bool CanUseThisComputer => Main.Info?.ThisComputer == true;

    /// <summary>Whether the run uses the server's own desktop.</summary>
    [ObservableProperty]
    public partial bool ThisComputer { get; set; }

    partial void OnThisComputerChanged(bool value) => ChoicesChanged();

    /// <summary>The pools of virtual machines, and how many of each the run uses.</summary>
    public ObservableCollection<PoolCount> Pools { get; } = [];

    /// <summary>The computers connected to the server, to tick.</summary>
    public ObservableCollection<LabChoice> Lab { get; } = [];

    /// <summary>Setups saved on the server.</summary>
    public ObservableCollection<ServerSetup> Setups { get; } = [];

    /// <summary>The saved setup loaded into the choices, if any.</summary>
    [ObservableProperty]
    public partial ServerSetup? Setup { get; set; }

    /// <summary>The name to save the choices under.</summary>
    [ObservableProperty]
    public partial string SetupName { get; set; } = "";

    /// <summary>Whether the choices are being named to save.</summary>
    [ObservableProperty]
    public partial bool Saving { get; set; }

    /// <summary>What the computers chosen are, in words.</summary>
    public string WhereText
    {
        get
        {
            var setup = Chosen();
            if (!UiText.Spanish)
                return setup.Describe() is { Length: > 0 } text ? char.ToUpperInvariant(text[0]) + text[1..] : "";
            List<string> parts = [];
            if (setup.ThisComputer)
                parts.Add(UiText.ThisComputer);
            parts.AddRange(setup.Computers ?? []);
            parts.AddRange((setup.Vms ?? []).Where(vm => vm.Count > 0).Select(vm => $"{vm.Count} MV de {vm.Pool}"));
            return parts.Count == 0 ? "Sin equipos" : string.Join(", ", parts);
        }
    }

    partial void OnSetupChanged(ServerSetup? value)
    {
        if (value is null)
            return;
        _loading = true;
        ThisComputer = value.ThisComputer && CanUseThisComputer;
        foreach (PoolCount pool in Pools)
            pool.Count = Math.Min(pool.Max, (value.Vms ?? []).Where(vms => vms.Pool == pool.Name).Sum(vms => vms.Count));
        foreach (LabChoice computer in Lab)
            computer.Picked = (value.Computers ?? []).Contains(computer.Name, StringComparer.OrdinalIgnoreCase);
        SetupName = value.Name;
        _loading = false;
        ChoicesChanged();
    }

    /// <summary>The computers chosen, as a setup.</summary>
    private ServerSetup Chosen() =>
        new(
            Setup?.Name ?? "",
            ThisComputer,
            [.. Pools.Where(pool => pool.Count > 0).Select(pool => new SetupVms(pool.Name, (int)pool.Count))],
            [.. Lab.Where(computer => computer.Picked).Select(computer => computer.Name)],
            Setup?.Actors,
            Setup?.Apps
        );

    /// <summary>Starts or ends naming the choices to save them.</summary>
    [RelayCommand]
    public void ToggleSaving() => Saving = !Saving;

    /// <summary>Saves the computers chosen as a setup anyone can load.</summary>
    /// <returns>A task representing the setup save request.</returns>
    [RelayCommand]
    public async Task SaveSetupAsync()
    {
        string name = SetupName.Trim();
        if (name.Length == 0)
        {
            Main.Say(UiText.NameTheSetupToSaveIt, error: true);
            return;
        }
        await Main.TryAsync(async client =>
        {
            ServerSetup saved = await client.Server.SaveSetupAsync(Chosen() with { Name = name });
            await LoadSetupsAsync(client);
            _loading = true;
            Setup = Setups.FirstOrDefault(setup => setup.Name == saved.Name);
            _loading = false;
            Saving = false;
            Main.Say((UiText.Spanish ? $"Se ha guardado la configuración {saved.Name}." : $"Setup {saved.Name} saved."), NoticeKind.Success);
        });
    }

    /// <summary>Deletes the saved setup loaded.</summary>
    /// <returns>A task representing the setup deletion request.</returns>
    [RelayCommand]
    public async Task DeleteSetupAsync()
    {
        if (Setup is not { } setup)
            return;
        await Main.TryAsync(async client =>
        {
            await client.Server.DeleteSetupAsync(setup.Name);
            await LoadSetupsAsync(client);
            Setup = null;
            Main.Say((UiText.Spanish ? $"Se ha eliminado la configuración {setup.Name}." : $"Setup {setup.Name} deleted."), NoticeKind.Success);
        });
    }

    /// <summary>Reads the saved setups, keeping the list while they are the same.</summary>
    private async Task LoadSetupsAsync(ServerClient client)
    {
        List<ServerSetup> setups = [.. (await client.Server.SetupsAsync()).OrderBy(each => each.Name, StringComparer.OrdinalIgnoreCase)];
        static string Key(ServerSetup setup) => $"{setup.Name}\n{setup.Describe()}\n{setup.Owner}\n{setup.ReservedBy}";
        if (setups.Select(Key).SequenceEqual(Setups.Select(Key)))
            return;
        string? chosen = Setup?.Name;
        _loading = true;
        Setups.Set(setups);
        Setup = Setups.FirstOrDefault(setup => setup.Name == chosen);
        _loading = false;
    }

    // ---- Plan and start ---------------------------------------------------------------------------------------------

    /// <summary>What the run would do, as the server plans it.</summary>
    [ObservableProperty]
    public partial string PlanText { get; private set; } = "";

    /// <summary>Why it cannot run, if it cannot.</summary>
    [ObservableProperty]
    public partial string? Problem { get; private set; }

    /// <summary>Whether it can start.</summary>
    [ObservableProperty]
    public partial bool CanStart { get; private set; }

    /// <summary>Whether something is being sent or started.</summary>
    [ObservableProperty]
    public partial bool Busy { get; private set; }

    /// <summary>Asks the server again what the choices would do, shortly after the last change.</summary>
    public void ChoicesChanged()
    {
        if (_loading)
            return;
        OnPropertyChanged(nameof(Picked));
        OnPropertyChanged(nameof(WhereText));
        Redeclare();
        OnPropertyChanged(nameof(SelectedNames));
        OnPropertyChanged(nameof(OverrideNames));
        InvalidatePlan();
        _plan.Start();
    }

    /// <summary>Shows the parameters of the tests picked, keeping the values given to those still declared.</summary>
    private void Redeclare()
    {
        IReadOnlyList<TestParameter> declared = RunParameters.Of(Tests.Where(test => test.Picked).Select(test => test.Test));
        _loading = true;
        foreach (ParameterChoice gone in Parameters.Where(each => declared.All(parameter => parameter.Name != each.Name)).ToList())
            Parameters.Remove(gone);
        foreach (TestParameter parameter in declared)
        {
            if (Parameters.FirstOrDefault(each => each.Name == parameter.Name) is { } kept)
                kept.Redeclare(parameter);
            else
                Parameters.Add(new ParameterChoice(this, parameter));
        }
        if (Parameters.Any(each => each.NoDefault))
            ParametersOpen = true;
        _loading = false;
    }

    private RunRequest? Request()
    {
        if (Suite is not { } suite)
            return null;
        List<TestChoice> picked = [.. Tests.Where(test => test.Picked)];
        TestFilter? filter = picked.Count == Tests.Count ? null : new TestFilter([.. picked.Select(test => test.Test.Id)]);
        // Values left at their default are not given: each test then takes its own.
        Dictionary<string, string> values = Parameters
            .Where(each => each.Value != each.Parameter.Default)
            .ToDictionary(each => each.Name, each => each.Value);
        return new RunRequest(
            suite,
            Version,
            filter,
            Computers: Chosen(),
            Recordings: Recording.Value,
            Video: VideoProfile,
            Parameters: values.Count > 0 ? values : null,
            Speed: Speed.Value,
            AppWindows: Windows.Value,
            Retries: Retries is > 0 ? (int)Retries : null,
            TestTimeoutSeconds: TestTimeoutSeconds is > 0 ? (int)TestTimeoutSeconds : null,
            FailFast: FailFast
        );
    }

    /// <summary>How many times a failed test runs again; none or 0 leaves it to the tests.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LaunchOverrides))]
    public partial decimal? Retries { get; set; }

    /// <summary>How many seconds a test may take; none or 0 leaves it to the tests.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LaunchOverrides))]
    public partial decimal? TestTimeoutSeconds { get; set; }

    /// <summary>Whether the run stops at the first test that fails.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LaunchOverrides))]
    public partial bool FailFast { get; set; }

    /// <summary>The choices of how the run shows its apps.</summary>
    public IReadOnlyList<AppWindowsOption> WindowsOptions => AppWindowsOption.All;

    /// <summary>
    /// How the run shows its apps: as each computer suits (in front on virtual machines, in the background elsewhere),
    /// or the same on all of them.
    /// </summary>
    [ObservableProperty]
    public partial AppWindowsOption Windows { get; set; } = AppWindowsOption.All[0];

    /// <summary>The choices of how fast a run goes.</summary>
    public IReadOnlyList<SpeedOption> SpeedOptions => SpeedOption.All;

    /// <summary>How fast the run started goes: slower than full speed, the apps show a cursor and keys for people watching.</summary>
    [ObservableProperty]
    public partial SpeedOption Speed { get; set; } = SpeedOption.All[0];

    private bool _showingSpeed;

    /// <summary>How fast the run watched goes; changing it changes the run's speed from its next action.</summary>
    [ObservableProperty]
    public partial SpeedOption WatchedSpeed { get; set; } = SpeedOption.All[0];

    partial void OnWatchedSpeedChanged(SpeedOption value)
    {
        if (_showingSpeed || Watched is not { Run.Finished: false } row)
            return;
        string id = row.Run.Id;
        _ = Main.TryAsync(client => client.Server.SetSpeedAsync(id, value.Value));
    }

    /// <summary>The choices of which screen recordings a run keeps.</summary>
    public IReadOnlyList<RecordingOption> RecordingOptions => RecordingOption.All;

    /// <summary>Which screen recordings the run keeps.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoEstimate))]
    public partial RecordingOption Recording { get; set; } = RecordingOption.All[0];

    /// <summary>Capture presets shared with the CLI.</summary>
    public IReadOnlyList<string> VideoProfiles { get; } = ["Compact", "Balanced", "Smooth", "Detailed"];

    /// <summary>Capture limits for each app.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoEstimate))]
    public partial string VideoProfile { get; set; } = "Balanced";

    /// <summary>Illustrative image traffic for a continuously changing sample app.</summary>
    public string VideoEstimate
    {
        get
        {
            VideoSettings limits = VideoSettings.Parse(VideoProfile);
            if (Recording.Value == ScreenRecordings.Never)
                return UiText.LiveViewingOnlyOnSupportedHostsNo;
            var estimate = limits.EstimateMp4(new VideoSize(1600, 900));
            if (UiText.Spanish)
                return $"{limits.Fps} fps, hasta {limits.RecordingTarget().Limit.Width} px. Para una aplicación de 1600 × 900 con cambios continuos, "
                    + $"la tasa de bits prevista en H.264 es de {estimate.Mbps:F2} Mbps (unos {estimate.MegabytesPerMinute:F1} MB/min por aplicación).";
            return $"{limits.Fps} fps, up to {limits.RecordingTarget().Limit.Width}px. For a continuously changing 1600 × 900 app, "
                + $"the H.264 target is {estimate.Mbps:F2} Mbps (~{estimate.MegabytesPerMinute:F1} MB/min per app).";
        }
    }

    [RelayCommand]
    private void RetryPlan() => ChoicesChanged();

    /// <summary>Retry, timeout and failure options overriding the test defaults.</summary>
    public string LaunchOverrides
    {
        get
        {
            List<string> options = [];
            if (Retries is > 0)
                options.Add((UiText.Spanish ? $"Reintentos · {Retries:0}" : $"Retries · {Retries:0}"));
            if (TestTimeoutSeconds is > 0)
                options.Add((UiText.Spanish ? $"Tiempo máximo · {TestTimeoutSeconds:0} s" : $"Timeout · {TestTimeoutSeconds:0} s"));
            if (FailFast)
                options.Add(UiText.StopAtFirstFailure);
            return string.Join("   /   ", options);
        }
    }

    private int _revision;

    /// <summary>Selected test names in execution order, one per line.</summary>
    public string SelectedNames => string.Join("\n", Tests.Where(test => test.Picked).Select(test => test.Name));
    /// <summary>Names of parameters changed from their defaults.</summary>
    public string OverrideNames => string.Join(", ", Parameters.Where(p => p.Value != p.Parameter.Default).Select(p => p.Name));

    private void InvalidatePlan()
    {
        _revision++;
        _plan.Stop();
        CanStart = false;
        Problem = null;
        PlanText = Suite is null ? UiText.ChooseASuiteToBegin : UiText.CheckingTheRunPlanPrompt;
    }

    private async Task PlanAsync(ServerClient client)
    {
        if (Main.Info?.Tester != true)
        {
            PlanText = "";
            Problem = UiText.OnlyTestersAndAdminsStartRuns;
            CanStart = false;
            return;
        }
        if (Version is null || _testsOf != Suite + "\n" + Version || Request() is not { } request)
        {
            PlanText = UiText.ChooseASuiteAndVersion;
            Problem = null;
            CanStart = false;
            return;
        }
        if (Tests.All(test => !test.Picked))
        {
            PlanText = "";
            Problem = UiText.PickAtLeastOneTest;
            CanStart = false;
            return;
        }
        int revision = _revision;
        RunPlan plan;
        try
        {
            plan = await client.Server.PlanAsync(request);
        }
        catch
        {
            if (revision == _revision)
                Problem = UiText.CouldNotCheckTheRunPlanChange;
            throw;
        }
        if (revision != _revision || client != Main.Client)
            return;
        Problem = UiText.Spanish && plan.Problem?.EndsWith(" has no computers.", StringComparison.Ordinal) == true
            && plan.Computers.Count == 0 && plan.ComputersNeeded > 0
            ? $"Selecciona al menos {TestWords.Computers(plan.ComputersNeeded)} para ejecutar las pruebas."
            : plan.Problem;
        string machines = TestWords.Computers(Math.Max(plan.ComputersNeeded, plan.Computers.Count));
        PlanText = (UiText.Spanish ? $"{TestWords.TestCount(plan.Tests.Count)} en {machines}"
            : $"{plan.Tests.Count} test{(plan.Tests.Count == 1 ? "" : "s")} on {machines}")
            + (plan.Computers.Count > 0 ? $": {string.Join(", ", plan.Computers.Select(Slot))}" : "");
        CanStart = Problem is null;
    }

    /// <summary>A setup's computer in words: "this computer", a lab name, "win11 VM 2".</summary>
    private static string Slot(string slot)
    {
        if (slot == ServerSetup.This)
            return UiText.ThisComputerLabel;
        int colon = slot.LastIndexOf(':');
        return colon > 0 && int.TryParse(slot[(colon + 1)..], out int n) ? (UiText.Spanish ? $"{slot[..colon]} MV {n}" : $"{slot[..colon]} VM {n}") : slot;
    }

    /// <summary>Starts the run planned and watches it.</summary>
    /// <returns>A task that completes after the launch attempt.</returns>
    [RelayCommand]
    public async Task StartAsync()
    {
        if (Request() is not { } request)
        {
            Main.Say(UiText.ChooseATestSuiteFirst, error: true);
            return;
        }
        if (!CanStart || Busy)
            return;
        Busy = true;
        try
        {
            await Main.TryAsync(async client =>
            {
                ServerRun run = await client.Server.StartRunAsync(request);
                Main.Follow(run);
                Watch(run);
                await RefreshRunsAsync(client);
            });
        }
        finally
        {
            Busy = false;
        }
    }

    // ---- Live -------------------------------------------------------------------------------------------------------

    /// <summary>Runs queued or going on.</summary>
    public ObservableCollection<RunRow> Active { get; } = [];

    /// <summary>The run watched.</summary>
    [ObservableProperty]
    public partial RunRow? Watched { get; set; }

    /// <summary>The tests of the run watched, and how each goes.</summary>
    public ObservableCollection<RunTestRow> WatchedTests { get; } = [];

    /// <summary>Whole desktops are only requested explicitly, independently of application replay.</summary>
    [ObservableProperty]
    public partial bool ShowDesktops { get; set; }

    partial void OnShowDesktopsChanged(bool value)
    {
        if (!value)
        {
            Focused = null;
            Screens.Clear();
        }
    }

    /// <summary>The desktops of its computers.</summary>
    public ObservableCollection<ScreenViewModel> Screens { get; } = [];

    /// <summary>The desktop shown large, if any.</summary>
    [ObservableProperty]
    public partial ScreenViewModel? Focused { get; set; }

    /// <summary>The end of what the run's program wrote.</summary>
    [ObservableProperty]
    public partial string Log { get; private set; } = "";

    /// <summary>How far it has gone, in words.</summary>
    [ObservableProperty]
    public partial string Progress { get; private set; } = "";

    /// <summary>Percentage of tests that have finished, from 0 to 100.</summary>
    [ObservableProperty]
    public partial double Completion { get; private set; }

    /// <summary>Elapsed time for the monitored run, in hours, minutes and seconds.</summary>
    [ObservableProperty]
    public partial string Elapsed { get; private set; } = "";

    /// <summary>Identifier of the active monitor panel.</summary>
    [ObservableProperty]
    public partial string MonitorPanel { get; private set; } = "overview";

    [RelayCommand]
    private void ShowMonitorPanel(string panel) => MonitorPanel = panel;

    partial void OnMonitorPanelChanged(string value)
    {
        if (value != "overview")
            StopRunVideo();
        if (value != "desktops")
            ShowDesktops = false;
        if (value == "steps")
            LoadMoment();
        else
            StopPlaying();
    }

    private bool MonitorVisible => Main.CurrentPage == this && !Reviewing && (!Main.IsNarrow || MobileLive);

    partial void OnMobileLiveChanged(bool value)
    {
        if (!value && Main.IsNarrow)
            LeaveMonitor();
    }

    /// <summary>Stops video, replay and remote desktop sessions when the monitor becomes hidden.</summary>
    internal void LeaveMonitor()
    {
        StopRunVideo();
        ShowDesktops = false;
        StopPlaying();
        _liveVideo?.Stop();
    }

    partial void OnReviewRequestedChanged(bool value)
    {
        if (value)
            LeaveMonitor();
        else if (MonitorPanel == "steps")
            LoadMoment();
    }

    /// <summary>Whether a run is watched.</summary>
    public bool Watching => Watched is not null;

    /// <summary>Whether the run watched has ended: its summary is shown.</summary>
    public bool Ended => Watched is { Run.Finished: true };

    /// <summary>Whether the run watched is shown: stays open seamlessly when the run finishes so replay &amp; logs stay visible.</summary>
    public bool ShowsSteps => Watching;

    /// <summary>Whether the watched run is still queued or preparing (unpacking, starting host/VMs).</summary>
    public bool IsPreparing => Watched is { Run.State: "Queued" or "Preparing" };

    /// <summary>Exact live preparing stage from the server.</summary>
    public string PreparingStatus =>
        Watched?.Run.Message is { Length: > 0 } msg ? msg
        : Watched?.Run.State == "Queued" ? UiText.QueuedWaitingForAvailableComputersPrompt
        : UiText.PreparingRunPrompt;

    /// <summary>Test start markers with elapsed timestamps along the timeline.</summary>
    public ObservableCollection<TimelineMarker> Markers { get; } = [];

    /// <summary>Differentiated test-start ticks, step dots, and failure diamonds for the interactive timeline scrubber.</summary>
    public ObservableCollection<Views.ScrubberMark> ScrubberMarks { get; } = [];

    /// <summary>Jumps the timeline scrubber directly to a test's first step.</summary>
    /// <param name="marker">Point in the timeline to navigate to.</param>
    [RelayCommand]
    public void JumpToMarker(TimelineMarker marker)
    {
        if (marker.StepIndex >= 0 && marker.StepIndex < Steps.Count)
            ShowStep(Steps[marker.StepIndex]);
    }

    /// <summary>The heading of the run watched.</summary>
    public string LiveHeading => Ended ? UiText.RunCompleted : UiText.LiveExecution;

    /// <summary>How the run that ended went, in words: "Passed", "Failed: 1 of 4".</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    /// <summary>Its tests, how long it took and where, in words.</summary>
    [ObservableProperty]
    public partial string SummaryDetail { get; private set; } = "";

    /// <summary>Whether the run that ended passed: for the summary's icon.</summary>
    public bool EndedPassed => Ended && Watched?.Run.State == "Passed";

    /// <summary>A small picture of its last step, when it took one.</summary>
    [ObservableProperty]
    public partial Avalonia.Media.Imaging.Bitmap? Preview { get; private set; }

    private string? _previewOf;

    /// <summary>Whether the user explicitly opened the launch review.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Reviewing))]
    public partial bool ReviewRequested { get; set; }

    /// <summary>Whether to show the launch review instead of the active monitor.</summary>
    public bool Reviewing => !Watching || ReviewRequested;

    /// <summary>On narrow screens show the right pane instead of the selectors.</summary>
    [ObservableProperty]
    public partial bool MobileLive { get; set; }

    /// <summary>Switches mobile workbench tab.</summary>
    /// <param name="tab">The tab identifier. Use <c>resume</c> to preserve the selected panel.</param>
    [RelayCommand]
    public void SetMobileTab(string tab)
    {
        MobileLive = tab != "config";
        if (MobileLive && tab != "resume")
            ReviewRequested = tab == "review";
    }

    /// <summary>Shows a run live on the Run page.</summary>
    /// <param name="run">Run to display in the monitor.</param>
    public void Watch(ServerRun run)
    {
        Main.Go("run");
        Watched = Active.FirstOrDefault(row => row.Run.Id == run.Id) ?? new RunRow(run);
        Following = true;
        SetMobileTab("live");
    }

    private void WatchedStateChanged()
    {
        OnPropertyChanged(nameof(Watching));
        OnPropertyChanged(nameof(Reviewing));
        OnPropertyChanged(nameof(Ended));
        OnPropertyChanged(nameof(EndedPassed));
        OnPropertyChanged(nameof(ShowsSteps));
        OnPropertyChanged(nameof(LiveHeading));
        OnPropertyChanged(nameof(IsPreparing));
        OnPropertyChanged(nameof(PreparingStatus));
    }

    private readonly StringBuilder _log = new();
    private long _logRead;

    /// <summary>The steps of the run's tests, as they happen.</summary>
    public ObservableCollection<LiveStep> Steps { get; } = [];

    /// <summary>The step shown: the newest while following, or one gone back to.</summary>
    [ObservableProperty]
    public partial LiveStep? Moment { get; private set; }

    /// <summary>The step shown, as a position on the run's timeline.</summary>
    [ObservableProperty]
    public partial double MomentIndex { get; set; }

    /// <summary>The last steps index, for the timeline's end.</summary>
    public double LastIndex => Math.Max(0, Steps.Count - 1);

    /// <summary>Whether the newest step is shown as it comes.</summary>
    [ObservableProperty]
    public partial bool Following { get; set; } = true;

    /// <summary>The last picture of the step shown.</summary>
    [ObservableProperty]
    public partial Avalonia.Media.Imaging.Bitmap? MomentPicture { get; private set; }

    /// <summary>What the run is doing now, in words: its test and step.</summary>
    [ObservableProperty]
    public partial string Now { get; private set; } = "";

    private readonly Dictionary<string, string> _outcomes = [];
    private readonly Dictionary<string, LiveStep> _stepOfTest = [];
    private IReadOnlyList<HostFile> _files = [];
    private int _eventsRead;
    private string? _pictureShown;
    private bool _moving;

    // ---- The moment shown: its screen, its app's picture, its controls -----------------------------------------------

    /// <summary>What the step shown shows: <c>screen</c> (the recording), <c>picture</c> (the app's) or <c>controls</c>.</summary>
    [ObservableProperty]
    public partial string View { get; set; } = "screen";

    /// <summary>Whether a person chose what the step shows; until then, its screen when recorded, else the app's picture.</summary>
    private bool _viewChosen;

    /// <summary>Shows the step's screen, its app's picture or its controls.</summary>
    /// <param name="view">Identifier of the requested view.</param>
    [RelayCommand]
    public void ShowView(string view)
    {
        _viewChosen = true;
        View = view;
    }

    partial void OnViewChanged(string value) => LoadMoment();

    /// <summary>The recordings of the computers of the step's session.</summary>
    public ObservableCollection<RecordingChoice> Recordings { get; } = [];

    /// <summary>Whether the step's session has recordings of more than one computer, to choose from.</summary>
    public bool ChooseComputer => Recordings.Count > 1;

    /// <summary>The recording shown.</summary>
    [ObservableProperty]
    public partial RecordingChoice? Recorded { get; set; }

    private bool _chosenTrack;

    partial void OnRecordedChanged(RecordingChoice? value)
    {
        if (!_loadingMoment && value is not null)
            _chosenTrack = true;
        LoadMoment();
    }

    /// <summary>The computer's screen at the step shown, as recorded.</summary>
    public ScreenReplay RecordedScreen { get; } = new();

    /// <summary>The apps whose controls were saved at the end of the step shown.</summary>
    public ObservableCollection<TreeChoice> Trees { get; } = [];

    /// <summary>Whether controls of more than one app were saved for the step, to choose from.</summary>
    public bool ChooseApp => Trees.Count > 1;

    /// <summary>The app whose controls are shown.</summary>
    [ObservableProperty]
    public partial TreeChoice? Tree { get; set; }

    partial void OnTreeChanged(TreeChoice? value) => LoadMoment();

    /// <summary>The app's windows and their controls as they were.</summary>
    public ObservableCollection<ControlRow> Controls { get; } = [];

    /// <summary>The control chosen in the tree.</summary>
    [ObservableProperty]
    public partial ControlRow? Control { get; set; }

    /// <summary>The control's properties as they were.</summary>
    public ObservableCollection<PropertyRow> ControlProperties { get; } = [];

    partial void OnControlChanged(ControlRow? value) =>
        ControlProperties.Set(value is { Control.Path.Length: > 0 } row ? PropertyRows.Of(row.Control) : []);

    /// <summary>Why no controls are shown, in words; empty when they are.</summary>
    [ObservableProperty]
    public partial string ControlsNote { get; private set; } = "";

    private string? _treeShown;

    partial void OnWatchedChanged(RunRow? oldValue, RunRow? newValue)
    {
        WatchedStateChanged();
        if (oldValue?.Run.Id != newValue?.Run.Id || oldValue?.Run.Video != newValue?.Run.Video)
        {
            var profile = VideoSettings.Parse(newValue?.Run.Video);
            RunVideoProfile = VideoProfiles.FirstOrDefault(name => VideoSettings.Parse(name) == profile);
            OriginalQuality = UiText.Spanish
                ? $"Calidad original · {UiText.Profile(RunVideoProfile ?? "Custom")} · hasta {profile.RecordingTarget().Limit.Width} px a {profile.Fps} fps"
                : $"Original quality · {RunVideoProfile ?? "Custom"} · up to {profile.RecordingTarget().Limit.Width}px at {profile.Fps} fps";
            OnPropertyChanged(nameof(ShowApplicationVideo));
            OnPropertyChanged(nameof(CanReduceVideo));
            OnPropertyChanged(nameof(CanChangeVideoQuality));
        }
        if (oldValue?.Run.Id == newValue?.Run.Id)
            return;
        _showingSpeed = true;
        WatchedSpeed = SpeedOption.Of(newValue?.Run.Speed ?? RunSpeed.Full);
        _showingSpeed = false;
        MonitorPanel = "overview";
        Completion = 0;
        Elapsed = "";
        Summary = "";
        SummaryDetail = "";
        _previewOf = null;
        Avalonia.Media.Imaging.Bitmap? preview = Preview;
        Preview = null;
        preview?.Dispose();
        WatchedTests.Clear();
        StopRunVideo();
        ShowDesktops = false;
        Screens.Clear();
        Focused = null;
        _log.Clear();
        _logRead = 0;
        _files = [];
        Log = "";
        Progress = "";
        Steps.Clear();
        _outcomes.Clear();
        _stepOfTest.Clear();
        _eventsRead = 0;
        _pictureShown = null;
        Moment = null;
        Avalonia.Media.Imaging.Bitmap? oldMoment = MomentPicture;
        MomentPicture = null;
        oldMoment?.Dispose();
        Now = "";
        Following = true;
        StopPlaying();
        Recordings.Clear();
        _chosenTrack = false;
        Trees.Clear();
        Controls.Clear();
        _treeShown = null;
        _unreadable.Clear();
        ControlsNote = "";
        RecordedScreen.Clear();
        if (!_viewChosen)
            View = "screen";
        OnPropertyChanged(nameof(LastIndex));
    }

    partial void OnMomentIndexChanged(double value)
    {
        if (_moving || Steps.Count == 0)
            return;
        StopPlaying();
        int index = (int)Math.Round(Math.Clamp(value, 0, Steps.Count - 1));
        // Going back stops following; reaching the end follows again.
        Following = index == Steps.Count - 1;
        Show(Steps[index]);
    }

    partial void OnFollowingChanged(bool value)
    {
        if (value && Steps.Count > 0)
            Show(Steps[^1]);
    }

    /// <summary>Shows a step of the run: its lines, and its screen, picture or controls.</summary>
    /// <param name="step">Step selected in the timeline.</param>
    [RelayCommand]
    public void ShowStep(LiveStep step)
    {
        StopPlaying();
        Following = step == Steps.LastOrDefault();
        Show(step);
    }

    private void Show(LiveStep step, bool playing = false)
    {
        if (Moment is { } before)
            before.Shown = false;
        Moment = step;
        step.Shown = true;
        _moving = true;
        MomentIndex = Steps.IndexOf(step);
        _moving = false;
        if (playing && Main.Client is { } client)
            _ = Main.TryAsync(_ => LoadPictureAsync(client, step));
        ChooseForMoment();
        // While playing, the screen follows the playing clock rather than each step's end.
        if (!playing)
            LoadMoment();
    }

    /// <summary>
    /// The recordings and saved controls the step shown has, from the run's files last listed; the computer and the
    /// app chosen stay chosen while the step has them.
    /// </summary>
    private bool ChooseForMoment()
    {
        if (Moment is not { } step)
            return false;
        bool changed = false;
        string? session = step.Folder is { } folder && folder.LastIndexOf('/') is > 0 and int slash ? folder[..slash] : null;
        List<RecordingChoice> recordings =
        [
            .. _files
                .Where(file =>
                    session is not null
                    && file.Path.StartsWith(session + "/recordings/", StringComparison.OrdinalIgnoreCase)
                    && file.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                )
                .Where(file => !_unreadable.Contains(file.Path))
                .Select(file => new RecordingChoice(System.IO.Path.GetFileNameWithoutExtension(file.Path), file.Path)),
        ];
        _loadingMoment = true;
        if (!recordings.SequenceEqual(Recordings))
        {
            changed = true;
            string? computer = Recorded?.Computer;
            Recordings.Set(recordings);
            OnPropertyChanged(nameof(ChooseComputer));
            Recorded = Recordings.FirstOrDefault(each => each.Computer == computer) ?? Recordings.FirstOrDefault();
        }
        if (!_chosenTrack && RecordingChoice.ForStep(Recordings, step.Lines) is { } track && Recorded != track)
        {
            Recorded = track;
            changed = true;
        }
        string prefix = $"{step.Folder}/{Driver.StepTrees.PrefixOf(step.Number)}";
        List<TreeChoice> trees =
        [
            .. _files
                .Where(file =>
                    step.Number > 0
                    && file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && file.Path.EndsWith(Driver.StepTrees.Suffix, StringComparison.OrdinalIgnoreCase)
                )
                .Select(file => new TreeChoice(Driver.StepTrees.AppOf(file.Path), file.Path)),
        ];
        if (!trees.SequenceEqual(Trees))
        {
            changed = true;
            string? app = Tree?.App;
            Trees.Set(trees);
            OnPropertyChanged(nameof(ChooseApp));
            Tree = Trees.FirstOrDefault(each => each.App == app) ?? Trees.FirstOrDefault();
        }
        if (!_viewChosen)
            View = Recordings.Count > 0 ? "screen" : "picture";
        _loadingMoment = false;
        return changed;
    }

    private bool _loadingMoment;
    private Avalonia.Threading.DispatcherTimer? _liveVideo;

    private void FollowVideo()
    {
        if (!MonitorVisible || MonitorPanel != "steps" || !Following || Playing || Ended || View != "screen" || Watched is null
            || Moment is not { Current: true } || Recorded is null || Main.Client is null)
        {
            _liveVideo?.Stop();
            return;
        }
        LoadMoment();
    }

    /// <summary>The recordings of the run watched the server could not read: left on computers that are gone.</summary>
    private readonly HashSet<string> _unreadable = [];

    /// <summary>Shows what the step shown shows now: its screen at its end, or its controls, fetched only when looked at.</summary>
    private void LoadMoment()
    {
        if (!MonitorVisible || MonitorPanel != "steps" || _loadingMoment || Moment is not { } step || Watched is not { } row || Main.Client is not { } client)
            return;
        if (View == "screen")
        {
            bool live = !Ended && Following && step.Current && !Playing && Main.CurrentPage == this;
            if (live && Recorded is not null)
            {
                _liveVideo ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(50),
                    Avalonia.Threading.DispatcherPriority.Background, (_, _) => FollowVideo());
                if (!_liveVideo.IsEnabled)
                    _liveVideo.Start();
            }
            if (Recorded is { } recorded)
                _ = Main.TryAsync(async _ =>
                {
                    await RecordedScreen.ShowAsync(client, row.Run.Id, recorded.Entry, live ? long.MaxValue : step.End.UtcTicks);
                    // A recording left on a computer that is gone cannot be shown: the step shows what it has.
                    if (RecordedScreen.Unreadable == recorded.Entry && _unreadable.Add(recorded.Entry) && ChooseForMoment())
                        LoadMoment();
                });
            else
                RecordedScreen.Clear(UiText.NoVideoOfThisStepTheRun);
        }
        else if (View == "picture")
            _ = Main.TryAsync(_ => LoadPictureAsync(client, step));
        else if (View == "controls")
            _ = Main.TryAsync(_ => LoadTreeAsync(client, row.Run.Id));
    }

    private async Task LoadTreeAsync(ServerClient client, string run)
    {
        if (Tree is not { } tree)
        {
            _treeShown = null;
            Controls.Clear();
            ControlsNote = UiText.NoControlsSavedForThisStep;
            return;
        }
        if (tree.File == _treeShown)
            return;
        _treeShown = tree.File;
        ControlsNote = "Reading…";
        byte[] bytes = await ReadAllAsync(client, run, tree.File);
        if (_treeShown != tree.File)
            return;
        IReadOnlyList<ControlNode> windows = await Task.Run(() =>
        {
            using MemoryStream stream = new(bytes);
            return Driver.StepTrees.Read(stream);
        });
        if (_treeShown != tree.File)
            return;
        // Saved whole: every row has its children already, and none is read from the app.
        Controls.Set(windows.Select(window => new ControlRow(Main.Apps, window, int.MaxValue) { Open = true }));
        Control = null;
        ControlsNote = windows.Count == 0 ? UiText.TheAppHadNoWindowOpen : "";
    }

    private async Task LoadPictureAsync(ServerClient client, LiveStep step)
    {
        if (!MonitorVisible || MonitorPanel != "steps" || Watched is not { } row || step.Shots.LastOrDefault() is not { } shot || shot == _pictureShown)
            return;
        _pictureShown = shot;
        byte[] bytes;
        try
        {
            bytes = await ReadAllAsync(client, row.Run.Id, System.IO.Path.ChangeExtension(shot, ".small.jpg"));
        }
        catch (StreamJsonRpc.RemoteInvocationException)
        {
            // No small copy: the picture itself.
            bytes = await ReadAllAsync(client, row.Run.Id, shot);
        }
        Avalonia.Media.Imaging.Bitmap? picture = await Pictures.DecodeAsync(bytes);
        if (Moment != step || _pictureShown != shot)
        {
            picture?.Dispose();
            return;
        }
        Avalonia.Media.Imaging.Bitmap? old = MomentPicture;
        MomentPicture = picture;
        old?.Dispose();
    }

    private static async Task<byte[]> ReadAllAsync(ServerClient client, string run, string path)
    {
        using MemoryStream stream = new();
        await client.FetchAsync(run, path, stream);
        return stream.ToArray();
    }

    /// <summary>Reads what the run's sessions said since the last time, and shows it.</summary>
    private async Task ReadEventsAsync(ServerClient client, string run)
    {
        while (true)
        {
            IReadOnlyList<RunEvent> events = await client.Server.RunEventsAsync(run, _eventsRead, 500);
            if (Watched?.Run.Id != run)
                return;
            foreach (RunEvent said in events)
                Apply(said);
            if (events.Count > 0)
                _eventsRead = events[^1].Number;
            if (events.Count < 500)
                break;
        }
        OnPropertyChanged(nameof(LastIndex));
        if (Following && Steps.Count > 0 && Moment != Steps[^1])
            Show(Steps[^1]);
        else if (View == "picture" && Moment is { } shown && shown.Shots.LastOrDefault() != _pictureShown)
            _ = Main.TryAsync(_ => LoadPictureAsync(client, shown));
    }

    private void Apply(RunEvent said)
    {
        string key = $"{said.Session}/{said.TestNumber}";
        switch (said.Kind)
        {
            case "test":
                _outcomes[said.Test ?? ""] = "Running";
                Now = said.Test ?? "";
                break;
            case "tested":
                _outcomes[said.Test ?? ""] = said.Outcome ?? "Passed";
                if (_stepOfTest.TryGetValue(key, out LiveStep? last))
                    last.Finish(said.Time);
                break;
            case "entry" when said.Line == "Step":
            {
                if (_stepOfTest.TryGetValue(key, out LiveStep? before))
                    before.Finish(said.Time);
                LiveStep step = new(said.Test ?? "", said.Folder, before is null ? 1 : before.Number + 1, said.Text ?? "", said.Time)
                {
                    Current = true,
                };
                _stepOfTest[key] = step;
                Steps.Add(step);
                Now = $"{said.Test} · {step.Title}";
                break;
            }
            // Lines of the session outside its tests (connecting to apps) belong to no step; of reads and waits, the long ones.
            case "entry"
                when (said.Line is not ("Test" or "Read") || (said.Line == "Read" && said.DurationMs >= StepLine.LongMs))
                    && said.TestNumber > 0:
            {
                if (!_stepOfTest.TryGetValue(key, out LiveStep? step))
                {
                    step = new LiveStep(said.Test ?? "", said.Folder, 0, UiText.BeforeTheFirstStep, said.Time) { Current = true };
                    _stepOfTest[key] = step;
                    Steps.Add(step);
                }
                if (said.File is { } file && file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    step.Shots.Add(file);
                else
                    step.Lines.Add(
                        new StepLine(
                            said.Time.LocalDateTime.ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture),
                            said.App ?? "",
                            said.Text ?? "",
                            said.DurationMs > 0 ? TestWords.Duration(said.DurationMs) : "",
                            said.Error,
                            said.Line ?? "",
                            said.DurationMs >= StepLine.LongMs
                        )
                    );
                if (said.Error is not null && said.Line != "Event")
                    step.Failed = true;
                step.End = Later(step.End, said.Time + TimeSpan.FromMilliseconds(said.DurationMs));
                break;
            }
        }
    }

    private static DateTimeOffset Later(DateTimeOffset one, DateTimeOffset other) => one >= other ? one : other;

    /// <summary>Shows a desktop large, or all of them again.</summary>
    /// <param name="screen">Desktop to enlarge, or null to return to the overview.</param>
    [RelayCommand]
    public void Focus(ScreenViewModel? screen) => Focused = Focused == screen ? null : screen;

    partial void OnFocusedChanged(ScreenViewModel? oldValue, ScreenViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.Large = false;
        if (newValue is not null)
            newValue.Large = true;
    }

    /// <summary>Stops the run watched.</summary>
    /// <returns>A task that completes once the cancellation request finishes.</returns>
    [RelayCommand]
    public async Task CancelAsync()
    {
        if (Watched is { } row)
            await Main.TryAsync(client => client.Server.CancelAsync(row.Run.Id));
        await Main.RefreshAsync();
    }

    // ---- Replay -----------------------------------------------------------------------------------------------------

    private Avalonia.Threading.DispatcherTimer? _player;

    /// <summary>Whether the timeline plays on by itself, a step at a time.</summary>
    [ObservableProperty]
    public partial bool Playing { get; private set; }

    /// <summary>Available replay playback speeds.</summary>
    public IReadOnlyList<PlaybackSpeedOption> PlaybackSpeeds => PlaybackSpeedOption.All;

    /// <summary>Selected replay playback speed (default 1×).</summary>
    [ObservableProperty]
    public partial PlaybackSpeedOption PlaybackSpeed { get; set; } = PlaybackSpeedOption.Normal;

    /// <summary>
    /// Plays the timeline from the start of the step shown, or pauses it: the recorded screen as it went, in real time,
    /// with the steps following it; without a recording shown, a step every second and a half.
    /// </summary>
    [RelayCommand]
    public void Play()
    {
        if (Playing)
        {
            StopPlaying();
            return;
        }
        if (Steps.Count == 0)
            return;
        Following = false;
        if (Moment is null || MomentIndex >= LastIndex)
            Show(Steps[0]);
        _playedTo = Moment?.Time.UtcTicks ?? 0;
        _stepShownAt = 0;
        _playClock.Restart();
        _player ??= new Avalonia.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(33),
            Avalonia.Threading.DispatcherPriority.Background,
            (_, _) => PlayOn()
        );
        _player.Start();
        Playing = true;
    }

    private readonly System.Diagnostics.Stopwatch _playClock = new();

    /// <summary>The moment played, in UTC ticks of the run's clock.</summary>
    private long _playedTo;

    /// <summary>When the step shown was shown, by the playing clock, while going a step at a time.</summary>
    private long _stepShownAt;

    private void PlayOn()
    {
        double factor = PlaybackSpeed?.Factor ?? 1.0;
        if (View != "screen" || Recorded is not { } recorded || Watched is not { } row || Main.Client is not { } client)
        {
            if (_playClock.ElapsedMilliseconds - _stepShownAt < 1500.0 / factor)
                return;
            _stepShownAt = _playClock.ElapsedMilliseconds;
            if (MomentIndex >= LastIndex)
                StopPlaying();
            else
                Show(Steps[(int)Math.Round(MomentIndex) + 1]);
            return;
        }
        _playedTo += (long)(_playClock.Elapsed.Ticks * factor);
        _playClock.Restart();
        _stepShownAt = 0;
        if (_playedTo > Steps[^1].End.UtcTicks + TimeSpan.TicksPerSecond)
        {
            StopPlaying();
            return;
        }
        if (Steps.LastOrDefault(step => step.Time.UtcTicks <= _playedTo) is { } now && now != Moment)
            Show(now, playing: true);
        long ticks = _playedTo;
        _ = Main.TryAsync(_ => RecordedScreen.ShowAsync(client, row.Run.Id, recorded.Entry, ticks));
    }

    private void StopPlaying()
    {
        _player?.Stop();
        Playing = false;
    }

    /// <summary>Opens the run watched in Results.</summary>
    [RelayCommand]
    public void OpenResults()
    {
        if (Watched is { } row)
            Main.Results.Show(row.Run.Id);
    }

    private async Task RefreshRunsAsync(ServerClient client)
    {
        IReadOnlyList<ServerRun> runs = await client.Server.RunsAsync();
        string? watched = Watched?.Run.Id;
        Active.Set(runs.Where(run => !run.Finished).Select(run => new RunRow(run)));
        // A run that just ended stays watched until another is chosen, so its end can be seen.
        Watched =
            Active.FirstOrDefault(row => row.Run.Id == watched)
            ?? (runs.FirstOrDefault(run => run.Id == watched) is { } ended ? new RunRow(ended) : Active.FirstOrDefault());
    }

    private async Task RefreshWatchedAsync(ServerClient client)
    {
        if (Watched is not { } row)
            return;
        string id = row.Run.Id;
        await ReadEventsAsync(client, id);
        if (Watched?.Run.Id != id)
            return;
        if (row.Run.Finished)
        {
            foreach (LiveStep step in Steps.Where(step => step.Current))
                step.Current = false;
            Now = "";
        }
        // The server knows each test's outcome once its session has written it; until then, what the session said live.
        IReadOnlyList<RunTest> tests =
        [
            .. (await client.Server.RunTestsAsync(id)).Select(test =>
                test.Outcome is "Pending" or "Running" && _outcomes.TryGetValue(test.Name, out string? live)
                    ? test with
                    {
                        Outcome = live,
                    }
                    : test
            ),
        ];
        if (Watched?.Run.Id != id)
            return;
        if (!row.Run.Finished && !tests.Any(test => test.Outcome == "Running") && !Steps.Any(step => step.Current))
            Now = "";
        WatchedTests.Set(tests.Select(test => new RunTestRow(test)));
        SyncLiveTestChoices(tests);
        RebuildMarkers(tests);
        OnPropertyChanged(nameof(IsPreparing));
        OnPropertyChanged(nameof(PreparingStatus));
        int done = tests.Count(test => test.Outcome is not "Pending" and not "Running");
        int total = Math.Max(row.Run.Tests, tests.Count);
        Completion = total > 0 ? 100.0 * done / total : 0;
        TimeSpan duration = (row.Run.Ended ?? DateTimeOffset.UtcNow) - (row.Run.Started ?? row.Run.Submitted);
        if (duration < TimeSpan.Zero)
            duration = TimeSpan.Zero;
        Elapsed = $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
        Progress =
            row.Run.Finished ? $"{row.Run.State} · {tests.Count(test => test.Outcome == "Passed")} of {tests.Count} passed"
            : total > 0 ? (UiText.Spanish ? $"Completadas: {done} de {total}" : $"{done} of {total} done")
            : row.Run.State;
        if (MonitorVisible && MonitorPanel is "steps" or "output")
        {
            var files = await client.Server.RunFilesAsync(id);
            if (Watched?.Run.Id != id)
                return;
            _files = files;
            if (MonitorPanel == "output")
                await ReadLogAsync(client, id);
            else if (MonitorPanel == "steps" && !Playing && (ChooseForMoment() || Moment is { Current: true }))
                LoadMoment();
        }
        if (Watched?.Run.Id != id)
            return;
        if (Ended)
        {
            StopRunVideo();
            ShowDesktops = false;
            if (MonitorPanel == "desktops")
                MonitorPanel = "overview";
            await SummarizeAsync(client, row.Run, tests);
            return;
        }
        if (!ShowDesktops)
            return;
        IReadOnlyList<LiveComputer> live = row.Run.Finished
            ? []
            : [.. (await client.Server.LiveComputersAsync()).Where(each => each.Run == id)];
        if (!ShowDesktops)
            return;
        foreach (ScreenViewModel gone in Screens.Where(screen => live.All(each => each.Computer != screen.Computer)).ToList())
        {
            Screens.Remove(gone);
            if (Focused == gone)
                Focused = null;
        }
        foreach (LiveComputer computer in live.Where(each => Screens.All(screen => screen.Computer != each.Computer)))
            Screens.Add(new ScreenViewModel(Main, computer.Computer));
        foreach (ScreenViewModel screen in Focused is { } focused ? [focused] : Screens.ToList())
        {
            try
            {
                if (!ShowDesktops)
                    return;
                await screen.RefreshAsync(client);
            }
            catch (StreamJsonRpc.RemoteInvocationException)
            {
                // The computer's host stopped as the run ended: its last picture stays.
            }
        }
    }

    /// <summary>Says how the run that ended went, with a small picture of its last step.</summary>
    private async Task SummarizeAsync(ServerClient client, ServerRun run, IReadOnlyList<RunTest> tests)
    {
        int passed = tests.Count(test => test.Outcome == "Passed");
        int failed = tests.Count(test => test.Outcome is "Failed" or "NotRun");
        string count = tests.Count == 1 ? "1 test" : $"{tests.Count} tests";
        Summary = run.State switch
        {
            "Passed" => UiText.State("Passed"),
            "Failed" when failed > 0 => (UiText.Spanish ? $"Fallidas: {failed} de {tests.Count}" : $"Failed: {failed} of {tests.Count}"),
            "Cancelled" => UiText.State("Stopped"),
            _ => UiText.State(run.State),
        };
        string took = run.Started is { } started && run.Ended is { } ended ? TestWords.Duration((ended - started).TotalMilliseconds) : "";
        int skipped = tests.Count - passed - failed;
        string tested =
            passed == tests.Count
                ? count
                : $"{count}: "
                    + string.Join(
                        ", ",
                        new[] { (passed, "passed"), (failed, "failed"), (skipped, "skipped") }
                            .Where(part => part.Item1 > 0)
                            .Select(part => $"{part.Item1} {part.Item2}")
                    );
        if (UiText.Spanish)
            tested = $"Pruebas: {tests.Count} · {RunOutcomes.Summary(tests)}";
        SummaryDetail = string.Join(" · ", new[] { tested, took, run.Setup == "this computer" ? UiText.ThisComputer : run.Setup }.Where(part => part.Length > 0));
        OnPropertyChanged(nameof(EndedPassed));
        if (Steps.LastOrDefault(step => step.Shots.Count > 0) is not { } last || last.Shots[^1] == _previewOf)
            return;
        string shot = last.Shots[^1];
        _previewOf = shot;
        byte[] bytes;
        try
        {
            bytes = await ReadAllAsync(client, run.Id, System.IO.Path.ChangeExtension(shot, ".small.jpg"));
        }
        catch (StreamJsonRpc.RemoteInvocationException)
        {
            // No small copy: the picture itself.
            bytes = await ReadAllAsync(client, run.Id, shot);
        }
        if (Watched?.Run.Id != run.Id)
            return;
        Avalonia.Media.Imaging.Bitmap? decoded = await Pictures.DecodeAsync(bytes);
        if (Watched?.Run.Id != run.Id)
        {
            decoded?.Dispose();
            return;
        }
        Avalonia.Media.Imaging.Bitmap? old = Preview;
        Preview = decoded;
        old?.Dispose();
    }

    /// <summary>Reads what the program wrote since the last time, keeping the last lines.</summary>
    private async Task ReadLogAsync(ServerClient client, string run)
    {
        HostFile? file = _files.FirstOrDefault(each => each.Path == "output.log");
        if (Watched?.Run.Id != run || file is null || file.Length <= _logRead)
            return;
        // Only the end matters: skip what would be cut anyway.
        if (file.Length - _logRead > 256 * 1024)
            _logRead = file.Length - 256 * 1024;
        while (_logRead < file.Length)
        {
            byte[] part = await client.Server.ReadRunFileAsync(run, "output.log", _logRead, 256 * 1024);
            if (Watched?.Run.Id != run || part.Length == 0)
                break;
            _logRead += part.Length;
            _log.Append(Encoding.UTF8.GetString(part));
        }
        if (_log.Length > 64 * 1024)
            _log.Remove(0, _log.Length - 64 * 1024);
        Log = _log.ToString();
    }

    // ---- Refresh ----------------------------------------------------------------------------------------------------

    /// <inheritdoc/>
    public override async Task RefreshAsync(ServerClient client)
    {
        OnPropertyChanged(nameof(CanUseThisComputer));
        if (!CanUseThisComputer)
            ThisComputer = false;
        IReadOnlyList<ServerSuite> suites = await client.Server.SuitesAsync();
        string? suite = Suite;
        Suites.Set(suites.Select(each => each.Name).Order(StringComparer.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(NoSuites));
        // The picker drops its choice while its list changes: give it back.
        if (suite is not null && Suites.Contains(suite))
        {
            _loading = true;
            Suite = null;
            Suite = suite;
            _loading = false;
        }
        if (Suite is null || !Suites.Contains(Suite))
            Suite = Suites.FirstOrDefault();
        else if (suites.FirstOrDefault(each => each.Name == Suite) is { } current && current.Versions.Count != Versions.Count)
            await LoadVersionsAsync(client);

        IReadOnlyList<ServerPool> pools = Main.Info?.Pools ?? [];
        if (!Pools.Select(pool => pool.Name).SequenceEqual(pools.Select(pool => pool.Name)))
        {
            _loading = true;
            // The first time, one machine of the first pool: what a run needs most often.
            bool first = Pools.Count == 0 && !ThisComputer;
            Pools.Set(pools.Select(pool => new PoolCount(this, pool)));
            if (first && !CanUseThisComputer && Pools.FirstOrDefault() is { } pool)
                pool.Count = 1;
            if (first && CanUseThisComputer)
                ThisComputer = true;
            _loading = false;
            ChoicesChanged();
        }
        IReadOnlyList<string> lab = Main.Info?.Computers ?? [];
        if (!Lab.Select(computer => computer.Name).SequenceEqual(lab))
        {
            _loading = true;
            HashSet<string> picked = [.. Lab.Where(computer => computer.Picked).Select(computer => computer.Name)];
            Lab.Set(lab.Select(name => new LabChoice(this, name) { Picked = picked.Contains(name) }));
            _loading = false;
            ChoicesChanged();
        }
        await LoadSetupsAsync(client);

        await RefreshRunsAsync(client);
        await RefreshWatchedAsync(client);
    }

    private void SyncLiveTestChoices(IReadOnlyList<RunTest> runTests)
    {
        Dictionary<string, RunTest> byName = new(StringComparer.OrdinalIgnoreCase);
        foreach (RunTest test in runTests)
        {
            byName[test.Name] = test;
            if (!string.IsNullOrEmpty(test.Id))
                byName[test.Id] = test;
        }
        foreach (TestChoice choice in Tests)
        {
            if (byName.TryGetValue(choice.Name, out RunTest? match) || byName.TryGetValue(choice.Test.Id, out match))
            {
                choice.LiveOutcome = match.Outcome;
                choice.LiveTook = match.DurationMs > 0 ? $"{match.DurationMs / 1000.0:0.0}s" : "";
            }
            else
            {
                choice.LiveOutcome = "";
                choice.LiveTook = "";
            }
        }
    }

    private void RebuildMarkers(IReadOnlyList<RunTest> runTests)
    {
        DateTimeOffset? start = Steps.Count > 0 ? Steps[0].Time : Watched?.Run.Started;
        List<TimelineMarker> built = new(runTests.Count);
        List<Views.ScrubberMark> marks = [];
        foreach (RunTest test in runTests)
        {
            int idx = -1;
            for (int i = 0; i < Steps.Count; i++)
            {
                if (string.Equals(Steps[i].Test, test.Name, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            string elapsed = "—";
            if (idx >= 0 && start is { } origin)
            {
                TimeSpan delta = Steps[idx].Time - origin;
                if (delta < TimeSpan.Zero)
                    delta = TimeSpan.Zero;
                elapsed = $"{(int)delta.TotalMinutes}:{delta.Seconds:00}";
                marks.Add(
                    new Views.ScrubberMark(
                        idx,
                        elapsed,
                        test.Name,
                        true,
                        test.Outcome == "Passed",
                        test.Outcome is "Failed" or "NotRun",
                        test.Outcome == "Running"
                    )
                );
            }
            built.Add(new TimelineMarker(test.Name, elapsed, idx, test.Outcome));
        }
        for (int i = 0; i < Steps.Count; i++)
        {
            LiveStep step = Steps[i];
            marks.Add(
                new Views.ScrubberMark(
                    i,
                    step.At,
                    $"{step.Test} · {step.Title}",
                    false,
                    !step.Failed && !step.Current,
                    step.Failed,
                    step.Current
                )
            );
        }
        Markers.Set(built);
        ScrubberMarks.Set(marks);
    }
}
