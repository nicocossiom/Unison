using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

public sealed partial class AppsViewModel
{
    private readonly Dictionary<(string?, string?), string> _aliases = [];
    private string DraftKey => "recordings:" + JsonSerializer.Serialize(
        new[] { Main.Current?.Address ?? "", Main.Current?.User ?? "", Computer ?? "", App?.App.App ?? "" }, StudioJson.Default.StringArray);

    /// <summary>Removes persisted drafts for a forgotten server account, across all of its computers.</summary>
    /// <param name="server">The server and account being forgotten.</param>
    internal void RemoveSavedDrafts(SavedServer server)
    {
        string identity = JsonSerializer.Serialize(new[] { server.Address, server.User ?? "" }, StudioJson.Default.StringArray);
        Main.Store.RemovePrefix("recordings:" + identity[..^1] + ",");
    }

    private (string Operation, TestDraft Target)? _confirmation;

    /// <summary>Requires a second click on the same action and unchanged saved draft before overwriting work.</summary>
    /// <param name="operation">The command being confirmed.</param>
    /// <param name="target">The existing draft on this device.</param>
    /// <param name="prompt">The warning shown on the first click.</param>
    /// <returns>True when the user confirms the pending change.</returns>
    private bool ConfirmReplacement(string operation, TestDraft target, string prompt)
    {
        if (_confirmation is { } pending && pending.Operation == operation && pending.Target.Matches(target))
        {
            _confirmation = null;
            return true;
        }
        _confirmation = (operation, target);
        Main.Say(prompt, error: true);
        return false;
    }

    /// <summary>The UnisonApp alias used in generated C#.</summary>
    [ObservableProperty]
    public partial string ProjectApp { get; set; } = "";

    partial void OnProjectAppChanged(string value)
    {
        if (App is not null)
            _aliases[(Computer, App.App.App)] = value;
        UpdateCode();
    }

    /// <summary>Draft names saved for the active account, server, computer and app.</summary>
    public ObservableCollection<string> SavedDrafts { get; } = [];

    /// <summary>The saved draft selected for loading.</summary>
    [ObservableProperty]
    public partial string? SavedDraft { get; set; }

    partial void OnSavedDraftChanged(string? value) => _confirmation = null;

    private TestDraft Snapshot() => new(TestName.Trim(), ProjectApp.Trim(), [.. Draft]);

    private List<TestDraft> ReadDrafts() => Main.Store.Get(DraftKey) is { } json
        ? JsonSerializer.Deserialize(json, StudioJson.Default.ListTestDraft) ?? []
        : [];

    private void RefreshDrafts()
    {
        SavedDrafts.Clear();
        SavedDraft = null;
        if (App is null || !CanAct)
            return;
        try
        {
            foreach (var draft in ReadDrafts())
                SavedDrafts.Add(draft.Name);
        }
        catch (JsonException)
        {
            Main.Say(UiText.CouldNotReadTheSavedDraftsFor, error: true);
        }
    }

    [RelayCommand]
    private void SaveDraft()
    {
        if (App is null || Recording || !CanAct)
            return;
        if (string.IsNullOrWhiteSpace(TestName) || Draft.Count == 0)
        {
            Main.Say(UiText.NameTheTestAndAddAStep, error: true);
            return;
        }
        try
        {
            var saved = ReadDrafts();
            var draft = Snapshot();
            var existing = saved.FirstOrDefault(item => item.Name == draft.Name);
            if (existing != null && !existing.Matches(draft) &&
                !ConfirmReplacement("save", existing, UiText.SelectSaveDraftAgainToReplaceThe))
                return;
            saved.RemoveAll(item => item.Name == draft.Name);
            saved.Add(draft);
            Main.Store.Set(DraftKey, JsonSerializer.Serialize(saved, StudioJson.Default.ListTestDraft));
            RefreshDrafts();
            SavedDraft = draft.Name;
            Main.Say((UiText.Spanish ? $"Se ha guardado {draft.Name} en este dispositivo." : $"Saved {draft.Name} on this device."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Main.Say(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void NewDraft()
    {
        if (Recording || App is null || !CanAct)
            return;
        try
        {
            if (Draft.Count > 0 && !ReadDrafts().Any(draft =>
                    draft.Name == TestName.Trim() && draft.App == ProjectApp.Trim() && draft.Steps.SequenceEqual(Draft)))
            {
                Main.Say(UiText.SaveYourCurrentDraftBeforeStartingAnother, error: true);
                return;
            }
        }
        catch (JsonException ex)
        {
            Main.Say(ex.Message, error: true);
            return;
        }
        Draft.Clear();
        SavedDraft = null;
        TestName = "";
        ShowDraft();
    }

    [RelayCommand]
    private void DeleteDraft()
    {
        if (Recording || App is null || !CanAct || SavedDraft is null)
            return;
        try
        {
            var saved = ReadDrafts();
            var target = saved.FirstOrDefault(item => item.Name == SavedDraft);
            if (target == null || !ConfirmReplacement("delete", target, UiText.SelectDeleteDraftAgainToRemoveThe))
                return;
            saved.Remove(target);
            Main.Store.Set(DraftKey, JsonSerializer.Serialize(saved, StudioJson.Default.ListTestDraft));
            RefreshDrafts();
            Main.Say(UiText.SavedDraftDeletedTheCurrentStepsAre);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Main.Say(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void LoadDraft()
    {
        if (Recording || App is null || !CanAct || SavedDraft is null)
            return;
        List<TestDraft> saved;
        try
        {
            saved = ReadDrafts();
        }
        catch (JsonException)
        {
            Main.Say(UiText.CouldNotReadTheSavedDraftsFor, error: true);
            return;
        }
        var draft = saved.FirstOrDefault(item => item.Name == SavedDraft);
        if (draft is null)
            return;
        var current = Snapshot();
        if (Draft.Count > 0 && !saved.Any(current.Matches) &&
            !ConfirmReplacement("load", draft, UiText.SelectLoadDraftAgainToDiscardUnsaved))
            return;
        Draft.Clear();
        Draft.AddRange(draft.Steps);
        TestName = draft.Name;
        ProjectApp = draft.App;
        ShowDraft();
    }

    [RelayCommand]
    private async Task ExportDraftAsync(string mode)
    {
        if (!CanAct || Recording || App is null || Main.Files is null || Main.ProjectSuite is not { Working: false } builder)
            return;
        var draft = Snapshot();
        string code = RecordedCode;
        var picked = await Main.Files.PickAsync(UiText.ChooseATrustedTestProject, UiText.CProject, ["*.csproj"], ["application/xml"]);
        if (picked?.LocalPath is not { } path || !CanAct || code != RecordedCode)
            return;
        try
        {
            string file = draft.WriteProjectFile(path);
            Main.Say(UiText.Spanish
                ? $"Se ha guardado {Path.GetFileName(file)} en {Path.GetFileName(path)}."
                : $"Saved {Path.GetFileName(file)} in {Path.GetFileName(path)}.");
            if (mode == "run")
                await builder.AddAsync(path, draft.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            Main.Say(ex.Message, error: true);
        }
    }
}
