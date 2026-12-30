using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Unison.Studio.Views;

/// <summary>Adding a server, signing in to one, and trusting one never seen.</summary>
public partial class SignInDialog : UserControl
{
    /// <summary>Makes the dialog.</summary>
    public SignInDialog() => AvaloniaXamlLoader.Load(this);
}
