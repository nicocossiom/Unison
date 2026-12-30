using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Unison.Studio.Views;

/// <summary>Help: how the parts fit together, what the words mean, and the keys.</summary>
public partial class HelpPanel : UserControl
{
    /// <summary>Makes the panel.</summary>
    public HelpPanel() => AvaloniaXamlLoader.Load(this);
}
