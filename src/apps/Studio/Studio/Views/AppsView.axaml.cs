using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>Apps of a computer: inspect, record, diagnose.</summary>
public partial class AppsView : UserControl
{
    /// <summary>Makes the view.</summary>
    public AppsView() => AvaloniaXamlLoader.Load(this);

    private void AddCheck(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TargetRow row } && DataContext is AppsViewModel page)
            page.AddCheck(row);
    }

    /// <summary>Puts a target of the control chosen on the clipboard.</summary>
    private async void CopyTarget(object? sender, RoutedEventArgs e)
    {
        if (
            sender is Control { DataContext: TargetRow row }
            && DataContext is AppsViewModel page
            && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard
        )
        {
            await clipboard.SetTextAsync(row.Target);
            page.Main.Say("The target is on the clipboard.");
        }
    }

    /// <summary>Puts the recorded test on the clipboard.</summary>
    private async void CopyCode(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AppsViewModel { RecordedCode.Length: > 0 } page && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(page.RecordedCode);
            page.Main.Say("The test is on the clipboard.");
        }
    }
}
