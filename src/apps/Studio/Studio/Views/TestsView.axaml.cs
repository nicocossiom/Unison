using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>Tests: the server's test suites.</summary>
public partial class TestsView : UserControl
{
    private readonly ListBox? _suiteList;
    private TestsViewModel? _bound;

    /// <summary>Makes the view.</summary>
    public TestsView()
    {
        AvaloniaXamlLoader.Load(this);
        _suiteList = this.FindControl<ListBox>("SuiteList");
        if (_suiteList is not null)
            _suiteList.SelectionChanged += OnSuiteListSelectionChanged;
    }

    /// <inheritdoc/>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_bound is not null)
            _bound.ClearSelectionRequested -= OnClearSelectionRequested;
        _bound = DataContext as TestsViewModel;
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

    private void OnSuiteListSelectionChanged(object? sender, SelectionChangedEventArgs e) => SyncSelection();

    private void SyncSelection()
    {
        if (_bound is null || _suiteList is null)
            return;
        _bound.UpdateSelectedSuites(_suiteList.SelectedItems?.OfType<SuiteRow>().ToList() ?? []);
    }

    private void OnClearSelectionRequested()
    {
        if (_suiteList is null)
            return;
        SuiteRow? keep = _bound?.Chosen;
        _suiteList.SelectedItems?.Clear();
        if (keep is not null)
            _suiteList.SelectedItems?.Add(keep);
        SyncSelection();
    }

    private async void CopyCode(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is TestsViewModel { Test.Code: { Length: > 0 } code } page
            && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard
        )
        {
            await clipboard.SetTextAsync(code);
            page.Main.Say("The test's source is on the clipboard.");
        }
    }

    // Returning to the list preserves selection. Tapping the same row raises no selection change.
    private void ReopenSuite(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (_bound is { Main.IsWide: false, HasMultiSelection: false } page
            && e.Source is Control { DataContext: SuiteRow row } && ReferenceEquals(row, page.Chosen))
            page.DetailOpen = true;
    }

    // Returning to the list preserves selection. Tapping the same row raises no selection change.
    private void ReopenTest(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (_bound is { Main.ThreePanes: false, HasMultiSelection: false } page
            && e.Source is Control { DataContext: TestCard row } && ReferenceEquals(row, page.Test))
            page.TestOpen = true;
    }

    private void ActivateSuite(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Enter && _bound is { Main.IsWide: false, HasMultiSelection: false } page
            && page.Chosen != null && sender is ListBox list && ReferenceEquals(list.SelectedItem, page.Chosen))
        {
            page.DetailOpen = true;
            e.Handled = true;
        }
    }

    private void FocusSuite(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (this.FindControl<ListBox>("SuiteList") is { SelectedItem: { } selected } list)
                (list.ContainerFromItem(selected) ?? list).Focus();
        });

    private void ActivateTest(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Enter && _bound is { Main.ThreePanes: false, HasMultiSelection: false } page
            && page.Test != null && sender is TreeView list && ReferenceEquals(list.SelectedItem, page.Test))
        {
            page.TestOpen = true;
            e.Handled = true;
        }
    }

    private void FocusTest(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (this.FindControl<TreeView>("TestTree") is { SelectedItem: { } selected } list)
                (list.ContainerFromItem(selected) ?? list).Focus();
        });
}
