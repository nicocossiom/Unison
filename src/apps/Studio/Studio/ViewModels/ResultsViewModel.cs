using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A session's <c>results.json</c>, as far as the Studio reads it.</summary>
internal sealed record SessionResults(DateTimeOffset? Started, string? Computer, string? Title, List<SessionTest>? Tests);

/// <summary>A test of a session.</summary>
internal sealed record SessionTest(
    int Number,
    string? Id,
    string Name,
    string Outcome,
    string? Error,
    double DurationMs,
    string? Folder,
    List<SessionLine>? Timeline
);

/// <summary>A line of a session's timeline.</summary>
internal sealed record SessionLine(
    DateTimeOffset Time,
    string App,
    string Kind,
    string Text,
    double? DurationMs = null,
    string? Error = null,
    string? File = null
);

/// <summary>A picture a step took of a computer's desktop or an app, loaded when first shown.</summary>
public sealed partial class Shot(ResultsViewModel page, string run, string path, string label) : ObservableObject
{
    /// <summary>What it shows: the app or computer, and what it was taken for.</summary>
    public string Label { get; } = label;

    /// <summary>The picture's file in the run's files.</summary>
    public string Path { get; } = path;

    /// <summary>The picture, small.</summary>
    [ObservableProperty]
    public partial Bitmap? Picture { get; private set; }

    private bool _loading;

    /// <summary>Loads the picture, the small copy beside it when there is one.</summary>
    /// <param name="client">Authenticated client for the selected server.</param>
    /// <returns>A task that completes after loading the requested data.</returns>
    public async Task LoadAsync(ServerClient client)
    {
        if (_loading || Picture is not null)
            return;
        _loading = true;
        try
        {
            string small = System.IO.Path.ChangeExtension(Path, ".small.jpg");
            Picture = await Pictures.DecodeAsync(await page.ReadBytesAsync(client, run, page.HasFile(small) ? small : Path));
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>Opens it full size in the file view.</summary>
    [RelayCommand]
    public void Open() => page.OpenFile(Path);
}

/// <summary>A line of what a step did.</summary>
/// <param name="At">When, from the test's start.</param>
/// <param name="App">The app it was about.</param>
/// <param name="Text">What happened.</param>
/// <param name="Took">How long it took.</param>
/// <param name="Error">Why it failed, if it did.</param>
/// <param name="Kind">Action, Read, Event or Note.</param>
/// <param name="Long">Whether it took long enough to show even when it only read or waited.</param>
public sealed record StepLine(string At, string App, string Text, string Took, string? Error, string Kind, bool Long = false)
{
    /// <summary>A read or wait at least this long shows among a step's actions.</summary>
    public const double LongMs = 2000;

    /// <summary>Whether it read or waited, rather than acted.</summary>
    public bool IsRead => Kind == "Read";

    /// <summary>Whether it is left out of a step's lines: a read or wait that was quick.</summary>
    public bool Hidden => IsRead && !Long && !Failed;

    /// <summary>Whether an app said it.</summary>
    public bool IsEvent => Kind == "Event";

    /// <summary>Whether it failed.</summary>
    public bool Failed => Error is not null && Kind != "Event";
}

/// <summary>A step of a test: its name, how long it took, what it did and the pictures it took.</summary>
public sealed partial class ResultStep(int number, string title, string took = "") : ObservableObject
{
    /// <summary>How long it took, from its start to the next step or the end of its test; empty when not known.</summary>
    public string Took { get; } = took;

    /// <summary>Its number in the test.</summary>
    public int Number { get; } = number;

    /// <summary>What it does, in words.</summary>
    public string Title { get; } = title;

    /// <summary>What it did.</summary>
    public List<StepLine> Lines { get; } = [];

    /// <summary>The pictures it took.</summary>
    public List<Shot> Shots { get; } = [];

    /// <summary>Whether it failed.</summary>
    public bool Failed => Lines.Any(line => line.Failed);

    /// <summary>How many pictures it took, in words.</summary>
    public string ShotsText => Shots.Count == 1 ? UiText.Label1Picture : UiText.Spanish ? $"{Shots.Count} imágenes" : $"{Shots.Count} pictures";

    /// <summary>Whether it took pictures.</summary>
    public bool HasShots => Shots.Count > 0;

    /// <summary>Whether its pictures are shown.</summary>
    [ObservableProperty]
    public partial bool ShotsOpen { get; set; }
}

/// <summary>A test of a run: what it is, how it went, and its steps when opened.</summary>
public sealed partial class ResultTest(ResultsViewModel page, RunTest test, TestInfo? info) : ObservableObject
{
    /// <summary>How it went, as the server says.</summary>
    public RunTest Test { get; } = test;

    /// <summary>Its row, for the outcome's look.</summary>
    public RunTestRow Row { get; } = new(test);

    /// <summary>Its name and how it went, as the row is read aloud or by an automation endpoint.</summary>
    public override string ToString() => Row.ToString();

    /// <summary>Short failure description with expected and actual text when available.</summary>
    public string ErrorSummary { get; } = test.Outcome == "Failed" ? FailureText.Summary(test.Error) : test.Error ?? "";
    /// <summary>Source file and line reported by the test project.</summary>
    public string SourceLocation { get; } = info?.File is { Length: > 0 } file
        ? info.Line is > 0 ? $"{file}:{info.Line}" : file
        : "";
    /// <summary>Whether the test provides a location or source code.</summary>
    public bool HasSource => !string.IsNullOrEmpty(info?.Code) || SourceLocation.Length > 0;
    /// <summary>Test source while the source panel is open.</summary>
    public string? SourceCode => SourceOpen ? info?.Code : null;

    /// <summary>Whether the test source panel is expanded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceCode))]
    public partial bool SourceOpen { get; set; }

    /// <summary>Whether this attempt failed.</summary>
    public bool IsFailure => Test.Outcome == "Failed";
    /// <summary>Replay action appropriate to the outcome.</summary>
    public string ReplayLabel => IsFailure ? UiText.ReplayFailure : UiText.Replay;

    /// <summary>Screenshot associated with the failure, when available.</summary>
    [ObservableProperty]
    public partial Shot? Evidence { get; private set; }

    /// <summary>Step or source location of the failure.</summary>
    [ObservableProperty]
    public partial string FailureLocation { get; private set; } = "";

    /// <summary>Whether step details are expanded.</summary>
    [ObservableProperty]
    public partial bool DetailsOpen { get; set; } = test.Outcome != "Failed";

    /// <summary>What it checks.</summary>
    public string? Description { get; } = info?.Description;

    /// <summary>The situation it plays out.</summary>
    public string? Scenario { get; } = info?.Scenario;

    /// <summary>Its tags.</summary>
    public IReadOnlyList<string> Tags { get; } = info?.Tags ?? [];

    /// <summary>Which attempt this is, when it ran more than once: "attempt 2".</summary>
    public string Attempt => Test.Attempt > 1 ? (UiText.Spanish ? $"intento {Test.Attempt}" : $"attempt {Test.Attempt}") : "";

    /// <summary>Why it was skipped, when it was.</summary>
    public string? Skip { get; } = info?.Skip;

    /// <summary>Its steps, once read.</summary>
    public ObservableCollection<ResultStep> Steps { get; } = [];

    /// <summary>Whether it is opened.</summary>
    [ObservableProperty]
    public partial bool Open { get; set; }

    /// <summary>Whether its steps are being read.</summary>
    [ObservableProperty]
    public partial bool Loading { get; private set; }

    /// <summary>Whether it left no steps to show.</summary>
    [ObservableProperty]
    public partial bool NoSteps { get; private set; }

    partial void OnOpenChanged(bool value)
    {
        if (value && Steps.Count == 0 && !NoSteps)
            _ = page.LoadStepsAsync(this);
    }

    /// <summary>Opens or closes it.</summary>
    [RelayCommand]
    public void Toggle() => Open = !Open;

    /// <summary>Why no steps show: none yet, or none were recorded.</summary>
    [ObservableProperty]
    public partial string NoStepsText { get; private set; } = "";

    /// <summary>Takes its steps as read.</summary>
    internal void Fill(IEnumerable<ResultStep> steps)
    {
        NoStepsText = page.Going ? UiText.StepsShowHereAsItRuns : UiText.NoStepsRecorded;
        Steps.Set(steps);
        NoSteps = Steps.Count == 0;
        if (IsFailure && Steps.Count > 0)
        {
            ResultStep? failed = Steps.FirstOrDefault(step => step.Failed);
            var focus = failed ?? Steps[^1];
            FailureLocation = (failed is null ? UiText.LastStep : UiText.FailedStep) + $" · {focus.Title}";
            Evidence = Steps.Take(Steps.IndexOf(focus) + 1).SelectMany(step => step.Shots).LastOrDefault();
        }
        Loading = false;
    }

    internal void StartLoading() => Loading = true;
}

/// <summary>A line of the run's timeline: every test's lines in time order.</summary>
/// <param name="At">When, from the run's start.</param>
/// <param name="Test">The test it belongs to.</param>
/// <param name="Line">What happened.</param>
public sealed record TimelineRow(string At, string Test, StepLine Line)
{
    /// <summary>Whether it is a step's start.</summary>
    public bool IsStep => Line.Kind == "Step";
}

/// <summary>A file's size in words: 512 B, 820 KB, 1.6 MB.</summary>
public static class FileSize
{
    /// <summary>The size in words.</summary>
    /// <param name="bytes">Size in bytes.</param>
    /// <returns>The size formatted with an appropriate unit.</returns>
    public static string Text(long bytes) =>
        bytes < 1024 ? $"{bytes} B"
        : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB"
        : bytes < 1024L * 1024 * 1024 ? $"{bytes / 1024.0 / 1024:0.#} MB"
        : $"{bytes / 1024.0 / 1024 / 1024:0.#} GB";
}

/// <summary>Results: every run; for one its tests with their steps and pictures, its replay, timeline, files and output.</summary>
public sealed partial class ResultsViewModel(MainViewModel main) : PageViewModel(main)
{
    /// <summary>The most of a text file read and shown; the rest is saved to be seen.</summary>
    private const int ShownMost = 128 * 1024;

    /// <summary>The most of the run's output read, from its end.</summary>
    private const int OutputMost = 256 * 1024;

    /// <summary>Kinds of files that are never text.</summary>
    private static readonly HashSet<string> Binary = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gz",
        ".zip",
        ".7z",
        ".exe",
        ".dll",
        ".pdb",
        ".bin",
        ".dmp",
        ".mp4",
        ".webm",
        ".ico",
        ".gif",
        ".nupkg",
    };

    /// <summary>The run gone through again.</summary>
    public RunReplay Replay { get; } = new(main);

    /// <summary>Every run, newest first, that the search matches.</summary>
    public ObservableCollection<RunRow> Runs { get; } = [];

    /// <summary>A search of the runs by suite, setup, person or state.</summary>
    [ObservableProperty]
    public partial string Query { get; set; } = "";

    /// <summary>The run shown.</summary>
    [ObservableProperty]
    public partial RunRow? Selected { get; set; }

    /// <summary>The part of the run shown: tests, timeline, files or output.</summary>
    [ObservableProperty]
    public partial string Section { get; set; } = "tests";

    /// <summary>Its tests.</summary>
    public ObservableCollection<ResultTest> Tests { get; } = [];

    /// <summary>Its timeline.</summary>
    public ObservableCollection<TimelineRow> Timeline { get; } = [];

    /// <summary>Whether reads and waits are shown in the timeline.</summary>
    [ObservableProperty]
    public partial bool ShowReads { get; set; }

    /// <summary>Its files.</summary>
    public ObservableCollection<HostFile> Files { get; } = [];

    /// <summary>The end of what its program wrote.</summary>
    [ObservableProperty]
    public partial string Output { get; private set; } = "";

    /// <summary>The file chosen.</summary>
    [ObservableProperty]
    public partial HostFile? File { get; set; }

    /// <summary>The file chosen, when it is a picture.</summary>
    [ObservableProperty]
    public partial Bitmap? Picture { get; private set; }

    /// <summary>The file chosen, when it is text.</summary>
    [ObservableProperty]
    public partial string? Text { get; private set; }

    /// <summary>The language of the text, for its colours: json, xml, html, log or text.</summary>
    [ObservableProperty]
    public partial string Language { get; private set; } = "text";

    /// <summary>What there is to say of the file chosen: its kind and size, or how much of it is shown.</summary>
    [ObservableProperty]
    public partial string FileNote { get; private set; } = "";

    /// <summary>Whether the file chosen is an application recording, to play.</summary>
    [ObservableProperty]
    public partial bool FileIsRecording { get; private set; }

    /// <summary>Whether the file chosen is being read.</summary>
    [ObservableProperty]
    public partial bool FileLoading { get; private set; }

    private int _fileAsked;

    /// <summary>How many tests passed, failed and did not run, in words.</summary>
    [ObservableProperty]
    public partial string Counts { get; private set; } = "";

    /// <summary>Whether the run list is loading for the first time.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyList))]
    public partial bool LoadingList { get; private set; } = true;

    /// <summary>Whether the selected run's details are currently loading.</summary>
    [ObservableProperty]
    public partial bool LoadingDetail { get; private set; }

    /// <summary>Whether the empty-list message should show (not while initial load is running).</summary>
    public bool ShowEmptyList => !LoadingList && Runs.Count == 0;

    /// <summary>Whether a phone shows the run chosen rather than the list.</summary>
    [ObservableProperty]
    public partial bool DetailOpen { get; set; }

    /// <summary>Whether archived runs are shown instead of active runs.</summary>
    [ObservableProperty]
    public partial bool ShowArchived { get; set; }

    /// <summary>Number of archived runs.</summary>
    public int ArchivedCount => _all.Count(r => r.Run.Archived);

    /// <summary>Whether there are any archived runs.</summary>
    public bool HasArchived => ArchivedCount > 0;

    /// <summary>Tooltip for the Archived runs button.</summary>
    public string ArchivedButtonTip => ArchivedCount > 0 ? (UiText.Spanish ? $"Ver ejecuciones archivadas ({ArchivedCount})" : $"View archived runs ({ArchivedCount})") : UiText.ViewArchivedRuns;

    /// <summary>Empty-list message for the current view.</summary>
    public string EmptyListText => ShowArchived ? UiText.NoArchivedRuns : UiText.NoRuns;

    /// <summary>Whether the selected run can be archived, restored, or deleted.</summary>
    public bool CanModifySelected => Selected is { Run.Finished: true } && Main.Info?.Tester == true;

    /// <summary>Whether the run selected has tests that failed or did not run, and can be rerun for them.</summary>
    [ObservableProperty]
    public partial bool CanRerunFailed { get; private set; }

    /// <summary>Runs the tests of the run selected that failed or did not run, again.</summary>
    /// <returns>A task representing submission of the rerun request.</returns>
    [RelayCommand]
    public async Task RerunFailedAsync()
    {
        if (Selected is not { Run: { Finished: true, Suite: { } suite } run } || !CanRerunFailed)
            return;
        await Main.TryAsync(async client =>
        {
            ServerRun started = await client.Server.StartRunAsync(RunOutcomes.Rerun(suite, run.Version, run.Id));
            Main.Follow(started);
        });
    }

    /// <summary>Label for the Archive / Restore button.</summary>
    public string ArchiveButtonText => Selected?.Run.Archived == true ? (UiText.Spanish ? "Restaurar" : "Restore") : (UiText.Spanish ? "Archivar" : "Archive");

    private IReadOnlyList<RunRow> _selectedRuns = [];

    /// <summary>Number of runs currently selected in the list.</summary>
    public int SelectedRunsCount => _selectedRuns.Count;

    /// <summary>Whether more than one run is selected in the list.</summary>
    public bool HasMultiSelection => SelectedRunsCount > 1;

    /// <summary>Whether bulk archive/restore/delete can be applied to the current selection.</summary>
    public bool CanModifyBulk => Main.Info?.Tester == true && _selectedRuns.Any(r => r.Run.Finished);

    /// <summary>Whether the bulk action bar should be visible.</summary>
    public bool ShowBulkBar => HasMultiSelection && CanModifyBulk;

    /// <summary>Label for the bulk Archive / Restore button.</summary>
    public string BulkArchiveText => ShowArchived ? (UiText.Spanish ? "Restaurar" : "Restore") : (UiText.Spanish ? "Archivar" : "Archive");

    /// <summary>Selection count text for the bulk action bar.</summary>
    public string SelectedCountText => UiText.Spanish ? $"Ejecuciones seleccionadas: {SelectedRunsCount}" : $"{SelectedRunsCount} selected";

    /// <summary>Raised when the view should clear extra multi-selected rows.</summary>
    public event Action? ClearSelectionRequested;

    /// <summary>Updates the tracked multi-selection from the list view.</summary>
    /// <param name="selected">Rows currently selected in the list.</param>
    public void UpdateSelectedRuns(IReadOnlyList<RunRow> selected)
    {
        _selectedRuns = selected;
        OnPropertyChanged(nameof(SelectedRunsCount));
        OnPropertyChanged(nameof(HasMultiSelection));
        OnPropertyChanged(nameof(CanModifyBulk));
        OnPropertyChanged(nameof(ShowBulkBar));
        OnPropertyChanged(nameof(BulkArchiveText));
        OnPropertyChanged(nameof(SelectedCountText));
    }

    partial void OnShowArchivedChanged(bool value)
    {
        OnPropertyChanged(nameof(EmptyListText));
        OnPropertyChanged(nameof(BulkArchiveText));
        Filter();
    }

    [RelayCommand]
    public void ToggleArchived() => ShowArchived = !ShowArchived;

    /// <param name="mode">Archive filter chosen by the user.</param>
    [RelayCommand]
    public void SetArchivedFilter(string mode) => ShowArchived = mode == "archived";

    [RelayCommand]
    public void AskArchive()
    {
        if (Selected is not { Run: { Finished: true } run })
            return;
        bool target = !run.Archived;
        Main.AskConfirm(
            target ? UiText.ArchiveRun : UiText.RestoreRun,
            target
                ? (UiText.Spanish ? $"¿Archivar la ejecución «{run.Name}» ({run.Id})? Podrás restaurarla o eliminarla más adelante." : $"Move \"{run.Name}\" ({run.Id}) to Archived? You can restore or delete it later.")
                : (UiText.Spanish ? $"¿Devolver «{run.Name}» ({run.Id}) a la lista de ejecuciones activas?" : $"Restore \"{run.Name}\" ({run.Id}) back to Active runs?"),
            target ? (UiText.Spanish ? "Archivar" : "Archive") : (UiText.Spanish ? "Restaurar" : "Restore"),
            danger: false,
            async () =>
            {
                await Main.TryAsync(async client =>
                {
                    await client.Server.ArchiveRunAsync(run.Id, target);
                    Main.Say(target ? UiText.RunArchived : UiText.RunRestored);
                    await RefreshAsync(client);
                });
            }
        );
    }

    [RelayCommand]
    public void AskDelete()
    {
        if (Selected is not { Run: { Finished: true } run })
            return;
        Main.AskConfirm(
            UiText.DeleteRunPermanently,
            (UiText.Spanish ? $"¿Eliminar la ejecución «{run.Name}» ({run.Id}) y todas sus grabaciones, capturas y registros? No podrás deshacer esta acción." : $"Permanently delete \"{run.Name}\" ({run.Id}) and all its recordings, screenshots, and logs? This cannot be undone."),
            UiText.Delete,
            danger: true,
            async () =>
            {
                await Main.TryAsync(async client =>
                {
                    await client.Server.DeleteRunAsync(run.Id);
                    Main.Say(UiText.RunDeleted);
                    await RefreshAsync(client);
                });
            }
        );
    }

    /// <summary>Archives or restores all finished runs in the current multi-selection.</summary>
    [RelayCommand]
    public void AskArchiveSelected()
    {
        List<ServerRun> runs = [.. _selectedRuns.Where(r => r.Run.Finished).Select(r => r.Run)];
        if (runs.Count == 0)
            return;
        bool target = !ShowArchived;
        string noun = UiText.Spanish ? (runs.Count == 1 ? "ejecución" : "ejecuciones") : runs.Count == 1 ? "run" : "runs";
        Main.AskConfirm(
            target ? (UiText.Spanish ? $"¿Archivar {runs.Count} {noun}?" : $"Archive {runs.Count} {noun}?") : (UiText.Spanish ? $"¿Restaurar {runs.Count} {noun}?" : $"Restore {runs.Count} {noun}?"),
            target
                ? (UiText.Spanish ? $"¿Archivar {runs.Count} {noun}? Después podrás restaurar o eliminar cualquier ejecución archivada." : $"Move {runs.Count} finished {noun} to Archived? You can restore or delete them later.")
                : (UiText.Spanish ? $"¿Devolver {runs.Count} {noun} a la lista de ejecuciones activas?" : $"Restore {runs.Count} finished {noun} back to Active runs?"),
            target ? (UiText.Spanish ? "Archivar" : "Archive") : (UiText.Spanish ? "Restaurar" : "Restore"),
            danger: false,
            async () =>
            {
                await Main.TryAsync(async client =>
                {
                    foreach (ServerRun run in runs)
                        await client.Server.ArchiveRunAsync(run.Id, target);
                    Main.Say(target ? (UiText.Spanish ? $"Ejecuciones archivadas: {runs.Count}." : $"Archived {runs.Count} {noun}.") : (UiText.Spanish ? $"Ejecuciones restauradas: {runs.Count}." : $"Restored {runs.Count} {noun}."));
                    await RefreshAsync(client);
                });
            }
        );
    }

    /// <summary>Deletes all finished runs in the current multi-selection permanently.</summary>
    [RelayCommand]
    public void AskDeleteSelected()
    {
        List<ServerRun> runs = [.. _selectedRuns.Where(r => r.Run.Finished).Select(r => r.Run)];
        if (runs.Count == 0)
            return;
        string noun = UiText.Spanish ? (runs.Count == 1 ? "ejecución" : "ejecuciones") : runs.Count == 1 ? "run" : "runs";
        Main.AskConfirm(
            (UiText.Spanish ? $"¿Eliminar definitivamente {runs.Count} {noun}?" : $"Delete {runs.Count} {noun} permanently?"),
            (UiText.Spanish ? $"¿Eliminar {runs.Count} {noun} y todas sus grabaciones, capturas y registros? No podrás deshacer esta acción." : $"Permanently delete {runs.Count} finished {noun} and all their recordings, screenshots, and logs? This cannot be undone."),
            UiText.Delete,
            danger: true,
            async () =>
            {
                await Main.TryAsync(async client =>
                {
                    foreach (ServerRun run in runs)
                        await client.Server.DeleteRunAsync(run.Id);
                    Main.Say((UiText.Spanish ? $"Ejecuciones eliminadas: {runs.Count}." : $"Deleted {runs.Count} {noun}."));
                    await RefreshAsync(client);
                });
            }
        );
    }

    /// <summary>Clears extra selected runs in the list, keeping only the current run.</summary>
    [RelayCommand]
    public void ClearMultiSelection() => ClearSelectionRequested?.Invoke();

    /// <summary>Archives or restores either all multi-selected runs or the active run (for context menu).</summary>
    [RelayCommand]
    public void ContextArchive()
    {
        if (HasMultiSelection)
            AskArchiveSelected();
        else
            AskArchive();
    }

    /// <summary>Deletes either all multi-selected runs or the active run (for context menu).</summary>
    [RelayCommand]
    public void ContextDelete()
    {
        if (HasMultiSelection)
            AskDeleteSelected();
        else
            AskDelete();
    }

    /// <summary>The run's suite and version, in words.</summary>
    public string SuiteText =>
        Selected?.Run is { Suite: { } suite } run
            ? $"{suite}{(run.Version is { } version ? $" v{version}" : "")}"
            : Selected?.Run.Name ?? "";

    private List<RunRow> _all = [];
    private string? _shown;
    private bool _choosing;
    private readonly Dictionary<string, SessionResults?> _sessions = [];
    private long _outputLength = -1;

    partial void OnQueryChanged(string value) => Filter();

    partial void OnShowReadsChanged(bool value)
    {
        _ = Main.TryAsync(BuildTimelineAsync);
    }

    partial void OnSectionChanged(string value)
    {
        if (value == "timeline" && Timeline.Count == 0)
            _ = Main.TryAsync(BuildTimelineAsync);
        else if (value == "replay")
            _ = Main.TryAsync(LoadReplayAsync);
    }

    private void Filter()
    {
        string query = Query.Trim();
        Runs.Set(
            _all.Where(row =>
                row.Run.Archived == ShowArchived
                && (
                    query.Length == 0
                    || $"{row.Run.Id} {row.Run.Name} {row.Run.Suite} {row.Run.Setup} {row.Run.User} {row.Run.State}".Contains(
                        query,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
            )
        );
        OnPropertyChanged(nameof(ArchivedCount));
        OnPropertyChanged(nameof(HasArchived));
        OnPropertyChanged(nameof(ArchivedButtonTip));
        OnPropertyChanged(nameof(ShowEmptyList));
    }

    /// <summary>Shows a run, from elsewhere in the Studio.</summary>
    /// <param name="run">Identifier of the run being displayed.</param>
    public void Show(string run)
    {
        Main.Go("results");
        if (_all.FirstOrDefault(row => row.Run.Id == run) is { } row)
            Selected = row;
        else
            _wanted = run;
    }

    private string? _wanted;

    /// <summary>Whether the run shown is still going on.</summary>
    internal bool Going => Selected?.Run.Finished == false;

    /// <summary>Goes back from a run to the list.</summary>
    [RelayCommand]
    public void Back() => DetailOpen = false;

    /// <summary>Shows a part of the run.</summary>
    /// <param name="section">Identifier of the section to display.</param>
    [RelayCommand]
    public void ShowSection(string section) => Section = section;

    partial void OnSelectedChanged(RunRow? value)
    {
        if (value is not null)
            foreach (var notice in Main.Notices.Where(n => n.Run is { Finished: true } run && (run.Id == value.Run.Id || run.State == "Passed")).ToList())
                Main.Dismiss(notice);
        OnPropertyChanged(nameof(CanModifySelected));
        OnPropertyChanged(nameof(ArchiveButtonText));
        _shown = null;
        _shownTests = null;
        _sessions.Clear();
        Tests.Clear();
        Timeline.Clear();
        File = null;
        ShowPicture(null);
        Text = null;
        FileNote = "";
        FileIsRecording = false;
        _replayKey = null;
        _pendingTest = null;
        _pendingRecording = null;
        Replay.Clear();
        _outputLength = -1;
        OnPropertyChanged(nameof(SuiteText));
        if (!_choosing && value is not null)
            DetailOpen = true;
        _ = Main.TryAsync(ShowAsync);
    }

    partial void OnFileChanged(HostFile? value)
    {
        if (value is not null && Selected is { } run)
            _ = Main.TryAsync(client => OpenAsync(client, run.Run.Id, value));
    }

    /// <summary>Plays the recording chosen in the files in the replay.</summary>
    [RelayCommand]
    public void PlayFile()
    {
        if (File is { } file)
            PlayRecording(file.Path);
    }

    private void PlayRecording(string path)
    {
        _pendingRecording = path;
        if (Section == "replay")
            _ = Main.TryAsync(LoadReplayAsync);
        else
            Section = "replay";
    }

    /// <summary>Saves the file chosen where a person chooses.</summary>
    /// <returns>A task that completes when the file is saved or the picker is cancelled.</returns>
    [RelayCommand]
    public async Task SaveFileAsync()
    {
        if (File is not { } file || Selected is not { } row || Main.Files is not { } files)
            return;
        string name = System.IO.Path.GetFileName(file.Path);
        string extension = System.IO.Path.GetExtension(name);
        await Main.TryAsync(async client =>
        {
            if (
                await files.SaveAsync(
                    name,
                    extension.Length > 0 ? extension[1..].ToUpperInvariant() + " file" : "File",
                    extension.Length > 0 ? "*" + extension : "*.*",
                    stream => client.FetchAsync(row.Run.Id, file.Path, stream)
                )
            )
                Main.Say(UiText.Spanish ? $"Se ha guardado «{name}»." : $"{name} saved.");
        });
    }

    /// <summary>Goes through a test again in the replay.</summary>
    /// <param name="test">Test to display or execute.</param>
    [RelayCommand]
    public void ReplayTest(ResultTest test)
    {
        _pendingTest = test.Test;
        if (Section == "replay")
            _ = Main.TryAsync(LoadReplayAsync);
        else
            Section = "replay";
    }

    private string? _replayKey;
    private bool _replayLoading;
    private RunTest? _pendingTest;
    private string? _pendingRecording;

    /// <summary>Gives the replay the run's steps and files when they changed, then what was asked of it.</summary>
    private async Task LoadReplayAsync(ServerClient client)
    {
        if (Selected is not { } row || _replayLoading)
            return;
        string id = row.Run.Id;
        string key = $"{id}|{row.Run.State}|{_eventsRead}|{Files.Count}";
        if (key != _replayKey)
        {
            _replayLoading = true;
            try
            {
                List<ReplayStep> steps = await ReplayStepsAsync(client, id);
                if (Selected?.Run.Id != id)
                    return;
                _replayKey = key;
                Replay.Load(id, [.. Files], steps);
            }
            finally
            {
                _replayLoading = false;
            }
        }
        if (_pendingTest is { } test)
        {
            _pendingTest = null;
            Replay.ShowTest(test.Name);
            var attempt = Replay.Steps.Where(step => step.Test == test.Name && step.Folder == test.Folder).ToList();
            if (test.Outcome == "Failed" && attempt.Count > 0)
                Replay.ShowStep(attempt.FirstOrDefault(step => step.Failed) ?? attempt[^1]);
            else if (attempt.Count > 0)
                Replay.ShowStep(attempt[0]);
        }
        if (_pendingRecording is { } recording)
        {
            _pendingRecording = null;
            await Replay.OpenRecordingAsync(client, recording);
        }
    }

    /// <summary>
    /// The run's steps in time order: as its sessions said them live where the run kept that, else from their results.
    /// </summary>
    private async Task<List<ReplayStep>> ReplayStepsAsync(ServerClient client, string run)
    {
        List<ReplayStep> steps = [];
        if (_eventsOf == run && _events.Any(said => said.Kind == "entry"))
        {
            Dictionary<string, ReplayStep> stepOf = [];
            foreach (RunEvent said in _events)
            {
                string key = $"{said.Session}/{said.TestNumber}";
                stepOf.TryGetValue(key, out ReplayStep? step);
                if (said.Kind == "tested" && step is not null)
                    step.End = Later(step.End, said.Time);
                else if (said.Kind == "entry" && said.Line == "Step")
                {
                    if (step is not null)
                        step.End = Later(step.End, said.Time);
                    ReplayStep next = new(said.Test ?? "", said.Folder, step is null ? 1 : step.Number + 1, said.Text ?? "", said.Time);
                    stepOf[key] = next;
                    steps.Add(next);
                }
                // Lines of the session outside its tests (connecting to apps) belong to no step.
                else if (said.Kind == "entry" && said.Line is not (null or "Test") && (said.Line != "Read" || said.Error is not null) && said.TestNumber > 0)
                {
                    if (step is null)
                    {
                        step = new ReplayStep(said.Test ?? "", said.Folder, 0, UiText.BeforeTheFirstStep, said.Time);
                        stepOf[key] = step;
                        steps.Add(step);
                    }
                    AddLine(
                        step,
                        new SessionLine(said.Time, said.App ?? "", said.Line, said.Text ?? "", said.DurationMs, said.Error, said.File),
                        said.File
                    );
                }
            }
        }
        else
        {
            foreach (
                string results in Files.Select(file => file.Path).Where(path => path.EndsWith("/results.json", StringComparison.Ordinal))
            )
            {
                string session = results[..results.LastIndexOf('/')];
                foreach (SessionTest test in (await SessionAsync(client, run, session))?.Tests ?? [])
                {
                    string? folder = test.Folder is { } name ? $"{session}/{name}" : null;
                    ReplayStep? step = null;
                    foreach (SessionLine line in (test.Timeline ?? []).OrderBy(line => line.Time))
                    {
                        if (line.Kind == "Step")
                        {
                            if (step is not null)
                                step.End = Later(step.End, line.Time);
                            step = new ReplayStep(test.Name, folder, step is null ? 1 : step.Number + 1, line.Text, line.Time);
                            steps.Add(step);
                            continue;
                        }
                        if (line.Kind == "Test" || (line.Kind == "Read" && line.Error is null))
                            continue;
                        if (step is null)
                        {
                            step = new ReplayStep(test.Name, folder, 0, UiText.BeforeTheFirstStep, line.Time);
                            steps.Add(step);
                        }
                        AddLine(step, line, line.File is { } file && folder is not null ? $"{folder}/{file}" : line.File);
                    }
                }
            }
        }
        return [.. steps.OrderBy(step => step.Time)];
    }

    private static void AddLine(ReplayStep step, SessionLine line, string? file)
    {
        if (file is not null && file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            step.Shots.Add(file);
        else
            step.Lines.Add(
                new StepLine(
                    line.Time.LocalDateTime.ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture),
                    line.App,
                    line.Text,
                    line.DurationMs is > 0 and double ms ? TestWords.Duration(ms) : "",
                    line.Error,
                    line.Kind
                )
            );
        if (line.Error is not null && line.Kind != "Event")
            step.Failed = true;
        step.End = Later(step.End, line.Time + TimeSpan.FromMilliseconds(line.DurationMs ?? 0));
    }

    private static DateTimeOffset Later(DateTimeOffset one, DateTimeOffset other) => one >= other ? one : other;

    /// <summary>Opens a file of the run in the files view.</summary>
    /// <param name="path">Path relative to the run artifacts.</param>
    public void OpenFile(string path)
    {
        Section = "files";
        File = Files.FirstOrDefault(file => file.Path == path);
    }

    /// <summary>Whether the run has a file.</summary>
    /// <param name="path">Path relative to the run artifacts.</param>
    /// <returns>True if the file is present in the selected run.</returns>
    public bool HasFile(string path) => Files.Any(file => file.Path == path);

    /// <summary>Opens the run's self-contained HTML report in the system browser (or downloads it on web).</summary>
    /// <returns>A task that completes after opening the report.</returns>
    [RelayCommand]
    public async Task OpenReportAsync()
    {
        if (Selected is not { } row)
            return;
        List<HostFile> reports = [.. Files.Where(file => file.Path.EndsWith("report.html", StringComparison.OrdinalIgnoreCase))];
        if (reports.Count == 0)
        {
            Main.Say(UiText.ThisRunLeftNoReport, error: true);
            return;
        }
        if (OperatingSystem.IsBrowser())
        {
            await SaveReportAsync();
            return;
        }
        await Main.TryAsync(async client =>
        {
            byte[] report = await ReadBytesAsync(client, row.Run.Id, reports[0].Path);
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unison-reports");
            Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, $"{row.Run.Id}-report.html");
            await System.IO.File.WriteAllBytesAsync(path, report);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        });
    }

    /// <summary>Saves the run's report, the one of each session it ran, where a person chooses.</summary>
    /// <returns>A task that completes when the report is saved or the picker is cancelled.</returns>
    [RelayCommand]
    public async Task SaveReportAsync()
    {
        if (Selected is not { } row || Main.Files is not { } files)
            return;
        List<HostFile> reports = [.. Files.Where(file => file.Path.EndsWith("report.html", StringComparison.OrdinalIgnoreCase))];
        if (reports.Count == 0)
        {
            Main.Say(UiText.ThisRunLeftNoReport, error: true);
            return;
        }
        await Main.TryAsync(async client =>
        {
            // The report holds its pictures itself, so it can be opened anywhere.
            byte[] report = await ReadBytesAsync(client, row.Run.Id, reports[0].Path);
            if (
                await files.SaveAsync($"{row.Run.Id}-report.html", UiText.ReportHtml, "*.html", stream => stream.WriteAsync(report).AsTask())
            )
                Main.Say(UiText.ReportSaved);
        });
    }

    /// <inheritdoc/>
    public override async Task RefreshAsync(ServerClient client)
    {
        string? selected = _wanted ?? Selected?.Run.Id;
        _wanted = null;
        try
        {
            _all = [.. (await client.Server.RunsAsync()).Select(run => new RunRow(run))];
            LoadingList = false;
            Filter();
            RunRow? again = Runs.FirstOrDefault(row => row.Run.Id == selected) ?? Runs.FirstOrDefault();
            if (again != Selected)
            {
                _choosing = selected is null;
                Selected = again;
                _choosing = false;
            }
            // A run going on is shown as it goes: what its sessions said since the last time.
            else if (Selected is { } row && (_shown != row.Run.State || !row.Run.Finished))
                await ShowAsync(client);
        }
        finally
        {
            LoadingList = false;
        }
    }

    /// <summary>What the selected run's sessions said as it ran, as the server keeps it.</summary>
    private readonly List<RunEvent> _events = [];
    private int _eventsRead;
    private string? _eventsOf;
    private string? _shownTests;

    private async Task ReadEventsAsync(ServerClient client, string run)
    {
        if (_eventsOf != run)
        {
            _events.Clear();
            _eventsRead = 0;
            _eventsOf = run;
        }
        while (true)
        {
            IReadOnlyList<RunEvent> read = await client.Server.RunEventsAsync(run, _eventsRead, 1000);
            _events.AddRange(read);
            if (read.Count > 0)
                _eventsRead = read[^1].Number;
            if (read.Count < 1000)
                return;
        }
    }

    /// <summary>A test's lines as its session said them live; empty for a run that kept none.</summary>
    private List<SessionLine> LiveLines(RunTest test) =>
        [
            .. _events
                .Where(said => said.Kind == "entry" && said.Test == test.Name && said.Folder == test.Folder)
                .Select(said => new SessionLine(
                    said.Time,
                    said.App ?? "",
                    said.Line ?? "",
                    said.Text ?? "",
                    said.DurationMs > 0 ? said.DurationMs : null,
                    said.Error,
                    said.File
                )),
        ];

    private async Task ShowAsync(ServerClient client)
    {
        if (Selected is not { } row)
            return;
        string id = row.Run.Id;
        bool initialForRun = _shownTests is null || _eventsOf != id;
        if (initialForRun)
            LoadingDetail = true;
        try
        {
            _shown = row.Run.State;
            // The three are independent: asked for together.
            Task<IReadOnlyList<HostFile>> reading = client.Server.RunFilesAsync(id);
            Task<IReadOnlyList<RunTest>> testing = client.Server.RunTestsAsync(id);
            await ReadEventsAsync(client, id);
            IReadOnlyList<HostFile> files = await reading;
            Files.Set(files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase));
            if (Selected?.Run.Id != id)
                return;
            if (Section == "replay")
                await LoadReplayAsync(client);
            Dictionary<string, string> live = [];
            foreach (RunEvent said in _events.Where(said => said.Kind is "test" or "tested" && said.Test is not null))
                live[said.Test!] = said.Kind == "test" ? "Running" : said.Outcome ?? "Passed";
            IReadOnlyList<RunTest> tests =
            [
                .. (await testing).Select(test =>
                    test.Outcome is "Pending" or "Running" && live.TryGetValue(test.Name, out string? now)
                        ? test with
                        {
                            Outcome = now,
                        }
                        : test
                ),
            ];
            // Nothing new: the tests and their steps stay as they are, opened or not.
            string shownTests = $"{row.Run.State}|{_eventsRead}|{string.Join(",", tests.Select(test => $"{test.Outcome}{test.Attempt}"))}";
            if (shownTests == _shownTests && Tests.Count > 0)
                return;
            _shownTests = shownTests;
            IReadOnlyList<TestInfo> infos = [];
            if (row.Run.Suite is { } suite)
            {
                try
                {
                    infos = await client.Server.TestsAsync(suite, row.Run.Version);
                }
                catch (StreamJsonRpc.RemoteInvocationException)
                {
                    // The suite's version may have been removed since; its tests are still shown by name.
                }
            }
            if (Selected?.Run.Id != id)
                return;
            HashSet<string> open = [.. Tests.Where(test => test.Open).Select(test => test.Test.Id + "\n" + test.Test.Name)];
            _sessions.Clear();
            Tests.Set(
                tests.OrderByDescending(test => test.Outcome == "Failed").Select(test => new ResultTest(this, test, infos.FirstOrDefault(info => info.Id == test.Id))
                {
                    Open = test.Outcome == "Failed" || open.Contains(test.Id + "\n" + test.Name),
                })
            );
            Counts = !row.Run.Finished
                ? (row.Run.State is "Queued" or "Preparing" ? UiText.WaitingForItsComputersPrompt : RunOutcomes.Progress(tests))
                : RunOutcomes.Summary(tests);
            CanRerunFailed = row.Run.Finished && row.Run.Suite is not null && RunOutcomes.HasUnpassed(tests);
            // Read again only when it grew: a run going on is shown every few seconds.
            HostFile? log = files.FirstOrDefault(file => file.Path == "output.log");
            long outputLength = log?.Length ?? -1;
            if (outputLength != _outputLength)
            {
                _outputLength = outputLength;
                Output = log is null ? "" : await TailAsync(client, id, log);
            }
            Timeline.Clear();
            if (Section == "timeline")
                await BuildTimelineAsync(client);
        }
        finally
        {
            LoadingDetail = false;
        }
    }

    /// <summary>Reads a test's steps from its session's results.</summary>
    internal async Task LoadStepsAsync(ResultTest test)
    {
        if (Main.Client is not { } client || Selected is not { } row || test.Test.Folder is not { } folder)
        {
            test.Fill([]);
            return;
        }
        test.StartLoading();
        await Main.TryAsync(async _ =>
        {
            // What the session said live, files named in the run's files; else its results, files in its folder.
            List<SessionLine> live = LiveLines(test.Test);
            if (live.Count > 0)
                test.Fill(Steps(row.Run.Id, live, file => file));
            else
            {
                string session = folder[..Math.Max(0, folder.LastIndexOf('/'))];
                SessionTest? found = (await SessionAsync(client, row.Run.Id, session))?.Tests?.FirstOrDefault(each =>
                    each.Folder == folder[(folder.LastIndexOf('/') + 1)..]
                );
                test.Fill(found is null ? [] : Steps(row.Run.Id, found.Timeline ?? [], file => $"{session}/{found.Folder}/{file}"));
            }
            if (Selected?.Run.Id == row.Run.Id && test.Evidence is { } shot)
                await shot.LoadAsync(client);
        });
        if (test.Loading)
            test.Fill([]);
    }

    /// <summary>Loads the pictures of a step when they are shown.</summary>
    /// <param name="step">Step selected in the timeline.</param>
    /// <returns>A task that completes after updating screenshot visibility.</returns>
    [RelayCommand]
    public async Task ToggleShotsAsync(ResultStep step)
    {
        step.ShotsOpen = !step.ShotsOpen;
        if (step.ShotsOpen)
            foreach (Shot shot in step.Shots)
                await Main.TryAsync(shot.LoadAsync);
    }

    private async Task<SessionResults?> SessionAsync(ServerClient client, string run, string session)
    {
        if (_sessions.TryGetValue(session, out SessionResults? known))
            return known;
        string path = session + "/results.json";
        SessionResults? results = null;
        if (HasFile(path))
        {
            byte[] json = await ReadBytesAsync(client, run, path);
            results = await Task.Run(() =>
            {
                try
                {
                    return JsonSerializer.Deserialize(json, StudioJson.Default.SessionResults);
                }
                catch (JsonException)
                {
                    // A report being written or of another shape: the test is shown without steps.
                    return null;
                }
            });
        }
        _sessions[session] = results;
        return results;
    }

    private IEnumerable<ResultStep> Steps(string run, List<SessionLine> said, Func<string, string> pathOf)
    {
        // In time order: an app's events can arrive after the call that caused them.
        List<SessionLine> lines = [.. said.OrderBy(line => line.Time)];
        DateTimeOffset start = lines.FirstOrDefault()?.Time ?? DateTimeOffset.Now;
        ResultStep? step = null;
        int number = 0;
        foreach (SessionLine line in lines.Where(line => line.Kind != "Test"))
        {
            if (line.Kind == "Step")
            {
                if (step is not null)
                    yield return step;
                step = new ResultStep(++number, line.Text, line.DurationMs is { } took ? TestWords.Duration(took) : "");
                continue;
            }
            step ??= new ResultStep(0, UiText.BeforeTheFirstStep);
            if (line.File is { } file && file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                string label =
                    (line.App.Length > 0 ? line.App + ": " : "") + line.Text.Replace("Screenshot: ", "", StringComparison.Ordinal);
                step.Shots.Add(new Shot(this, run, pathOf(file), label));
                continue;
            }
            step.Lines.Add(Line(start, line));
        }
        if (step is not null)
            yield return step;
    }

    private static StepLine Line(DateTimeOffset start, SessionLine line) =>
        new(
            $"{(line.Time - start).TotalSeconds:0.00}",
            line.App,
            line.Text,
            line.DurationMs is { } ms ? TestWords.Duration(ms) : "",
            line.Error,
            line.Kind,
            line.DurationMs >= StepLine.LongMs
        );

    private async Task BuildTimelineAsync(ServerClient client)
    {
        if (Selected is not { } row)
            return;
        string id = row.Run.Id;
        List<(DateTimeOffset Time, string Test, SessionLine Line)> all = [];
        // What the sessions said live where the run kept it, which holds a run going on too; else their results.
        foreach (RunEvent said in _eventsOf == id ? _events : [])
            if (said.Kind == "entry" && said.Line is not null and not "Test" && (ShowReads || said.Line != "Read"))
                all.Add(
                    (
                        said.Time,
                        said.Test ?? "",
                        new SessionLine(
                            said.Time,
                            said.App ?? "",
                            said.Line,
                            said.Text ?? "",
                            said.DurationMs > 0 ? said.DurationMs : null,
                            said.Error,
                            said.File
                        )
                    )
                );
        foreach (
            string results in all.Count > 0
                ? []
                : Files.Select(file => file.Path).Where(path => path.EndsWith("/results.json", StringComparison.Ordinal))
        )
        {
            string session = results[..results.LastIndexOf('/')];
            foreach (SessionTest test in (await SessionAsync(client, id, session))?.Tests ?? [])
            foreach (SessionLine line in test.Timeline ?? [])
                if (line.Kind != "Test" && (ShowReads || line.Kind != "Read"))
                    all.Add((line.Time, test.Name, line));
        }
        if (Selected?.Run.Id != id)
            return;
        DateTimeOffset start = row.Run.Started ?? (all.Count > 0 ? all.Min(each => each.Time) : DateTimeOffset.Now);
        Timeline.Set(
            all.OrderBy(each => each.Time)
                .Take(5000)
                .Select(each => new TimelineRow(Offset(each.Time - start), each.Test, Line(each.Time, each.Line)))
        );
    }

    private static string Offset(TimeSpan span) =>
        span < TimeSpan.Zero ? "0:00.0" : $"{(int)span.TotalMinutes}:{span.Seconds:00}.{span.Milliseconds / 100}";

    /// <summary>
    /// Shows a file of the run: a picture, the start of a text in colour, or for anything else its size to save it; a
    /// recording plays in the replay. Reading and decoding are done away from the UI.
    /// </summary>
    private async Task OpenAsync(ServerClient client, string run, HostFile file)
    {
        int asked = ++_fileAsked;
        ShowPicture(null);
        Text = null;
        FileNote = "";
        string extension = Path.GetExtension(file.Path).ToLowerInvariant();
        FileIsRecording = (extension == ".mp4" && ("/" + file.Path.Replace('\\', '/')).Contains("/recordings/", StringComparison.OrdinalIgnoreCase));
        if (FileIsRecording)
        {
            FileNote = UiText.Spanish ? $"Grabación de la aplicación · {FileSize.Text(file.Length)}" : $"Application recording, {FileSize.Text(file.Length)}";
            PlayRecording(file.Path);
            return;
        }
        if (Binary.Contains(extension))
        {
            FileNote = UiText.Spanish ? $"Archivo binario · {FileSize.Text(file.Length)}" : $"Not text, {FileSize.Text(file.Length)}";
            return;
        }
        FileLoading = true;
        try
        {
            if (extension is ".png" or ".jpg" or ".jpeg" or ".bmp" && file.Length < 64 * 1024 * 1024)
            {
                byte[] bytes = await ReadBytesAsync(client, run, file.Path);
                Bitmap picture = await Task.Run(() => new Bitmap(new MemoryStream(bytes)));
                if (asked != _fileAsked)
                {
                    picture.Dispose();
                    return;
                }
                ShowPicture(picture);
                return;
            }
            byte[] start = await client.Server.ReadRunFileAsync(run, file.Path, 0, ShownMost);
            string language = extension switch
            {
                ".json" => "json",
                ".xml" or ".trx" or ".csproj" or ".axaml" or ".xaml" or ".html" or ".htm" => "xml",
                ".log" or ".txt" => "log",
                ".cs" => "csharp",
                _ => "text",
            };
            bool whole = start.Length >= file.Length;
            string? text = await Task.Run(() => AsText(start, whole, language));
            if (asked != _fileAsked)
                return;
            if (text is null)
            {
                FileNote = UiText.Spanish ? $"Archivo binario · {FileSize.Text(file.Length)}" : $"Not text, {FileSize.Text(file.Length)}";
                return;
            }
            Language = language;
            Text = text;
            FileNote = whole ? "" : UiText.Spanish ? $"Se muestran los primeros {FileSize.Text(start.Length)} de {FileSize.Text(file.Length)}. Guarda el archivo para verlo completo." : $"The first {FileSize.Text(start.Length)} of {FileSize.Text(file.Length)}. Save it to see all of it.";
        }
        finally
        {
            if (asked == _fileAsked)
                FileLoading = false;
        }
    }

    /// <summary>The start of a file as text, a whole JSON file indented; null when it is not text.</summary>
    private static string? AsText(byte[] bytes, bool whole, string language)
    {
        // Text has no zero bytes and few control characters other than tabs and line ends.
        int sample = Math.Min(bytes.Length, 8192);
        int control = 0;
        for (int i = 0; i < sample; i++)
        {
            byte b = bytes[i];
            if (b == 0)
                return null;
            if (b < 32 && b is not (9 or 10 or 12 or 13 or 27))
                control++;
        }
        if (sample > 0 && control * 20 > sample)
            return null;
        // Windows' line ends would show as two once coloured.
        string text = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!whole && text.LastIndexOf('\n') is > 0 and int end)
            text = text[..end];
        return whole && language == "json" ? Indent(text) : text;
    }

    private static string Indent(string json)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(json)?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? json;
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>Reads a file of a run.</summary>
    internal async Task<byte[]> ReadBytesAsync(ServerClient client, string run, string path)
    {
        using MemoryStream stream = new();
        await client.FetchAsync(run, path, stream);
        return stream.ToArray();
    }

    /// <summary>The last lines of the run's output: only its end is read.</summary>
    private static async Task<string> TailAsync(ServerClient client, string run, HostFile log)
    {
        long from = Math.Max(0, log.Length - OutputMost);
        byte[] end = await client.Server.ReadRunFileAsync(run, log.Path, from, OutputMost);
        return await Task.Run(() =>
        {
            string[] lines = Encoding.UTF8.GetString(end).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            // Read from within a line: that line is left out.
            return string.Join('\n', lines.Skip(from > 0 ? 1 : 0).TakeLast(400));
        });
    }

    /// <summary>Shows a picture of the files view, letting the one before go.</summary>
    private void ShowPicture(Bitmap? picture)
    {
        Bitmap? old = Picture;
        Picture = picture;
        old?.Dispose();
    }
}
