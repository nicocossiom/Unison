using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Unison.Studio.Views;

/// <summary>Settings: appearance, shortcuts, account and about.</summary>
public partial class SettingsView : UserControl
{
    /// <summary>Makes the view.</summary>
    public SettingsView() => AvaloniaXamlLoader.Load(this);
}
