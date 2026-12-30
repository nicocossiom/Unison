using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Client;

/// <summary>
/// What an automation server does for the people and pipelines signed in to it: keeps test suites and saved setups of
/// computers, queues runs of a suite's tests on a setup, runs each on computers it reserves, and keeps their results.
/// Served over JSON-RPC on a secure WebSocket.
/// </summary>
[StreamJsonRpc.JsonRpcContract]
[PolyType.GenerateShape(IncludeMethods = PolyType.MethodShapeFlags.PublicInstance)]
public partial interface IAutomationServer
{
    /// <summary>The server's protocol numbers (<see cref="ServerProtocol.Range"/>), served before signing in.</summary>
    Task<ProtocolRange> ProtocolAsync(CancellationToken cancellation = default);

    /// <summary>Signs this connection in; nothing else is served before, but <see cref="ProtocolAsync"/>.</summary>
    Task SignInAsync(string user, string password, CancellationToken cancellation = default);

    /// <summary>The saved setups: named combinations of computers runs can use, and who is using each.</summary>
    Task<IReadOnlyList<ServerSetup>> SetupsAsync(CancellationToken cancellation = default);

    /// <summary>Saves a setup, new or changed by its name; the setup as saved, its owner the person signed in.</summary>
    Task<ServerSetup> SaveSetupAsync(ServerSetup setup, CancellationToken cancellation = default);

    /// <summary>Deletes a saved setup.</summary>
    Task DeleteSetupAsync(string name, CancellationToken cancellation = default);

    /// <summary>The test suites the server keeps, each with its versions, newest last.</summary>
    Task<IReadOnlyList<ServerSuite>> SuitesAsync(CancellationToken cancellation = default);

    /// <summary>The tests of a version of a suite (the newest when null), from its manifest: nothing is run.</summary>
    Task<IReadOnlyList<TestInfo>> TestsAsync(string suite, string? version = null, CancellationToken cancellation = default);

    /// <summary>
    /// Keeps the bundle sent, once its SHA-256 matches, as a new version of the suite its <c>run.json</c> names; a bundle
    /// equal to the newest version is not kept twice. The suite with its versions.
    /// </summary>
    Task<ServerSuite> AddSuiteAsync(string upload, string sha256, CancellationToken cancellation = default);

    /// <summary>Deletes a version of a suite, or the whole suite when the version is null.</summary>
    Task DeleteSuiteAsync(string suite, string? version = null, CancellationToken cancellation = default);

    /// <summary>
    /// What a run would be, without queueing it: the tests chosen, the computers they need and those it would use, and
    /// why it cannot run, if it cannot.
    /// </summary>
    Task<RunPlan> PlanAsync(RunRequest request, CancellationToken cancellation = default);

    /// <summary>
    /// Queues a run of a suite's tests on a setup. Refused, saying why, when the tests chosen need more computers than
    /// the setup has, or apps it does not copy.
    /// </summary>
    Task<ServerRun> StartRunAsync(RunRequest request, CancellationToken cancellation = default);

    /// <summary>Starts sending a suite's bundle of a size; the upload's name.</summary>
    Task<string> BeginUploadAsync(long size, CancellationToken cancellation = default);

    /// <summary>Sends part of a bundle.</summary>
    Task UploadPartAsync(string upload, long offset, byte[] part, CancellationToken cancellation = default);

    /// <summary>
    /// Keeps the bundle sent as a suite's version (<see cref="AddSuiteAsync"/>) and queues a run of it: the request's
    /// suite and version are taken from the bundle.
    /// </summary>
    Task<ServerRun> SubmitAsync(string upload, string sha256, RunRequest request, CancellationToken cancellation = default);

    /// <summary>
    /// How each test of a run went, so far: tests chosen that have not run yet are "Pending", and "NotRun" once the run
    /// ended without them.
    /// </summary>
    Task<IReadOnlyList<RunTest>> RunTestsAsync(string run, CancellationToken cancellation = default);

    /// <summary>
    /// What a run's sessions said as they ran, numbered from 1: tests starting and ending, each step, action, read and
    /// event of their timelines, with the pictures they took. Only those after a number come, so that a client
    /// following a run asks for what it has not seen yet.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="after">The number of the last event the client has; 0 for all.</param>
    /// <param name="most">How many to send at most.</param>
    /// <param name="cancellation">Stops waiting.</param>
    Task<IReadOnlyList<RunEvent>> RunEventsAsync(string run, int after, int most, CancellationToken cancellation = default);

    /// <summary>Every run, newest first.</summary>
    Task<IReadOnlyList<ServerRun>> RunsAsync(CancellationToken cancellation = default);

    /// <summary>What the server can push notifications through, for a device to register for.</summary>
    Task<PushSetup> PushSetupAsync(CancellationToken cancellation = default);

    /// <summary>
    /// Registers a device of the person signed in to be told when runs end, while the Studio there is not running; a
    /// device registered before by its <see cref="PushRegistration.Device"/> is registered anew.
    /// </summary>
    Task RegisterPushAsync(PushRegistration registration, CancellationToken cancellation = default);

    /// <summary>Stops telling a device of the person signed in about runs.</summary>
    Task UnregisterPushAsync(string device, CancellationToken cancellation = default);

    /// <summary>Takes a run out of the queue, or stops it.</summary>
    Task<ServerRun> CancelAsync(string run, CancellationToken cancellation = default);

    /// <summary>Archives or restores a finished run.</summary>
    Task<ServerRun> ArchiveRunAsync(string run, bool archived, CancellationToken cancellation = default);

    /// <summary>Permanently deletes a finished run and its files from the server.</summary>
    Task DeleteRunAsync(string run, CancellationToken cancellation = default);

    /// <summary>
    /// Changes how fast a queued or running run goes, for people watching it: a running one takes it at its next action.
    /// Testers only.
    /// </summary>
    Task<ServerRun> SetSpeedAsync(string run, RunSpeed speed, CancellationToken cancellation = default);

    /// <summary>The computers whose hosts are up for a run now, with what proves a connection to each.</summary>
    Task<IReadOnlyList<LiveComputer>> LiveComputersAsync(CancellationToken cancellation = default);

    /// <summary>Single-use ticket for the application's live H.264 WebSocket.</summary>
    Task<string?> OpenRecordedVideoAsync(string run, string computer, int processId, int port, CancellationToken cancellation = default);

    /// <summary>Prepare the shared GPU device for a reduced preview of a live run. Does not reserve a session.</summary>
    /// <param name="run">Identifier of the active run.</param>
    /// <param name="cancellation">Cancels the preparation request.</param>
    /// <returns>A task that completes once the preparation hint is accepted.</returns>
    Task PrewarmPreviewAsync(string run, CancellationToken cancellation = default);

    /// <summary>Request an adaptive (-1), original (0), 480p or 720p live preview without changing the recording.</summary>
    /// <param name="run">Identifier of the active run.</param>
    /// <param name="computer">Reserved computer hosting the application.</param>
    /// <param name="processId">Process identifier of the launched application.</param>
    /// <param name="port">Automation endpoint port of that process.</param>
    /// <param name="height">Preview height in pixels, zero for original quality or -1 for automatic selection.</param>
    /// <param name="cancellation">Cancels creation of the ticket.</param>
    /// <returns>A single-use preview ticket, or null if a preview is unavailable.</returns>
    Task<string?> OpenPreviewAsync(string run, string computer, int processId, int port, int height, CancellationToken cancellation = default);

    /// <summary>Set the original capture profile for the whole run. Testers only.</summary>
    Task SetRunVideoQualityAsync(string run, string profile, CancellationToken cancellation = default);

    /// <summary>A ticket, good once and for a few seconds, for a new connection relayed to a computer's host.</summary>
    Task<string> OpenRelayAsync(string computer, CancellationToken cancellation = default);

    /// <summary>The files a run left.</summary>
    Task<IReadOnlyList<HostFile>> RunFilesAsync(string run, CancellationToken cancellation = default);

    /// <summary>Returns a local recording path only for a local Server with a copy in its results.</summary>
    Task<string?> LocalRecordingAsync(string run, string recording, CancellationToken cancellation = default);

    /// <summary>Issues a single-use ticket for a finalized recording over a separate binary TLS connection.</summary>
    Task<string> OpenRecordingDownloadAsync(string run, string recording, CancellationToken cancellation = default);

    /// <summary>Part of a file of a run, by its path within the run; empty past its end.</summary>
    Task<byte[]> ReadRunFileAsync(string run, string path, long offset, int count, CancellationToken cancellation = default);

    /// <summary>
    /// What to paint to show a moment of a run's recording of a computer's screen, after the moment shown, so that a
    /// client never fetches the whole recording: the frames between the two, or from the key point before the moment
    /// (<see cref="ScreenRecording.Since"/>). Read from the run's files once brought there, else from the computer's host
    /// while the run uses it.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="recording">
    /// The recording's entry in the run's files: <c>…/recordings/&lt;computer&gt;.json</c>; or a recording file there
    /// (Host-generated fragmented MP4), read on its own clock.
    /// </param>
    /// <param name="shownTicks">The moment shown now, 0 for none, in UTC ticks of the clock of the run's events.</param>
    /// <param name="ticks">The moment to show, on the same clock; the frames' times come on it too.</param>
    /// <param name="cancellation">Stops waiting.</param>
    Task<ScreenMoment> RecordingMomentAsync(
        string run,
        string recording,
        long shownTicks,
        long ticks,
        CancellationToken cancellation = default
    );

    /// <summary>What the server is and who is signed in: what a client shows first.</summary>
    Task<ServerInfo> InfoAsync(CancellationToken cancellation = default);

    /// <summary>Whether each of the server's virtual machine pools can start machines.</summary>
    Task<IReadOnlyList<PoolCheck>> CheckPoolsAsync(CancellationToken cancellation = default);

    /// <summary>Every computer the server has: lab computers, machines started from its pools, and what each is doing.</summary>
    Task<IReadOnlyList<ServerComputer>> ComputersAsync(CancellationToken cancellation = default);

    /// <summary>
    /// Starts a machine from a pool for the person signed in, with its host running, to use by hand: thrown away when
    /// released or when its time is up. A kept machine keeps its changes until then, and may be kept for days.
    /// </summary>
    Task<ServerComputer> GetComputerAsync(
        string pool,
        bool keep,
        double hours,
        MachineSize? size,
        CancellationToken cancellation = default
    );

    /// <summary>(Admins) The lab computers, with how the server reaches each over SSH.</summary>
    Task<IReadOnlyList<LabComputer>> LabComputersAsync(CancellationToken cancellation = default);

    /// <summary>
    /// (Admins) Adds a lab computer, or changes the one named <paramref name="replacing"/>, in <c>server.json</c>. A
    /// computer in a run cannot change.
    /// </summary>
    Task SetLabComputerAsync(string? replacing, LabComputer computer, CancellationToken cancellation = default);

    /// <summary>(Admins) Removes a lab computer from <c>server.json</c>. A computer in a run cannot be removed.</summary>
    Task RemoveLabComputerAsync(string name, CancellationToken cancellation = default);

    /// <summary>
    /// (Admins) Connects to a computer over SSH as given, saved or not, and says what it found: its Windows, whether the
    /// SSH user is signed in, and whether a host answers on its port.
    /// </summary>
    Task<LabComputerCheck> CheckLabComputerAsync(LabComputer computer, CancellationToken cancellation = default);

    /// <summary>Gives back a machine got by hand; it is thrown away.</summary>
    Task ReleaseComputerAsync(string computer, CancellationToken cancellation = default);

    /// <summary>Gives a machine got by hand more time, from now.</summary>
    Task<ServerComputer> ExtendComputerAsync(string computer, double hours, CancellationToken cancellation = default);

    /// <summary>
    /// A PNG of the desktop of a computer whose host is up (in a run, or got by hand): a live view for clients that
    /// cannot use the relay, such as a browser.
    /// </summary>
    Task<byte[]> ScreenshotAsync(string computer, CancellationToken cancellation = default);

    /// <summary>
    /// How busy a computer has been, sampled every two seconds for the last hour, oldest first: the server's own
    /// computer when null, or a computer whose host is up, sampled while asked for (so the first answer may be empty).
    /// Only samples after a time are sent, in UTC ticks of that computer's clock (ask again with the last one's), and at
    /// most the newest <paramref name="most"/>.
    /// </summary>
    Task<IReadOnlyList<MachineSample>> SamplesAsync(
        string? computer,
        long afterUtcTicks,
        int most,
        CancellationToken cancellation = default
    );

    /// <summary>Get the Host WebRTC offer for this connection’s desktop view.</summary>
    Task<string> DesktopOfferAsync(string view, CancellationToken cancellation = default);
    /// <summary>Complete the WebRTC handshake on a view owned by this connection.</summary>
    Task AnswerDesktopAsync(string view,string answer,CancellationToken cancellation=default);
    /// <summary>Open an authenticated desktop view.</summary>
    Task<string> OpenScreenAsync(string computer, ScreenRequest request, CancellationToken cancellation = default);

    /// <summary>Wait for monitor geometry, pointer, control or status updates.</summary>
    Task<IReadOnlyList<ScreenUpdate>> ScreenUpdatesAsync(string view, int waitMs, CancellationToken cancellation = default);

    /// <summary>Asks a view for another monitor, size or rate.</summary>
    Task ChangeScreenAsync(string view, ScreenRequest request, CancellationToken cancellation = default);

    /// <summary>(Testers) Takes control of a view's computer under the person's name, or gives it back.</summary>
    Task ControlScreenAsync(string view, bool take, CancellationToken cancellation = default);

    /// <summary>(Testers holding control) Sends the pointer, buttons, wheel and keys to a view's computer, in order.</summary>
    Task SendScreenInputAsync(string view, IReadOnlyList<ScreenInput> inputs, CancellationToken cancellation = default);

    /// <summary>Closes a view; control held through it is given back.</summary>
    Task CloseScreenAsync(string view, CancellationToken cancellation = default);

    // ---- Apps of a computer: inspecting, recording, diagnosing --------------------------------------------------------

    /// <summary>
    /// The apps running with an endpoint on a computer whose host is up, or on the server's own computer, whoever
    /// started them.
    /// </summary>
    Task<IReadOnlyList<RunningApp>> ComputerAppsAsync(string computer, CancellationToken cancellation = default);

    /// <summary>
    /// (Testers) Starts an app with its endpoint on a computer whose host is up, or on the server's own computer, and
    /// leaves it running: it ends when it is closed (<c>close</c> through <see cref="AppCallAsync"/>) or with its
    /// computer. The app is one of the host's catalogue, an executable of that computer, or one sent first with
    /// <see cref="BeginUploadAsync"/>.
    /// </summary>
    Task<RunningApp> LaunchAppAsync(string computer, AppLaunch launch, CancellationToken cancellation = default);

    /// <summary>
    /// Attaches to an app of a computer by its endpoint's port, to inspect it or record what is done in it; the name of
    /// the view the next calls use. It reads the app, and acts on it only through <see cref="AppCallAsync"/>. Closed when its client goes, or after five minutes unused.
    /// </summary>
    Task<string> OpenAppAsync(string computer, int port, CancellationToken cancellation = default);

    /// <summary>An app's controls: its windows' trees, or the tree below a target, as deep as asked (0: all).</summary>
    Task<IReadOnlyList<ControlNode>> AppTreeAsync(string view, string? target, int depth, CancellationToken cancellation = default);

    /// <summary>
    /// A control of an app: what it is, its state, its properties, and every target that finds it, the most stable first.
    /// </summary>
    Task<ControlInfo> AppDescribeAsync(string view, string target, CancellationToken cancellation = default);

    /// <summary>A picture of an app's window, or of one of its controls.</summary>
    Task<Picture> AppPictureAsync(string view, string? target, CancellationToken cancellation = default);

    /// <summary>
    /// (Testers) Waits for the next click in the app, which it does not act on, and gives the control clicked; null when
    /// nothing is clicked in time. Described as <see cref="AppDescribeAsync"/> describes it.
    /// </summary>
    Task<ControlInfo?> AppPickAsync(string view, int timeoutMs, CancellationToken cancellation = default);

    /// <summary>(Testers) Starts recording what is done in the app as test steps; one recording per app.</summary>
    Task StartAppRecordingAsync(string view, CancellationToken cancellation = default);

    /// <summary>The lines of code recorded so far, after the first <paramref name="after"/>.</summary>
    Task<IReadOnlyList<string>> AppRecordedAsync(string view, int after, CancellationToken cancellation = default);

    /// <summary>(Testers) Stops recording: the actions, and a <c>[UnisonTest]</c> method named as given that repeats them.</summary>
    Task<RecordedTestCode> StopAppRecordingAsync(string view, string name, CancellationToken cancellation = default);

    /// <summary>
    /// (Testers) Calls the app as <c>unison app</c> does on its own computer: <paramref name="call"/> is an
    /// <see cref="Protocol.IUiAutomation"/> method without "Async" (<c>invoke</c>, <c>setValue</c>, <c>select</c>…) or an
    /// app service's <c>prefix.Method</c>, <paramref name="parameters"/> a JSON object of its named parameters. The answer
    /// as JSON, null when it has none. It acts on the app as a test would, and the server's log says so.
    /// </summary>
    Task<string?> AppCallAsync(string view, string call, string parameters, CancellationToken cancellation = default);

    /// <summary>Closes an app's view; a recording going on stops.</summary>
    Task CloseAppAsync(string view, CancellationToken cancellation = default);

    /// <summary>
    /// (Testers) The stacks of every thread of a process of a computer, from a snapshot taken while it goes on: an app
    /// that does not answer is read too.
    /// </summary>
    Task<string> ProcessStacksAsync(string computer, int processId, CancellationToken cancellation = default);

    /// <summary>
    /// (Testers) Writes a full dump of a process of a computer, for a debugger, to a file on that computer; where it
    /// is. It stays there: dumps are large.
    /// </summary>
    Task<string> ProcessDumpAsync(string computer, int processId, CancellationToken cancellation = default);

    /// <summary>(Admins) The people who may sign in, with whether each is connected now, from where and since when.</summary>
    Task<IReadOnlyList<ServerUser>> UsersAsync(CancellationToken cancellation = default);

    /// <summary>
    /// (Admins) Adds a person with a password and a role (<see cref="Roles"/>), or changes a person's role, and their
    /// password when one is given. A password has at least 12 characters. The last admin cannot stop being one.
    /// </summary>
    Task SetUserAsync(string name, string? password, string role, CancellationToken cancellation = default);

    /// <summary>(Admins) Removes a person; their connections end. The last admin cannot be removed.</summary>
    Task RemoveUserAsync(string name, CancellationToken cancellation = default);

    /// <summary>Changes the password of the person signed in, given the one they have now.</summary>
    Task ChangePasswordAsync(string current, string next, CancellationToken cancellation = default);

    /// <summary>(Admins) The server's configuration, as the JSON of <c>server.json</c>.</summary>
    Task<string> ConfigAsync(CancellationToken cancellation = default);

    /// <summary>
    /// (Admins) What its configuration may hold, as a JSON Schema: each option's type, title, description and default,
    /// with <c>x-category</c> (the group it is shown in), <c>x-shared</c> (it applies to a shared server only),
    /// <c>x-restart</c> (it applies after a restart), <c>x-warning</c> with <c>x-warnWhen</c> (the value that weakens
    /// security and what that exposes), <c>x-localDefault</c> (its default on a local server), <c>x-path</c> (a file or
    /// folder on the server's computer) and <c>x-hidden</c> (not changed while it runs).
    /// </summary>
    Task<string> ConfigSchemaAsync(CancellationToken cancellation = default);

    /// <summary>
    /// (Admins) Replaces the configuration, checked first: unknown options are refused. Its name, announcing, guests,
    /// computers, apps and pools apply at once or to the next runs; its port, address and certificate after a restart.
    /// </summary>
    Task SetConfigAsync(string json, CancellationToken cancellation = default);
}

/// <summary>What a server tells its clients as it happens, over the same connection.</summary>
[StreamJsonRpc.JsonRpcContract]
[PolyType.GenerateShape(IncludeMethods = PolyType.MethodShapeFlags.PublicInstance)]
public partial interface IServerEvents
{
    /// <summary>A run was queued, or changed: it started, ended, or its speed changed.</summary>
    Task RunChangedAsync(ServerRun run);
}

/// <summary>What a person may do on a server, by role; each role may do what the ones after it may.</summary>
public static class Roles
{
    /// <summary>Changes the server: its settings, people, computers and pools; anything a tester does.</summary>
    public const string Admin = "admin";

    /// <summary>Runs tests, adds suites and setups, gets machines by hand and takes control of computers.</summary>
    public const string Tester = "tester";

    /// <summary>Watches runs and their results and sees the computers' desktops, but changes nothing.</summary>
    public const string Viewer = "viewer";

    /// <summary>The roles, from the one that may do most.</summary>
    public static IReadOnlyList<string> All { get; } = [Admin, Tester, Viewer];

    /// <summary>Whether a role may do what another may.</summary>
    public static bool Covers(string role, string needed) => Rank(role) >= Rank(needed);

    private static int Rank(string role) =>
        role switch
        {
            Admin => 3,
            Tester => 2,
            Viewer => 1,
            _ => 0,
        };

    /// <summary>What a role may do, in words.</summary>
    public static string Describe(string role) =>
        role switch
        {
            Admin => "Changes the server, its people, computers and pools, and does anything a tester does.",
            Tester => "Runs tests, adds suites and setups, gets machines and takes control of computers.",
            Viewer => "Watches runs, results and desktops; changes nothing.",
            _ => "Nothing.",
        };
}

/// <summary>Something that changed on a live view the server passes on; one of its parts is set.</summary>
/// <param name="Format">The picture starts anew, at this size.</param>
/// <param name="Cursor">The pointer moved.</param>
/// <param name="Control">Who controls the computer changed, or taking it was refused.</param>
/// <param name="Waiting">Why there is no picture now; empty when there is again.</param>
/// <param name="Ended">Why the view ended, when it did.</param>
public sealed record ScreenUpdate(
    ScreenFormat? Format = null,
    ScreenCursor? Cursor = null,
    ScreenControlState? Control = null,
    string? Waiting = null,
    string? Ended = null
);

/// <summary>A server as it announces itself on the local network.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Port">Its port; its address is where the announcement came from.</param>
/// <param name="Fingerprint">Its certificate's fingerprint, to compare with what the server's admins say.</param>
/// <param name="Computer">Its computer's name.</param>
/// <param name="Os">Its computer's operating system.</param>
/// <param name="Version">The server's version.</param>
/// <param name="Guests">Whether people may watch without signing in.</param>
public sealed record ServerAnnouncement(
    string Name,
    int Port,
    string Fingerprint,
    string Computer,
    string Os,
    string Version,
    bool Guests = false
)
{
    /// <summary>The UDP port servers announce themselves on.</summary>
    public const int UdpPort = 47962;
}

/// <summary>What a server is, and who is signed in to it.</summary>
/// <param name="Name">The name people know it by.</param>
/// <param name="Version">The version of the server.</param>
/// <param name="Local">Whether it serves only its own user on its own computer.</param>
/// <param name="User">Who is signed in; "guest" for someone watching without signing in.</param>
/// <param name="Role">What that person may do: one of <see cref="Roles"/>.</param>
/// <param name="Setups">The names of the saved setups runs can use.</param>
/// <param name="Pools">Its pools of virtual machines.</param>
/// <param name="Platform">The .NET runtime identifier of its computer, such as win-x64 or linux-x64: what test programs are built for.</param>
/// <param name="Computers">The names of its lab computers, which setups may name.</param>
/// <param name="Apps">The apps it can copy to the computers of a run.</param>
/// <param name="ThisComputer">Whether runs may use its own desktop ("this computer" in a setup).</param>
/// <param name="Os">Its computer's operating system.</param>
/// <param name="Cores">Its computer's logical processors.</param>
/// <param name="MemoryMB">Its computer's memory.</param>
/// <param name="Started">When the server started.</param>
/// <param name="Computer">Its computer's name.</param>
public sealed record ServerInfo(
    string Name,
    string Version,
    bool Local,
    string User,
    string Role,
    IReadOnlyList<string> Setups,
    IReadOnlyList<ServerPool> Pools,
    string Platform = "",
    IReadOnlyList<string>? Computers = null,
    IReadOnlyList<string>? Apps = null,
    bool ThisComputer = false,
    string Os = "",
    int Cores = 0,
    long MemoryMB = 0,
    DateTimeOffset? Started = null,
    string Computer = ""
)
{
    /// <summary>The optional video worker is installed and enabled. GPU startup can still fail.</summary>
    public bool ReducedVideo { get; init; }

    /// <summary>How long the server has run.</summary>
    public TimeSpan Uptime => Started is { } started ? DateTimeOffset.Now - started : TimeSpan.Zero;

    /// <summary>Whether the person may change the server.</summary>
    public bool Admin => Role == Roles.Admin;

    /// <summary>Whether the person may run tests and use computers.</summary>
    public bool Tester => Roles.Covers(Role, Roles.Tester);
}

/// <summary>Whether a virtual machine pool can start machines.</summary>
/// <param name="Pool">The pool's name.</param>
/// <param name="Provider">What starts its machines: qemu, hyperv, libvirt or proxmox.</param>
/// <param name="Problem">Why it cannot; null when it can.</param>
public sealed record PoolCheck(string Pool, string Provider, string? Problem);

/// <summary>A pool of virtual machines started from one template.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Os">What its template has installed, in full: "Windows 11 Pro (core)".</param>
/// <param name="Max">How many may run at once.</param>
/// <param name="Running">How many are running now.</param>
/// <param name="RunsOnly">Whether only runs may use it, not people by hand.</param>
/// <param name="MemoryMb">The memory of each machine, unless a size is asked for.</param>
/// <param name="Cpus">The processors of each machine, unless a size is asked for.</param>
/// <param name="DiskGb">The size of each machine's disk; null for the template's own.</param>
public sealed record ServerPool(string Name, string Os, int Max, int Running, bool RunsOnly, int MemoryMb, int Cpus, int? DiskGb)
{
    /// <summary>The system's name alone, as people know it: "Windows 11"; the whole <see cref="Os"/> when it is none known.</summary>
    public string Family => OsFamily.Of(Os);
}

/// <summary>The size of a virtual machine asked for when getting one.</summary>
/// <param name="MemoryMb">Its memory.</param>
/// <param name="Cpus">Its processors.</param>
/// <param name="DiskGb">Its disk; null for the template's own size. A larger disk is grown, and its last partition with it.</param>
public sealed record MachineSize(int MemoryMb, int Cpus, int? DiskGb);

/// <summary>Names a system by its family, as people know it.</summary>
public static partial class OsFamily
{
    /// <summary>"Windows 11", "Windows 10", "Windows 7", "Windows Server 2022"…; the text itself when it names none.</summary>
    public static string Of(string os)
    {
        Match found = Pattern().Match(os);
        return found.Success ? Spaces().Replace(found.Value, " ") : os;
    }

    [GeneratedRegex(@"Windows\s+(Server\s+\d{4}(\s+R2)?|\d+(\.\d)?|XP|Vista)", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

/// <summary>A computer of a server.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Kind">"lab" for a computer of the lab, "vm" for a machine started from a pool, "this" for the server's own desktop.</param>
/// <param name="State">"available", "in run", "in use" (got by hand) or "kept".</param>
/// <param name="UsedBy">The run or person using it.</param>
/// <param name="Pool">The pool it was started from.</param>
/// <param name="Until">When a machine got by hand is thrown away.</param>
/// <param name="Live">Whether its host is up, so its desktop can be seen and controlled.</param>
public sealed record ServerComputer(
    string Name,
    string Kind,
    string State,
    string? UsedBy = null,
    string? Pool = null,
    DateTimeOffset? Until = null,
    bool Live = false
);

/// <summary>An app to start on a computer of a server.</summary>
/// <param name="App">
/// A name of the host's catalogue, or an executable: a path on that computer, or with <paramref name="Upload"/> a path
/// within the folder sent.
/// </param>
/// <param name="Arguments">Its own arguments; the endpoint's are added.</param>
/// <param name="Upload">A zipped folder sent with <see cref="IAutomationServer.BeginUploadAsync"/>, copied to the computer first.</param>
/// <param name="Sha256">The zip's SHA-256, with <paramref name="Upload"/>.</param>
/// <param name="Front">Whether it starts in front, as Windows starts any app, rather than behind the window in front.</param>
public sealed record AppLaunch(
    string App,
    IReadOnlyList<string>? Arguments = null,
    string? Upload = null,
    string? Sha256 = null,
    bool Front = false
);

/// <summary>
/// A lab computer and how the server reaches it: over SSH, or directly through its installed host without SSH.
/// What is left out comes from the SSH configuration and keys of the server's user.
/// </summary>
/// <param name="Name">How setups and people name it; its SSH name too when it has no address (a host of the SSH configuration).</param>
/// <param name="Address">Its address or host name (with optional :port for a direct host); its name when null.</param>
/// <param name="User">The user SSH signs in as, who must be signed in on its desktop.</param>
/// <param name="Port">Its SSH port; 22 when null.</param>
/// <param name="KeyFile">The private key on the server's computer to sign in with; the server's user's own keys when null.</param>
/// <param name="DirectHost">Whether the server connects directly to the installed host over TLS without SSH.</param>
/// <param name="HostKey">The key of the installed host; the server's lab key when null.</param>
/// <param name="HostFingerprint">The SHA-256 fingerprint of the installed host's certificate, when pinned.</param>
public sealed record LabComputer(
    string Name,
    string? Address = null,
    string? User = null,
    int? Port = null,
    string? KeyFile = null,
    bool DirectHost = false,
    string? HostKey = null,
    string? HostFingerprint = null
);

/// <summary>Connection information exported by an installed host (<c>.unisonhost.json</c> or clipboard).</summary>
/// <param name="Name">The computer's name.</param>
/// <param name="Address">Its host address and port.</param>
/// <param name="Key">The host's key, if set.</param>
/// <param name="Fingerprint">The SHA-256 fingerprint of the host's TLS certificate, if known.</param>
public sealed record HostConnectionFile(string? Name = null, string? Address = null, string? Key = null, string? Fingerprint = null);

/// <summary>What checking a lab computer over SSH found.</summary>
/// <param name="Problem">Why SSH did not get through; null when it did, and the rest is set.</param>
/// <param name="Computer">Its Windows name.</param>
/// <param name="User">The user SSH signed in as.</param>
/// <param name="Os">Its Windows.</param>
/// <param name="SignedIn">Whether that user has a desktop.</param>
/// <param name="Locked">Whether the desktop is locked or at the sign-in screen.</param>
/// <param name="FreeGb">Free space on its system drive.</param>
/// <param name="HostPort">Whether the host's port answers from the server.</param>
/// <param name="Installed">
/// Whether a host installed on it answers with the server's lab key; null when the server has no lab key or nothing
/// answers.
/// </param>
/// <param name="HostProblem">Why a host that answers did not take the lab key.</param>
public sealed record LabComputerCheck(
    string? Problem,
    string Computer = "",
    string User = "",
    string Os = "",
    bool SignedIn = false,
    bool Locked = false,
    long FreeGb = 0,
    bool HostPort = false,
    bool? Installed = null,
    string? HostProblem = null
);

/// <summary>A person who may sign in to a server.</summary>
/// <param name="Name">Their name.</param>
/// <param name="Role">What they may do: one of <see cref="Roles"/>.</param>
/// <param name="Connections">Their connections now: from where and since when; empty when they are not connected.</param>
/// <param name="LastSeen">When they last signed in.</param>
public sealed record ServerUser(
    string Name,
    string Role,
    IReadOnlyList<UserConnection>? Connections = null,
    DateTimeOffset? LastSeen = null
)
{
    /// <summary>Whether they are connected now.</summary>
    public bool Online => (Connections ?? []).Count > 0;
}

/// <summary>A connection of a person to a server.</summary>
/// <param name="From">The address it comes from.</param>
/// <param name="Since">When it signed in.</param>
public sealed record UserConnection(string From, DateTimeOffset Since);

/// <summary>
/// A combination of computers for runs, saved under a name or given for one run: the server's own desktop, virtual
/// machines from pools, and lab computers, with actors optionally put on particular ones. Its computers are named, in
/// this order: <c>this</c>, each lab computer by its SSH name, then <c>pool:1</c>, <c>pool:2</c>... for each pool's
/// machines (<see cref="Slots"/>).
/// </summary>
/// <param name="Name">Its name.</param>
/// <param name="ThisComputer">Whether it holds the server's own desktop: no virtual machine, the apps run beside the server.</param>
/// <param name="Vms">How many machines of each pool it starts.</param>
/// <param name="Computers">The lab computers it holds, by SSH name.</param>
/// <param name="Actors">Actors put on particular computers of it; the others take any computer left.</param>
/// <param name="Apps">The apps to copy to its computers; null for every app of the server.</param>
/// <param name="Owner">Who saved it.</param>
/// <param name="ReservedBy">The run holding its lab computers or desktop now; null while available.</param>
public sealed record ServerSetup(
    string Name,
    bool ThisComputer = false,
    IReadOnlyList<SetupVms>? Vms = null,
    IReadOnlyList<string>? Computers = null,
    IReadOnlyList<ActorAssignment>? Actors = null,
    IReadOnlyList<string>? Apps = null,
    string? Owner = null,
    string? ReservedBy = null
)
{
    /// <summary>The name of the server's own desktop among a setup's computers.</summary>
    public const string This = "this";

    /// <summary>The names of its computers, in order.</summary>
    public IReadOnlyList<string> Slots()
    {
        List<string> slots = [];
        if (ThisComputer)
            slots.Add(This);
        slots.AddRange(Computers ?? []);
        foreach (SetupVms vms in Vms ?? [])
        {
            for (int n = 1; n <= vms.Count; n++)
                slots.Add($"{vms.Pool}:{n}");
        }
        return slots;
    }

    /// <summary>Its computers, in words: "this computer, lab-3, 2 VMs of win11".</summary>
    public string Describe()
    {
        List<string> parts = [];
        if (ThisComputer)
            parts.Add("this computer");
        parts.AddRange(Computers ?? []);
        parts.AddRange(
            (Vms ?? []).Where(vms => vms.Count > 0).Select(vms => vms.Count == 1 ? $"1 VM of {vms.Pool}" : $"{vms.Count} VMs of {vms.Pool}")
        );
        return parts.Count == 0 ? "no computers" : string.Join(", ", parts);
    }
}

/// <summary>Machines of a pool in a setup.</summary>
/// <param name="Pool">The pool.</param>
/// <param name="Count">How many.</param>
public sealed record SetupVms(string Pool, int Count);

/// <summary>An actor put on computers.</summary>
/// <param name="Actor">The actor's name.</param>
/// <param name="Computers">
/// Its computers: names of a setup's computers (<see cref="ServerSetup.Slots"/>), or, in a run's results, the computers'
/// own names.
/// </param>
public sealed record ActorAssignment(string Actor, IReadOnlyList<string> Computers);

/// <summary>A test suite the server keeps: a test project, built, in versions.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Versions">Its versions, oldest first.</param>
public sealed record ServerSuite(string Name, IReadOnlyList<SuiteVersion> Versions)
{
    /// <summary>Its newest version.</summary>
    public SuiteVersion? Latest => Versions.Count > 0 ? Versions[Versions.Count - 1] : null;
}

/// <summary>A version of a test suite.</summary>
/// <param name="Version">Its version: what its bundle said, else its number among the suite's versions.</param>
/// <param name="Kind">What runs its tests: one of <see cref="SuiteKinds"/>.</param>
/// <param name="Source">Where it was built from, such as a project's path or a commit.</param>
/// <param name="Added">When it was added.</param>
/// <param name="AddedBy">Who added it.</param>
/// <param name="Tests">How many tests it has.</param>
/// <param name="Sha256">The hash of its bundle.</param>
/// <param name="ComputersNeeded">The largest minimum across its tests.</param>
/// <param name="ComputersUsable">The largest number one test can use.</param>
public sealed record SuiteVersion(
    string Version,
    string Kind,
    string? Source,
    DateTimeOffset Added,
    string AddedBy,
    int Tests,
    string Sha256,
    int ComputersNeeded = 0,
    int ComputersUsable = 0
);

/// <summary>A run to queue: tests of a suite, on a saved setup or on computers given for this run alone.</summary>
/// <param name="Suite">The suite.</param>
/// <param name="Version">Its version; null for the newest.</param>
/// <param name="Filter">The tests to run; null for all.</param>
/// <param name="Setup">A saved setup's name; null when <paramref name="Computers"/> is given.</param>
/// <param name="Computers">Computers for this run alone, instead of a saved setup; its name is ignored.</param>
/// <param name="TimeoutMinutes">How long it may run; null for the suite's own limit.</param>
/// <param name="Recordings">Which recordings of the computers' screens the run keeps in its files.</param>
/// <param name="Parameters">Values for the parameters the tests declare, by name; a test takes its default for others.</param>
/// <param name="Speed">How fast it goes: slower than full speed for people watching it (<see cref="RunSpeed"/>).</param>
/// <param name="AppWindows">
/// How the apps are shown on every computer of the run; null for each computer's usual: in front on virtual machines,
/// which are left to the tests, in the background on the server's desktop and lab computers, which people may be using.
/// </param>
/// <param name="Via">What started it on the person's behalf, such as "assistant" for a coding assistant; null for the person.</param>
/// <param name="Retries">How many more times a failed test runs; null for each test's own.</param>
/// <param name="TestTimeoutSeconds">How long a test may take; null for each test's own.</param>
/// <param name="FailFast">Whether the run stops at the first test that fails.</param>
/// <param name="RerunFailed">
/// An earlier run whose failed and not-run tests to run again, instead of <paramref name="Filter"/>; its suite, unless
/// <paramref name="Suite"/> says.
/// </param>
/// <param name="Video">Application video profile or fps,width,quality.</param>
/// <param name="ReuseRunSettings">Restore the original launch settings for a same-suite rerun.</param>
public sealed record RunRequest(
    string Suite,
    string? Version = null,
    TestFilter? Filter = null,
    string? Setup = null,
    ServerSetup? Computers = null,
    int? TimeoutMinutes = null,
    ScreenRecordings Recordings = ScreenRecordings.Never,
    IReadOnlyDictionary<string, string>? Parameters = null,
    RunSpeed Speed = RunSpeed.Full,
    AppWindows? AppWindows = null,
    string? Via = null,
    int? Retries = null,
    int? TestTimeoutSeconds = null,
    bool FailFast = false,
    string? RerunFailed = null,
    string? Video = null,
    bool ReuseRunSettings = false
);

/// <summary>What a run would be.</summary>
/// <param name="Suite">The suite.</param>
/// <param name="Version">Its version.</param>
/// <param name="Tests">The tests chosen.</param>
/// <param name="ComputersNeeded">How many computers they need: the most one of them needs.</param>
/// <param name="Computers">The setup's computers it would use (<see cref="ServerSetup.Slots"/>): only as many as needed.</param>
/// <param name="Setup">The setup: its name, or its computers in words.</param>
/// <param name="Problem">Why it cannot run; null when it can.</param>
/// <param name="Parameters">The parameters the tests chosen declare, and the values the run gives them.</param>
public sealed record RunPlan(
    string Suite,
    string Version,
    IReadOnlyList<TestInfo> Tests,
    int ComputersNeeded,
    IReadOnlyList<string> Computers,
    string Setup,
    string? Problem,
    IReadOnlyList<TestParameter>? Parameters = null
);

/// <summary>How a test of a run went.</summary>
/// <param name="Id">The test's id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Outcome">Pending, Running, Passed, Failed, Skipped (not applicable where it ran) or NotRun.</param>
/// <param name="DurationMs">How long it took.</param>
/// <param name="Error">Why it failed, was skipped or did not run.</param>
/// <param name="Folder">Its folder of evidence (steps, screenshots, replays) within the run's files, if it has one.</param>
/// <param name="Actors">The computers each of its actors ran on, by the computers' own names.</param>
/// <param name="Intervened">Whether a person took control of one of its computers while it ran: its timing does not hold.</param>
/// <param name="Attempt">Which run of the test this is, from 1: more than 1 when it ran again after failing.</param>
public sealed record RunTest(
    string Id,
    string Name,
    string Outcome,
    double DurationMs = 0,
    string? Error = null,
    string? Folder = null,
    IReadOnlyList<ActorAssignment>? Actors = null,
    bool Intervened = false,
    int Attempt = 1
);

/// <summary>A computer reachable through the server's relay while a run uses it.</summary>
/// <param name="Computer">Its SSH name on the server.</param>
/// <param name="Run">The run using it.</param>
/// <param name="Key">The key of its host for this run.</param>
/// <param name="Fingerprint">The certificate of its host.</param>
public sealed record LiveComputer(string Computer, string Run, string Key, string Fingerprint);

/// <summary>A run on the server.</summary>
/// <param name="Id">Its identifier.</param>
/// <param name="Name">What it runs: the suite's name.</param>
/// <param name="Setup">The computers it runs on: a saved setup's name, or the computers given, in words.</param>
/// <param name="User">Who submitted it.</param>
/// <param name="State">Queued, Preparing, Running, Passed, Failed, Cancelled or Interrupted.</param>
/// <param name="Submitted">When it was submitted.</param>
/// <param name="Started">When it started.</param>
/// <param name="Ended">When it ended.</param>
/// <param name="Message">What went wrong, or how it went.</param>
/// <param name="Suite">The suite.</param>
/// <param name="Version">The suite's version.</param>
/// <param name="Tests">How many tests it runs.</param>
/// <param name="Computers">The setup's computers it uses (<see cref="ServerSetup.Slots"/>).</param>
/// <param name="Parameters">The values it gave its tests' parameters.</param>
/// <param name="Speed">How fast it goes, as last chosen.</param>
/// <param name="Via">What started it on its person's behalf (<see cref="RunRequest.Via"/>); null when they did.</param>
/// <param name="Archived">Whether the run is archived.</param>
/// <param name="Video">Requested original application video settings, shared by every viewer.</param>
public sealed record ServerRun(
    string Id,
    string Name,
    string Setup,
    string User,
    string State,
    DateTimeOffset Submitted,
    DateTimeOffset? Started = null,
    DateTimeOffset? Ended = null,
    string? Message = null,
    string? Suite = null,
    string? Version = null,
    int Tests = 0,
    IReadOnlyList<string>? Computers = null,
    IReadOnlyDictionary<string, string>? Parameters = null,
    RunSpeed Speed = RunSpeed.Full,
    string? Via = null,
    bool Archived = false,
    string? Video = null
)
{
    /// <summary>Whether it has ended.</summary>
    public bool Finished => State is "Passed" or "Failed" or "Cancelled" or "Interrupted";
}

/// <summary>
/// What a suite's bundle runs: <c>run.json</c> at its root, beside its files and <c>tests.json</c>
/// (<see cref="TestManifest"/>).
/// </summary>
/// <param name="Name">The suite's name.</param>
/// <param name="Program">
/// The program, relative to the bundle's root, or a command on the server's path.
/// </param>
/// <param name="Arguments">Its arguments.</param>
/// <param name="TimeoutMinutes">How long it may run.</param>
/// <param name="Kind">What runs its tests: one of <see cref="SuiteKinds"/>.</param>
/// <param name="Version">Its version; null to number it.</param>
/// <param name="Source">Where it was built from.</param>
/// <param name="Apps">
/// The apps under test it carries, each in <c>apps/&lt;name&gt;/</c>: every computer of a run gets them, so its tests
/// launch them by name wherever they run.
/// </param>
public sealed record BundleManifest(
    string Name,
    string Program,
    IReadOnlyList<string> Arguments,
    int TimeoutMinutes = 120,
    string Kind = SuiteKinds.Program,
    string? Version = null,
    string? Source = null,
    IReadOnlyList<BundleApp>? Apps = null
);

/// <summary>Something a run's session said as it ran.</summary>
/// <param name="Number">Its number in the run, from 1.</param>
/// <param name="Time">When it happened, on the computer the tests ran from.</param>
/// <param name="Kind">
/// <c>session</c> (a session began), <c>app</c> (it connected to an app), <c>test</c> (a test began), <c>tested</c> (it
/// ended, with its outcome), <c>entry</c> (a line of the test's timeline) or <c>ended</c> (the session ended).
/// </param>
/// <param name="Session">The session it is from.</param>
/// <param name="Title">The session's title, with <c>session</c>.</param>
/// <param name="TestNumber">The test's number in its session.</param>
/// <param name="Test">The test's name.</param>
/// <param name="Folder">The test's folder in the run's files.</param>
/// <param name="Outcome">Running, Passed, Failed, Skipped or NotRun, with <c>test</c> and <c>tested</c>.</param>
/// <param name="DurationMs">How long the test or the line took.</param>
/// <param name="Error">Why the test or the line failed.</param>
/// <param name="Line">With <c>entry</c>: Step, Action, Read, Event, Note, Test or Chart.</param>
/// <param name="Text">With <c>entry</c>: what happened, in words.</param>
/// <param name="App">The app it is about.</param>
/// <param name="Computer">With <c>app</c>: the computer the app runs on.</param>
/// <param name="File">A picture or file it left, in the run's files.</param>
public sealed record RunEvent(
    int Number,
    DateTimeOffset Time,
    string Kind,
    string Session,
    string? Title = null,
    int TestNumber = 0,
    string? Test = null,
    string? Folder = null,
    string? Outcome = null,
    double DurationMs = 0,
    string? Error = null,
    string? Line = null,
    string? Text = null,
    string? App = null,
    string? Computer = null,
    string? File = null
);

/// <summary>An app under test a suite carries, in its bundle's <c>apps/&lt;name&gt;/</c>.</summary>
/// <param name="Name">The name tests launch it by.</param>
/// <param name="Executable">Its executable, relative to its folder.</param>
/// <param name="Arguments">Its usual arguments.</param>
public sealed record BundleApp(string Name, string Executable, IReadOnlyList<string>? Arguments = null)
{
    /// <summary>The folder of the bundle it is in.</summary>
    public const string Folder = "apps";
}

/// <summary>What was recorded in an app.</summary>
/// <param name="Code">A <c>[UnisonTest]</c> method that repeats it.</param>
/// <param name="Actions">The actions, each with its line of code.</param>
public sealed record RecordedTestCode(string Code, IReadOnlyList<RecordedAction> Actions);

/// <summary>What a server and its clients (Studio, unison) say.</summary>
public static class ServerProtocol
{
    /// <summary>
    /// The numbers of this side: a client asks the server for its own (<see cref="IAutomationServer.ProtocolAsync"/>)
    /// when it connects, and checks them against these.
    /// </summary>
    public static readonly ProtocolRange Range = new(6, 6);
}
