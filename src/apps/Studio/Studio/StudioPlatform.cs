using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;

namespace Unison.Studio;

/// <summary>What the app running the Studio gives it: where settings live, and a local server where there can be one.</summary>
public interface IStudioPlatform
{
    /// <summary>Remembers small settings between starts.</summary>
    ISettings Settings { get; }

    /// <summary>The server on this computer for hands-on work; null where there cannot be one (a phone, a browser).</summary>
    ILocalServer? LocalServer { get; }

    /// <summary>
    /// Whether the Studio can be drawn by the graphics card instead of the processor, as the setting
    /// <see cref="DrawingKey"/> says when it starts (the Windows desktop).
    /// </summary>
    bool ChoosesDrawing => false;

    /// <summary>The setting that has the Studio drawn by the graphics card: "gpu"; otherwise by the processor.</summary>
    public const string DrawingKey = "drawing";

    /// <summary>Builds suites from test projects; null where the Studio cannot build (a phone, a browser).</summary>
    ISuiteBuilder? SuiteBuilder => null;

    /// <summary>A server address the Studio was opened with, such as a link's <c>?server=</c>, to show first.</summary>
    string? OpenedWith => null;

    /// <summary>Whether the Studio is driven by tests: its window then does not take the keyboard from the person at the computer.</summary>
    bool Automated => false;

    /// <summary>Called with the Studio's window once made, for what the platform adds to it (a test endpoint).</summary>
    void WindowMade(Avalonia.Controls.Window window) { }

    /// <summary>The system's notifications; null where the Studio shows none outside its window.</summary>
    INotifier? Notifier => null;

    /// <summary>Updates the Studio from a folder or web address; null where the Studio cannot update itself.</summary>
    IUpdater? Updater => null;

    /// <summary>The setting holding where updates come from: a folder or a web address; empty for none.</summary>
    public const string UpdateSourceKey = "updates";

    /// <summary>The environment variable that presets where updates come from, when the setting is empty.</summary>
    public const string UpdateSourceVariable = "UNISON_UPDATES";

    /// <summary>Where updates come from when neither the setting nor the environment says.</summary>
    public const string DefaultUpdateSource = Unison.Client.UnisonReleases.StudioUpdates;
}

/// <summary>Updates the Studio from a release folder, as the packager writes it.</summary>
public interface IUpdater
{
    /// <summary>Whether the Studio is installed, so that it can be updated; one run from where it was built cannot.</summary>
    bool Installed { get; }

    /// <summary>Looks for a newer version at the source and downloads it. Its version; null when this one is the newest.</summary>
    /// <param name="source">A folder or a web address.</param>
    /// <param name="cancellation">Stops the download.</param>
    Task<string?> DownloadAsync(string source, CancellationToken cancellation = default);

    /// <summary>Closes the Studio and starts the version downloaded.</summary>
    void Restart();
}

/// <summary>The system's notifications, and the push service that reaches the device while the Studio is not running.</summary>
public interface INotifier
{
    /// <summary>Whether the person allowed the Studio's notifications, or none needs allowing.</summary>
    bool Allowed { get; }

    /// <summary>Asks the person to allow them, where the system asks; from a click. Whether they are allowed.</summary>
    Task<bool> AllowAsync();

    /// <summary>Shows a notice; one with the same tag shown before is replaced.</summary>
    void Show(PushNotice notice);

    /// <summary>
    /// The person opened a notice: what it shows (<see cref="PushNotice.Open"/>). On any thread; one that opened
    /// the Studio comes once the Studio has started.
    /// </summary>
    event Action<string>? Opened;

    /// <summary>
    /// Registers the device with its push service, for servers to reach it while the Studio is not running: what to
    /// register with a server, or null where there is no push service or the server cannot use it.
    /// </summary>
    /// <param name="setup">What the server pushes through.</param>
    /// <param name="device">What names this device to servers.</param>
    Task<PushRegistration?> PushAsync(PushSetup setup, string device) => Task.FromResult<PushRegistration?>(null);
}

/// <summary>A server on this computer, started by the Studio when it is first needed.</summary>
public interface ILocalServer
{
    /// <summary>Starts it if it is not running; its address and the fingerprint of its certificate.</summary>
    Task<(string Address, string Fingerprint)> StartAsync(CancellationToken cancellation = default);

    /// <summary>Checks whether this computer is ready for testing, starting the server when it must.</summary>
    Task<IReadOnlyList<ReadinessCheck>> CheckAsync();
}

/// <summary>One check of a test project before it is built.</summary>
/// <param name="Subject">What was checked: the toolchain, the project, or an app.</param>
/// <param name="Passed">Whether it can be built as far as this check goes.</param>
/// <param name="Message">What was found; when it did not pass, what is missing and how to fix it.</param>
public sealed record ProjectCheck(string Subject, bool Passed, string Message);

/// <summary>Builds a test project and the apps it names into a suite, as <c>unison test</c> does.</summary>
public interface ISuiteBuilder
{
    /// <summary>Checks what the build needs: the .NET SDK, that it is a test project servers run, its apps.</summary>
    Task<IReadOnlyList<ProjectCheck>> CheckAsync(string project, CancellationToken cancellation);

    /// <summary>Builds the suite's bundle for a server's platform.</summary>
    /// <param name="project">The project file.</param>
    /// <param name="platform">The server's runtime identifier, such as <c>win-x64</c>.</param>
    /// <param name="step">Told each step.</param>
    /// <param name="output">Told each line the builds write.</param>
    /// <param name="cancellation">Stops the build.</param>
    /// <param name="localFastPath">Uses incremental framework-dependent builds when targeting the local server.</param>
    Task<Stream> BuildAsync(
        string project,
        string platform,
        Action<string> step,
        Action<string> output,
        CancellationToken cancellation,
        bool localFastPath = false
    );
}
