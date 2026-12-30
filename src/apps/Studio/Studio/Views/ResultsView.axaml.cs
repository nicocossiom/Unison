using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>Results: every run, and one run in detail.</summary>
public partial class ResultsView : UserControl
{
    private readonly ListBox? _runList;
    private ResultsViewModel? _bound;

    /// <summary>Makes the view.</summary>
    public ResultsView()
    {
        AvaloniaXamlLoader.Load(this);
        _runList = this.FindControl<ListBox>("RunList");
        if (_runList is not null)
            _runList.SelectionChanged += OnRunListSelectionChanged;
    }

    /// <inheritdoc/>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_bound is not null)
            _bound.ClearSelectionRequested -= OnClearSelectionRequested;
        _bound = DataContext as ResultsViewModel;
        if (_bound is not null)
            _bound.ClearSelectionRequested += OnClearSelectionRequested;
        SyncSelection();
    }

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncSelection();
    }

    private void OnRunListSelectionChanged(object? sender, SelectionChangedEventArgs e) => SyncSelection();

    private void SyncSelection()
    {
        if (_bound is null || _runList is null)
            return;
        _bound.UpdateSelectedRuns(_runList.SelectedItems?.OfType<RunRow>().ToList() ?? []);
    }

    private void OnClearSelectionRequested()
    {
        if (_runList is null)
            return;
        RunRow? keep = _bound?.Selected;
        _runList.SelectedItems?.Clear();
        if (keep is not null)
            _runList.SelectedItems?.Add(keep);
        SyncSelection();
    }

    // Returning to the list preserves selection. Tapping the same row raises no selection change.
    private void ReopenRun(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (_bound is { Main.IsWide: false, HasMultiSelection: false } page
            && e.Source is Control { DataContext: RunRow row } && ReferenceEquals(row, page.Selected))
            page.DetailOpen = true;
    }

    private void ActivateRun(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Enter && _bound is { Main.IsWide: false, HasMultiSelection: false } page
            && page.Selected != null && sender is ListBox list && ReferenceEquals(list.SelectedItem, page.Selected))
        {
            page.DetailOpen = true;
            e.Handled = true;
        }
    }

    private void FocusRun(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (this.FindControl<ListBox>("RunList") is { SelectedItem: { } selected } list)
                (list.ContainerFromItem(selected) ?? list).Focus();
        });
}
