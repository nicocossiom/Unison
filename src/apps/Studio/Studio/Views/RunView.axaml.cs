using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Unison.Studio.Views;

/// <summary>Run: choosing what and where, and watching runs live.</summary>
public partial class RunView : UserControl
{
    /// <summary>Makes the view.</summary>
    public RunView() => AvaloniaXamlLoader.Load(this);
}
