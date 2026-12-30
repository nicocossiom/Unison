using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Endpoint.WinForms;

namespace AutomationSample;

/// <summary>A service of the sample's own on its endpoint, beside the generic UI one.</summary>
public interface ISampleService
{
    /// <summary>How many lines the event log has.</summary>
    Task<int> EventCountAsync();

    /// <summary>The event log's last line.</summary>
    Task<string> LastEventAsync();
}

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        AutomationEndpoint? endpoint = AutomationEndpoint.Start(
            new EndpointOptions { AppName = "AutomationSample", ErrorLog = ArgumentAfter("--error-log") },
            configure: started => started.AddService<ISampleService>("sample", new SampleService())
        );
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
#if NET
        // The DPI mode after the endpoint started: what an app that starts the endpoint first in Main does.
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--high-dpi") >= 0)
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
#endif
        if (endpoint is not null && Array.IndexOf(Environment.GetCommandLineArgs(), "--startup-dialog") >= 0)
        {
            using Form startup = new() { Name = "startupForm", Text = "Startup" };
            Button continueButton = new()
            {
                Name = "continueButton",
                Text = "Continue",
                DialogResult = DialogResult.OK,
            };
            Button cancelButton = new()
            {
                Name = "cancelStartupButton",
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                Left = 90,
            };
            startup.Controls.Add(continueButton);
            startup.Controls.Add(cancelButton);
            startup.AcceptButton = continueButton;
            startup.CancelButton = cancelButton;
            if (startup.ShowDialog() != DialogResult.OK)
                return;
        }
        SampleForm main = new() { Endpoint = endpoint };
        // A splash screen the app hides, not closes, once its main window shows.
        if (endpoint is not null && Array.IndexOf(Environment.GetCommandLineArgs(), "--splash") >= 0)
        {
            Form splash = new() { Name = "splashForm", Text = "Splash" };
            splash.Show();
            main.Shown += (_, _) => splash.Hide();
        }
        // A splash screen of its own thread, which stays.
        if (endpoint is not null && Array.IndexOf(Environment.GetCommandLineArgs(), "--splash-thread") >= 0)
            ShowSplashOnItsOwnThread();
        Application.Run(main);
    }

    private static string? ArgumentAfter(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    private static void ShowSplashOnItsOwnThread()
    {
        using ManualResetEventSlim shown = new();
        Thread thread = new(() =>
        {
            Form splash = new() { Name = "splashThreadForm", Text = "Splash on its own thread" };
            splash.Shown += (_, _) => shown.Set();
            Application.Run(splash);
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        shown.Wait(TimeSpan.FromSeconds(10));
    }

    /// <summary>Answers from the sample's main form, once it is open.</summary>
    private sealed class SampleService : ISampleService
    {
        public Task<int> EventCountAsync() => Task.FromResult(OnForm(form => form.EventCount));

        public Task<string> LastEventAsync() => Task.FromResult(OnForm(form => form.LastEvent));

        private static T OnForm<T>(Func<SampleForm, T> read)
        {
            SampleForm form =
                Application.OpenForms.OfType<SampleForm>().FirstOrDefault()
                ?? throw new InvalidOperationException("The sample's form is not open yet.");
            return (T)form.Invoke(new Func<T>(() => read(form)));
        }
    }
}
