using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Unison.Studio.Views;

/// <summary>Servers: every server the Studio knows.</summary>
public partial class ServersView : UserControl
{
    /// <summary>Makes the view.</summary>
    public ServersView() => AvaloniaXamlLoader.Load(this);
}
