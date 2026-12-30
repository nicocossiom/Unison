using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>One line of the readiness card: what a check found, and what to do about it.</summary>
/// <param name="Check">The check.</param>
public sealed record ReadinessRow(ReadinessCheck Check)
{
    /// <summary>What it found.</summary>
    public string Text => Check.Text;

    /// <summary>What to do about it; empty when nothing needs doing.</summary>
    public string Todo => Check.Todo ?? "";

    /// <summary>Whether it has something to do.</summary>
    public bool HasTodo => Check.Todo is not null;

    /// <summary>Whether it is fine.</summary>
    public bool Passed => Check.Verdict == ReadinessVerdict.Ok;

    /// <summary>Whether it is a warning.</summary>
    public bool Warned => Check.Verdict == ReadinessVerdict.Warning;

    /// <summary>Whether it is a problem.</summary>
    public bool Failed => Check.Verdict == ReadinessVerdict.Problem;

    /// <summary>Whether it is only a note.</summary>
    public bool Idle => Check.Verdict == ReadinessVerdict.Note;
}

/// <summary>Whether this computer's own server is ready to test, and what to do when it is not.</summary>
/// <param name="server">The computer's own server.</param>
public sealed partial class ComputerReadinessViewModel(ILocalServer server) : ObservableObject
{
    /// <summary>
    /// What the card is called: "Checks" on the Home of this computer's own server, which the page already names, else
    /// "This computer".
    /// </summary>
    [ObservableProperty]
    public partial string Heading { get; set; } = UiText.ThisComputer;

    /// <summary>The checks worth showing: the server, its pools, and whatever is not fine.</summary>
    public ObservableCollection<ReadinessRow> Rows { get; } = [];

    /// <summary>Whether the checks ran once.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary), nameof(Ready), nameof(Warned), nameof(Failed), nameof(Unchecked))]
    public partial bool Checked { get; private set; }

    /// <summary>Whether the checks are running.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckAgainCommand))]
    public partial bool Checking { get; private set; }

    /// <summary>Whether nothing is wrong.</summary>
    public bool Ready => Checked && _problems == 0 && _warnings == 0;

    /// <summary>Whether it can test, with warnings.</summary>
    public bool Warned => Checked && _problems == 0 && _warnings > 0;

    /// <summary>Whether it cannot test.</summary>
    public bool Failed => Checked && _problems > 0;

    /// <summary>Whether it has not been looked at yet.</summary>
    public bool Unchecked => !Checked;

    /// <summary>Its state in words.</summary>
    public string Summary =>
        !Checked ? UiText.NotChecked
        : _problems > 0 ? UiText.NotReady
        : _warnings > 0 ? UiText.ReadyWithWarnings
        : UiText.Spanish ? "Listo" : "Ready";

    private int _problems;
    private int _warnings;

    /// <summary>Checks once; later checks are asked for.</summary>
    /// <returns>A task representing the initial readiness check.</returns>
    public Task CheckOnceAsync() => Checked || Checking ? Task.CompletedTask : CheckAgainAsync();

    /// <summary>Checks again.</summary>
    /// <returns>A task representing a fresh readiness check.</returns>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    public async Task CheckAgainAsync()
    {
        Checking = true;
        try
        {
            IReadOnlyList<ReadinessCheck> checks = await Task.Run(() => server.CheckAsync());
            _problems = checks.Count(check => check.Verdict == ReadinessVerdict.Problem);
            _warnings = checks.Count(check => check.Verdict == ReadinessVerdict.Warning);
            Rows.Clear();
            foreach (
                ReadinessCheck check in checks.Where(check =>
                    check.Topic is ReadinessTopic.Server or ReadinessTopic.Pool || check.Verdict >= ReadinessVerdict.Warning
                )
            )
                Rows.Add(new ReadinessRow(check));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _problems = 1;
            _warnings = 0;
            Rows.Clear();
            Rows.Add(new ReadinessRow(new ReadinessCheck(ReadinessTopic.Server, ReadinessVerdict.Problem, exception.Message)));
        }
        finally
        {
            Checking = false;
            Checked = true;
        }
    }

    private bool CanCheck() => !Checking;
}
