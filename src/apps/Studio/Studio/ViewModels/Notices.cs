using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>What a notification says: for its icon and colour.</summary>
public enum NoticeKind
{
    /// <summary>Something going on, or done.</summary>
    Info,

    /// <summary>Something went well.</summary>
    Success,

    /// <summary>Something went wrong.</summary>
    Failure,

    /// <summary>A run going on.</summary>
    Running,
}

/// <summary>A notification at the top of the window: a message, or a run started from the Studio and how it goes.</summary>
public sealed partial class Notice : ObservableObject
{
    /// <summary>Makes a message.</summary>
    public Notice(string text, NoticeKind kind)
    {
        Text = text;
        Kind = kind;
    }

    /// <summary>Makes a message with one action, which stays until dismissed.</summary>
    public Notice(string text, NoticeKind kind, string commandText, IRelayCommand command)
        : this(text, kind)
    {
        CommandText = commandText;
        Command = command;
    }

    /// <summary>Its text, as it is read aloud or by an automation endpoint.</summary>
    public override string ToString() => Text;

    /// <summary>What its action is called; empty for none.</summary>
    public string CommandText { get; } = "";

    /// <summary>Its action; null for none.</summary>
    public IRelayCommand? Command { get; }

    /// <summary>Makes the notification of a run that just started.</summary>
    public Notice(ServerRun run)
    {
        Run = run;
        Kind = NoticeKind.Running;
        Text = (UiText.Spanish ? $"{run.Name} se inició en {Where(run)}" : $"{run.Name} started on {Where(run)}");
        Detail = UiText.Spanish ? UiText.StartingPrompt : "Starting";
    }

    /// <summary>The run it follows; null for a message.</summary>
    [ObservableProperty]
    public partial ServerRun? Run { get; private set; }

    /// <summary>What it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInfo), nameof(IsSuccess), nameof(IsFailure), nameof(IsRunning))]
    public partial NoticeKind Kind { get; private set; }

    /// <summary>What it says.</summary>
    [ObservableProperty]
    public partial string Text { get; private set; }

    /// <summary>A second line: how far a run has gone, or how it went.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    public partial string Detail { get; private set; } = "";

    /// <summary>The run's tests done.</summary>
    [ObservableProperty]
    public partial int Done { get; private set; }

    /// <summary>The run's tests; 0 while not known, and the bar then only moves.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Indeterminate))]
    public partial int Total { get; private set; }

    /// <summary>Whether it has a second line.</summary>
    public bool HasDetail => Detail.Length > 0;

    /// <summary>Whether how far the run has gone is not known yet.</summary>
    public bool Indeterminate => Total == 0;

    /// <summary>Whether it is a plain message.</summary>
    public bool IsInfo => Kind == NoticeKind.Info;

    /// <summary>Whether it says something went well.</summary>
    public bool IsSuccess => Kind == NoticeKind.Success;

    /// <summary>Whether it says something went wrong.</summary>
    public bool IsFailure => Kind == NoticeKind.Failure;

    /// <summary>Whether it follows a run going on.</summary>
    public bool IsRunning => Kind == NoticeKind.Running;

    /// <summary>Whether it follows a run that has ended.</summary>
    public bool Ended => Run is { Finished: true };

    /// <summary>Takes how the run goes now.</summary>
    internal void Update(ServerRun run, IReadOnlyList<RunTest> tests)
    {
        Run = run;
        int total = tests.Count > 0 ? tests.Count : run.Tests;
        int done = tests.Count(test => test.Outcome is not ("Pending" or "Running"));
        int failed = tests.Count(test => test.Outcome is "Failed" or "NotRun");
        string count = TestWords.TestCount(total);
        if (!run.Finished)
        {
            Kind = NoticeKind.Running;
            Done = done;
            Total = run.State == "Running" ? total : 0;
            Detail =
                run.State == "Running" && total > 0 ? (UiText.Spanish ? $"{done} de {count}" : $"{done} of {count}")
                : run.State == "Queued" ? UiText.WaitingForComputers
                : UiText.Spanish ? UiText.StartingPrompt : "Starting";
            return;
        }
        Text = (UiText.Spanish ? $"{run.Name} en {Where(run)}" : $"{run.Name} on {Where(run)}");
        Done = total;
        Total = total;
        (Kind, Detail) = run.State switch
        {
            "Passed" => (NoticeKind.Success, UiText.Spanish ? $"Pruebas superadas: {total}" : $"Passed: {count}"),
            "Failed" when failed > 0 => (NoticeKind.Failure, (UiText.Spanish ? $"Fallidas: {failed} de {total}" : $"Failed: {failed} of {total}")),
            "Cancelled" => (NoticeKind.Failure, UiText.State("Stopped")),
            _ => (NoticeKind.Failure, UiText.State(run.State)),
        };
        OnPropertyChanged(nameof(Ended));
    }

    private static string Where(ServerRun run) => run.Setup == "this computer" ? UiText.ThisComputer : run.Setup is { Length: > 0 } setup ? setup : UiText.TheServer;
}
