using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Unison.Studio.Views;

/// <summary>Adding a suite from a test project: its checks, its build's steps and log.</summary>
public partial class ProjectSuiteDialog : UserControl
{
    /// <summary>Makes the dialog; its log keeps its last lines in view.</summary>
    public ProjectSuiteDialog()
    {
        AvaloniaXamlLoader.Load(this);
        ScrollViewer scroller = this.FindControl<ScrollViewer>("LogScroller")!;
        this.FindControl<CodeView>("LogView")!.PropertyChanged += (_, change) =>
        {
            if (change.Property == CodeView.CodeProperty)
                Dispatcher.UIThread.Post(scroller.ScrollToEnd, DispatcherPriority.Background);
        };
    }
}
