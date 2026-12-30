using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace RenderFixture;

public sealed class Localized : UserControl
{
    public Localized()
    {
        Text = new ComponentResourceManager(typeof(Localized)).GetString("Greeting")!;
        Size = new Size(280, 100);
        Controls.Add(
            new Label
            {
                Text = Text,
                AutoSize = true,
                Location = new Point(12, 12),
            }
        );
#if NETFRAMEWORK
        Controls.Add(new NumericUpDown { Location = new Point(12, 42), Value = 42 });
#endif
    }
}

public sealed class WorkerProbe : UserControl
{
    public WorkerProbe()
    {
        if (Environment.GetEnvironmentVariable("UNISON_PASSWORD") != null || Console.Read() != -1)
            throw new InvalidOperationException("Worker inherited automation input.");
        Text = "isolated";
    }
}

public sealed class Broken : Form
{
    public Broken() => throw new InvalidOperationException("Fixture initialization failed.");
}

public sealed class NeedsSession : Form
{
    public NeedsSession()
    {
        Controls.Add(new Button { Name = "action", Dock = DockStyle.Fill });
        Load += (_, _) => throw new InvalidOperationException("Missing session.");
    }
}

internal sealed class Badge : Control
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Count
    {
        get => int.Parse(Text);
        set => Text = value.ToString();
    }

    protected override void OnPaint(PaintEventArgs e) => e.Graphics.DrawString(Text, Font, Brushes.Red, Point.Empty);
}

public sealed class NonVisual : Component { }

public sealed class DesignerPanel : UserControl
{
    public DesignerPanel() => throw new InvalidOperationException("Runtime-only constructor.");

    protected override void OnLayout(LayoutEventArgs e) => throw new InvalidOperationException("Runtime-only layout.");

    private void InitializeComponent()
    {
        AutoScaleMode = AutoScaleMode.None;
        Size = new Size(320, 140);
        Controls.Add(
            new Button
            {
                Name = "action",
                Text = "Preview",
                Size = new Size(128, 45),
            }
        );
    }
}

public sealed class PaintPanel : UserControl
{
    private void InitializeComponent()
    {
        Size = new Size(320, 140);
        Controls.Add(new FirstPrintButton { FlatStyle = FlatStyle.Flat, Name = "action", Text = "Preview", Size = new Size(128, 45) });
        Controls.Add(new Label { Text = "Ready", Top = 60 });
    }

    private sealed class FirstPrintButton : Button
    {
        private bool printing;

        protected override void WndProc(ref Message m)
        {
            // Simulate a blank composited surface with a working WM_PRINT.
            if (m.Msg == 0x317)
                printing = true;
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (printing)
                base.OnPaint(e);
            else
                e.Graphics.Clear(Color.White);
        }
    }
}

public sealed class Parameterized : Form
{
    public Parameterized(string caption, int count, bool active = true)
    {
        InitializeComponent();
        Text = $"{caption}/{count}/{active}";
    }

    private void InitializeComponent()
    {
        Text = "Designer only";
        Controls.Add(new Label { Text = Text, Dock = DockStyle.Fill });
    }
}

public sealed class SessionForm : Form
{
    public SessionForm()
    {
        InitializeComponent();
        throw new InvalidOperationException("Constructor ran.");
    }

    private void InitializeComponent()
    {
        Text = "Session preview";
        Controls.Add(new Button { Text = Text, Dock = DockStyle.Fill });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            throw new InvalidOperationException("Fixture cleanup failure.");
    }
}
