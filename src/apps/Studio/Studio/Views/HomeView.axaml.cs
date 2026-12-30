using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Unison.Studio.Views;

/// <summary>Home: the server at a glance.</summary>
public partial class HomeView : UserControl
{
    /// <summary>Makes the view.</summary>
    public HomeView() => AvaloniaXamlLoader.Load(this);
}
