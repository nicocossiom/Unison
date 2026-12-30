using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>Computers: virtual machines and connected computers.</summary>
public partial class ComputersView : UserControl
{
    /// <summary>Makes the view.</summary>
    public ComputersView() => AvaloniaXamlLoader.Load(this);

    /// <summary>Reads host connection JSON from the clipboard and fills the form.</summary>
    private async void PasteConnectionInfo(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: LabComputerForm form } && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            string? text = await clipboard.TryGetTextAsync();
            form.ApplyConnectionJson(text);
        }
    }
}
