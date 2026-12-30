using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Driver;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>An app running on a computer, as the Apps page lists it.</summary>
/// <param name="App">The app, as the host says.</param>
public sealed record AppChoice(RunningApp App)
{
    /// <summary>Its name and process.</summary>
    public string Label => (UiText.Spanish ? $"{App.App} · proceso {App.ProcessId}" : $"{App.App} · process {App.ProcessId}");

    /// <summary>Its program and how it came to run.</summary>
    // The path is of the app's computer, whatever system the Studio runs on: both separators split it.
    public string Detail
    {
        get
        {
            string file = App.Executable[(App.Executable.LastIndexOfAny(['\\', '/']) + 1)..];
            return UiText.Spanish
                ? $"{file} · {(App.Launched ? "iniciada por una prueba" : "iniciada manualmente")} · puerto {App.Port}"
                : $"{file} · {(App.Launched ? "started by a run" : "started by someone")} · port {App.Port}";
        }
    }

    /// <inheritdoc/>
    public override string ToString() => Label;
}

/// <summary>A control in an app's tree; its children are read when it is opened.</summary>
public sealed partial class ControlRow : ObservableObject
{
    private readonly AppsViewModel _page;
    private bool _read;

    /// <summary>Makes a row for a control, with the children already read.</summary>
    public ControlRow(AppsViewModel page, ControlNode node, int depthRead)
    {
        _page = page;
        Control = node.Control;
        foreach (ControlNode child in node.Children)
            Children.Add(new ControlRow(page, child, depthRead - 1));
        _read = depthRead > 1 || node.Children.Count > 0;
        // A row not read yet gets a stand-in child, so that it shows as one that opens.
        if (!_read)
            Children.Add(Placeholder);
    }

    private ControlRow(AppsViewModel page)
    {
        _page = page;
        Control = new ControlInfo("", "", "…", "", true, true, false, "", "", [], null, null, new Dictionary<string, string>(), null);
        _read = true;
    }

    private ControlRow Placeholder => new(_page);

    /// <summary>The control.</summary>
    public ControlInfo Control { get; }

    /// <summary>What it is: its type, and its name or text.</summary>
    public string Label =>
        Control.Type
        + (Control.Name is { Length: > 0 } name ? $" #{name}" : "")
        + (Control.Text is { Length: > 0 } text ? $"  \"{(text.Length > 40 ? text[..40] + "…" : text)}\"" : "");

    /// <summary>Whether it is hidden.</summary>
    public bool Hidden => !Control.Visible;

    /// <inheritdoc/>
    public override string ToString() => Label;

    /// <summary>Its children.</summary>
    public ObservableCollection<ControlRow> Children { get; } = [];

    /// <summary>Whether its children are shown.</summary>
    [ObservableProperty]
    public partial bool Open { get; set; }

    partial void OnOpenChanged(bool value)
    {
        if (value && !_read)
        {
            _read = true;
            _ = _page.ReadChildrenAsync(this);
        }
    }
}

/// <summary>A property of the control chosen.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Value">Its value.</param>
public sealed record PropertyRow(string Name, string Value);

/// <summary>A target that finds the control chosen.</summary>
/// <param name="Choice">The target, how stable it is and whether it finds that control only.</param>
public sealed record TargetRow(TargetChoice Choice)
{
    /// <summary>The target.</summary>
    public string Target => Choice.Target;

    /// <summary>What change makes it stop finding the control, and whether it finds others too.</summary>
    public string Mark =>
        (
            Choice.Stability switch
            {
                TargetStability.Stable => UiText.Stable,
                TargetStability.Text => UiText.ChangesWithTheText,
                _ => UiText.ChangesWithTheLayout,
            }
        ) + (Choice.Unique ? "" : UiText.FindsOthersToo);

    /// <summary>Whether it keeps finding the control whatever changes on the screen, and only it.</summary>
    public bool IsStable => Choice.Stability == TargetStability.Stable && Choice.Unique;
}

/// <summary>
/// Apps: the apps running on a computer of the server, to inspect (their controls and properties, picked by clicking),
/// to record what is done in them as a test, and to diagnose (the stacks of all their threads, a dump), whether they
/// answer or not. It all goes through the server, so it works wherever the Studio runs.
/// </summary>
public sealed partial class AppsViewModel(MainViewModel main) : PageViewModel(main)
{
    private ServerClient? _client;
    private string? _view;
    private int _recordedCount;
    private (string Address, string? User, string? Fingerprint)? _draftOwner;

    /// <summary>Detaches the previous viewer and retains local edits only for the same server and account.</summary>
    /// <param name="next">The reconnecting identity, or null when signing out.</param>
    internal void ClearSession(SavedServer? next = null)
    {
        Computer = null;
        App = null;
        Computers.Clear();
        (string, string?, string?)? owner = next == null ? null : (next.Address, next.User, next.Fingerprint);
        if (owner == null || owner != _draftOwner)
            ForgetDrafts();
        _draftOwner = owner;
        _confirmation = null;
        ExpectedText = EditedText = "";
        SavedDrafts.Clear();
        RecordedLines.Clear();
        PendingLines.Clear();
        RecordedCode = "";
        TestName = UiText.RecordedTest;
    }

    /// <summary>Clears all in-memory test drafts and their application aliases.</summary>
    internal void ForgetDrafts()
    {
        _drafts.Clear();
        _names.Clear();
        _aliases.Clear();
        _confirmation = null;
    }

    private readonly Dictionary<(string?, string?), string> _names = [];
    private int _segment;
    private readonly Dictionary<(string?, string?), List<RecordedAction>> _drafts = [];
    private List<RecordedAction> Draft => _drafts[(Computer, App?.App.App)];

    /// <summary>Zero-based selection in the draft, or -1 when no step is selected.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ChangeStepCommand))]
    public partial int StepIndex { get; set; } = -1;

    /// <summary>Whether the recorded actions lack a verification step.</summary>
    [ObservableProperty]
    public partial bool NeedsCheck { get; private set; }

    /// <summary>Text expected from the selected control.</summary>
    [ObservableProperty]
    public partial string ExpectedText { get; set; } = "";

    partial void OnTestNameChanged(string value)
    {
        if (App is not null)
            _names[(Computer, App.App.App)] = value;
        UpdateCode();
    }

    /// <summary>Whether the current draft has a name and at least one recorded step.</summary>
    public bool CanSaveDraft => RecordedLines.Count > 0 && !string.IsNullOrWhiteSpace(TestName);

    /// <summary>Whether the draft also identifies the application declared in its test project.</summary>
    public bool CanExportDraft => CanSaveDraft && !string.IsNullOrWhiteSpace(ProjectApp);

    private void UpdateCode()
    {
        _confirmation = null;
        OnPropertyChanged(nameof(CanSaveDraft));
        OnPropertyChanged(nameof(CanExportDraft));
        RecordedCode = RecordedLines.Count == 0 ? "" : RecordedTest.ToCode(
            string.IsNullOrWhiteSpace(TestName) ? UiText.RecordedTest : TestName.Trim(), Draft, ProjectApp.Trim());
        NeedsCheck = RecordedLines.Count > 0 && !Draft.Any(step => step.Kind == "verifyText");
    }

    private void ShowDraft(int selected = -1)
    {
        StepIndex = -1;
        RecordedLines.Clear();
        foreach (var step in Draft)
            RecordedLines.Add(step.Code);
        StepIndex = selected;
        UpdateCode();
    }

    /// <summary>Appends a text verification for a uniquely identified control.</summary>
    /// <param name="target">The selector chosen in the inspector.</param>
    internal void AddCheck(TargetRow target)
    {
        if (!CanAct || Recording || App is null || !Targets.Contains(target) || !target.Choice.Unique)
            return;
        Draft.Add(RecordingCheck.Create(target.Target, ExpectedText));
        ShowDraft(Draft.Count - 1);
        Section = "record";
    }

    /// <summary>Editable value of the selected step.</summary>
    [ObservableProperty]
    public partial string EditedText { get; set; } = "";

    /// <summary>Whether the selected step accepts a replacement value.</summary>
    [ObservableProperty]
    public partial bool EditingCheck { get; private set; }

    partial void OnStepIndexChanged(int value)
    {
        EditingCheck = value >= 0 && value < Draft.Count && Draft[value].Kind is "verifyText" or "set" or "select" or "node";
        EditedText = EditingCheck ? Draft[value].Value ?? "" : "";
    }

    [RelayCommand]
    private void UpdateCheck()
    {
        if (Recording || !EditingCheck || StepIndex < 0 || StepIndex >= Draft.Count)
            return;
        int index = StepIndex;
        Draft[index] = TestDraft.Update(Draft[index], EditedText);
        ShowDraft(index);
    }

    private bool CanChangeStep(string? operation) =>
        StepIndex >= 0 && StepIndex < RecordedLines.Count && operation switch
        {
            "up" => StepIndex > 0,
            "down" => StepIndex + 1 < RecordedLines.Count,
            "duplicate" or "remove" => true,
            _ => false,
        };

    [RelayCommand(CanExecute = nameof(CanChangeStep))]
    private void ChangeStep(string operation)
    {
        int index = StepIndex;
        if (Recording || !CanChangeStep(operation))
            return;
        int next = operation == "up" ? index - 1 : index + 1;
        if (operation == "duplicate")
            Draft.Insert(next, Draft[index]);
        else if (operation == "remove")
        {
            Draft.RemoveAt(index);
            next = Math.Min(index, Draft.Count - 1);
        }
        else if (next >= 0 && next < Draft.Count)
            (Draft[index], Draft[next]) = (Draft[next], Draft[index]);
        else
            return;
        ShowDraft(next);
    }


    /// <summary>The part shown: inspect, record or diagnose.</summary>
    [ObservableProperty]
    public partial string Section { get; set; } = "inspect";

    /// <summary>Shows a part.</summary>
    /// <param name="section">Identifier of the section to display.</param>
    [RelayCommand]
    public void ShowSection(string section) => Section = section;

    /// <summary>The computers whose apps can be reached: the server's own, and those whose host is up.</summary>
    public ObservableCollection<string> Computers { get; } = [];

    /// <summary>The computer chosen.</summary>
    [ObservableProperty]
    public partial string? Computer { get; set; }

    /// <summary>Its apps.</summary>
    public ObservableCollection<AppChoice> Apps { get; } = [];

    /// <summary>The app chosen.</summary>
    [ObservableProperty]
    public partial AppChoice? App { get; set; }

    /// <summary>What there is to say about the apps listed: none, or why they cannot be.</summary>
    [ObservableProperty]
    public partial string AppsNote { get; private set; } = "";

    /// <summary>Whether the person may pick, record and diagnose: testers and admins.</summary>
    public bool CanAct => Main.Info?.Tester == true;

    // ---- Inspect -------------------------------------------------------------------------------------------------------

    /// <summary>The app's windows and their controls.</summary>
    public ObservableCollection<ControlRow> Tree { get; } = [];

    /// <summary>The control chosen in the tree.</summary>
    [ObservableProperty]
    public partial ControlRow? Chosen { get; set; }

    /// <summary>The control described: what it is and its state.</summary>
    [ObservableProperty]
    public partial ControlInfo? Described { get; private set; }

    /// <summary>The control's properties, and what can be done with it.</summary>
    public ObservableCollection<PropertyRow> Properties { get; } = [];

    /// <summary>A picture of the control.</summary>
    [ObservableProperty]
    public partial Bitmap? Picture { get; private set; }

    /// <summary>Whether a click in the app is awaited.</summary>
    [ObservableProperty]
    public partial bool Picking { get; private set; }

    /// <summary>The targets that find the control described, the best first.</summary>
    public ObservableCollection<TargetRow> Targets { get; } = [];

    /// <summary>Whether the control described has no name given in the code, so that its targets change with the screen.</summary>
    public bool NeedsName => Described is { Name.Length: 0 };

    partial void OnDescribedChanged(ControlInfo? value)
    {
        ExpectedText = value?.Text ?? "";
        Targets.Clear();
        foreach (TargetChoice choice in value?.Targets ?? [])
            Targets.Add(new TargetRow(choice));
        OnPropertyChanged(nameof(NeedsName));
    }

    // ---- Record --------------------------------------------------------------------------------------------------------

    /// <summary>Whether what is done in the app is being recorded.</summary>
    [ObservableProperty]
    public partial bool Recording { get; private set; }

    /// <summary>The name of the test recorded.</summary>
    [ObservableProperty]
    public partial string TestName { get; set; } = UiText.RecordedTest;

    /// <summary>The lines recorded so far.</summary>
    public ObservableCollection<string> PendingLines { get; } = [];

    public ObservableCollection<string> RecordedLines { get; } = [];

    /// <summary>The test method made of the recording, once stopped.</summary>
    [ObservableProperty]
    public partial string RecordedCode { get; private set; } = "";

    // ---- Diagnose ------------------------------------------------------------------------------------------------------

    /// <summary>The stacks of the app's threads, last read.</summary>
    [ObservableProperty]
    public partial string Stacks { get; private set; } = "";

    /// <summary>Where the last dump was written.</summary>
    [ObservableProperty]
    public partial string DumpNote { get; private set; } = "";

    /// <summary>Whether the stacks or a dump are being taken.</summary>
    [ObservableProperty]
    public partial bool Diagnosing { get; private set; }

    partial void OnComputerChanged(string? value)
    {
        _ = CloseViewAsync();
        Apps.Clear();
        App = null;
        if (value is not null)
            _ = Main.TryAsync(ListAppsAsync);
    }

    partial void OnAppChanged(AppChoice? value)
    {
        _ = CloseViewAsync();
        Tree.Clear();
        Described = null;
        Properties.Clear();
        Avalonia.Media.Imaging.Bitmap? old = Picture;
        Picture = null;
        old?.Dispose();
        _drafts.TryAdd((Computer, value?.App.App), []);
        PendingLines.Clear();
        RecordedLines.Clear();
        ProjectApp = _aliases.GetValueOrDefault((Computer, value?.App.App), value?.App.App ?? "");
        RefreshDrafts();
        ShowDraft();
        TestName = _names.GetValueOrDefault((Computer, value?.App.App), UiText.RecordedTest);
        Stacks = "";
        DumpNote = "";
        if (value is not null)
            _ = Main.TryAsync(OpenAsync);
    }

    partial void OnChosenChanged(ControlRow? value)
    {
        if (value is { Control.Path.Length: > 0 } row)
            _ = Main.TryAsync(client => DescribeAsync(client, row.Control.Path));
    }

    /// <summary>Lists the apps of the computer chosen again.</summary>
    /// <returns>A task that completes after refreshing the application list.</returns>
    [RelayCommand]
    public Task ReloadAppsAsync() => Main.TryAsync(ListAppsAsync);

    private async Task ListAppsAsync(ServerClient client)
    {
        if (Computer is not { } computer)
            return;
        IReadOnlyList<RunningApp> running = await client.Server.ComputerAppsAsync(computer);
        int? keep = App?.App.Port;
        Apps.Clear();
        foreach (RunningApp app in running)
            Apps.Add(new AppChoice(app));
        AppsNote = running.Count == 0 ? UiText.NoAppWithAnAutomationEndpointRuns : "";
        if (keep is not null && Apps.FirstOrDefault(each => each.App.Port == keep) is { } same)
            App = same;
    }

    private async Task OpenAsync(ServerClient client)
    {
        if (App is not { } app || Computer is not { } computer)
            return;
        _view = await client.Server.OpenAppAsync(computer, app.App.Port);
        _client = client;
        await ReadTreeAsync(client);
    }

    private async Task<string> ViewAsync(ServerClient client)
    {
        if (_view is null || !ReferenceEquals(client, _client))
            await OpenAsync(client);
        return _view ?? throw new InvalidOperationException(UiText.ChooseAnAppFirst);
    }

    /// <summary>Reads the app's windows and controls again.</summary>
    /// <returns>A task that completes after refreshing the control hierarchy.</returns>
    [RelayCommand]
    public Task ReloadTreeAsync() => Main.TryAsync(ReadTreeAsync);

    private async Task ReadTreeAsync(ServerClient client)
    {
        const int depth = 3;
        IReadOnlyList<ControlNode> windows = await client.Server.AppTreeAsync(await ViewAsync(client), null, depth);
        Tree.Clear();
        foreach (ControlNode window in windows)
            Tree.Add(new ControlRow(this, window, depth) { Open = true });
    }

    /// <summary>Reads the children of a control opened in the tree.</summary>
    internal Task ReadChildrenAsync(ControlRow row) =>
        Main.TryAsync(async client =>
        {
            const int depth = 2;
            IReadOnlyList<ControlNode> below = await client.Server.AppTreeAsync(await ViewAsync(client), row.Control.Path, depth);
            row.Children.Clear();
            foreach (ControlNode child in below.Count == 1 && below[0].Control.Path == row.Control.Path ? below[0].Children : below)
                row.Children.Add(new ControlRow(this, child, depth - 1));
        });

    private async Task DescribeAsync(ServerClient client, string target)
    {
        string view = await ViewAsync(client);
        ControlInfo info = await client.Server.AppDescribeAsync(view, target);
        Described = info;
        Properties.Clear();
        Properties.Add(new PropertyRow("Type", info.Type));
        if (info.Name.Length > 0)
            Properties.Add(new PropertyRow("Name", info.Name));
        if (info.Text.Length > 0)
            Properties.Add(new PropertyRow("Text", info.Text));
        if (info.Value is { } value)
            Properties.Add(new PropertyRow("Value", value));
        if (info.Checked is { } isChecked)
            Properties.Add(new PropertyRow("Checked", isChecked ? "yes" : "no"));
        Properties.Add(
            new PropertyRow(
                "State",
                string.Join(
                    ", ",
                    new[]
                    {
                        info.Enabled ? "enabled" : "disabled",
                        info.Visible ? "visible" : "hidden",
                        info.Focused ? "focused" : null,
                    }.OfType<string>()
                )
            )
        );
        Properties.Add(new PropertyRow("Bounds", info.Bounds));
        if (info.Capabilities.Count > 0)
            Properties.Add(new PropertyRow("Can", string.Join(", ", info.Capabilities)));
        foreach ((string name, string text) in info.Properties.OrderBy(each => each.Key, StringComparer.OrdinalIgnoreCase))
            Properties.Add(new PropertyRow(name, text));
        Picture? picture = info.Visible ? await client.Server.AppPictureAsync(view, target) : null;
        Bitmap? decoded = picture is null ? null : await Pictures.DecodeAsync(picture.Png);
        Bitmap? old = Picture;
        Picture = decoded;
        old?.Dispose();
    }

    /// <summary>Waits for a click in the app and shows the control clicked.</summary>
    /// <returns>A task that completes after selection or timeout.</returns>
    [RelayCommand]
    public async Task PickAsync()
    {
        Picking = true;
        Main.Say(UiText.ClickAControlInTheAppThe);
        await Main.TryAsync(async client =>
        {
            ControlInfo? picked = await client.Server.AppPickAsync(await ViewAsync(client), 60_000);
            if (picked is null)
                Main.Say(UiText.NothingWasClicked);
            else
                await DescribeAsync(client, picked.Path);
        });
        Picking = false;
    }

    /// <summary>Starts recording what is done in the app.</summary>
    /// <returns>A task that completes when the recording request finishes.</returns>
    [RelayCommand]
    public async Task StartRecordingAsync()
    {
        await Main.TryAsync(async client =>
        {
            string view = await ViewAsync(client);
            await client.Server.StartAppRecordingAsync(view);
            if (view != _view)
                return;
            _segment++;
            PendingLines.Clear();
            _recordedCount = 0;
            Recording = true;
            Main.Say(UiText.RecordingWhatIsDoneInTheApp);
        });
    }

    /// <summary>Stops recording and makes the test.</summary>
    /// <returns>A task that completes after collecting the recorded segment.</returns>
    [RelayCommand]
    public async Task StopRecordingAsync()
    {
        await Main.TryAsync(async client =>
        {
            string view = await ViewAsync(client);
            RecordedTestCode made = await client.Server.StopAppRecordingAsync(
                view,
                TestName.Trim().Length > 0 ? TestName.Trim() : UiText.RecordedTest
            );
            if (view != _view)
                return;
            Recording = false;
            PendingLines.Clear();
            Draft.AddRange(made.Actions);
            ShowDraft(Draft.Count - 1);
            Main.Say(UiText.Spanish ? $"Pasos grabados: {made.Actions.Count}." : $"Recorded {made.Actions.Count} step{(made.Actions.Count == 1 ? "" : "s")}.");
        });
    }

    /// <summary>Reads the stacks of every thread of the app's process.</summary>
    /// <returns>A task that completes after retrieving thread stacks.</returns>
    [RelayCommand]
    public async Task ReadStacksAsync()
    {
        if (App is not { } app || Computer is not { } computer)
            return;
        Diagnosing = true;
        await Main.TryAsync(async client => Stacks = await client.Server.ProcessStacksAsync(computer, app.App.ProcessId));
        Diagnosing = false;
    }

    /// <summary>Writes a full dump of the app's process on its computer.</summary>
    /// <returns>A task that completes when dump creation finishes.</returns>
    [RelayCommand]
    public async Task DumpAsync()
    {
        if (App is not { } app || Computer is not { } computer)
            return;
        Diagnosing = true;
        DumpNote = UiText.WritingTheDumpALargeAppTakes;
        bool done = await Main.TryAsync(async client =>
            DumpNote = $"Written: {await client.Server.ProcessDumpAsync(computer, app.App.ProcessId)}"
        );
        if (!done)
            DumpNote = "";
        Diagnosing = false;
    }

    private async Task CloseViewAsync()
    {
        string? view = _view;
        ServerClient? client = _client;
        _view = null;
        Recording = false;
        if (view is not null && client is not null)
        {
            try
            {
                await client.Server.CloseAppAsync(view);
            }
            catch (Exception)
            {
                // The server closes it anyway once unused.
            }
        }
    }

    /// <inheritdoc/>
    public override async Task RefreshAsync(ServerClient client)
    {
        OnPropertyChanged(nameof(CanAct));
        IReadOnlyList<ServerComputer> computers = await client.Server.ComputersAsync();
        List<string> reachable = [.. computers.Where(each => each.Live || each.Kind == "this").Select(each => each.Name)];
        if (!reachable.SequenceEqual(Computers))
        {
            string? keep = Computer;
            Computers.Clear();
            foreach (string name in reachable)
                Computers.Add(name);
            Computer = keep is not null && reachable.Contains(keep) ? keep : reachable.FirstOrDefault();
        }
        // Apps not listed yet for the computer shown: listed now, on the refresh's own connection.
        if (Computer is not null && Apps.Count == 0 && AppsNote.Length == 0)
            await ListAppsAsync(client);
        if (Recording && _view is not null && ReferenceEquals(client, _client))
        {
            int segment = _segment;
            IReadOnlyList<string> lines = await client.Server.AppRecordedAsync(_view, _recordedCount);
            if (!Recording || segment != _segment)
                return;
            foreach (string line in lines)
                PendingLines.Add(line);
            _recordedCount += lines.Count;
        }
    }
}
