using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A step of a test of a run, gone through again: what it did and the pictures it took.</summary>
public sealed partial class ReplayStep(string test, string? folder, int number, string title, DateTimeOffset time) : ObservableObject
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

    /// <summary>When it ended: the moment its screen and controls are shown at.</summary>
    public DateTimeOffset End { get; set; } = time;

    /// <summary>When it began, from the start of the replay.</summary>
    [ObservableProperty]
    public partial string At { get; set; } = "";

    /// <summary>What it did, reads and waits left out.</summary>
    public List<StepLine> Lines { get; } = [];

    /// <summary>The pictures it took, in the run's files.</summary>
    public List<string> Shots { get; } = [];

    /// <summary>Whether something in it failed.</summary>
    public bool Failed { get; set; }

    /// <summary>Whether it is the one shown.</summary>
    [ObservableProperty]
    public partial bool Shown { get; set; }
}

/// <summary>
/// A run gone through again: its steps on a timeline, and at each moment the computer's screen from the run's recording,
/// the app's picture or its controls as they were. Plays the recording in real time with the steps following it.
/// </summary>
public sealed partial class RunReplay : ObservableObject
{
    /// <summary>The scope that takes every test.</summary>
    public static string EveryTest => UiText.EveryTest;

    private readonly MainViewModel _main;
    private readonly DispatcherTimer _player = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _clock = new();
    private readonly HashSet<string> _unreadable = [];
    private string? _run;
    private IReadOnlyList<HostFile> _files = [];
    private List<ReplayStep> _all = [];
    private RecordingChoice? _opened;
    private bool _recordingChosen;
    private bool _viewChosen;
    private bool _moving;
    private bool _choosing;
    private long _ticks;
    private long _startTicks;
    private long _endTicks;
    private long _stepShownAt;
    private string? _pictureShown;
    private string? _treeShown;

    /// <summary>Makes a replay for the Studio's pages.</summary>
    public RunReplay(MainViewModel main)
    {
        _main = main;
        _player.Tick += (_, _) => PlayOn();
        RecordedScreen.PropertyChanged += OnScreenChanged;
    }

    /// <summary>The Studio, for how wide it is.</summary>
    public MainViewModel Main => _main;

    /// <summary>What is gone through: every test, or one of them.</summary>
    public ObservableCollection<string> Scopes { get; } = [];

    /// <summary>The scope chosen, by its place in <see cref="Scopes"/>.</summary>
    [ObservableProperty]
    public partial int ScopeIndex { get; set; }

    /// <summary>The scope chosen.</summary>
    public string Scope => ScopeIndex > 0 && ScopeIndex < Scopes.Count ? Scopes[ScopeIndex] : EveryTest;

    /// <summary>The steps of the scope chosen.</summary>
    public ObservableCollection<ReplayStep> Steps { get; } = [];

    /// <summary>Differentiated test-start ticks and step/error markers for <see cref="Views.TimelineScrubber"/>.</summary>
    public ObservableCollection<Views.ScrubberMark> ScrubberMarks { get; } = [];

    /// <summary>The step shown.</summary>
    [ObservableProperty]
    public partial ReplayStep? Moment { get; private set; }

    /// <summary>Where the replay is, in seconds from its start.</summary>
    [ObservableProperty]
    public partial double Position { get; set; }

    /// <summary>How long the replay is, in seconds.</summary>
    [ObservableProperty]
    public partial double Duration { get; private set; }

    /// <summary>Where the replay is and how long it is, as a clock shows them.</summary>
    [ObservableProperty]
    public partial string PositionText { get; private set; } = "";

    /// <summary>Whether it plays.</summary>
    [ObservableProperty]
    public partial bool Playing { get; private set; }

    /// <summary>Available replay playback speeds.</summary>
    public IReadOnlyList<PlaybackSpeedOption> PlaybackSpeeds => PlaybackSpeedOption.All;

    /// <summary>Selected replay playback speed (default 1×).</summary>
    [ObservableProperty]
    public partial PlaybackSpeedOption PlaybackSpeed { get; set; } = PlaybackSpeedOption.Normal;

    /// <summary>Whether there is anything to go through.</summary>
    [ObservableProperty]
    public partial bool HasAny { get; private set; }

    /// <summary>What the moment shows: <c>screen</c> (the recording), <c>picture</c> (the app's) or <c>controls</c>.</summary>
    [ObservableProperty]
    public partial string View { get; set; } = "screen";

    /// <summary>The recordings of the run's computers.</summary>
    public ObservableCollection<RecordingChoice> Recordings { get; } = [];

    /// <summary>Whether there is more than one recording, to choose from.</summary>
    public bool ChooseComputer => Recordings.Count > 1;

    /// <summary>The recording shown.</summary>
    [ObservableProperty]
    public partial RecordingChoice? Recorded { get; set; }

    /// <summary>The computer's screen at the moment, as recorded.</summary>
    public ScreenReplay RecordedScreen { get; } = new();

    /// <summary>The app's last picture of the step shown.</summary>
    [ObservableProperty]
    public partial Bitmap? MomentPicture { get; private set; }

    /// <summary>The apps whose controls were saved at the end of the step shown.</summary>
    public ObservableCollection<TreeChoice> Trees { get; } = [];

    /// <summary>Whether controls of more than one app were saved for the step, to choose from.</summary>
    public bool ChooseApp => Trees.Count > 1;

    /// <summary>The app whose controls are shown.</summary>
    [ObservableProperty]
    public partial TreeChoice? Tree { get; set; }

    /// <summary>The app's windows and their controls as they were.</summary>
    public ObservableCollection<ControlRow> Controls { get; } = [];

    /// <summary>The control chosen in the tree.</summary>
    [ObservableProperty]
    public partial ControlRow? Control { get; set; }

    /// <summary>The control's properties as they were.</summary>
    public ObservableCollection<PropertyRow> ControlProperties { get; } = [];

    /// <summary>Why no controls are shown, in words; empty when they are.</summary>
    [ObservableProperty]
    public partial string ControlsNote { get; private set; } = "";

    partial void OnControlChanged(ControlRow? value) =>
        ControlProperties.Set(value is { Control.Path.Length: > 0 } row ? PropertyRows.Of(row.Control) : []);

    partial void OnScopeIndexChanged(int value)
    {
        if (!_choosing)
            ApplyScope(keep: false);
    }

    partial void OnPositionChanged(double value)
    {
        if (!_moving)
            Seek(_startTicks + (long)(value * TimeSpan.TicksPerSecond));
    }

    partial void OnViewChanged(string value) => ShowMoment();

    public bool CanSaveVideo => Recorded != null && !OperatingSystem.IsBrowser() && Main.Files != null;

    [ObservableProperty]
    public partial string? VideoLocation { get; private set; }

    [RelayCommand]
    private async Task SaveVideoAsync()
    {
        if (OperatingSystem.IsBrowser() || Recorded is not { } choice || _run is not { } run || Main.Files is not { } files)
            return;
        await Main.TryAsync(async client =>
        {
            if (await client.Server.LocalRecordingAsync(run, choice.Entry) is { } local)
            {
                if (_run == run && Recorded == choice)
                    VideoLocation = local;
                return;
            }
            string name = await client.RecordingNameAsync(run, choice.Entry);
            if (await files.SaveAsync(name, UiText.ApplicationRecording, "*" + Path.GetExtension(name),
                    stream => client.DownloadRecordingAsync(run, choice.Entry, stream)))
                Main.Say(UiText.Spanish ? $"Se ha guardado «{name}»." : $"{name} saved.");
        });
    }

    partial void OnRecordedChanged(RecordingChoice? value)
    {
        VideoLocation = null;
        OnPropertyChanged(nameof(CanSaveVideo));
        if (!_choosing)
        {
            _recordingChosen = true;
            ShowMoment();
        }
    }

    partial void OnTreeChanged(TreeChoice? value)
    {
        if (!_choosing)
            ShowMoment();
    }

    /// <summary>Forgets the run gone through.</summary>
    public void Clear()
    {
        StopPlaying();
        _run = null;
        _files = [];
        _all = [];
        _opened = null;
        _recordingChosen = false;
        _unreadable.Clear();
        _pictureShown = null;
        _treeShown = null;
        _choosing = true;
        Scopes.Clear();
        ScopeIndex = 0;
        Recordings.Clear();
        Recorded = null;
        Trees.Clear();
        Tree = null;
        _choosing = false;
        Steps.Clear();
        ScrubberMarks.Clear();
        Moment = null;
        Controls.Clear();
        ControlsNote = "";
        SetPicture(null);
        RecordedScreen.Clear();
        _ticks = _startTicks = _endTicks = 0;
        Duration = 0;
        SetPosition();
        HasAny = false;
        OnPropertyChanged(nameof(ChooseComputer));
        OnPropertyChanged(nameof(ChooseApp));
    }

    /// <summary>
    /// Takes a run's steps and files: anew for another run; for the same one, the moment shown stays where it is.
    /// </summary>
    /// <param name="run">Identifier of the run being displayed.</param>
    /// <param name="files">Files available for the selected run.</param>
    /// <param name="steps">Ordered steps used to populate the timeline.</param>
    public void Load(string run, IReadOnlyList<HostFile> files, List<ReplayStep> steps)
    {
        bool same = _run == run;
        if (!same)
            Clear();
        _run = run;
        _files = files;
        _all = steps;
        _choosing = true;
        string scope = Scope;
        Scopes.Set([EveryTest, .. steps.Select(step => step.Test).Distinct()]);
        // The list may have been empty when the choice was given to it: given again, as a change, now that it has it.
        ScopeIndex = -1;
        ScopeIndex = Math.Max(0, Scopes.IndexOf(scope));
        _choosing = false;
        ChooseRecordings();
        ApplyScope(keep: same);
    }

    /// <summary>Goes through one test only, from its start.</summary>
    /// <param name="test">Test to display or execute.</param>
    public void ShowTest(string test)
    {
        StopPlaying();
        if (Scopes.IndexOf(test) is not (> 0 and int index))
            return;
        if (ScopeIndex == index)
            ApplyScope(keep: false);
        else
            ScopeIndex = index;
    }

    /// <summary>Plays a recording of the run's files from its start: its entry, else the recording file itself.</summary>
    /// <param name="client">Authenticated client for the selected server.</param>
    /// <param name="path">Path relative to the run artifacts.</param>
    /// <returns>A task representing opening or downloading the recording.</returns>
    public async Task OpenRecordingAsync(ServerClient client, string path)
    {
        if (_run is not { } run)
            return;
        StopPlaying();
        RecordingChoice choice = await EntryOfAsync(client, run, path) is { } entry
            ? Recordings.FirstOrDefault(each => each.Entry == entry) ?? new RecordingChoice(ComputerOf(entry), entry)
            : new RecordingChoice(Path.GetFileNameWithoutExtension(path), path);
        if (_run != run)
            return;
        _opened = Recordings.Contains(choice) ? null : choice;
        _unreadable.Remove(choice.Entry);
        _choosing = true;
        ScopeIndex = 0;
        _choosing = false;
        _viewChosen = true;
        View = "screen";
        ChooseRecordings();
        _choosing = true;
        Recorded = Recordings.FirstOrDefault(each => each.Entry == choice.Entry);
        _choosing = false;
        _recordingChosen = true;
        ApplyScope(keep: false);
    }

    /// <summary>The entry of a recording file: the one that brought it into the run's files, or that names it on its computer.</summary>
    private async Task<string?> EntryOfAsync(ServerClient client, string run, string path)
    {
        string name = Path.GetFileName(path);
        foreach (HostFile file in _files.Where(file => IsEntry(file.Path)))
        {
            RecordingEntry? entry;
            try
            {
                using MemoryStream stream = new();
                await client.FetchAsync(run, file.Path, stream);
                entry = JsonSerializer.Deserialize(stream.ToArray(), StudioJson.Default.RecordingEntry);
            }
            catch (Exception exception) when (exception is JsonException or StreamJsonRpc.RemoteInvocationException)
            {
                continue;
            }
            if (entry is null)
                continue;
            string folder = file.Path[..(file.Path.LastIndexOf('/') + 1)];
            if (entry.LocalFile is { } local && folder + local == path)
                return file.Path;
            if (
                entry.LocalFile is null
                && string.Equals(Path.GetFileName(entry.RemotePath.Replace('\\', '/')), name, StringComparison.OrdinalIgnoreCase)
            )
                return file.Path;
        }
        return null;
    }

    private static bool IsEntry(string path) =>
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && path.Contains("/recordings/", StringComparison.OrdinalIgnoreCase);

    private static string ComputerOf(string entry) => Path.GetFileNameWithoutExtension(entry);

    private static string? SessionOf(string? folder) =>
        folder is not null && folder.LastIndexOf('/') is > 0 and int slash ? folder[..slash] : null;

    /// <summary>The recordings of the run's computers, without those the server could not read.</summary>
    private void ChooseRecordings()
    {
        List<string> entries = [.. _files.Select(file => file.Path).Where(IsEntry).Where(path => !_unreadable.Contains(path))];
        // The same computer in more than one session is told apart by its session.
        List<RecordingChoice> recordings =
        [
            .. entries.Select(entry => new RecordingChoice(
                entries.Count(other => ComputerOf(other) == ComputerOf(entry)) > 1
                    ? $"{ComputerOf(entry)} · {entry[..entry.IndexOf("/recordings/", StringComparison.OrdinalIgnoreCase)]}"
                    : ComputerOf(entry),
                entry
            )),
        ];
        if (_opened is { } opened && !_unreadable.Contains(opened.Entry))
            recordings.Add(opened);
        _choosing = true;
        if (!recordings.SequenceEqual(Recordings))
        {
            string? entry = Recorded?.Entry;
            Recordings.Set(recordings);
            OnPropertyChanged(nameof(ChooseComputer));
            Recorded = Recordings.FirstOrDefault(each => each.Entry == entry);
        }
        // Until a person chooses one: the recording of the session of the step shown.
        if (!_recordingChosen || Recorded is null)
        {
            string? session = SessionOf(Moment?.Folder);
            var tracks = Recordings.Where(each =>
                session is not null && each.Entry.StartsWith(session + "/recordings/", StringComparison.OrdinalIgnoreCase)
            ).ToList();
            Recorded = (Moment is null ? null : RecordingChoice.ForStep(tracks, Moment.Lines))
                ?? tracks.FirstOrDefault() ?? Recordings.FirstOrDefault();
        }
        _choosing = false;
        if (!_viewChosen)
            View = Recordings.Count > 0 ? "screen" : "picture";
    }

    /// <summary>Shows the steps of the scope chosen, and the span the replay goes over.</summary>
    private void ApplyScope(bool keep)
    {
        List<ReplayStep> steps = [.. _all.Where(step => Scope == EveryTest || step.Test == Scope)];
        if (!steps.SequenceEqual(Steps))
            Steps.Set(steps);
        Span();
        HasAny = Steps.Count > 0 || Recorded is not null;
        if (keep && _ticks >= _startTicks && _ticks <= _endTicks)
            Seek(_ticks, keepMoment: true);
        else
            Seek(FirstToSee());
    }

    /// <summary>
    /// From the first step to the last one's end; for every test, the recording shown too, so that what it holds before
    /// and after the steps can be seen.
    /// </summary>
    private void Span()
    {
        long start = Steps.Count > 0 ? Steps.Min(step => step.Time.UtcTicks) : 0;
        long end = Steps.Count > 0 ? Steps.Max(step => step.End.UtcTicks) : 0;
        if ((Scope == EveryTest || Steps.Count == 0) && RecordedScreen.FirstTicks > 0)
        {
            start = start == 0 ? RecordedScreen.FirstTicks : Math.Min(start, RecordedScreen.FirstTicks);
            end = Math.Max(end, RecordedScreen.LastTicks);
        }
        _startTicks = start;
        _endTicks = Math.Max(start, end);
        foreach (ReplayStep step in _all)
            step.At = Clock(step.Time.UtcTicks - _startTicks);
        Duration = (_endTicks - _startTicks) / (double)TimeSpan.TicksPerSecond;
        RebuildScrubberMarks();
        SetPosition();
    }

    private void RebuildScrubberMarks()
    {
        List<Views.ScrubberMark> marks = [];
        HashSet<string> seenTests = new(StringComparer.OrdinalIgnoreCase);
        foreach (ReplayStep step in Steps)
        {
            double pos = Math.Max(0, (step.Time.UtcTicks - _startTicks) / (double)TimeSpan.TicksPerSecond);
            bool isTestStart = seenTests.Add(step.Test);
            if (isTestStart)
            {
                bool testFailed = Steps.Any(s => string.Equals(s.Test, step.Test, StringComparison.OrdinalIgnoreCase) && s.Failed);
                marks.Add(new Views.ScrubberMark(pos, step.At, step.Test, true, !testFailed, testFailed, false));
            }
            marks.Add(new Views.ScrubberMark(pos, step.At, $"{step.Test} · {step.Title}", false, !step.Failed, step.Failed, false));
        }
        ScrubberMarks.Set(marks);
    }

    /// <summary>The start, or where the recording shown starts when that is later: the first moment with something to see.</summary>
    private long FirstToSee() => View == "screen" && Recorded is not null ? Math.Max(_startTicks, RecordedScreen.FirstTicks) : _startTicks;

    private void OnScreenChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(ScreenReplay.FirstTicks) or nameof(ScreenReplay.LastTicks)) || RecordedScreen.FirstTicks == 0)
            return;
        long before = _ticks;
        long start = _startTicks;
        Span();
        // Not moved yet: the replay goes to where there is something to see.
        if (before == start && !Playing)
            Seek(FirstToSee());
        else if (before < _startTicks)
            Seek(_startTicks);
        else
            SetPosition();
    }

    /// <summary>Shows a step: the screen at its end, its picture and its controls.</summary>
    /// <param name="step">Step selected in the timeline.</param>
    [RelayCommand]
    public void ShowStep(ReplayStep step)
    {
        StopPlaying();
        Seek(Math.Max(step.Time.UtcTicks, step.End.UtcTicks), step);
    }

    /// <summary>Shows the step before the one shown.</summary>
    [RelayCommand]
    public void Previous()
    {
        int index = Moment is null ? -1 : Steps.IndexOf(Moment);
        if (index > 0)
            ShowStep(Steps[index - 1]);
    }

    /// <summary>Shows the step after the one shown.</summary>
    [RelayCommand]
    public void Next()
    {
        int index = Moment is null ? -1 : Steps.IndexOf(Moment);
        if (index + 1 < Steps.Count)
            ShowStep(Steps[index + 1]);
    }

    /// <summary>Shows what the step shown shows, its screen, picture or controls.</summary>
    /// <param name="view">Identifier of the requested view.</param>
    [RelayCommand]
    public void ShowView(string view)
    {
        _viewChosen = true;
        View = view;
    }

    /// <summary>
    /// Plays from where it is, or pauses: the recorded screen in real time, with the steps following it; without a
    /// recording shown, a step every second and a half.
    /// </summary>
    [RelayCommand]
    public void Play()
    {
        if (Playing)
        {
            StopPlaying();
            return;
        }
        if (!HasAny)
            return;
        if (_ticks >= _endTicks)
            Seek(FirstToSee());
        _stepShownAt = 0;
        _clock.Restart();
        _player.Start();
        Playing = true;
    }

    private void PlayOn()
    {
        double factor = PlaybackSpeed?.Factor ?? 1.0;
        if (View != "screen" || Recorded is null)
        {
            if (_clock.ElapsedMilliseconds - _stepShownAt < 1500.0 / factor)
                return;
            _stepShownAt = _clock.ElapsedMilliseconds;
            int index = Moment is null ? -1 : Steps.IndexOf(Moment);
            if (index + 1 >= Steps.Count)
                StopPlaying();
            else
                Seek(Math.Max(Steps[index + 1].Time.UtcTicks, Steps[index + 1].End.UtcTicks), Steps[index + 1]);
            return;
        }
        long ticks = _ticks + (long)(_clock.Elapsed.Ticks * factor);
        _clock.Restart();
        if (ticks >= _endTicks)
        {
            StopPlaying();
            ticks = _endTicks;
        }
        Seek(ticks);
    }

    private void StopPlaying()
    {
        _player.Stop();
        Playing = false;
    }

    /// <summary>Goes to a moment: the step going on then, or the one given, and the screen at that moment.</summary>
    private void Seek(long ticks, ReplayStep? step = null, bool keepMoment = false)
    {
        _ticks = Math.Clamp(ticks, _startTicks, _endTicks);
        SetPosition();
        ReplayStep? now = step ?? (keepMoment && Moment is { } shown && Steps.Contains(shown) ? shown : StepAt(_ticks));
        if (now != Moment)
        {
            if (Moment is { } before)
                before.Shown = false;
            Moment = now;
            if (now is not null)
                now.Shown = true;
            ChooseRecordings();
            ChooseTrees();
            LoadPicture();
            if (View == "controls")
                LoadTree();
        }
        ShowScreen();
    }

    private ReplayStep? StepAt(long ticks) => Steps.LastOrDefault(step => step.Time.UtcTicks <= ticks) ?? Steps.FirstOrDefault();

    private void SetPosition()
    {
        _moving = true;
        Position = Math.Max(0, (_ticks - _startTicks) / (double)TimeSpan.TicksPerSecond);
        _moving = false;
        PositionText = Duration > 0 ? $"{Clock(_ticks - _startTicks)} / {Clock(_endTicks - _startTicks)}" : "";
    }

    private static string Clock(long ticks)
    {
        TimeSpan span = TimeSpan.FromTicks(Math.Max(0, ticks));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes}:{span.Seconds:00}";
    }

    /// <summary>Shows the moment again as the view chosen shows it.</summary>
    private void ShowMoment()
    {
        if (View == "controls")
            LoadTree();
        ShowScreen();
    }

    private void ShowScreen()
    {
        if (View != "screen" || _run is not { } run || _main.Client is not { } client)
            return;
        if (Recorded is not { } recorded)
        {
            RecordedScreen.Clear(UiText.NoVideoTheRunKeptNone);
            return;
        }
        // Before anything is known of the recording, a moment before it: the answer says where it starts.
        long ticks = Math.Max(1, _ticks);
        _ = _main.TryAsync(async _ =>
        {
            await RecordedScreen.ShowAsync(client, run, recorded.Entry, ticks);
            // A recording left on a computer that is gone cannot be shown: another is, if there is one.
            if (RecordedScreen.Unreadable == recorded.Entry && _unreadable.Add(recorded.Entry) && _run == run)
            {
                string note = RecordedScreen.Note;
                _recordingChosen = false;
                ChooseRecordings();
                if (Recorded is not null)
                    ShowScreen();
                else
                    RecordedScreen.Clear(note);
            }
        });
    }

    private void ChooseTrees()
    {
        List<TreeChoice> trees = [];
        if (Moment is { Number: > 0, Folder: { } folder } step)
        {
            string prefix = $"{folder}/{StepTrees.PrefixOf(step.Number)}";
            trees =
            [
                .. _files
                    .Where(file =>
                        file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && file.Path.EndsWith(StepTrees.Suffix, StringComparison.OrdinalIgnoreCase)
                    )
                    .Select(file => new TreeChoice(StepTrees.AppOf(file.Path), file.Path)),
            ];
        }
        if (trees.SequenceEqual(Trees))
            return;
        string? app = Tree?.App;
        _choosing = true;
        Trees.Set(trees);
        Tree = Trees.FirstOrDefault(each => each.App == app) ?? Trees.FirstOrDefault();
        _choosing = false;
        OnPropertyChanged(nameof(ChooseApp));
    }

    private void LoadTree()
    {
        if (_run is not { } run || _main.Client is not { } client)
            return;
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
        ControlsNote = UiText.ReadingPrompt;
        _ = _main.TryAsync(async _ =>
        {
            using MemoryStream stream = new();
            await client.FetchAsync(run, tree.File, stream);
            stream.Position = 0;
            AppsViewModel apps = _main.Apps;
            // Saved whole: every row has its children already, and none is read from the app.
            List<ControlRow> rows = await Task.Run(() =>
                StepTrees.Read(stream).Select(window => new ControlRow(apps, window, int.MaxValue) { Open = true }).ToList()
            );
            if (_treeShown != tree.File)
                return;
            Controls.Set(rows);
            Control = null;
            ControlsNote = rows.Count == 0 ? UiText.TheAppHadNoWindowOpen : "";
        });
    }

    private void LoadPicture()
    {
        if (_run is not { } run || _main.Client is not { } client)
            return;
        string? shot = Moment?.Shots.LastOrDefault();
        if (shot == _pictureShown)
            return;
        _pictureShown = shot;
        if (shot is null)
        {
            SetPicture(null);
            return;
        }
        string small = Path.ChangeExtension(shot, ".small.jpg");
        string path = _files.Any(file => file.Path == small) ? small : shot;
        _ = _main.TryAsync(async _ =>
        {
            using MemoryStream stream = new();
            await client.FetchAsync(run, path, stream);
            stream.Position = 0;
            Bitmap picture = await Task.Run(() => new Bitmap(stream));
            if (_pictureShown != shot)
            {
                picture.Dispose();
                return;
            }
            SetPicture(picture);
        });
    }

    private void SetPicture(Bitmap? picture)
    {
        Bitmap? old = MomentPicture;
        MomentPicture = picture;
        old?.Dispose();
    }
}
