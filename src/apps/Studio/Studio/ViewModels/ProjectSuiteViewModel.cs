using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A step of a build: an app's, the project's, sending the suite.</summary>
public sealed partial class BuildStep(string text) : ObservableObject
{
    /// <summary>What it does.</summary>
    public string Text { get; } = text;

    /// <summary>Whether it is over.</summary>
    [ObservableProperty]
    public partial bool Done { get; set; }
}

/// <summary>
/// Adding a suite from a test project: its checks, then its build (steps and log) and sending it to the server, which
/// keeps it as the suite's newest version.
/// </summary>
public sealed partial class ProjectSuiteViewModel(MainViewModel main, ISuiteBuilder builder) : ObservableObject
{
    private readonly StringBuilder _log = new();
    private CancellationTokenSource? _cancel;
    private bool _logPosted;

    /// <summary>Whether the dialog is shown.</summary>
    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    /// <summary>The project file.</summary>
    [ObservableProperty]
    public partial string Project { get; private set; } = "";

    /// <summary>Its name, without its folder.</summary>
    public string Name => Path.GetFileName(Project);

    partial void OnProjectChanged(string value) => OnPropertyChanged(nameof(Name));

    /// <summary>What the checks found.</summary>
    public ObservableCollection<ProjectCheck> Checks { get; } = [];

    /// <summary>The build's steps so far.</summary>
    public ObservableCollection<BuildStep> Steps { get; } = [];

    /// <summary>What the builds wrote.</summary>
    [ObservableProperty]
    public partial string Log { get; private set; } = "";

    /// <summary>Whether it is being checked.</summary>
    [ObservableProperty]
    public partial bool Checking { get; private set; }

    /// <summary>Whether it is being checked, built or sent.</summary>
    [ObservableProperty]
    public partial bool Working { get; private set; }

    /// <summary>What went wrong; empty while nothing has.</summary>
    [ObservableProperty]
    public partial string Error { get; private set; } = "";

    /// <summary>Current stage text shown next to the progress bar while working.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = "";

    /// <summary>The suite added when the build succeeded.</summary>
    [ObservableProperty]
    public partial string? AddedSuite { get; private set; }

    /// <summary>The version added when the build succeeded.</summary>
    [ObservableProperty]
    public partial string? AddedVersion { get; private set; }

    /// <summary>Whether the suite finished building and uploading cleanly.</summary>
    public bool Succeeded => AddedSuite is not null && !Working && Error.Length == 0;

    partial void OnAddedSuiteChanged(string? value) => OnPropertyChanged(nameof(Succeeded));

    partial void OnWorkingChanged(bool value) => OnPropertyChanged(nameof(Succeeded));

    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(Succeeded));

    private string? _draftName;

    /// <summary>Builds and uploads a project, then opens its suite or prepares the named test in Workbench.</summary>
    /// <param name="project">Path to the local test project.</param>
    /// <param name="draftName">Name of the recorded test to select after a successful upload, if any.</param>
    /// <returns>A task that completes after the build and upload attempt.</returns>
    public async Task AddAsync(string project, string? draftName = null)
    {
        if (Working)
            return;
        _draftName = draftName;
        _cancel?.Dispose();
        _cancel = new CancellationTokenSource();
        CancellationToken cancellation = _cancel.Token;
        Project = project;
        Checks.Clear();
        Steps.Clear();
        lock (_log)
            _log.Clear();
        Log = "";
        Error = "";
        AddedSuite = null;
        AddedVersion = null;
        StatusText = UiText.CheckingToolchainAndProjectPrompt;
        IsOpen = true;
        Working = true;
        Checking = true;
        try
        {
            IReadOnlyList<ProjectCheck> checks = await Task.Run(() => builder.CheckAsync(project, cancellation), cancellation);
            Checks.Set(checks);
            Checking = false;
            if (checks.Any(check => !check.Passed))
            {
                Error = UiText.BuildBlockedFixTheFailedChecksAbove;
                return;
            }
            if (main.Client is not { } client)
            {
                Error = UiText.NotConnectedToAServer;
                return;
            }
            string platform = main.Info?.Platform is { Length: > 0 } given ? given : "win-x64";
            bool localFastPath = main.Current?.IsLocal == true;
            await using Stream bundle = await Task.Run(
                () =>
                    builder.BuildAsync(
                        project,
                        platform,
                        step =>
                            Dispatcher.UIThread.Post(() =>
                            {
                                StatusText = step;
                                Step(step);
                            }),
                        line => Write(line),
                        cancellation,
                        localFastPath
                    ),
                cancellation
            );
            string uploadStep = UiText.Spanish
                ? $"Subiendo {Math.Max(1, bundle.Length / 1024 / 1024)} MB a {main.Current?.Name ?? "servidor"}…"
                : $"Uploading {Math.Max(1, bundle.Length / 1024 / 1024)} MB to {main.Current?.Name ?? "server"}…";
            StatusText = uploadStep;
            Step(uploadStep);
            ServerSuite suite = await client.AddSuiteAsync(bundle, cancellation);
            Step("");
            AddedSuite = suite.Name;
            AddedVersion = suite.Latest?.Version;
            StatusText = UiText.Spanish ? $"Suite «{suite.Name}» (v{suite.Latest?.Version}) lista" : $"{suite.Name} v{suite.Latest?.Version} ready";
            main.Say(UiText.Spanish ? $"Se ha añadido la suite «{suite.Name}» (v{suite.Latest?.Version})." : $"{suite.Name} v{suite.Latest?.Version} added.");
            await main.TryAsync(async server =>
            {
                await main.Tests.RefreshAsync(server);
                await main.Run.RefreshAsync(server);
                main.Tests.Chosen = main.Tests.Suites.FirstOrDefault(row => row.Name == suite.Name);
                if (main.Tests.Versions.FirstOrDefault(version => version.Version == suite.Latest?.Version) is { } added)
                    main.Tests.Version = added;
            });
            if (draftName is not null && AddedVersion is { } version)
            {
                var tests = await client.Server.TestsAsync(suite.Name, version);
                var matches = tests.Where(test => test.Name == draftName).ToList();
                if (matches.Count != 1)
                {
                    Error = (UiText.Spanish ? $"Debe haber una sola prueba llamada «{draftName}». Coincidencias: {matches.Count}. Revisa los nombres y los archivos del proyecto." : $"Expected one test named {draftName}, found {matches.Count}. Check project inclusion and test names.");
                    return;
                }
                if (!cancellation.IsCancellationRequested && main.Client == client)
                {
                    IsOpen = false;
                    main.Run.Prepare(suite.Name, version, matches[0].Id);
                }
            }
        }
        catch (OperationCanceledException)
        {
            Error = UiText.Spanish ? "Cancelado." : "Cancelled.";
        }
#pragma warning disable CA1031 // Shown in the dialog, with the log.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Error = exception.Message;
        }
        finally
        {
            Checking = false;
            Working = false;
            Dispatcher.UIThread.Post(ShowLog);
        }
    }

    /// <summary>Closes the dialog and opens the newly added suite in the Run workbench.</summary>
    [RelayCommand]
    public void RunNow()
    {
        if (AddedSuite is not { } suite)
            return;
        IsOpen = false;
        main.Run.Prepare(suite, AddedVersion, null);
        main.Go("run");
    }

    /// <summary>Checks and builds the same project again.</summary>
    /// <returns>A task that completes after the repeated build and upload attempt.</returns>
    [RelayCommand]
    public Task AgainAsync() => AddAsync(Project, _draftName);

    /// <summary>Stops the checks or the build.</summary>
    [RelayCommand]
    public void Cancel() => _cancel?.Cancel();

    /// <summary>Closes the dialog, stopping what it does.</summary>
    [RelayCommand]
    public void Close()
    {
        _cancel?.Cancel();
        IsOpen = false;
    }

    /// <summary>Ends the step before and, unless it is empty, starts another.</summary>
    private void Step(string text)
    {
        if (Steps.Count > 0)
            Steps[^1].Done = true;
        if (text.Length > 0)
            Steps.Add(new BuildStep(text));
    }

    /// <summary>Adds a line to the log, shown a little later with the lines that follow it.</summary>
    private void Write(string line)
    {
        lock (_log)
        {
            _log.AppendLine(line);
            if (_logPosted)
                return;
            _logPosted = true;
        }
        Dispatcher.UIThread.Post(() => DispatcherTimer.RunOnce(ShowLog, TimeSpan.FromMilliseconds(200)));
    }

    private void ShowLog()
    {
        lock (_log)
        {
            _logPosted = false;
            Log = _log.ToString();
        }
    }
}
