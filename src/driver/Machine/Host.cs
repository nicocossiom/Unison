using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Protocol;
using PolyType;
using StreamJsonRpc;

namespace Unison.Machine;

/// <summary>
/// What a computer's host does for drivers on other computers (and on its own): says what the computer is, launches and
/// stops apps, lists the apps with an endpoint running there, moves files, takes pictures of the desktop, reads the
/// stacks of a process, starts the remote debugger. Served over JSON-RPC under the <see cref="HostProtocol.Service"/>
/// prefix on a connection opened with <see cref="HostProtocol"/>'s handshake.
/// </summary>
[JsonRpcContract]
[GenerateShape(IncludeMethods = MethodShapeFlags.PublicInstance)]
public partial interface IAutomationHost
{
    Task<string> CreateInstanceAsync(string app, string executable, CancellationToken cancellation = default);

    Task<string> SetupCacheAsync(string name, string digest, string? upload, CancellationToken cancellation = default);

    /// <summary>The computer and its host.</summary>
    Task<HostInfo> HelloAsync(CancellationToken cancellation = default);

    /// <summary>The apps it knows by name (its catalogue), to launch by name.</summary>
    Task<IReadOnlyList<CatalogueApp>> CatalogueAsync(CancellationToken cancellation = default);

    /// <summary>
    /// Launches an app (by its catalogue name or its executable) with its automation endpoint on a free port, and
    /// answers once the endpoint listens; drivers then reach it through the host's relay.
    /// </summary>
    Task<RunningApp> LaunchAsync(LaunchRequest request, CancellationToken cancellation = default);

    /// <summary>
    /// Starts a program that has no automation endpoint, such as a proxy a test drives over its own port, and answers
    /// once it runs (or once it listens on <see cref="ProgramRequest.WaitForPort"/>); <see cref="KillAsync"/> stops it.
    /// </summary>
    Task<RunningProgram> StartProgramAsync(ProgramRequest request, CancellationToken cancellation = default);

    /// <summary>
    /// Puts a fault on the computer's own network traffic, in place of any of the same name: the traffic it matches is
    /// cut, lost, delayed or held to a bandwidth until healed. Needs WinDivert and the host running as administrator.
    /// The host's own port is never touched, so that drivers can still heal it.
    /// </summary>
    Task ApplyNetworkFaultAsync(NetworkFault fault, CancellationToken cancellation = default);

    /// <summary>Removes a fault by name, or every fault when null.</summary>
    Task HealNetworkAsync(string? name = null, CancellationToken cancellation = default);

    /// <summary>The faults on the computer's traffic now.</summary>
    Task<IReadOnlyList<NetworkFault>> NetworkFaultsAsync(CancellationToken cancellation = default);

    /// <summary>The apps running on the computer with an endpoint: those it launched and those started otherwise.</summary>
    Task<IReadOnlyList<RunningApp>> AppsAsync(CancellationToken cancellation = default);

    /// <summary>Waits until a process exits; whether it did within the time.</summary>
    Task<bool> WaitForExitAsync(int processId, int timeoutMs, CancellationToken cancellation = default);

    /// <summary>The exit code of an app it launched once it has exited; null while it runs, or for another process.</summary>
    Task<int?> ExitCodeAsync(int processId, CancellationToken cancellation = default);

    /// <summary>Ends a process at once.</summary>
    Task KillAsync(int processId, CancellationToken cancellation = default);

    /// <summary>
    /// Writes part of a file on the computer, for files too large to send at once (folders made as needed): the part at
    /// offset 0 starts the file anew, the others follow it in order. A relative path is under <see cref="HostInfo.Files"/>.
    /// </summary>
    Task WriteFilePartAsync(string path, long offset, byte[] part, CancellationToken cancellation = default);

    /// <summary>Copies a file between two paths on the host. Relative paths are under <see cref="HostInfo.Files"/>.</summary>
    Task CopyFileAsync(string source, string destination, bool overwrite, CancellationToken cancellation = default);

    /// <summary>The files in a folder of the computer matching a pattern, with their sizes and times.</summary>
    Task<IReadOnlyList<HostFile>> FilesAsync(string folder, string pattern = "*", CancellationToken cancellation = default);

    /// <summary>A PNG of the computer's whole desktop, every screen.</summary>
    Task<byte[]> ScreenshotAsync(CancellationToken cancellation = default);

    /// <summary>How busy the computer is now; rates are since the call before, or since the host started.</summary>
    Task<MachineSample> SampleAsync(CancellationToken cancellation = default);

    /// <summary>Records an application to an independent H.264 MP4, finalized on stop.</summary>
    Task<string> StartAppMp4Async(int processId, int port, int fps, int bitrate, int width, int height, CancellationToken cancellation = default);

    /// <summary>Returns a private resume token for a bounded H.264 recording stream.</summary>
    Task<string> StartAppStreamAsync(int processId, int port, int fps, int bitrate, int width, int height, CancellationToken cancellation = default);

    /// <summary>Finalizes a track without transferring its contents.</summary>
    Task<AppRecordingInfo> StopAppRecordingAsync(string path, CancellationToken cancellation = default);

    /// <summary>Releases this connection's track. Retain the file only for playback on the Host.</summary>
    Task ReleaseAppRecordingAsync(string path, bool retain, CancellationToken cancellation = default);

    /// <summary>
    /// What to paint to show a moment of a recording of the computer, finished or still being written, after the moment
    /// shown (<see cref="ScreenRecording.Since"/>): only that crosses the network, never the whole file. Times are UTC
    /// ticks of the computer's clock.
    /// </summary>
    Task<ScreenMoment> RecordingMomentAsync(string path, long shownTicks, long ticks, CancellationToken cancellation = default);

    /// <summary>
    /// Part of a file of the computer, for files too large to read at once and for following one that grows; empty past
    /// its end. A relative path is under <see cref="HostInfo.Files"/>.
    /// </summary>
    Task<byte[]> ReadFilePartAsync(string path, long offset, int count, CancellationToken cancellation = default);

    /// <summary>The stacks of every managed thread of a process, as text.</summary>
    Task<string> StacksAsync(int processId, CancellationToken cancellation = default);

    /// <summary>Writes a full dump of a process to a file of the computer; why not, when it could not.</summary>
    Task<string?> DumpAsync(int processId, string path, CancellationToken cancellation = default);

    /// <summary>
    /// Starts Visual Studio's remote debugger (msvsmon) on the computer, when installed, for a developer to attach to
    /// its apps; where to attach.
    /// </summary>
    Task<DebuggerInfo> StartDebuggerAsync(CancellationToken cancellation = default);
}

/// <summary>Configures and releases a reservation on a host on the server's own desktop.</summary>
[JsonRpcContract]
[GenerateShape(IncludeMethods = MethodShapeFlags.PublicInstance)]
public partial interface ILocalHostRun
{
    Task ConfigureAsync(string files, IReadOnlyList<CatalogueApp> apps, CancellationToken cancellation = default);

    Task FinishAsync(CancellationToken cancellation = default);
}

/// <summary>A computer and its host.</summary>
/// <param name="Protocol">The host's protocol numbers.</param>
/// <param name="Computer">The computer's name.</param>
/// <param name="User">The user the host runs as: the apps it launches run as them, on their desktop.</param>
/// <param name="Os">Windows' version.</param>
/// <param name="Screens">Its screens: <c>width×height@dpi</c>, the primary first.</param>
/// <param name="Cores">Its logical processors.</param>
/// <param name="MemoryMB">Its memory.</param>
/// <param name="UtcTicks">Its clock when it answered, in UTC ticks: to set the timelines of computers side by side.</param>
/// <param name="HostVersion">The host's own version.</param>
/// <param name="Files">Its folder for files drivers send without a full path.</param>
/// <param name="Elevated">Whether the host runs as administrator: what it launches does too.</param>
/// <param name="DesktopSession">The Windows session the host runs in, when reported.</param>
/// <param name="HostExecutable">The executable of the host, when reported.</param>
public sealed record HostInfo(
    ProtocolRange Protocol,
    string Computer,
    string User,
    string Os,
    IReadOnlyList<string> Screens,
    int Cores,
    long MemoryMB,
    long UtcTicks,
    string HostVersion,
    string Files,
    bool Elevated = false,
    int? DesktopSession = null,
    string? HostExecutable = null
)
{
    /// <summary>Whether this Host provides screen viewing and input control. Older Hosts always did.</summary>
    public bool SupportsDesktopControl { get; init; } = true;

    /// <summary>The native application MP4 and WebRTC components are installed.</summary>
    public bool SupportsAppVideo { get; init; }
}

/// <summary>An app of a host's catalogue: a name for an executable and its usual arguments.</summary>
public sealed record CatalogueApp(string Name, string Executable, IReadOnlyList<string> Arguments);

/// <summary>What to launch.</summary>
/// <param name="App">A catalogue app's name; or null, and <paramref name="Executable"/>.</param>
/// <param name="Executable">The executable, when not from the catalogue.</param>
/// <param name="Arguments">Its own arguments (after the catalogue's); the endpoint's are added.</param>
/// <param name="WorkingDirectory">Where it runs; the executable's folder when null.</param>
/// <param name="Environment">Environment variables set for it.</param>
/// <param name="TimeoutMs">How long to wait for its endpoint; 60 s when 0.</param>
/// <param name="Elevated">
/// Whether it runs as administrator: as the host does when the host is elevated, otherwise asked of Windows, which asks
/// the person at the computer unless its account elevates without asking.
/// </param>
/// <param name="Windows">How it is shown: behind the window in front, or as Windows starts any app.</param>
public sealed record LaunchRequest(
    string? App = null,
    string? Executable = null,
    IReadOnlyList<string>? Arguments = null,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    int TimeoutMs = 0,
    bool Elevated = false,
    AppWindows Windows = AppWindows.Background
);

/// <summary>A program without an automation endpoint to start.</summary>
/// <param name="App">A catalogue app's name; or null, and <paramref name="Executable"/>.</param>
/// <param name="Executable">The executable, when not from the catalogue.</param>
/// <param name="Arguments">Its arguments (after the catalogue's).</param>
/// <param name="WorkingDirectory">Where it runs; the executable's folder when null.</param>
/// <param name="Environment">Environment variables set for it.</param>
/// <param name="Elevated">Whether it runs as administrator, as <see cref="LaunchRequest.Elevated"/>.</param>
/// <param name="WaitForPort">A TCP port of the computer to wait for it to listen on; 0 to answer once it started.</param>
/// <param name="TimeoutMs">How long to wait for the port; 60 s when 0.</param>
/// <param name="Windows">How its windows are shown, as <see cref="LaunchRequest.Windows"/>; a console of its own is not shown in the background.</param>
public sealed record ProgramRequest(
    string? App = null,
    string? Executable = null,
    IReadOnlyList<string>? Arguments = null,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    bool Elevated = false,
    int WaitForPort = 0,
    int TimeoutMs = 0,
    AppWindows Windows = AppWindows.Background
);

/// <summary>A program started without an endpoint.</summary>
/// <param name="Name">Its catalogue name, or its executable's name.</param>
/// <param name="ProcessId">Its process.</param>
/// <param name="Executable">Its executable.</param>
/// <param name="LogFile">
/// What it writes to its console, in this file of the computer; null when not kept (when Windows elevated it).
/// </param>
public sealed record RunningProgram(string Name, int ProcessId, string Executable, string? LogFile = null);

/// <summary>Which way traffic goes, seen from the computer.</summary>
public enum NetworkDirection
{
    /// <summary>Both ways.</summary>
    Both,

    /// <summary>Coming in.</summary>
    Inbound,

    /// <summary>Going out.</summary>
    Outbound,
}

/// <summary>Which transport traffic uses.</summary>
public enum NetworkTransport
{
    /// <summary>TCP and UDP.</summary>
    Any,

    /// <summary>TCP only.</summary>
    Tcp,

    /// <summary>UDP only.</summary>
    Udp,
}

/// <summary>
/// A fault on a computer's network traffic: which traffic (by ports, addresses, direction and transport; all of the
/// computer's when none are given) and what happens to it.
/// </summary>
/// <param name="Name">What names it, to replace or heal it alone.</param>
/// <param name="Ports">Traffic to or from these ports, at either end; any port when null.</param>
/// <param name="Addresses">Traffic to or from these IPv4 addresses of other computers; any when null.</param>
/// <param name="Direction">Which way.</param>
/// <param name="Transport">TCP, UDP or both.</param>
/// <param name="Loopback">Whether traffic within the computer counts too, as between apps on it.</param>
/// <param name="Cut">Whether nothing gets through at all.</param>
/// <param name="LossPercent">How much of it is lost, from 0 to 100.</param>
/// <param name="LatencyMs">How long each packet is held back.</param>
/// <param name="BandwidthKbps">How many kilobits a second get through each way; no limit when 0.</param>
/// <param name="WinDivert">
/// Where WinDivert's <c>WinDivert.dll</c> and <c>WinDivert64.sys</c> are on the computer (as in Clumsy's folder): a
/// folder, or the name of a catalogue app whose folder has them; the host's own setting, then its folder, when null.
/// </param>
public sealed record NetworkFault(
    string Name = "fault",
    IReadOnlyList<int>? Ports = null,
    IReadOnlyList<string>? Addresses = null,
    NetworkDirection Direction = NetworkDirection.Both,
    NetworkTransport Transport = NetworkTransport.Any,
    bool Loopback = false,
    bool Cut = false,
    double LossPercent = 0,
    int LatencyMs = 0,
    int BandwidthKbps = 0,
    string? WinDivert = null
)
{
    /// <summary>What it does, in words: "cut", "10% lost, 200 ms late".</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Effect
    {
        get
        {
            if (Cut)
                return "cut";
            List<string> effects = [];
            if (LossPercent > 0)
                effects.Add($"{LossPercent.ToString("0.#", CultureInfo.InvariantCulture)}% lost");
            if (LatencyMs > 0)
                effects.Add($"{LatencyMs.ToString(CultureInfo.InvariantCulture)} ms late");
            if (BandwidthKbps > 0)
                effects.Add($"{BandwidthKbps.ToString(CultureInfo.InvariantCulture)} kbit/s");
            return effects.Count > 0 ? string.Join(", ", effects) : "untouched";
        }
    }
}

/// <summary>A file of a host's computer.</summary>
public sealed record HostFile(string Path, long Length, DateTime ModifiedUtc);

/// <summary>Where a remote debugger listens.</summary>
/// <param name="Started">Whether it runs now.</param>
/// <param name="Address">What to give Visual Studio's Attach to Process (<c>computer:port</c>).</param>
/// <param name="Message">Why not, or how.</param>
public sealed record DebuggerInfo(bool Started, string? Address, string Message);

/// <summary>
/// How a connection to a host starts. It is TLS from its first byte, with the certificate the host made when it started.
/// The host sends a line <c>Unison-AUTOMATION-HOST {current protocol} {challenge}</c>; the driver answers with one line: <c>RPC {proof}</c>
/// (the host's service follows, as JSON-RPC), <c>RELAY {port} {proof}</c> (the connection is joined to the endpoint on that
/// port of the host's loopback address, byte for byte), <c>SCREEN {proof}</c> (<see cref="ScreenWire"/>'s pictures) or
/// <c>CONTROL {proof}</c> (the pointer and input). The proof (<see cref="Proof"/>) is <c>-</c> without a key, which a host
/// without a key accepts from its own computer only: a host with a key takes its own computer's drivers with it too. The host answers <c>OK {its proof} {minimum protocol}</c> or <c>NO {reason}</c>. A driver trusts the
/// host by its proof, or by the certificate's fingerprint when it was given it through a channel it trusts.
/// </summary>
public static class HostProtocol
{
    /// <summary>What a driver and a host say: the host gives its current number in its greeting, its minimum in its answer, and the driver checks them.</summary>
    public static readonly ProtocolRange Range = new(5, 5);

    /// <summary>Run credentials passed from the local server to the test process.</summary>
    public const string LocalRunVariable = "UNISON_LOCAL_RUN";

    public const string LocalRunOwner = "RUN-OWNER";
    public const string LocalRunService = "local-run";

    /// <summary>The host's port, unless it is told another.</summary>
    public const int DefaultPort = 47900;

    /// <summary>The prefix of <see cref="IAutomationHost"/>'s methods.</summary>
    public const string Service = "host";

    /// <summary>The UDP port hosts announce themselves on, to the broadcast address, every few seconds.</summary>
    public const int DiscoveryPort = 47901;

    /// <summary>The first word of the host's line.</summary>
    public const string Greeting = "Unison-AUTOMATION-HOST";

    /// <summary>
    /// The driver's proof for a challenge on a TLS connection: the key's HMAC-SHA256 of the challenge and the host
    /// certificate's fingerprint, or "-" without a key. Bound to the certificate, it is of no use to anyone between the two.
    /// </summary>
    public static string Proof(string? key, string challenge, string fingerprint) =>
        string.IsNullOrEmpty(key) ? "-" : Hmac(key!, $"driver|{challenge}|{fingerprint}");

    /// <summary>The host's proof, in its <c>OK</c>, that it knows the key too; "-" without a key.</summary>
    public static string HostProof(string? key, string challenge, string fingerprint) =>
        string.IsNullOrEmpty(key) ? "-" : Hmac(key!, $"host|{challenge}|{fingerprint}");

    /// <summary>A certificate's fingerprint: the SHA-256 of its bytes, in hexadecimal.</summary>
    public static string Fingerprint(byte[] certificate)
    {
        using SHA256 sha = SHA256.Create();
        return Hex(sha.ComputeHash(certificate));
    }

    /// <summary>Whether two proofs or fingerprints are equal, in a time that does not depend on where they differ.</summary>
    public static bool Same(string a, string b)
    {
        if (a.Length != b.Length)
            return false;
        int difference = 0;
        for (int i = 0; i < a.Length; i++)
            difference |= a[i] ^ b[i];
        return difference == 0;
    }

    private static string Hmac(string key, string text)
    {
        using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(key));
        return Hex(hmac.ComputeHash(Encoding.UTF8.GetBytes(text)));
    }

    private static string Hex(byte[] bytes)
    {
        StringBuilder hex = new(bytes.Length * 2);
        foreach (byte each in bytes)
            hex.Append(each.ToString("x2", CultureInfo.InvariantCulture));
        return hex.ToString();
    }

    /// <summary>The file where a host on a port writes its certificate's fingerprint while it runs.</summary>
    public static string FingerprintFile(int port) =>
        Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData, System.Environment.SpecialFolderOption.Create),
            "Unison",
            "Automation",
            $"host-{port.ToString(CultureInfo.InvariantCulture)}.fingerprint"
        );

    /// <summary>
    /// Deletes the fingerprint files of hosts that are gone: a host deletes its own as it stops, but not when its process
    /// is killed (by the run or test that started it, or as that one is killed). A file whose port nothing listens on
    /// belongs to no host; one written after the ports were read may belong to a host starting now, and stays.
    /// </summary>
    public static void RemoveStaleFingerprints()
    {
        DateTime read = DateTime.UtcNow;
        HashSet<int> listening;
        try
        {
            listening = [.. IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(endpoint => endpoint.Port)];
        }
        catch (NetworkInformationException)
        {
            return;
        }
        RemoveStaleFingerprints(Path.GetDirectoryName(FingerprintFile(DefaultPort))!, listening, read);
    }

    internal static void RemoveStaleFingerprints(string folder, ISet<int> listening, DateTime read)
    {
        if (!Directory.Exists(folder))
            return;
        foreach (string file in Directory.GetFiles(folder, "host-*.fingerprint"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (
                !int.TryParse(name.Substring("host-".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
                || listening.Contains(port)
            )
                continue;
            try
            {
                if (File.GetLastWriteTimeUtc(file) < read)
                    File.Delete(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Another host's account's, or being replaced: left for its next start.
            }
        }
    }

    /// <summary>The file a host reads its settings from unless it is given another: <c>%LocalAppData%\Unison\Automation\host.json</c>.</summary>
    public static string SettingsFile => Path.Combine(Path.GetDirectoryName(FingerprintFile(DefaultPort))!, "host.json");

    /// <summary>
    /// The key of the host of this computer, for a driver of this computer that was not given one: the <c>key</c> of
    /// <see cref="SettingsFile"/> when the host there listens on <paramref name="port"/> (<c>port</c>, 47900 when the file
    /// has none). A host with a key takes its own computer's drivers with the key too. The account that runs the host
    /// finds it as it is; null when there is no file, it names no key or it is another host's (another port).
    /// </summary>
    /// <param name="port">The port of the host the driver connects to.</param>
    /// <param name="problem">Why the file could not be read, when it exists and could not; otherwise null.</param>
    public static string? LocalKey(int port, out string? problem) => LocalKey(SettingsFile, port, out problem);

    internal static string? LocalKey(string file, int port, out string? problem)
    {
        problem = null;
        try
        {
            if (!File.Exists(file))
                return null;
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
            int hostPort = DefaultPort;
            string? key = null;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("port", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Number)
                    hostPort = property.Value.GetInt32();
                else if (
                    property.Name.Equals("key", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                )
                    key = property.Value.GetString();
            }
            return hostPort == port && !string.IsNullOrEmpty(key) ? key : null;
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            problem = $"{file} could not be read: {exception.Message}";
            return null;
        }
    }

    /// <summary>A new challenge: 32 random hexadecimal digits.</summary>
    public static string Challenge()
    {
        byte[] bytes = new byte[16];
        using (RandomNumberGenerator random = RandomNumberGenerator.Create())
            random.GetBytes(bytes);
        StringBuilder hex = new(32);
        foreach (byte each in bytes)
            hex.Append(each.ToString("x2", CultureInfo.InvariantCulture));
        return hex.ToString();
    }

    /// <summary>Reads one line of the handshake, byte by byte (nothing after it is taken from the stream).</summary>
    public static async Task<string> ReadLineAsync(Stream stream, CancellationToken cancellation)
    {
        List<byte> line = [];
        byte[] one = new byte[1];
        while (line.Count < 512)
        {
            int read = await stream.ReadAsync(one, 0, 1, cancellation).ConfigureAwait(false);
            if (read == 0)
                throw new IOException("The connection closed during the handshake.");
            if (one[0] == (byte)'\n')
                return Encoding.ASCII.GetString([.. line]).TrimEnd('\r');
            line.Add(one[0]);
        }
        throw new IOException("The handshake's line is too long.");
    }

    /// <summary>Writes one line of the handshake.</summary>
    public static Task WriteLineAsync(Stream stream, string line, CancellationToken cancellation)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(line + "\n");
        return stream.WriteAsync(bytes, 0, bytes.Length, cancellation);
    }
}
