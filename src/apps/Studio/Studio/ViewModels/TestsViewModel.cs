using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Driver;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>Words for what the server says about suites and tests.</summary>
public static class TestWords
{
    /// <summary>What runs a suite's tests, in words.</summary>
    /// <param name="kind">Suite kind reported by the server.</param>
    /// <returns>The display name of the suite kind.</returns>
    public static string Kind(string kind) =>
        kind switch
        {
            SuiteKinds.Declared => UiText.UnisonTests,
            _ => "Program",
        };

    /// <summary>What runs a suite's tests, explained.</summary>
    /// <param name="kind">Suite kind reported by the server.</param>
    /// <returns>A description of how the suite is executed.</returns>
    public static string KindHelp(string kind) =>
        kind switch
        {
            SuiteKinds.Declared => UiText.TestsDeclaredWithUnisonIhmAutomationEach,
            _ => UiText.APlainProgramOneTestPassedWhen,
        };

    /// <summary>Formats a test count with the appropriate singular or plural noun.</summary>
    /// <param name="count">Number of tests to display.</param>
    /// <returns>The localized test count.</returns>
    internal static string TestCount(int count) =>
        UiText.Spanish ? count == 1 ? "1 prueba" : $"{count} pruebas"
        : count == 1 ? "1 test" : $"{count} tests";

    /// <summary>Formats the supported number of computers for one test.</summary>
    /// <param name="fewest">Minimum number required.</param>
    /// <param name="most">Maximum number that can be used.</param>
    /// <returns>A count or inclusive range with a localized unit.</returns>
    internal static string ComputerRange(int fewest, int most) =>
        !UiText.Spanish ? ActorPlan.Computers(fewest, most)
        : most > fewest ? $"{fewest} a {most} equipos"
        : fewest == 1 ? "1 equipo" : $"{fewest} equipos";

    /// <summary>How many computers, in words.</summary>
    /// <param name="count">Number of computers required.</param>
    /// <returns>The localized number of computers.</returns>
    public static string Computers(int count) => TestWords.ComputerRange(count, count);

    /// <summary>How many computers a test runs on, in words: "2 computers", or "1 to 3 computers" when an actor spreads.</summary>
    /// <param name="test">Test to display or execute.</param>
    /// <returns>A localized count or range of computers.</returns>
    public static string Computers(TestInfo test) => TestWords.ComputerRange(Math.Max(1, test.ComputersNeeded), test.ComputersUsable);

    /// <summary>A test's actors in words: "operator ×2 · supervisor · node ×3 spread".</summary>
    /// <param name="actors">Actor definitions and their placement constraints.</param>
    /// <returns>A description of the actors and their placement.</returns>
    public static string Actors(IReadOnlyList<TestActor>? actors) =>
        actors is { Count: > 0 }
            ? string.Join(
                " · ",
                actors.Select(actor =>
                    actor.Count <= 1
                        ? actor.Name
                        : actor.Placement switch
                        {
                            ActorPlacement.Together => UiText.Spanish ? $"{actor.Name} ×{actor.Count} en el mismo equipo" : $"{actor.Name} ×{actor.Count} together",
                            ActorPlacement.Spread => UiText.Spanish ? $"{actor.Name} ×{actor.Count} en distintos equipos" : $"{actor.Name} ×{actor.Count} spread",
                            _ => $"{actor.Name} ×{actor.Count}",
                        }
                )
            )
            : "";

    /// <summary>A duration, short.</summary>
    /// <param name="ms">Elapsed time in milliseconds.</param>
    /// <returns>The duration formatted for display.</returns>
    public static string Duration(double ms) =>
        ms < 1000 ? $"{ms:0} ms"
        : ms < 60000 ? $"{ms / 1000:0.0} s"
        : $"{(int)(ms / 60000)} min {ms % 60000 / 1000:0} s";
}

/// <summary>A suite in the library.</summary>
public sealed record SuiteRow(ServerSuite Suite)
{
    /// <summary>Its name.</summary>
    public string Name => Suite.Name;

    /// <summary>Its newest version, kind and size, in a line.</summary>
    public string Line =>
        Suite.Latest is { } latest
            ? $"v{latest.Version} · {TestWords.Kind(latest.Kind)} · {TestWords.TestCount(latest.Tests)}"
            : UiText.NoVersions;

    /// <summary>Who added its newest version, and when.</summary>
    public string Added => Suite.Latest is { } latest ? $"{latest.AddedBy} · {latest.Added.LocalDateTime:dd MMM HH:mm}" : "";

    /// <summary>How many computers its tests need at most.</summary>
    public string Needs => Suite.Latest is { ComputersNeeded: > 0 } latest ? TestWords.ComputerRange(latest.ComputersNeeded, latest.ComputersUsable) : "";

    /// <summary>The same suite with the same versions: lists keep their rows while nothing changed.</summary>
    /// <param name="other">Value to compare with the current row.</param>
    /// <returns>True when both rows have the same suite name and versions.</returns>
    public bool Equals(SuiteRow? other) => other is not null && Name == other.Name && Suite.Versions.SequenceEqual(other.Suite.Versions);

    /// <inheritdoc/>
    public override int GetHashCode() => Name.GetHashCode(StringComparison.Ordinal);
}

/// <summary>A node of a suite's tests as a tree: a namespace, a class, or a test.</summary>
public abstract partial class TestNode : ObservableObject
{
    /// <summary>Its name.</summary>
    public abstract string Name { get; }

    /// <summary>Its name, as the tree's node is read aloud or by an automation endpoint.</summary>
    public override string ToString() => Name;

    /// <summary>Whether what is in it shows.</summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>Told when a person opens or closes it.</summary>
    public Action<TestNode>? Toggled { get; init; }

    partial void OnIsExpandedChanged(bool value) => Toggled?.Invoke(this);
}

/// <summary>A namespace or a class, with the tests in it that the search matches.</summary>
/// <param name="key">What names it among the suite's nodes, to remember whether it is open.</param>
/// <param name="name">Its name.</param>
/// <param name="isClass">Whether it is a class rather than a namespace.</param>
/// <param name="children">What is in it.</param>
public sealed class TestGroup(string key, string name, bool isClass, IReadOnlyList<TestNode> children) : TestNode
{
    /// <summary>What names it among the suite's nodes.</summary>
    public string Key => key;

    /// <inheritdoc/>
    public override string Name => name;

    /// <summary>Whether it is a class rather than a namespace.</summary>
    public bool IsClass => isClass;

    /// <summary>What is in it.</summary>
    public IReadOnlyList<TestNode> Children => children;

    /// <summary>How many tests are in it, in all.</summary>
    public int Count { get; } = children.Sum(child => child is TestGroup group ? group.Count : 1);
}

/// <summary>A parameter of a test, as its details show it.</summary>
public sealed record ParameterLine(TestParameter Parameter)
{
    /// <summary>Its name.</summary>
    public string Name => Parameter.Name;

    /// <summary>Its default, or that it has none.</summary>
    public string Default => Parameter.Default.Length > 0 ? Parameter.Default : UiText.NoDefault;

    /// <summary>The values it takes, when only some.</summary>
    public string Choices => (Parameter.Choices ?? []).Count > 0 ? string.Join(" · ", Parameter.Choices!) : "";

    /// <summary>What it changes.</summary>
    public string? Description => Parameter.Description;
}

/// <summary>A test of a suite, as the library shows it.</summary>
public sealed class TestCard(TestInfo test) : TestNode
{
    /// <summary>The test.</summary>
    public TestInfo Test => test;

    /// <inheritdoc/>
    public override string Name => Test.Name;

    /// <summary>Its parameters.</summary>
    public IReadOnlyList<ParameterLine> Parameters { get; } = [.. (test.Parameters ?? []).Select(each => new ParameterLine(each))];

    /// <summary>Whether it takes parameters.</summary>
    public bool HasParameters => Parameters.Count > 0;

    /// <summary>Its method's source; null when the suite does not carry it.</summary>
    public string? Code => Test.Code;

    /// <summary>Whether its source is known.</summary>
    public bool HasCode => Code is { Length: > 0 };

    /// <summary>Where its source is: its file and line.</summary>
    public string Where => Test.File is { } file ? (Test.Line is { } line ? (UiText.Spanish ? $"{file} · línea {line}" : $"{file} · line {line}") : file) : "";

    /// <summary>What it checks.</summary>
    public string? Description => Test.Description;

    /// <summary>The situation it plays out.</summary>
    public string? Scenario => Test.Scenario;

    /// <summary>Its tags.</summary>
    public IReadOnlyList<string> Tags => Test.Tags ?? [];

    /// <summary>Whether it has tags.</summary>
    public bool HasTags => Tags.Count > 0;

    /// <summary>Its actors, in words.</summary>
    public string Actors => TestWords.Actors(Test.Actors);

    /// <summary>How many computers it needs, in words.</summary>
    public string Needs => TestWords.Computers(Test);

    /// <summary>Why it is skipped; null when it is not.</summary>
    public string? Skip => Test.Skip;

    /// <summary>Whether it is skipped.</summary>
    public bool IsSkipped => Test.Skip is not null;

    /// <summary>Whether it runs only when a run names it.</summary>
    public bool IsExplicit => Test.Explicit;

    /// <summary>Whether a search matches it.</summary>
    /// <param name="query">Search text entered by the user.</param>
    /// <returns>True if the test matches the search text.</returns>
    public bool Matches(string query) =>
        query.Length == 0
        || Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (Scenario?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (Test.Case?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || Tags.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A version of a suite that can be checked for bulk removal.</summary>
public sealed partial class VersionChoice(SuiteVersion version, bool isLatest, Action onChanged) : ObservableObject
{
    /// <summary>The version.</summary>
    public SuiteVersion Version { get; } = version;

    /// <summary>Whether this is the newest version of the suite.</summary>
    public bool IsLatest { get; } = isLatest;

    /// <summary>The version, who added it, and when.</summary>
    public string Label => $"v{Version.Version} · {Version.AddedBy} · {Version.Added.LocalDateTime:dd MMM HH:mm}";

    /// <summary>Whether it is checked for removal.</summary>
    [ObservableProperty]
    public partial bool Checked { get; set; }

    partial void OnCheckedChanged(bool value) => onChanged();
}

/// <summary>Tests: the suites the server keeps, their versions and tests, adding and removing them.</summary>
public sealed partial class TestsViewModel(MainViewModel main) : PageViewModel(main)
{
    /// <summary>The suites.</summary>
    public ObservableCollection<SuiteRow> Suites { get; } = [];

    /// <summary>Whether suites are loading for the first time.</summary>
    [ObservableProperty]
    public partial bool LoadingSuites { get; private set; } = true;

    /// <summary>Whether the chosen suite's tests are loading.</summary>
    [ObservableProperty]
    public partial bool LoadingTests { get; private set; }

    /// <summary>The suite shown.</summary>
    [ObservableProperty]
    public partial SuiteRow? Chosen { get; set; }

    /// <summary>The versions of the suite shown, newest first.</summary>
    public ObservableCollection<SuiteVersion> Versions { get; } = [];

    /// <summary>The versions of the suite shown, checkable for bulk removal.</summary>
    public ObservableCollection<VersionChoice> VersionChoices { get; } = [];

    /// <summary>Whether the suite shown has more than one version.</summary>
    public bool HasMultipleVersions => Versions.Count > 1;

    /// <summary>Whether the inline multi-version manager is open.</summary>
    [ObservableProperty]
    public partial bool ManagingVersions { get; set; }

    /// <summary>Number of versions currently checked in the version manager.</summary>
    public int CheckedVersionsCount => VersionChoices.Count(v => v.Checked);

    /// <summary>Whether at least one version is checked in the version manager.</summary>
    public bool HasCheckedVersions => CheckedVersionsCount > 0;

    /// <summary>Label for the version manager's bulk delete button.</summary>
    public string DeleteCheckedVersionsText => (UiText.Spanish ? $"Eliminar ({CheckedVersionsCount})" : $"Delete ({CheckedVersionsCount})");

    /// <summary>The version shown.</summary>
    [ObservableProperty]
    public partial SuiteVersion? Version { get; set; }

    /// <summary>
    /// The tests of the version shown that the search matches, as a tree: by namespace, then class, from each test's
    /// full name. A plain program's one test stands alone.
    /// </summary>
    public ObservableCollection<TestNode> Tree { get; } = [];

    /// <summary>The node chosen in the tree.</summary>
    [ObservableProperty]
    public partial object? Selected { get; set; }

    /// <summary>The test whose details show.</summary>
    [ObservableProperty]
    public partial TestCard? Test { get; private set; }

    /// <summary>Whether a phone shows the test chosen rather than the tree.</summary>
    [ObservableProperty]
    public partial bool TestOpen { get; set; }

    /// <summary>A search of the tests by name, description or tag.</summary>
    [ObservableProperty]
    public partial string Query { get; set; } = "";

    /// <summary>How many tests the search shows, in words.</summary>
    public string TestsText => TestWords.TestCount(_shown);

    /// <summary>Whether the server keeps no suites.</summary>
    [ObservableProperty]
    public partial bool Empty { get; private set; }

    /// <summary>Whether a suite is being sent.</summary>
    [ObservableProperty]
    public partial bool Adding { get; private set; }

    /// <summary>Whether a phone shows the suite chosen rather than the list.</summary>
    [ObservableProperty]
    public partial bool DetailOpen { get; set; }

    private IReadOnlyList<SuiteRow> _selectedSuites = [];

    /// <summary>Number of suites currently selected in the list.</summary>
    public int SelectedSuitesCount => _selectedSuites.Count;

    /// <summary>Whether more than one suite is selected in the list.</summary>
    public bool HasMultiSelection => SelectedSuitesCount > 1;

    /// <summary>Whether the bulk action bar should be visible.</summary>
    public bool ShowBulkBar => HasMultiSelection && Main.Info?.Tester == true;

    /// <summary>Selection count text for the bulk action bar.</summary>
    public string SelectedCountText => UiText.Spanish ? $"Suites seleccionadas: {SelectedSuitesCount}" : $"{SelectedSuitesCount} selected";

    /// <summary>Raised when the view should clear extra multi-selected rows.</summary>
    public event Action? ClearSelectionRequested;

    /// <summary>Updates the tracked multi-selection from the list view.</summary>
    /// <param name="selected">Rows currently selected in the list.</param>
    public void UpdateSelectedSuites(IReadOnlyList<SuiteRow> selected)
    {
        _selectedSuites = selected;
        OnPropertyChanged(nameof(SelectedSuitesCount));
        OnPropertyChanged(nameof(HasMultiSelection));
        OnPropertyChanged(nameof(ShowBulkBar));
        OnPropertyChanged(nameof(SelectedCountText));
    }

    /// <summary>How the command line reaches the server shown and where it runs: this computer for the Studio's own.</summary>
    public string ServerAddress => Main.Current is { IsLocal: false } server ? $"--server {server.Address} --setup <setup>" : "--this";

    /// <summary>What runs the version shown, explained.</summary>
    public string KindHelp => Version is { } version ? TestWords.KindHelp(version.Kind) : "";

    /// <summary>What runs the version shown.</summary>
    public string KindText => Version is { } version ? TestWords.Kind(version.Kind) : "";

    /// <summary>Where the version shown was built from, when known.</summary>
    public string Source => Version?.Source ?? "";

    private List<TestCard> _all = [];
    private int _shown;
    private bool _refreshing;
    private bool _building;

    /// <summary>The groups a person closed, by key: groups are open otherwise.</summary>
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);

    partial void OnChosenChanged(SuiteRow? value)
    {
        ManagingVersions = false;
        TestOpen = false;
        Versions.Set(value is null ? [] : value.Suite.Versions.Reverse());
        VersionChoices.Set(Versions.Select((v, i) => new VersionChoice(v, i == 0, NotifyVersionChoicesChanged)));
        OnPropertyChanged(nameof(HasMultipleVersions));
        NotifyVersionChoicesChanged();
        Version = Versions.FirstOrDefault();
        if (!_refreshing && value is not null)
            DetailOpen = true;
    }

    private void NotifyVersionChoicesChanged()
    {
        OnPropertyChanged(nameof(CheckedVersionsCount));
        OnPropertyChanged(nameof(HasCheckedVersions));
        OnPropertyChanged(nameof(DeleteCheckedVersionsText));
    }

    partial void OnVersionChanged(SuiteVersion? value)
    {
        OnPropertyChanged(nameof(KindHelp));
        OnPropertyChanged(nameof(KindText));
        OnPropertyChanged(nameof(Source));
        _all = [];
        Test = null;
        TestOpen = false;
        Show();
        if (value is not null && Chosen is { } suite && Main.Client is { } client)
            _ = Main.TryAsync(_ => LoadTestsAsync(client, suite.Name, value.Version));
    }

    partial void OnQueryChanged(string value) => Show();

    partial void OnSelectedChanged(object? value)
    {
        if (value is not TestCard test)
            return;
        Test = test;
        if (!_building)
            TestOpen = true;
    }

    private async Task LoadTestsAsync(ServerClient client, string suite, string version)
    {
        LoadingTests = true;
        try
        {
            IReadOnlyList<TestInfo> tests = await client.Server.TestsAsync(suite, version);
            if (Chosen?.Name != suite || Version?.Version != version)
                return;
            _all = [.. tests.Select(test => new TestCard(test))];
            Show();
        }
        finally
        {
            LoadingTests = false;
        }
    }

    /// <summary>
    /// Builds the tree of the tests the search matches, keeping the groups a person closed closed (all open while
    /// searching) and the test chosen chosen while it still shows; the first test otherwise.
    /// </summary>
    private void Show()
    {
        string query = Query.Trim();
        List<TestCard> shown = [.. _all.Where(test => test.Matches(query))];
        _shown = shown.Count;
        List<TestNode> roots = [];
        if (Version?.Kind == SuiteKinds.Program)
            roots.AddRange(shown);
        else
        {
            foreach (IGrouping<string?, TestCard> space in shown.GroupBy(test => PlaceOf(test.Test)?.Space))
            {
                if (space.Key is null)
                {
                    roots.AddRange(space);
                    continue;
                }
                List<TestNode> classes =
                [
                    .. space
                        .GroupBy(test => PlaceOf(test.Test)!.Value.Type)
                        .Select(type => Group($"{space.Key}/{type.Key}", type.Key.Replace('+', '.'), true, [.. type], query)),
                ];
                if (space.Key.Length == 0)
                    roots.AddRange(classes);
                else
                    roots.Add(Group(space.Key, space.Key, false, classes, query));
            }
        }
        _building = true;
        try
        {
            Tree.Set(roots);
            Test = Test is { } chosen && shown.Contains(chosen) ? chosen : shown.FirstOrDefault();
            Selected = Test;
        }
        finally
        {
            _building = false;
        }
        OnPropertyChanged(nameof(TestsText));
    }

    private TestGroup Group(string key, string name, bool isClass, IReadOnlyList<TestNode> children, string query) =>
        new(key, name, isClass, children) { IsExpanded = query.Length > 0 || !_closed.Contains(key), Toggled = Remember };

    /// <summary>Remembers a group a person opened or closed, unless a search opened every group.</summary>
    private void Remember(TestNode node)
    {
        if (_building || Query.Trim().Length > 0 || node is not TestGroup group)
            return;
        if (group.IsExpanded)
            _closed.Remove(group.Key);
        else
            _closed.Add(group.Key);
    }

    /// <summary>
    /// A test's namespace and class from its id, the full name of its method (arguments after the name dropped); null
    /// when the id is not such a name.
    /// </summary>
    private static (string Space, string Type)? PlaceOf(TestInfo test)
    {
        string id = test.Id.IndexOf('(', StringComparison.Ordinal) is >= 0 and int open ? test.Id[..open] : test.Id;
        int method = id.LastIndexOf('.');
        if (method <= 0)
            return null;
        string type = id[..method];
        int dot = type.LastIndexOf('.');
        return dot < 0 ? ("", type) : (type[..dot], type[(dot + 1)..]);
    }

    /// <summary>Goes back from a suite to the list.</summary>
    [RelayCommand]
    public void Back() => DetailOpen = false;

    /// <summary>Goes back from a test to the tree.</summary>
    [RelayCommand]
    public void BackToTests() => TestOpen = false;

    /// <summary>Sends a built suite (.zip) a person picks; the server keeps it as the suite's newest version.</summary>
    /// <returns>A task representing selection and upload of a test suite.</returns>
    [RelayCommand]
    public async Task AddAsync()
    {
        if (await Main.PickSuiteAsync() is not { } file || Main.AddProject(file))
            return;
        Adding = true;
        Main.Say((UiText.Spanish ? $"Enviando {file.Name}…" : $"Sending {file.Name}…"));
        await Main.TryAsync(async client =>
        {
            await using Stream stream = await file.ReadAsync();
            ServerSuite suite = await client.AddSuiteAsync(stream);
            Main.Say(UiText.Spanish ? $"Se ha añadido la suite «{suite.Name}» (v{suite.Latest?.Version})." : $"{suite.Name} v{suite.Latest?.Version} added.", NoticeKind.Success);
            await RefreshAsync(client);
            Chosen = Suites.FirstOrDefault(row => row.Name == suite.Name);
        });
        Adding = false;
    }

    /// <summary>Removes the version shown after confirmation.</summary>
    [RelayCommand]
    public void Delete()
    {
        if (Chosen is not { } suite || Version is not { } version)
            return;
        bool last = suite.Suite.Versions.Count == 1;
        Main.AskConfirm(
            last ? UiText.DeleteSuitePermanently : UiText.RemoveVersion,
            last
                ? UiText.Spanish ? $"La versión {version.Version} es la única que queda. Si la eliminas, también se eliminará la suite «{suite.Name}». No podrás deshacer esta acción."
                    : $"Permanently delete \"{suite.Name}\" (v{version.Version} is its only version)? This cannot be undone."
                : (UiText.Spanish ? $"¿Eliminar la versión {version.Version} de la suite «{suite.Name}»? No podrás deshacer esta acción." : $"Remove v{version.Version} from \"{suite.Name}\"? This cannot be undone."),
            last || UiText.Spanish ? UiText.Delete : UiText.Remove,
            danger: true,
            async () =>
            {
                await Main.TryAsync(async client =>
                {
                    await client.Server.DeleteSuiteAsync(suite.Name, last ? null : version.Version);
                    string message = UiText.Spanish
                        ? last ? $"Se ha eliminado la suite «{suite.Name}»." : $"Se ha eliminado la versión {version.Version} de «{suite.Name}»."
                        : last ? $"{suite.Name} removed." : $"{suite.Name} v{version.Version} removed.";
                    Main.Say(message, NoticeKind.Success);
                    await RefreshAsync(client);
                });
            }
        );
    }

    /// <summary>Deletes all suites in the current multi-selection permanently.</summary>
    [RelayCommand]
    public void AskDeleteSelectedSuites()
    {
        List<SuiteRow> suites = [.. _selectedSuites];
        if (suites.Count == 0)
            return;
        int count = suites.Count;
        Main.AskConfirm(
            UiText.DeleteSuitesPermanently,
            (UiText.Spanish ? $"¿Eliminar las suites seleccionadas ({count}) y todas sus versiones? No podrás deshacer esta acción." : $"Permanently delete {count} suites and all their versions? This cannot be undone."),
            UiText.Delete,
            danger: true,
            async () =>
            {
                await Main.TryAsync(async client =>
                {
                    foreach (SuiteRow suite in suites)
                        await client.Server.DeleteSuiteAsync(suite.Name, null);
                    Main.Say((UiText.Spanish ? $"Suites eliminadas: {count}." : $"Deleted {count} suites."), NoticeKind.Success);
                    await RefreshAsync(client);
                });
            }
        );
    }

    /// <summary>Clears extra selected suites in the list, keeping only the current suite.</summary>
    [RelayCommand]
    public void ClearMultiSelection() => ClearSelectionRequested?.Invoke();

    /// <summary>Deletes either all multi-selected suites or the selected suite version (for context menu).</summary>
    [RelayCommand]
    public void ContextDelete()
    {
        if (HasMultiSelection)
            AskDeleteSelectedSuites();
        else
            Delete();
    }

    /// <summary>Opens or closes the inline multi-version manager.</summary>
    [RelayCommand]
    public void ToggleManageVersions() => ManagingVersions = !ManagingVersions;

    /// <summary>Checks every version except the newest one.</summary>
    [RelayCommand]
    public void SelectOlderVersions()
    {
        for (int i = 0; i < VersionChoices.Count; i++)
            VersionChoices[i].Checked = i > 0;
    }

    /// <summary>Removes all checked versions of the chosen suite after confirmation.</summary>
    [RelayCommand]
    public void AskDeleteCheckedVersions()
    {
        if (Chosen is not { } suite)
            return;
        List<SuiteVersion> picked = [.. VersionChoices.Where(v => v.Checked).Select(v => v.Version)];
        if (picked.Count == 0)
            return;
        bool all = picked.Count == VersionChoices.Count;
        string noun = UiText.Spanish ? (picked.Count == 1 ? "versión" : "versiones") : picked.Count == 1 ? "version" : "versions";
        Main.AskConfirm(
            all ? UiText.DeleteSuitePermanently : (UiText.Spanish ? $"¿Eliminar {picked.Count} {noun}?" : $"Remove {picked.Count} {noun}?"),
            all
                ? (UiText.Spanish ? $"Al eliminar todas las versiones, también se eliminará la suite «{suite.Name}». No podrás deshacer esta acción." : $"All {picked.Count} versions of \"{suite.Name}\" are selected. Removing them will permanently delete the entire suite. This cannot be undone.")
                : (UiText.Spanish ? $"¿Eliminar {picked.Count} {noun} de la suite «{suite.Name}»? No podrás deshacer esta acción." : $"Remove {picked.Count} {noun} from \"{suite.Name}\"? This cannot be undone."),
            all || UiText.Spanish ? UiText.Delete : UiText.Remove,
            danger: true,
            async () =>
            {
                await Main.TryAsync(async client =>
                {
                    if (all)
                        await client.Server.DeleteSuiteAsync(suite.Name, null);
                    else
                    {
                        foreach (SuiteVersion version in picked)
                            await client.Server.DeleteSuiteAsync(suite.Name, version.Version);
                    }
                    ManagingVersions = false;
                    string message = UiText.Spanish
                        ? all ? $"Se ha eliminado la suite «{suite.Name}»." : $"Versiones eliminadas de «{suite.Name}»: {picked.Count}."
                        : all ? $"{suite.Name} removed." : $"Removed {picked.Count} {noun} from {suite.Name}.";
                    Main.Say(message, NoticeKind.Success);
                    await RefreshAsync(client);
                });
            }
        );
    }

    /// <summary>Opens Run with every test of the version shown.</summary>
    [RelayCommand]
    public void RunAll()
    {
        if (Chosen is { } suite)
            Main.Run.Prepare(suite.Name, Version?.Version, null);
    }

    /// <summary>Opens Run with one test.</summary>
    /// <param name="test">Test to display or execute.</param>
    [RelayCommand]
    public void RunOne(TestCard test)
    {
        if (Chosen is { } suite)
            Main.Run.Prepare(suite.Name, Version?.Version, test.Test.Id);
    }

    /// <inheritdoc/>
    public override async Task RefreshAsync(ServerClient client)
    {
        OnPropertyChanged(nameof(ServerAddress));
        IReadOnlyList<ServerSuite> suites = await client.Server.SuitesAsync();
        string? chosen = Chosen?.Name;
        string? version = Version?.Version;
        _refreshing = true;
        try
        {
            Suites.Set(suites.OrderBy(suite => suite.Name, StringComparer.OrdinalIgnoreCase).Select(suite => new SuiteRow(suite)));
            Empty = Suites.Count == 0;
            SuiteRow? again = Suites.FirstOrDefault(row => row.Name == chosen) ?? Suites.FirstOrDefault();
            if (again != Chosen)
            {
                Chosen = again;
                if (version is not null && Versions.FirstOrDefault(each => each.Version == version) is { } same)
                    Version = same;
            }
        }
        finally
        {
            _refreshing = false;
            LoadingSuites = false;
        }
    }
}
