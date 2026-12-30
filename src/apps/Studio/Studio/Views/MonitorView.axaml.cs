using Avalonia;
using Avalonia.Controls;

namespace Unison.Studio.Views;

/// <summary>How busy a computer has been lately: processor, memory and network charts, and how full its disks are.</summary>
public partial class MonitorView : UserControl
{
    /// <summary>How many of its four cards go side by side.</summary>
    public static readonly StyledProperty<int> ColumnsProperty = AvaloniaProperty.Register<MonitorView, int>(nameof(Columns), 2);

    /// <summary>Makes the view.</summary>
    public MonitorView() => InitializeComponent();

    /// <summary>How many of its four cards go side by side.</summary>
    public int Columns
    {
        get => GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }
}
