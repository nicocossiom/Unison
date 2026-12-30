using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace Unison.Studio.Views;

/// <summary>The server's own area: people, virtual machines and settings.</summary>
public partial class AdminView : UserControl
{
    /// <summary>Makes the view.</summary>
    public AdminView() => AvaloniaXamlLoader.Load(this);

    /// <summary>Puts the JSON editor's caret on the line of the problem pressed.</summary>
    private void GoToProblem(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: int line } && line > 0 && this.FindControl<JsonEditor>("JsonText") is { } editor)
            editor.GoTo(line);
    }
}
