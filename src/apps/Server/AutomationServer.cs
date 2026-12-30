using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Server;

/// <summary>
/// The server's configuration: <c>server.json</c> in its folder. A local server listens only on its own computer, for
/// the user it runs as, who need not sign in: the Studio starts one for hands-on work. A certificate file (PFX, its
/// password in <c>UNISON_CERTIFICATE_PASSWORD</c>) issued by a CA the clients trust is needed for the Studio in a
/// browser, which cannot be told a fingerprint; without one, the server makes its own. Saved setups are kept apart, in
/// <c>setups.json</c>, since anyone signed in may save one.
/// </summary>
/// <param name="Port">Its port; 0 for the usual one, or any unused one for a local server.</param>
/// <param name="HostFolder">The host to copy to computers; the one beside the server when null.</param>
/// <param name="Vms">Its pools of virtual machines.</param>
/// <param name="Local">Whether it serves only its own user on its own computer.</param>
/// <param name="Certificate">Its certificate file.</param>
/// <param name="Computers">Its lab computers and how it reaches each over SSH.</param>
/// <param name="Apps">The apps it copies to the computers of runs.</param>
/// <param name="ThisComputer">Whether runs may use its own desktop; null for a local server only.</param>
/// <param name="Name">The name people know it by; its computer's name when null.</param>
/// <param name="Announce">Whether it announces itself on the local network (a shared server only); on when null.</param>
/// <param name="Guests">Whether people may watch without signing in, as viewers; off when null.</param>
/// <param name="Listen">The address a shared server listens on; every address of its computer when null.</param>
/// <param name="HostKey">
/// The key of the hosts installed on its lab computers: a run then uses the installed host of a computer that answers
/// with it as it is, and copies a host over SSH to the others; every host of the run has this key. None when null.
/// </param>
/// <param name="PushAppleKey">Apple's push key file (.p8) of the team that signs the Studio for iPhone and iPad.</param>
/// <param name="PushAppleKeyId">The key's identifier, as Apple's developer site shows it.</param>
/// <param name="PushAppleTeam">The team's identifier.</param>
/// <param name="PushAppleTopic">The Studio's bundle identifier on iPhone and iPad.</param>
/// <param name="PushAppleSandbox">Whether the Studio there is a development build, told through Apple's sandbox.</param>
/// <param name="PushFirebase">The key file (JSON) of a Firebase service account, for the Studio on Android.</param>
/// <param name="PushContact">Who push services may contact about the server's Web Push messages: a mailto: or https: address.</param>
/// <param name="PushProxy">The proxy the server reaches push services through; the system's when null.</param>
/// <param name="VideoSessions">Maximum simultaneous reduced app streams. Zero disables transcoding.</param>
/// <param name="VideoIdleSeconds">Warm worker lifetime after its last session ends.</param>
/// <param name="VideoAdapter">Optional PCI vendor and device ID for hardware Media Foundation. Zero selects its default adapter.</param>
public sealed record ServerConfig(
    int Port,
    string? HostFolder,
    List<VirtualMachines.VmPoolConfig>? Vms = null,
    bool Local = false,
    string? Certificate = null,
    List<LabComputer>? Computers = null,
    List<AppDeployment>? Apps = null,
    bool? ThisComputer = null,
    string? Name = null,
    bool? Announce = null,
    bool? Guests = null,
    string? Listen = null,
    string? HostKey = null,
    string? PushAppleKey = null,
    string? PushAppleKeyId = null,
    string? PushAppleTeam = null,
    string? PushAppleTopic = null,
    bool? PushAppleSandbox = null,
    string? PushFirebase = null,
    string? PushContact = null,
    string? PushProxy = null,
    int VideoSessions = 0,
    int VideoIdleSeconds = 30,
    string? VideoAdapter = null
);

/// <summary>What a server's lab computers may be.</summary>
public static class LabComputers
{
    /// <summary>A computer as typed, trimmed, and with empty parts left out.</summary>
    public static LabComputer Clean(LabComputer computer)
    {
        static string? Part(string? text) => text?.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        return new LabComputer(
            computer.Name.Trim(),
            Part(computer.Address),
            computer.DirectHost ? null : Part(computer.User),
            computer.DirectHost ? null : computer.Port,
            computer.DirectHost ? null : Part(computer.KeyFile),
            computer.DirectHost,
            computer.DirectHost ? Part(computer.HostKey) : null,
            computer.DirectHost ? Part(computer.HostFingerprint) : null
        );
    }

    /// <summary>Refuses computers without a name, with a name a setup reads as something else, twice the same, or with a port out of range.</summary>
    public static void Check(IReadOnlyList<LabComputer> computers)
    {
        foreach (LabComputer computer in computers)
        {
            if (string.IsNullOrWhiteSpace(computer.Name))
                throw new ArgumentException("Give every computer a name.");
            if (
                computer.Name.Contains(':', StringComparison.Ordinal)
                || string.Equals(computer.Name, ServerSetup.This, StringComparison.OrdinalIgnoreCase)
            )
                throw new ArgumentException(
                    $"A computer cannot be named {computer.Name}: give it a name without a colon, other than \"{ServerSetup.This}\"."
                );
            if (computer.Port is < 1 or > 65535)
                throw new ArgumentException($"The SSH port of {computer.Name} is from 1 to 65535.");
        }
        if (computers.GroupBy(each => each.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(same => same.Count() > 1) is { } twice)
            throw new ArgumentException($"Two computers are named {twice.Key}.");
    }
}

/// <summary>The people who may use a server, their passwords kept only as salted PBKDF2 hashes.</summary>
public static class ServerUsers
{
    private const int Iterations = 310_000;

    internal sealed record Entry(string Name, string Salt, string Hash, int Iterations, string Role, DateTimeOffset? LastSeen = null);

    private static readonly object Lock = new();

    private static string PathIn(string folder) => Path.Combine(folder, "users.json");

    /// <summary>
    /// Adds a person with a password, or changes a person's role and, when one is given, their password. The last admin
    /// cannot stop being one, so the server always has someone who can change it.
    /// </summary>
    public static void Set(string folder, string name, string? password, string role)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Equals("guest", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Give the person a name other than \"guest\".");
        if (!Roles.All.Contains(role))
            throw new ArgumentException($"A role is one of: {string.Join(", ", Roles.All)}.");
        if (password is not null && password.Length < 12)
            throw new ArgumentException("A password has at least 12 characters.");
        lock (Lock)
        {
            List<Entry> users = Load(folder);
            Entry? known = users.FirstOrDefault(user => string.Equals(user.Name, name, StringComparison.OrdinalIgnoreCase));
            if (known is null && password is null)
                throw new ArgumentException($"{name} is new: give them a password.");
            if (known is { Role: Roles.Admin } && role != Roles.Admin && users.Count(user => user.Role == Roles.Admin) == 1)
                throw new ArgumentException($"{known.Name} is the server's only admin: make someone else an admin first.");
            Entry entry;
            if (password is null)
                entry = known! with { Role = role };
            else
            {
                byte[] salt = RandomNumberGenerator.GetBytes(16);
                entry = new Entry(
                    known?.Name ?? name,
                    Convert.ToBase64String(salt),
                    Convert.ToBase64String(Hash(password, salt, Iterations)),
                    Iterations,
                    role,
                    known?.LastSeen
                );
            }
            users.Remove(known!);
            users.Add(entry);
            Save(folder, users);
        }
    }

    /// <summary>Removes a person; the last admin cannot be removed.</summary>
    public static void Remove(string folder, string name)
    {
        lock (Lock)
        {
            List<Entry> users = Load(folder);
            Entry known =
                users.FirstOrDefault(user => string.Equals(user.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"The server has no person \"{name}\".");
            if (known.Role == Roles.Admin && users.Count(user => user.Role == Roles.Admin) == 1)
                throw new ArgumentException($"{known.Name} is the server's only admin: make someone else an admin first.");
            users.Remove(known);
            Save(folder, users);
        }
    }

    /// <summary>The people, their roles and when they last signed in.</summary>
    public static IReadOnlyList<(string Name, string Role, DateTimeOffset? LastSeen)> List(string folder)
    {
        lock (Lock)
            return
            [
                .. Load(folder)
                    .OrderBy(user => user.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(user => (user.Name, user.Role, user.LastSeen)),
            ];
    }

    /// <summary>A person's role; null when the server does not know them.</summary>
    public static string? RoleOf(string folder, string name) =>
        List(folder).FirstOrDefault(user => string.Equals(user.Name, name, StringComparison.OrdinalIgnoreCase)).Role;

    /// <summary>Writes down that a person signed in now.</summary>
    public static void Seen(string folder, string name)
    {
        lock (Lock)
        {
            List<Entry> users = Load(folder);
            int at = users.FindIndex(user => string.Equals(user.Name, name, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
                return;
            users[at] = users[at] with { LastSeen = DateTimeOffset.Now };
            Save(folder, users);
        }
    }

    private static readonly Dictionary<string, (DateTime WrittenUtc, List<Entry> Users)> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static void Save(string folder, List<Entry> users)
    {
        Directory.CreateDirectory(folder);
        string path = PathIn(folder);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(users, ServerJson.Default.ListEntry));
        File.Move(temp, path, true);
        Cache[Path.GetFullPath(folder)] = (File.GetLastWriteTimeUtc(path), [.. users]);
    }

    /// <summary>Whether a name and password are right; the name as written down.</summary>
    public static string? Check(string folder, string name, string password)
    {
        Entry? user;
        lock (Lock)
            user = Load(folder).FirstOrDefault(each => string.Equals(each.Name, name, StringComparison.OrdinalIgnoreCase));
        // The same work whether or not the person exists.
        byte[] salt = user is null ? new byte[16] : Convert.FromBase64String(user.Salt);
        byte[] hash = Hash(password, salt, user?.Iterations ?? Iterations);
        return user is not null && CryptographicOperations.FixedTimeEquals(hash, Convert.FromBase64String(user.Hash)) ? user.Name : null;
    }

    private static byte[] Hash(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    private static List<Entry> Load(string folder)
    {
        string full = Path.GetFullPath(folder);
        string path = PathIn(full);
        if (!File.Exists(path))
        {
            Cache.Remove(full);
            return [];
        }
        DateTime written = File.GetLastWriteTimeUtc(path);
        if (Cache.TryGetValue(full, out (DateTime WrittenUtc, List<Entry> Users) cached) && cached.WrittenUtc == written)
            return [.. cached.Users];
        List<Entry> loaded = JsonSerializer.Deserialize(File.ReadAllText(path), ServerJson.Default.ListEntry) ?? [];
        Cache[full] = (written, loaded);
        return [.. loaded];
    }
}

/// <summary>
/// The automation server: takes run bundles from people signed in, runs one at a time per set of computers, prepares
/// those over SSH, and keeps each run's files in its folder. Runs go on when the person who submitted them disconnects.
/// </summary>
public sealed partial class AutomationServer : IDisposable
{
    /// <summary>The server's calls as a JSON-RPC target, from their shape generated at build time.</summary>
    private static readonly RpcTargetMetadata ServerTarget = RpcTargetMetadata.FromShape<IAutomationServer>();

    private readonly string _folder;
    private ServerConfig _config;
    private readonly string _hostFolder;
    private readonly X509Certificate2 _certificate;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lock = new();
    private readonly List<ServerRun> _runs = [];
    private readonly Dictionary<string, string> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _cancels = [];
    private readonly Dictionary<string, (string Path, long Size)> _uploads = [];
    private readonly Dictionary<string, RunOrder> _orders = [];
    private readonly SemaphoreSlim _wake = new(0);
    private readonly DateTimeOffset _started = DateTimeOffset.Now;
    private readonly SuiteStore _suites;
    private readonly SetupStore _setups;
    private readonly MachineWatch _watch;
    private readonly PushSender _push;

    /// <summary>The connections open now, signed in or not, to tell what changes.</summary>
    private readonly HashSet<Connection> _clients = [];

    /// <summary>Starts a server on a folder holding its configuration, people and runs.</summary>
    public AutomationServer(string folder)
    {
        _folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(RunsFolder);
        _config = ReadConfig(_folder);
        _worker = new VideoWorker(_config.VideoSessions, _config.VideoIdleSeconds, VideoWorker.AdapterId(_config.VideoAdapter));
        _hostFolder = _config.HostFolder ?? Path.Combine(AppContext.BaseDirectory, "host");
        // A shared server keeps its computer's last hour for whoever looks; a local one samples only while its Studio looks.
        _watch = new MachineWatch(always: !_config.Local);
        _suites = new SuiteStore(_folder);
        _setups = new SetupStore(_folder);
        _certificate = LoadCertificate();
        Fingerprint = HostProtocol.Fingerprint(_certificate.RawData);
        LoadRuns();
        _push = new PushSender(_folder, () => _config, Log);
        _listener = new TcpListener(
            _config.Local ? IPAddress.Loopback
                : _config.Listen is { Length: > 0 } listen ? IPAddress.Parse(listen)
                : IPAddress.Any,
            _config.Port > 0 ? _config.Port
                : _config.Local ? 0
                : DefaultPort
        );
        _listener.Start();
        // How a client on this computer finds it: the port and the fingerprint to trust.
        File.WriteAllText(Path.Combine(_folder, "server.address"), $"127.0.0.1:{Port} {Fingerprint}");
        _ = Task.Run(AcceptAsync);
        _ = Task.Run(ScheduleAsync);
        _ = Task.Run(AnnounceAsync);
        _ = Task.Run(CloseForgottenViewsAsync);
    }

    /// <summary>
    /// Where a shared server announces itself, every few seconds while its settings say so: the local network's broadcast
    /// address and <see cref="ServerAnnouncement.UdpPort"/> by default.
    /// </summary>
    public IPEndPoint AnnounceTo { get; set; } = new(IPAddress.Broadcast, ServerAnnouncement.UdpPort);

    /// <summary>Says who it is to clients on the local network, so that they list it; a local server never does.</summary>
    private async Task AnnounceAsync()
    {
        using UdpClient udp = new() { EnableBroadcast = true };
        string version = typeof(AutomationServer).Assembly.GetName().Version?.ToString() ?? "";
        string os = Machine.MachineMonitor.System();
        while (!_stop.IsCancellationRequested)
        {
            ServerConfig config = _config;
            if (!config.Local && config.Announce != false)
            {
                (string Name, bool Announce, bool Guests) settings = Settings;
                byte[] message = JsonSerializer.SerializeToUtf8Bytes(
                    new ServerAnnouncement(settings.Name, Port, Fingerprint, Environment.MachineName, os, version, settings.Guests),
                    ServerJson.Default.ServerAnnouncement
                );
                try
                {
                    await udp.SendAsync(message, AnnounceTo, _stop.Token).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // No network now; the next announcement may go out.
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>The server's port, unless its configuration says another.</summary>
    public const int DefaultPort = ServerClient.DefaultPort;

    /// <summary>Whether it serves only its own user on its own computer.</summary>
    public bool Local => _config.Local;

    /// <summary>The fingerprint of its certificate, for clients to trust it by.</summary>
    public string Fingerprint { get; }

    /// <summary>The port it listens on.</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private string RunsFolder => Path.Combine(_folder, "runs");

    private string RunFolder(string id) => Path.Combine(RunsFolder, id);

    /// <summary>
    /// The certificate kept between starts: on Windows encrypted for the server's user, elsewhere in a file only that user
    /// may read.
    /// </summary>
    private X509Certificate2 LoadCertificate()
    {
        if (_config.Certificate is { Length: > 0 } given)
            return X509CertificateLoader.LoadPkcs12FromFile(
                Path.GetFullPath(given, _folder),
                Environment.GetEnvironmentVariable("UNISON_CERTIFICATE_PASSWORD"),
                OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet
            );
        string file = Path.Combine(_folder, OperatingSystem.IsWindows() ? "server.pfx.protected" : "server.pfx");
        byte[] pfx;
        if (File.Exists(file))
        {
            byte[] stored = File.ReadAllBytes(file);
            pfx = OperatingSystem.IsWindows() ? ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser) : stored;
        }
        else
        {
            using RSA key = RSA.Create(2048);
            CertificateRequest request = new(
                $"CN={Environment.MachineName} automation server",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1
            );
            using X509Certificate2 made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
            pfx = made.Export(X509ContentType.Pfx);
            if (OperatingSystem.IsWindows())
                File.WriteAllBytes(file, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
            else
            {
                File.WriteAllBytes(file, []);
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.WriteAllBytes(file, pfx);
            }
        }
        return X509CertificateLoader.LoadPkcs12(
            pfx,
            null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet
        );
    }

    /// <summary>Whether runs may use the server's own desktop: a local server's by default.</summary>
    private bool ThisComputerAllowed => _config.ThisComputer ?? _config.Local;

    private void LoadRuns()
    {
        foreach (string state in Directory.GetFiles(RunsFolder, "run-state.json", SearchOption.AllDirectories))
        {
            try
            {
                if (JsonSerializer.Deserialize(File.ReadAllText(state), ServerJson.Default.ServerRun) is not { } run)
                    continue;
                // What was going on when the server stopped did not finish.
                if (!run.Finished)
                {
                    RemoveIncompleteRecordings(Path.GetDirectoryName(state)!);
                    run = run with { State = "Interrupted", Ended = DateTimeOffset.Now, Message = "The server stopped during this run." };
                    File.WriteAllText(state, JsonSerializer.Serialize(run, ServerJson.Default.ServerRun));
                }
                _runs.Add(run);
            }
            catch (JsonException)
            {
                // A state file cut short: that run is not listed.
            }
        }
    }

    private void Log(string line)
    {
        string stamped = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}";
        lock (_lock)
            File.AppendAllText(Path.Combine(_folder, "server.log"), stamped + Environment.NewLine);
        Console.WriteLine(stamped);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        string from = client.Client.RemoteEndPoint?.ToString() ?? "?";
        try
        {
            using (client)
            {
                client.NoDelay = true;
                using CancellationTokenSource handshake = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(10));
                // A local server listens only on its own computer and needs no sign-in, so TLS adds nothing there; it
                // also takes plain WebSockets, which a browser page served from that computer can open without a
                // certificate it trusts. A TLS connection starts with a handshake record (0x16).
                if (_config.Local)
                {
                    byte[] start = new byte[1];
                    if (await client.Client.ReceiveAsync(start, SocketFlags.Peek, handshake.Token).ConfigureAwait(false) == 0)
                        return;
                    if (start[0] != 0x16)
                    {
                        NetworkStream plain = client.GetStream();
                        string request = await ReadHeaderLineAsync(plain, handshake.Token).ConfigureAwait(false);
                        if (request.StartsWith("GET ", StringComparison.Ordinal))
                            await ServeWebSocketAsync(plain, from, handshake.Token, request == "GET /video HTTP/1.1").ConfigureAwait(false);
                        return;
                    }
                }
                await using SslStream stream = new(client.GetStream());
                await stream
                    .AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        },
                        handshake.Token
                    )
                    .ConfigureAwait(false);
                // The first line says what the connection is for: a WebSocket for the server's calls, from any client
                // including a browser, or a relay to a computer's host with a ticket.
                string first = await ReadHeaderLineAsync(stream, handshake.Token).ConfigureAwait(false);
                if (first.StartsWith("GET ", StringComparison.Ordinal))
                {
                    await ServeWebSocketAsync(stream, from, handshake.Token, first == "GET /video HTTP/1.1").ConfigureAwait(false);
                    return;
                }
                if (first.Split(' ') is ["RECORDING", var download])
                    await SendRecordingAsync(stream, download).ConfigureAwait(false);
                else if (first.Split(' ') is ["RELAY", var ticket])
                    await RelayAsync(stream, ticket, from, handshake.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
            when (exception
                    is IOException
                        or SocketException
                        or AuthenticationException
                        or OperationCanceledException
                        or ObjectDisposedException
                        or WebSocketException
            )
        {
            // The client went away.
        }
#pragma warning disable CA1031 // Log unexpected transport failures so they are diagnosable in server.log.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Log($"client {from} ended unexpectedly: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static bool IsLoopbackOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri)
        && (
            uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("127.0.0.1", StringComparison.Ordinal)
            || uri.Host.Equals("::1", StringComparison.Ordinal)
        );

    /// <summary>A line of an HTTP request's head.</summary>
    private static async Task<string> ReadHeaderLineAsync(Stream stream, CancellationToken cancellation)
    {
        List<byte> line = [];
        byte[] one = new byte[1];
        while (line.Count < 8192)
        {
            if (await stream.ReadAsync(one, cancellation).ConfigureAwait(false) == 0)
                throw new IOException("The connection closed during the handshake.");
            if (one[0] == (byte)'\n')
                return Encoding.ASCII.GetString([.. line]).TrimEnd('\r');
            line.Add(one[0]);
        }
        throw new IOException("A line of the handshake is too long.");
    }

    /// <summary>Accepts a WebSocket (RFC 6455) on the TLS connection and serves the server's calls over it.</summary>
    private async Task ServeWebSocketAsync(Stream stream, string from, CancellationToken handshake, bool video = false)
    {
        string? key = null;
        string? origin = null;
        for (string line; (line = await ReadHeaderLineAsync(stream, handshake).ConfigureAwait(false)).Length > 0; )
        {
            int colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            string header = line[..colon].Trim();
            if (header.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                key = line[(colon + 1)..].Trim();
            else if (header.Equals("Origin", StringComparison.OrdinalIgnoreCase))
                origin = line[(colon + 1)..].Trim();
        }
        // Prevent Cross-Site WebSocket Hijacking (CSWSH) on local admin servers from arbitrary web pages.
        if (_config.Local && origin is { Length: > 0 } && !IsLoopbackOrigin(origin))
        {
            await stream
                .WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), handshake)
                .ConfigureAwait(false);
            return;
        }
        if (key is null)
        {
            await stream
                .WriteAsync(
                    Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                    handshake
                )
                .ConfigureAwait(false);
            return;
        }
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream
            .WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"
                ),
                handshake
            )
            .ConfigureAwait(false);
        await stream.FlushAsync(handshake).ConfigureAwait(false);
        using WebSocket socket = WebSocket.CreateFromStream(
            stream,
            new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) }
        );
        if (video)
        {
            try
            {
                await ServeRecordedVideoAsync(socket, handshake).ConfigureAwait(false);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                // Incomplete or invalid recording metadata ends only this preview.
            }
            return;
        }
        SystemTextJsonFormatter formatter = Rpc.Formatter(ClientJson.Default, MachineJson.Default);
        using JsonRpc rpc = new(new WebSocketMessageHandler(socket, formatter));
        using Connection connection = new(this, from, rpc);
        rpc.AddLocalRpcTarget(ServerTarget, connection, null);
        rpc.StartListening();
        lock (_lock)
            _clients.Add(connection);
        using (_stop.Token.Register(rpc.Dispose))
            await rpc.Completion.ConfigureAwait(false);
    }

    /// <summary>The live views the server passes on to clients, by name.</summary>
    private readonly Dictionary<string, ScreenView> _views = [];

    /// <summary>The apps the server passes on to clients to inspect and record, by name.</summary>
    private readonly Dictionary<string, AppView> _apps = [];

    /// <summary>Closes the views no client has asked for updates for half a minute: their client went away.</summary>
    private async Task CloseForgottenViewsAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            List<ScreenView> forgotten;
            lock (_lock)
            {
                forgotten = [.. _views.Values.Where(view => DateTime.UtcNow - view.LastAsked > TimeSpan.FromSeconds(30))];
                foreach (ScreenView view in forgotten)
                    _views.Remove(view.Id);
            }
            foreach (ScreenView view in forgotten)
                await view.DisposeAsync().ConfigureAwait(false);
            List<AppView> unused;
            lock (_lock)
            {
                unused = [.. _apps.Values.Where(app => DateTime.UtcNow - app.LastUsed > TimeSpan.FromMinutes(5))];
                foreach (AppView app in unused)
                    _apps.Remove(app.Id);
            }
            foreach (AppView app in unused)
                await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The people connected now: by connection, who, from where and since when.</summary>
    private readonly Dictionary<object, (string User, string From, DateTimeOffset Since)> _connected = [];

    /// <summary>The server's name, whether it announces itself and whether guests may watch, from its configuration.</summary>
    private (string Name, bool Announce, bool Guests) Settings =>
        (
            _config.Name is { Length: > 0 } name ? name
            : _config.Local ? "This computer"
            : Environment.MachineName,
            _config.Announce ?? true,
            _config.Guests == true
        );

    // ---- The relay --------------------------------------------------------------------------------------------------

    private readonly Dictionary<string, (string Run, PreparedComputer Computer)> _live = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Computer, string User, DateTime Until)> _tickets = [];

    /// <summary>The moments of the runs' screen recordings clients ask for.</summary>
    private readonly RunRecordings _recordings = new();

    /// <summary>The hosts of a run's computers that are up now, by the computers' names.</summary>
    private IReadOnlyList<(string Name, PreparedComputer Host)> HostOf(string run)
    {
        lock (_lock)
        {
            var active = _live.Where(each => each.Value.Run == run).Select(each => (each.Key, each.Value.Computer)).ToList();
            if (active.Count > 0)
                return active;
        }
        return RetainedHosts(run);
    }

    /// <summary>Resolves a computer's live host: from an active run/held VM, or from a direct-host lab computer.</summary>
    private PreparedComputer? ResolveLiveHost(string computer)
    {
        lock (_lock)
        {
            if (_live.TryGetValue(computer, out (string Run, PreparedComputer Computer) live))
                return live.Computer;
            if (
                _config.Computers?.FirstOrDefault(each =>
                    each.DirectHost && string.Equals(each.Name, computer, StringComparison.OrdinalIgnoreCase)
                ) is
                { } direct
            )
            {
                return new PreparedComputer(
                    direct.Name,
                    ComputerSetup.DirectAddress(direct),
                    direct.HostKey ?? _config.HostKey ?? "",
                    direct.HostFingerprint ?? "",
                    PortOpen: true,
                    Problem: null,
                    Installed: true
                );
            }
            return null;
        }
    }

    /// <summary>Joins a client to a computer's host, byte for byte: their TLS runs inside, so nothing here can read it.</summary>
    private async Task RelayAsync(Stream client, string ticket, string from, CancellationToken handshake)
    {
        PreparedComputer? target;
        string user;
        lock (_lock)
        {
            if (!_tickets.Remove(ticket, out (string Computer, string User, DateTime Until) held) || held.Until < DateTime.UtcNow)
            {
                target = null;
                user = "";
            }
            else
            {
                target = ResolveLiveHost(held.Computer);
                user = held.User;
            }
        }
        if (target is null)
        {
            Log($"Refused a relay from {from}: no valid ticket");
            await HostProtocol.WriteLineAsync(client, "NO", handshake).ConfigureAwait(false);
            return;
        }
        int colon = target.Address.LastIndexOf(':');
        (string name, int port) =
            colon > 0
                ? (target.Address[..colon], int.Parse(target.Address[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture))
                : (target.Address, HostProtocol.DefaultPort);
        using TcpClient host = new() { NoDelay = true };
        await host.ConnectAsync(name, port, handshake).ConfigureAwait(false);
        await HostProtocol.WriteLineAsync(client, "OK", handshake).ConfigureAwait(false);
        Log($"{user} is relayed to {target.Target} from {from}");
        NetworkStream toHost = host.GetStream();
        using CancellationTokenSource ended = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        Task up = client.CopyToAsync(toHost, 64 * 1024, ended.Token);
        Task down = CopyFlushingAsync(toHost, client, ended.Token);
        await Task.WhenAny(up, down).ConfigureAwait(false);
        ended.Cancel();
        Log($"{user}'s relay to {target.Target} ended");
    }

    private static async Task CopyFlushingAsync(Stream from, Stream to, CancellationToken cancellation)
    {
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = await from.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            await to.FlushAsync(cancellation).ConfigureAwait(false);
        }
    }

    // ---- The queue --------------------------------------------------------------------------------------------------

    private (RunPlan Plan, RunOrder? Order) Plan(RunRequest request)
    {
        ServerConfig config;
        lock (_lock)
            config = _config;
        if (request.RerunFailed is { Length: > 0 } earlier)
        {
            (RunRequest? rerun, string? problem) = RerunOf(request, earlier);
            if (rerun is null)
                return (new RunPlan(request.Suite, request.Version ?? "", [], 0, [], "", problem), null);
            request = rerun;
        }
        return RunPlanner.Plan(request, _suites, _setups, config, ThisComputerAllowed, slot => SystemOf(slot, config));
    }

    /// <summary>
    /// The request with the filter of an earlier run's failed and not-run tests, that run's suite unless the request
    /// names one, and that run's computers unless it gives a setup; or why it cannot be made.
    /// </summary>
    private (RunRequest? Request, string? Problem) RerunOf(RunRequest request, string earlier)
    {
        ServerRun? found;
        lock (_lock)
            found = _runs.FirstOrDefault(each => each.Id == earlier);
        if (found is null || OrderOf(found) is not { } order)
            return (null, $"The server has no run {earlier}.");
        List<string> ids =
        [
            .. RunResults
                .Read(RunFolder(found.Id), order, found.State)
                .Where(test => test.Outcome is "Failed" or "NotRun")
                .Select(test => test.Id)
                .Distinct(),
        ];
        if (ids.Count == 0)
            return (null, $"Run {earlier} has no failed tests.");
        bool sameSuite = request.Suite.Length == 0 || string.Equals(request.Suite, order.Suite, StringComparison.OrdinalIgnoreCase);
        if (sameSuite && request.ReuseRunSettings)
            request = request with
            {
                TimeoutMinutes = order.TimeoutMinutes,
                Recordings = order.Recordings,
                Parameters = order.Parameters,
                Speed = order.Speed,
                AppWindows = order.AppWindows,
                Retries = order.Retries,
                TestTimeoutSeconds = order.TestTimeoutSeconds,
                FailFast = order.FailFast,
                Video = order.Video,
            };
        bool sameComputers = request.Setup is not { Length: > 0 } && request.Computers is null;
        return (
            request with
            {
                Suite = sameSuite ? order.Suite : request.Suite,
                Version = request.Version ?? (sameSuite ? order.Version : null),
                Filter = new TestFilter(ids),
                Computers = sameComputers ? order.Setup : request.Computers,
                RerunFailed = null,
            },
            null
        );
    }

    /// <summary>What a run was asked to run, once queued; null before.</summary>
    private RunOrder? OrderOf(ServerRun run)
    {
        string file = Path.Combine(RunFolder(run.Id), "order.json");
        return File.Exists(file)
            ? JsonSerializer.Deserialize(File.ReadAllText(file), ServerJson.Default.RunOrder)
                ?? throw new InvalidDataException("The run's order is empty.")
            : null;
    }

    /// <summary>The tests of a run with how each went; none when it has no order yet.</summary>
    private IReadOnlyList<RunTest> ReadRunTests(ServerRun run) =>
        OrderOf(run) is { } order ? RunResults.Read(RunFolder(run.Id), order, run.State) : [];

    /// <summary>Queues a run of a suite's tests, or refuses it saying why it cannot run.</summary>
    private ServerRun Queue(string user, RunRequest request)
    {
        (RunPlan plan, RunOrder? order) = Plan(request);
        if (order is null)
            throw new ArgumentException(plan.Problem);
        string id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        Directory.CreateDirectory(RunFolder(id));
        File.WriteAllText(Path.Combine(RunFolder(id), "order.json"), JsonSerializer.Serialize(order, ServerJson.Default.RunOrder));
        ServerRun run = new(
            id,
            order.Suite,
            plan.Setup,
            user,
            "Queued",
            DateTimeOffset.Now,
            Suite: order.Suite,
            Version: order.Version,
            Tests: order.Tests.Count,
            Computers: order.Computers,
            Parameters: order.Parameters,
            Speed: order.Speed,
            Via: request.Via,
            Video: VideoSettings.Parse(order.Video).ToString()
        );
        WriteSpeed(id, order.Speed);
        File.WriteAllText(VideoFile(id), VideoSettings.Parse(order.Video).ToString());
        lock (_lock)
        {
            _orders[id] = order;
            _runs.Add(run);
            File.WriteAllText(Path.Combine(RunFolder(id), "run-state.json"), JsonSerializer.Serialize(run, ServerJson.Default.ServerRun));
        }
        Changed(null, run);
        Log(
            $"{user}{(request.Via is { } via ? $" (through the {via})" : "")} queued {id}: {order.Tests.Count} tests of {order.Suite} {order.Version} on {plan.Setup} ({string.Join(", ", order.Computers)})"
                + (
                    order.Parameters is { Count: > 0 } values
                        ? $" with {string.Join(", ", values.Select(pair => $"{pair.Key}={pair.Value}"))}"
                        : ""
                )
        );
        _wake.Release();
        return run;
    }

    /// <summary>The file a run's program reads its speed from before each action (<see cref="Driver.SessionOptions.SpeedFile"/>).</summary>
    private string SpeedFile(string id) => Path.Combine(RunFolder(id), "speed.txt");

    private void WriteSpeed(string id, RunSpeed speed) => File.WriteAllText(SpeedFile(id), speed.ToString());

    private void Update(string id, Func<ServerRun, ServerRun> change)
    {
        ServerRun before;
        ServerRun after;
        lock (_lock)
        {
            int at = _runs.FindIndex(run => run.Id == id);
            if (at < 0)
                return;
            before = _runs[at];
            after = _runs[at] = change(before);
            File.WriteAllText(Path.Combine(RunFolder(id), "run-state.json"), JsonSerializer.Serialize(after, ServerJson.Default.ServerRun));
        }
        Changed(before, after);
    }

    /// <summary>
    /// Tells the clients connected that a run was queued or changed, and the devices of those who follow it that it ended.
    /// </summary>
    private void Changed(ServerRun? before, ServerRun after)
    {
        if (before == after)
            return;
        List<Connection> clients;
        lock (_lock)
            clients = [.. _clients];
        foreach (Connection client in clients)
            client.Tell(after);
        if (after.Finished && before?.Finished != true)
            _push.RunEnded(after, user => _config.Local || ServerUsers.RoleOf(_folder, user) is not null);
    }

    private async Task ScheduleAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(2), _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            ReleaseExpired();
            lock (_lock)
            {
                foreach (ServerRun run in _runs.Where(run => run.State == "Queued").OrderBy(run => run.Submitted).ToList())
                {
                    if (!_orders.TryGetValue(run.Id, out RunOrder? order))
                        continue;
                    List<string> physical = [.. order.Computers.Where(slot => !IsVmSlot(slot))];
                    Dictionary<string, int> vms = order
                        .Computers.Where(IsVmSlot)
                        .GroupBy(PoolOfSlot, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.Count());
                    if (
                        vms.Keys.FirstOrDefault(pool =>
                            _config.Vms?.Any(each => string.Equals(each.Name, pool, StringComparison.OrdinalIgnoreCase)) != true
                        ) is
                        { } missing
                    )
                    {
                        Update(
                            run.Id,
                            each =>
                                each with
                                {
                                    State = "Failed",
                                    Ended = DateTimeOffset.Now,
                                    Message = $"The configuration has no virtual machine pool \"{missing}\".",
                                }
                        );
                        continue;
                    }
                    if (
                        physical.Any(_reserved.ContainsKey)
                        || vms.Any(pool => _vmsRunning.GetValueOrDefault(pool.Key) + pool.Value > Pool(pool.Key).Max)
                    )
                        continue;
                    foreach (string computer in physical)
                        _reserved[computer] = run.Id;
                    foreach ((string pool, int count) in vms)
                        _vmsRunning[pool] = _vmsRunning.GetValueOrDefault(pool) + count;
                    CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    _cancels[run.Id] = cancel;
                    Update(run.Id, each => each with { State = "Preparing", Started = DateTimeOffset.Now });
                    _ = Task.Run(() => ExecuteAsync(run.Id, order, cancel));
                }
            }
        }
    }

    private readonly Dictionary<string, int> _vmsRunning = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a setup's computer is a machine of a pool: <c>pool:n</c>.</summary>
    /// <summary>Refuses to change a lab computer while a run has it.</summary>
    private void RefuseInRun(string computer, string done)
    {
        if (_reserved.TryGetValue(computer, out string? run))
            throw new InvalidOperationException($"{computer} is in the run {run}: it can be {done} once the run ends.");
    }

    /// <summary>Writes the lab computers into <c>server.json</c>, the rest of it as it was, and uses them from now.</summary>
    private void SaveComputers(List<LabComputer> computers)
    {
        string file = Path.Combine(_folder, "server.json");
        JsonObject json = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? [];
        JsonSerializerOptions options = Rpc.JsonOptions(ServerJson.Default, MachineJson.Default);
        options.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
        json["computers"] = JsonSerializer.SerializeToNode(computers, ServerJson.Info<List<LabComputer>>(options));
        File.WriteAllText(file, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        _config = _config with { Computers = computers };
    }

    private static bool IsVmSlot(string slot) => slot.LastIndexOf(':') > 0 && int.TryParse(slot[(slot.LastIndexOf(':') + 1)..], out _);

    private static string PoolOfSlot(string slot) => slot[..slot.LastIndexOf(':')];

    private VirtualMachines.VmPoolConfig Pool(string name) =>
        _config.Vms!.First(pool => string.Equals(pool.Name, name, StringComparison.OrdinalIgnoreCase));

    private async Task ExecuteAsync(string id, RunOrder order, CancellationTokenSource cancel)
    {
        string state;
        string? message = null;
        string folder = RunFolder(id);
        List<ComputerSetup> prepared = [];
        List<VirtualMachines.IVmLease> leased = [];
        List<string> names = [];
        LocalHost? local = null;
        InstalledLocalHost? installedLocal = null;
        List<PreparedComputer> ready = [];
        try
        {
            Update(id, each => each with { Message = $"Unpacking {order.Suite} v{order.Version}…" });
            (SuiteVersion _, TestManifest manifest, BundleManifest bundle, string _) = _suites.Get(order.Suite, order.Version);
            // Reuse a shared extracted cache per (suite, version) instead of re-extracting and leaking runs/<id>/files/.
            string files = _suites.Unpacked(order.Suite, order.Version);
            // Every computer gets the suite's own apps, from where the bundle was unpacked, and the server's others.
            List<AppDeployment> apps =
            [
                .. (bundle.Apps ?? []).Select(app => new AppDeployment(
                    app.Name,
                    Path.Combine(files, BundleApp.Folder, app.Name),
                    app.Executable,
                    app.Arguments ?? []
                )),
                .. order.Apps,
            ];

            // With a lab key, the hosts installed on the computers take part as they are, and the copied ones share it.
            string? labKey = _config.HostKey is { Length: > 0 } configured ? configured : null;
            string key = labKey ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            // Hosts run as administrator when a test needs it of one of its actors' computers.
            bool elevated = order.Tests.Any(test => (test.Actors ?? []).Any(actor => actor.Elevated));
            Dictionary<string, string> addresses = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> computerNames = new(StringComparer.OrdinalIgnoreCase);
            // Apps go in front on virtual machines, left to the tests, and stay in the background where people may be working.
            Dictionary<string, AppWindows> windows = new(StringComparer.OrdinalIgnoreCase);
            // The computers are started and prepared at once: each waits mostly on its own boot and copy.
            async Task<(string Computer, PreparedComputer Done)> PrepareSlotAsync(string slot)
            {
                if (slot == ServerSetup.This)
                {
                    if (OperatingSystem.IsWindows())
                    {
                        installedLocal = await InstalledLocalHost
                            .TryPrepareAsync(
                                labKey,
                                apps,
                                folder,
                                progress =>
                                {
                                    Update(id, each => each with { Message = progress });
                                    Log($"{id}: {progress}");
                                },
                                cancel.Token
                            )
                            .ConfigureAwait(false);
                        if (installedLocal is not null)
                            return (Environment.MachineName, installedLocal.Ready);
                    }
                    Update(id, each => each with { Message = "Starting temporary host on this computer…" });
                    Log($"{id}: starting a temporary host on this computer's desktop");
                    local = await LocalHost.StartAsync(_hostFolder, apps, key, folder, cancel.Token).ConfigureAwait(false);
                    return (Environment.MachineName, local.Ready);
                }
                ComputerSetup setup;
                string computer;
                if (IsVmSlot(slot))
                {
                    VirtualMachines.VmPoolConfig pool = Pool(PoolOfSlot(slot));
                    computer = $"{pool.Name}-{id[^6..]}-{slot[(slot.LastIndexOf(':') + 1)..]}";
                    Update(id, each => each with { Message = $"Starting VM {computer}…" });
                    Log($"{id}: starting {computer}");
                    VirtualMachines.IVmLease lease = await Provider(pool)
                        .StartAsync(computer, HostProtocol.DefaultPort, cancel.Token)
                        .ConfigureAwait(false);
                    lock (leased)
                        leased.Add(lease);
                    setup = await VirtualMachines
                        .VmProviders.WaitReadyAsync(lease, TimeSpan.FromMinutes(10), Path.Combine(folder, "results"), cancel.Token)
                        .ConfigureAwait(false);
                }
                else
                {
                    computer = slot;
                    LabComputer lab =
                        _config.Computers?.FirstOrDefault(each => string.Equals(each.Name, slot, StringComparison.OrdinalIgnoreCase))
                        ?? new LabComputer(slot);
                    if (lab.DirectHost)
                    {
                        Update(id, each => each with { Message = $"Connecting to {computer}…" });
                        Log($"{id}: preparing direct host {computer}");
                        PreparedComputer directDone = await ComputerSetup
                            .PrepareDirectHostAsync(
                                lab.Name,
                                ComputerSetup.DirectAddress(lab),
                                lab.HostKey ?? labKey,
                                lab.HostFingerprint,
                                apps,
                                null,
                                cancel.Token
                            )
                            .ConfigureAwait(false);
                        if (directDone.Problem is not null)
                            throw new InvalidOperationException($"{computer}: {directDone.Problem}");
                        Log($"{id}: {computer} takes part directly through its installed host (no SSH)");
                        return (computer, directDone);
                    }
                    setup = ComputerSetup.Of(lab);
                    lock (prepared)
                        prepared.Add(setup);
                }
                Update(id, each => each with { Message = $"Preparing {computer}…" });
                Log($"{id}: preparing {computer}");
                PreparedComputer done = await setup
                    .PrepareAsync(_hostFolder, apps, HostProtocol.DefaultPort, null, cancel.Token, key, elevated, labKey is not null)
                    .ConfigureAwait(false);
                if (done.Problem is not null)
                    throw new InvalidOperationException($"{computer}: {done.Problem}");
                Log(
                    done.Installed
                        ? $"{id}: {computer} takes part through its installed host"
                        : $"{id}: {computer} takes part through a host copied over SSH"
                );
                return (computer, done);
            }
            (string Computer, PreparedComputer Done)[] started = await Task.WhenAll(order.Computers.Select(PrepareSlotAsync))
                .ConfigureAwait(false);
            for (int i = 0; i < started.Length; i++)
            {
                string slot = order.Computers[i];
                (string computer, PreparedComputer done) = started[i];
                names.Add(computer);
                ready.Add(done);
                addresses[slot] = done.Address;
                windows[done.Address] = order.AppWindows ?? (IsVmSlot(slot) ? AppWindows.Front : AppWindows.Background);
                computerNames[done.Address] = computer;
                lock (_lock)
                    _live[computer] = (id, done);
            }
            File.WriteAllText(
                Path.Combine(folder, "computers.json"),
                JsonSerializer.Serialize(computerNames, ServerJson.Default.DictionaryStringString)
            );

            // The actors put on computers by the setup, by the addresses of their hosts.
            Dictionary<string, IReadOnlyList<string>> assigned = new(StringComparer.OrdinalIgnoreCase);
            foreach (ActorAssignment actor in order.Setup.Actors ?? [])
                assigned[actor.Actor] = [.. actor.Computers.Where(addresses.ContainsKey).Select(slot => addresses[slot])];
            List<string> given = [.. order.Computers.Select(slot => addresses[slot])];

            Update(id, each => each with { State = "Running", Message = null });
            Log($"{id}: running {order.Tests.Count} tests of {order.Suite} {order.Version}");
            string program = Path.Combine(files, bundle.Program);
            // A C# file is a file-based program: "dotnet run" builds and runs it.
            bool csharpFile = program.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && File.Exists(program);
            // Zip files made on Windows carry no execute permission.
            if (!OperatingSystem.IsWindows() && !csharpFile && File.Exists(program))
                File.SetUnixFileMode(program, File.GetUnixFileMode(program) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute);
            ProcessStartInfo start = new(
                csharpFile ? "dotnet"
                : File.Exists(program) ? program
                : bundle.Program
            );
            if (csharpFile)
            {
                start.ArgumentList.Add("run");
                start.ArgumentList.Add(program);
                start.ArgumentList.Add("--");
            }
            foreach (string argument in bundle.Arguments)
                start.ArgumentList.Add(argument);
            start.WorkingDirectory = files;
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            string runKey = key;
            if (installedLocal is not null)
            {
                if (ready.Count == 1)
                    runKey = installedLocal.Ready.Key;
            }
            else if (labKey is null && ready.Count > 0 && ready.All(each => each.Installed && !string.IsNullOrEmpty(each.Key)))
                runKey = ready[0].Key;
            start.Environment["UNISON_SUITE_RUN"] = "1";
            if (File.Exists(Path.Combine(files, Driver.PreparedSuite.FileName)))
                start.Environment["UNISON_PREPARED_SUITE"] = files;
            else
                start.Environment.Remove("UNISON_PREPARED_SUITE");
            start.Environment["UNISON_RESULTS"] = Path.Combine(folder, "results");
            start.Environment["UNISON_KEY"] = runKey;
            start.Environment.Remove(HostProtocol.LocalRunVariable);
            if (installedLocal is not null)
                start.Environment[HostProtocol.LocalRunVariable] = installedLocal.RunCredentials;
            start.Environment["UNISON_COMPUTERS"] = string.Join(",", given);
            start.Environment["UNISON_FINGERPRINTS"] = string.Join(";", ready.Select(each => $"{each.Address}={each.Fingerprint}"));
            start.Environment[ActorPlan.Variable] = ActorPlan.Format(assigned);
            start.Environment[Driver.SessionOptions.RecordingsVariable] = order.Recordings.ToString();
            start.Environment[Driver.SessionOptions.RetainedHostsVariable] = "";
            if (order.Video is not null)
                start.Environment[Driver.SessionOptions.VideoVariable] = VideoSettings.Parse(order.Video).ToString();
            start.Environment[Driver.SessionOptions.AppWindowsVariable] = Driver.SessionOptions.AppWindowsValue(windows);
            start.Environment[RunParameters.Variable] = JsonSerializer.Serialize(
                order.Parameters ?? new Dictionary<string, string>(),
                ServerJson.Default.IReadOnlyDictionaryStringString
            );
            // The speed it starts at, and the file it follows when the speed is changed while it runs.
            RunSpeed speed;
            lock (_lock)
                speed = _runs.FirstOrDefault(each => each.Id == id)?.Speed ?? order.Speed;
            start.Environment[Driver.SessionOptions.SpeedVariable] = speed.ToString();
            start.Environment[Driver.SessionOptions.VideoFileVariable] = VideoFile(id);
            start.Environment[Driver.SessionOptions.SpeedFileVariable] = SpeedFile(id);
            start.Environment["UNISON_FILTER"] = JsonSerializer.Serialize(
                new TestFilter([.. order.Tests.Select(test => test.Id)]),
                ServerJson.Default.TestFilter
            );
            if (order.Retries is { } retries)
                start.Environment["UNISON_RETRIES"] = retries.ToString(CultureInfo.InvariantCulture);
            if (order.TestTimeoutSeconds is { } testTimeout)
                start.Environment["UNISON_TEST_TIMEOUT"] = testTimeout.ToString(CultureInfo.InvariantCulture);
            if (order.FailFast)
                start.Environment["UNISON_FAIL_FAST"] = "1";

            // What the tests do, as they do it, for clients following the run.
            await using LiveCollector live = new(folder, id);
            start.Environment[LiveCollector.Variable] = live.Pipe;
            using StreamWriter output = new(Path.Combine(folder, "output.log"), false, new UTF8Encoding(false)) { AutoFlush = true };
            cancel.Token.ThrowIfCancellationRequested();
            using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{bundle.Program} did not start.");
            void Write(string? line)
            {
                if (line is null)
                    return;
                lock (output)
                    output.WriteLine(line);
            }
            process.OutputDataReceived += (_, e) => Write(e.Data);
            process.ErrorDataReceived += (_, e) => Write(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            limit.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, order.TimeoutMinutes)));
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill(true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                if (cancel.IsCancellationRequested)
                    throw;
                throw new TimeoutException($"It ran for more than {order.TimeoutMinutes} minutes.");
            }
            (int total, int failures) = Junit.Write(Path.Combine(folder, "results"), Path.Combine(folder, "junit.xml"));
            if (order.Kind == SuiteKinds.Program)
            {
                state = process.ExitCode == 0 && failures == 0 ? "Passed" : "Failed";
                message = $"{total} tests, {failures} failed, exit code {process.ExitCode}";
            }
            else
            {
                // A test chosen that did not run fails the run: what was asked was not checked.
                IReadOnlyList<RunTest> tests = RunResults.Read(folder, order, "Running");
                int failed = tests.Count(test => test.Outcome is "Failed");
                int notRun = tests.Count(test => test.Outcome is "NotRun" or "Pending" or "Running");
                state = failed == 0 && notRun == 0 && process.ExitCode == 0 ? "Passed" : "Failed";
                message = $"{tests.Count} tests, {failed} failed{(notRun > 0 ? $", {notRun} not run" : "")}, exit code {process.ExitCode}";
            }
        }
        catch (OperationCanceledException)
        {
            state = "Cancelled";
        }
#pragma warning disable CA1031 // Whatever stopped a run is that run's result; the server goes on.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            state = "Failed";
            message = exception.Message;
        }
        Connection[] viewers;
        lock (_lock)
        {
            foreach (string computer in names)
                _live.Remove(computer);
            viewers = [.. _clients];
        }
        foreach (var viewer in viewers)
            viewer.EndVideos(id);
        if (state != "Passed")
            RemoveIncompleteRecordings(folder);
        try
        {
            if (installedLocal is not null)
                await installedLocal.DisposeAsync().ConfigureAwait(false);
            if (local is not null)
                await local.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Log($"{id}: could not clean this computer's run: {exception.Message}");
        }
        // On cancellation, stop apps on the other computers as well.
        if (state == "Cancelled" || cancel.IsCancellationRequested)
        {
            foreach (PreparedComputer computer in ready.Where(each => each.Target != ServerSetup.This))
            {
                try
                {
                    await using Driver.AutomationSession cleanup = new();
                    Driver.Computer remote = await cleanup
                        .ConnectAsync(computer.Address, key: computer.Key, fingerprint: computer.Fingerprint)
                        .ConfigureAwait(false);
                    foreach (RunningApp runningApp in await remote.AppsAsync().ConfigureAwait(false))
                    {
                        Driver.AutomatedApp attached = await remote.AttachAsync(runningApp.Port).ConfigureAwait(false);
                        await attached.KillAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Best-effort cleanup of remote apps on cancel.
                }
            }
        }
        // A machine started for the run is thrown away, with whatever the run changed on it.
        foreach (VirtualMachines.IVmLease lease in leased)
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                Log($"{id}: could not stop {lease.Name}: {exception.Message}");
            }
        }
        foreach (ComputerSetup setup in prepared)
        {
            try
            {
                await setup.CleanAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                Log($"{id}: could not clean {setup.Target}: {exception.Message}");
            }
        }
        string finalState = state;
        string? finalMessage = message;
        Update(id, each => each with { State = finalState, Ended = DateTimeOffset.Now, Message = finalMessage });
        lock (_lock)
        {
            foreach (string computer in order.Computers.Where(slot => !IsVmSlot(slot)))
                _reserved.Remove(computer);
            foreach (
                IGrouping<string, string> pool in order.Computers.Where(IsVmSlot).GroupBy(PoolOfSlot, StringComparer.OrdinalIgnoreCase)
            )
                _vmsRunning[pool.Key] = Math.Max(0, _vmsRunning.GetValueOrDefault(pool.Key) - pool.Count());
            _cancels.Remove(id);
        }
        cancel.Dispose();
        Log($"{id}: {state}{(message is null ? "" : ": " + message)}");
        _wake.Release();
    }

    /// <summary>Stops listening and every run going on.</summary>
    /// <summary>A server's configuration, <c>server.json</c> in its folder.</summary>
    public static ServerConfig ReadConfig(string folder)
    {
        string file = Path.Combine(folder, "server.json");
        if (!File.Exists(file))
            throw new FileNotFoundException($"The server needs its configuration: {file}");
        return JsonSerializer.Deserialize(File.ReadAllText(file), ServerJson.Default.ServerConfig)
            ?? throw new InvalidDataException("The server's configuration is empty.");
    }

    /// <summary>Writes a server's configuration, <c>server.json</c> in its folder, atomically.</summary>
    public static void WriteConfig(string folder, ServerConfig config)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "server.json");
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(config, ServerJson.Default.ServerConfig));
        File.Move(temp, path, true);
    }

    /// <summary>Whether nothing is going on: no client connected, every run finished, no machine kept for anyone.</summary>
    public bool Idle
    {
        get
        {
            lock (_lock)
                return _clients.Count == 0 && _runs.All(run => run.Finished) && _held.Count == 0;
        }
    }

    public void Dispose()
    {
        // Clients on this computer no longer find it.
        try
        {
            string written = Path.Combine(_folder, "server.address");
            if (File.Exists(written) && File.ReadAllText(written).Contains(Fingerprint, StringComparison.Ordinal))
                File.Delete(written);
        }
        catch (IOException)
        {
            // Another server of the folder is writing it.
        }
        _stop.Cancel();
        Task[] pumps;
        Subscription[] unclaimed;
        lock (_lock)
        {
            pumps = [.. _previews.Values.Select(p => p.Pump), .. _reduced.Values.Select(p => p.Pump)];
            unclaimed = [.. _subscriptions.Values];
            _subscriptions.Clear();
        }
        foreach (var sub in unclaimed)
            sub.ReleaseConnection();
        try
        {
            Task.WaitAll(pumps, TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // Shutdown cancels active preview pumps.
        }
        _worker.Dispose();
        _watch.Dispose();
        _listener.Stop();
        List<string> held;
        lock (_lock)
            held = [.. _held.Keys];
        Task.WaitAll([.. held.Select(name => ReleaseAsync(name, "the server stopped"))], TimeSpan.FromSeconds(30));
        _recordings.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
        _push.Dispose();
        _certificate.Dispose();
    }

    /// <summary>One client's connection: nothing is served until it has signed in.</summary>
    private sealed partial class Connection(AutomationServer server, string from, JsonRpc rpc) : IAutomationServer, IDisposable
    {
        /// <summary>Tells the client a run changed, when the person may see runs; a connection going away is told nothing.</summary>
        public void Tell(ServerRun run)
        {
            try
            {
                _ = User;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
            _ = TellAsync(run);
        }

        private async Task TellAsync(ServerRun run)
        {
            try
            {
                await rpc.NotifyAsync(nameof(IServerEvents.RunChangedAsync), run).ConfigureAwait(false);
            }
            catch (Exception exception)
                when (exception is ConnectionLostException or ObjectDisposedException or IOException or WebSocketException)
            {
                // The client went; its connection ends on its own.
            }
        }

        public Task<PushSetup> PushSetupAsync(CancellationToken cancellation = default)
        {
            _ = User;
            return Task.FromResult(server._push.Setup);
        }

        public Task RegisterPushAsync(PushRegistration registration, CancellationToken cancellation = default)
        {
            string user = User;
            if (_user is null)
                throw new UnauthorizedAccessException("Sign in to be told about runs.");
            server._push.Register(user, registration);
            server.Log($"{user} registered {registration.Name} for notifications through {registration.Service}");
            return Task.CompletedTask;
        }

        public Task UnregisterPushAsync(string device, CancellationToken cancellation = default)
        {
            string user = User;
            server._push.Unregister(user, device);
            return Task.CompletedTask;
        }

        // A local server is reached only from its own computer, so its user is whoever runs it, as its admin.
        private string? _user = server._config.Local ? Environment.UserName : null;

        private readonly DateTimeOffset _since = DateTimeOffset.Now;

        /// <summary>
        /// The person signed in; "guest" for someone watching without signing in where the server lets guests in. A person
        /// removed since they signed in is no longer served.
        /// </summary>
        private string User =>
            _user is { } user
                ? server._config.Local || ServerUsers.RoleOf(server._folder, user) is not null
                    ? user
                    : throw new UnauthorizedAccessException("You are no longer a person of this server.")
                : server._config.Guests == true
                    ? "guest"
                    : throw new UnauthorizedAccessException("Sign in first.");

        /// <summary>What the person may do now: their role as it is at this call, so a change applies at once.</summary>
        private string Role =>
            server._config.Local ? Roles.Admin
            : _user is null ? (server._config.Guests == true ? Roles.Viewer : throw new UnauthorizedAccessException("Sign in first."))
            : ServerUsers.RoleOf(server._folder, _user)
                ?? throw new UnauthorizedAccessException("You are no longer a person of this server.");

        private void Require(string role)
        {
            if (!Roles.Covers(Role, role))
                throw new UnauthorizedAccessException($"Only a {role} or an admin may do that; {User} is a {Role}.");
        }

        /// <summary>The person signed in, who must be a tester or an admin.</summary>
        private string Tester
        {
            get
            {
                Require(Roles.Tester);
                return User;
            }
        }

        public Task<ProtocolRange> ProtocolAsync(CancellationToken cancellation = default) => Task.FromResult(ServerProtocol.Range);

        public async Task SignInAsync(string user, string password, CancellationToken cancellation = default)
        {
            string? known = await Task.Run(() => ServerUsers.Check(server._folder, user, password), cancellation).ConfigureAwait(false);
            if (known is null)
            {
                server.Log($"Refused sign-in of \"{user}\" from {from}");
                await Task.Delay(1000, cancellation).ConfigureAwait(false);
                throw new UnauthorizedAccessException("The name or password is wrong.");
            }
            _user = known;
            ServerUsers.Seen(server._folder, known);
            lock (server._lock)
                server._connected[this] = (known, from, _since);
            server.Log($"{known} signed in from {from}");
        }

        public async Task ChangePasswordAsync(string current, string next, CancellationToken cancellation = default)
        {
            string user = User;
            if (server._config.Local || _user is null)
                throw new InvalidOperationException("Only a person signed in to a shared server has a password here.");
            if (await Task.Run(() => ServerUsers.Check(server._folder, user, current), cancellation).ConfigureAwait(false) is null)
            {
                await Task.Delay(1000, cancellation).ConfigureAwait(false);
                throw new UnauthorizedAccessException("The password you have now is wrong.");
            }
            ServerUsers.Set(server._folder, user, next, Role);
            server.Log($"{user} changed their password");
        }

        /// <summary>The connection ended: the person is no longer connected through it, and its views close.</summary>
        public void Dispose()
        {
            List<ScreenView> views;
            lock (server._lock)
            {
                server._clients.Remove(this);
                server._connected.Remove(this);
                views = [.. server._views.Values.Where(view => view.Owner == _id)];
                foreach (ScreenView view in views)
                    server._views.Remove(view.Id);
            }
            EndVideos(null);
            foreach (ScreenView view in views)
                _ = view.DisposeAsync().AsTask();
            List<AppView> apps;
            lock (server._lock)
            {
                apps = [.. server._apps.Values.Where(app => app.Owner == _id)];
                foreach (AppView app in apps)
                    server._apps.Remove(app.Id);
            }
            foreach (AppView app in apps)
                _ = app.DisposeAsync().AsTask();
        }

        // ---- Live views passed on by the server ------------------------------------------------------------------

        private readonly string _id = Guid.NewGuid().ToString("N");

        private ScreenView View(string view)
        {
            lock (server._lock)
                return server._views.TryGetValue(view, out ScreenView? found) && found.Owner == _id
                    ? found
                    : throw new ArgumentException("No such view: it was closed, or not asked for updates for too long.");
        }

        public Task<string> DesktopOfferAsync(string view,CancellationToken cancellation=default)
        {
            _ = User;
            return View(view).Offer.WaitAsync(cancellation);
        }

        public Task AnswerDesktopAsync(string view,string answer,CancellationToken cancellation=default)
        {
            _ = User;
            return View(view).AnswerAsync(answer);
        }

        public async Task<string> OpenScreenAsync(string computer, ScreenRequest request, CancellationToken cancellation = default)
        {
            string user = User;
            PreparedComputer host = server.ResolveLiveHost(computer) ?? throw new ArgumentException($"{computer}'s host is not up.");
            string id = Guid.NewGuid().ToString("N");
            ScreenView view = await ScreenView.OpenAsync(id, _id, computer, host, request, cancellation).ConfigureAwait(false);
            lock (server._lock)
                server._views[id] = view;
            server.Log($"{user} watches {computer} through the server");
            return id;
        }

        public Task<IReadOnlyList<ScreenUpdate>> ScreenUpdatesAsync(string view, int waitMs, CancellationToken cancellation = default)
        {
            _ = User;
            return View(view).TakeAsync(waitMs, cancellation);
        }

        public Task ChangeScreenAsync(string view, ScreenRequest request, CancellationToken cancellation = default)
        {
            _ = User;
            return View(view).ChangeAsync(request);
        }

        public async Task ControlScreenAsync(string view, bool take, CancellationToken cancellation = default)
        {
            string user = Tester;
            ScreenView shown = View(view);
            await shown.ControlAsync(take, user).ConfigureAwait(false);
            server.Log($"{user} {(take ? "takes" : "gives back")} control of {shown.Computer}");
        }

        public Task SendScreenInputAsync(string view, IReadOnlyList<ScreenInput> inputs, CancellationToken cancellation = default)
        {
            _ = Tester;
            ScreenView shown = View(view);
            if (!shown.InControl)
                throw new InvalidOperationException("Take control of the computer first.");
            shown.Send(inputs);
            return Task.CompletedTask;
        }

        // ---- Apps of a computer ----------------------------------------------------------------------------------

        /// <summary>The host to reach a computer through; null for the server's own computer, reached directly.</summary>
        private PreparedComputer? HostOf(string computer)
        {
            if (server.ResolveLiveHost(computer) is { } live)
                return live;
            if (string.Equals(computer, Environment.MachineName, StringComparison.OrdinalIgnoreCase) && server.ThisComputerAllowed)
                return null;
            throw new ArgumentException($"{computer}'s host is not up: its apps can be reached during a run, or while someone has it.");
        }

        private AppView AppViewOf(string view)
        {
            lock (server._lock)
                return server._apps.TryGetValue(view, out AppView? found) && found.Owner == _id
                    ? found
                    : throw new ArgumentException("No such app view: it was closed, or not used for too long.");
        }

        public async Task<IReadOnlyList<RunningApp>> ComputerAppsAsync(string computer, CancellationToken cancellation = default)
        {
            _ = User;
            PreparedComputer? host = HostOf(computer);
            await using Driver.AutomationSession session = AppView.Session();
            Driver.Computer reached = await AppView.ReachAsync(session, host, cancellation).ConfigureAwait(false);
            return await reached.AppsAsync(null, cancellation).ConfigureAwait(false);
        }

        public async Task<RunningApp> LaunchAppAsync(string computer, AppLaunch launch, CancellationToken cancellation = default)
        {
            string user = Tester;
            PreparedComputer? host = HostOf(computer);
            await using Driver.AutomationSession session = AppView.Session();
            Driver.Computer reached = await AppView.ReachAsync(session, host, cancellation).ConfigureAwait(false);
            reached.AppWindows = launch.Front ? AppWindows.Front : AppWindows.Background;
            string executable = launch.Upload is null
                ? launch.App
                : await CopyAppAsync(reached, launch, cancellation).ConfigureAwait(false);
            Driver.AutomatedApp app = await reached
                .LaunchAsync(executable, new Driver.LaunchOptions { Arguments = launch.Arguments }, cancellation)
                .ConfigureAwait(false);
            RunningApp running = new(app.Info.App, app.ProcessId, app.Port, executable, true);
            await app.DetachAsync().ConfigureAwait(false);
            server.Log($"{user} started {running.App} on {computer} (process {running.ProcessId}, port {running.Port})");
            return running;
        }

        /// <summary>
        /// Copies a folder sent zipped to a computer, once for each content: under the server's folder on its own computer,
        /// under the host's folder for files on another. Where the app's executable is there.
        /// </summary>
        private async Task<string> CopyAppAsync(Driver.Computer computer, AppLaunch launch, CancellationToken cancellation)
        {
            string zip = await ArrivedAsync(launch.Upload!, launch.Sha256 ?? "", cancellation).ConfigureAwait(false);
            string relative = launch.App.Replace('\\', '/').TrimStart('/');
            if (relative.Split('/').Contains(".."))
                throw new ArgumentException("The app's executable is a path within the folder sent.");
            string name = $"{Path.GetFileNameWithoutExtension(relative)}-{launch.Sha256![..12].ToLowerInvariant()}";
            try
            {
                if (computer.IsThisComputer)
                {
                    string folder = Path.Combine(server._folder, "apps", name);
                    if (!Directory.Exists(folder))
                    {
                        string unpacking = folder + "-" + Guid.NewGuid().ToString("N");
                        ZipFile.ExtractToDirectory(zip, unpacking);
                        Directory.Move(unpacking, folder);
                    }
                    return Path.Combine(folder, relative);
                }
                string files = computer.Info!.Files.TrimEnd('\\');
                string executable = $@"{files}\apps\{name}\{relative.Replace('/', '\\')}";
                IReadOnlyList<HostFile> there = await computer
                    .FilesAsync(executable[..executable.LastIndexOf('\\')], Path.GetFileName(relative), cancellation)
                    .ConfigureAwait(false);
                if (there.Count == 0)
                {
                    using ZipArchive archive = ZipFile.OpenRead(zip);
                    foreach (ZipArchiveEntry entry in archive.Entries.Where(entry => entry.Name.Length > 0))
                    {
                        await using Stream content = entry.Open();
                        await computer
                            .WriteFileAsync($@"{files}\apps\{name}\{entry.FullName.Replace('/', '\\')}", content, cancellation)
                            .ConfigureAwait(false);
                    }
                }
                return executable;
            }
            finally
            {
                lock (server._lock)
                    server._uploads.Remove(launch.Upload!);
                File.Delete(zip);
            }
        }

        public async Task<string> OpenAppAsync(string computer, int port, CancellationToken cancellation = default)
        {
            string user = User;
            PreparedComputer? host = HostOf(computer);
            string id = Guid.NewGuid().ToString("N");
            AppView view = await AppView.OpenAsync(id, _id, computer, host, port, cancellation).ConfigureAwait(false);
            lock (server._lock)
                server._apps[id] = view;
            server.Log($"{user} inspects {view.App.Name} on {computer}");
            return id;
        }

        public Task<IReadOnlyList<ControlNode>> AppTreeAsync(
            string view,
            string? target,
            int depth,
            CancellationToken cancellation = default
        )
        {
            _ = User;
            return AppViewOf(view).App.Raw.TreeAsync(target, depth, cancellation);
        }

        public Task<ControlInfo> AppDescribeAsync(string view, string target, CancellationToken cancellation = default)
        {
            _ = User;
            return AppViewOf(view).App.Raw.DescribeAsync(target, 0, cancellation);
        }

        public Task<Picture> AppPictureAsync(string view, string? target, CancellationToken cancellation = default)
        {
            _ = User;
            return AppViewOf(view).App.Raw.PictureAsync(target, 480, 0, cancellation);
        }

        public Task<ControlInfo?> AppPickAsync(string view, int timeoutMs, CancellationToken cancellation = default)
        {
            _ = Tester;
            return AppViewOf(view).App.Raw.PickAsync(Math.Clamp(timeoutMs, 1000, 120_000), cancellation);
        }

        public async Task<string?> AppCallAsync(string view, string call, string parameters, CancellationToken cancellation = default)
        {
            string user = Tester;
            AppView app = AppViewOf(view);
            Dictionary<string, JsonElement> named;
            using (JsonDocument given = JsonDocument.Parse(parameters.Length == 0 ? "{}" : parameters))
                named =
                    given.RootElement.ValueKind == JsonValueKind.Object
                        ? given.RootElement.EnumerateObject().ToDictionary(each => each.Name, each => each.Value.Clone())
                        : throw new ArgumentException("The parameters are a JSON object of named values.");
            server.Log($"{user} calls {call} in {app.App.Name} on {app.Computer}");
            JsonElement answer = await app.App.CallJsonAsync(call, named, cancellation).ConfigureAwait(false);
            return answer.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : answer.GetRawText();
        }

        public async Task StartAppRecordingAsync(string view, CancellationToken cancellation = default)
        {
            string user = Tester;
            AppView app = AppViewOf(view);
            await app.StartRecordingAsync(cancellation).ConfigureAwait(false);
            server.Log($"{user} records in {app.App.Name} on {app.Computer}");
        }

        public Task<IReadOnlyList<string>> AppRecordedAsync(string view, int after, CancellationToken cancellation = default)
        {
            _ = User;
            return Task.FromResult(AppViewOf(view).RecordedAfter(after));
        }

        public Task<RecordedTestCode> StopAppRecordingAsync(string view, string name, CancellationToken cancellation = default)
        {
            _ = Tester;
            return AppViewOf(view).StopRecordingAsync(name, cancellation);
        }

        public async Task CloseAppAsync(string view, CancellationToken cancellation = default)
        {
            AppView app = AppViewOf(view);
            lock (server._lock)
                server._apps.Remove(view);
            await app.DisposeAsync().ConfigureAwait(false);
        }

        public async Task<string> ProcessStacksAsync(string computer, int processId, CancellationToken cancellation = default)
        {
            string user = Tester;
            PreparedComputer? host = HostOf(computer);
            await using Driver.AutomationSession session = AppView.Session();
            Driver.Computer reached = await AppView.ReachAsync(session, host, cancellation).ConfigureAwait(false);
            server.Log($"{user} reads the stacks of process {processId} on {computer}");
            return await reached.StacksAsync(processId, cancellation).ConfigureAwait(false);
        }

        public async Task<string> ProcessDumpAsync(string computer, int processId, CancellationToken cancellation = default)
        {
            string user = Tester;
            PreparedComputer? host = HostOf(computer);
            await using Driver.AutomationSession session = AppView.Session();
            Driver.Computer reached = await AppView.ReachAsync(session, host, cancellation).ConfigureAwait(false);
            string name = $"dump-{processId}-{DateTime.Now:yyyyMMdd-HHmmss}.dmp";
            string path = host is null ? Path.Combine(server._folder, "dumps", name) : Path.Combine("dumps", name);
            string? problem = await reached.DumpAsync(processId, path, cancellation).ConfigureAwait(false);
            if (problem is not null)
                throw new InvalidOperationException(problem);
            server.Log($"{user} dumped process {processId} on {computer}");
            return host is null ? path : $"{path} in the host's folder for files on {computer}";
        }

        public async Task CloseScreenAsync(string view, CancellationToken cancellation = default)
        {
            ScreenView shown = View(view);
            lock (server._lock)
                server._views.Remove(view);
            await shown.DisposeAsync().ConfigureAwait(false);
        }

        // ---- Setups and suites -------------------------------------------------------------------------------------

        public Task<IReadOnlyList<ServerSetup>> SetupsAsync(CancellationToken cancellation = default)
        {
            _ = User;
            IReadOnlyList<ServerSetup> saved = server._setups.List();
            lock (server._lock)
                return Task.FromResult<IReadOnlyList<ServerSetup>>([
                    .. saved.Select(setup =>
                        setup with
                        {
                            ReservedBy = setup
                                .Slots()
                                .Select(slot => server._reserved.GetValueOrDefault(slot))
                                .FirstOrDefault(run => run is not null),
                        }
                    ),
                ]);
        }

        public Task<ServerSetup> SaveSetupAsync(ServerSetup setup, CancellationToken cancellation = default)
        {
            string user = Tester;
            ServerSetup saved = server._setups.Save(setup with { Owner = user });
            server.Log($"{user} saved the setup {saved.Name}: {saved.Describe()}");
            return Task.FromResult(saved);
        }

        public Task DeleteSetupAsync(string name, CancellationToken cancellation = default)
        {
            string user = Tester;
            server._setups.Delete(name);
            server.Log($"{user} deleted the setup {name}");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ServerSuite>> SuitesAsync(CancellationToken cancellation = default)
        {
            _ = User;
            return Task.FromResult(server._suites.List());
        }

        public Task<IReadOnlyList<TestInfo>> TestsAsync(string suite, string? version = null, CancellationToken cancellation = default)
        {
            _ = User;
            return Task.FromResult(server._suites.Get(suite, version).Tests.Tests);
        }

        public async Task<ServerSuite> AddSuiteAsync(string upload, string sha256, CancellationToken cancellation = default)
        {
            (string suite, SuiteVersion _) = await KeepAsync(upload, sha256, cancellation).ConfigureAwait(false);
            return server._suites.List().First(each => string.Equals(each.Name, suite, StringComparison.OrdinalIgnoreCase));
        }

        public Task DeleteSuiteAsync(string suite, string? version = null, CancellationToken cancellation = default)
        {
            string user = Tester;
            server._suites.Delete(suite, version);
            server.Log($"{user} deleted {suite}{(version is null ? "" : " " + version)}");
            return Task.CompletedTask;
        }

        /// <summary>Checks an upload's hash and keeps it as a version of its suite.</summary>
        private async Task<(string Suite, SuiteVersion Version)> KeepAsync(string upload, string sha256, CancellationToken cancellation)
        {
            string user = Tester;
            string path = await ArrivedAsync(upload, sha256, cancellation).ConfigureAwait(false);
            (string suite, SuiteVersion version) = server._suites.Add(path, sha256, user);
            lock (server._lock)
                server._uploads.Remove(upload);
            server.Log($"{user} added {suite} {version.Version} ({version.Tests} tests)");
            return (suite, version);
        }

        // ---- Runs ---------------------------------------------------------------------------------------------------

        public Task<RunPlan> PlanAsync(RunRequest request, CancellationToken cancellation = default)
        {
            _ = User;
            return Task.FromResult(server.Plan(request).Plan);
        }

        public Task<ServerRun> StartRunAsync(RunRequest request, CancellationToken cancellation = default) =>
            Task.FromResult(server.Queue(Tester, request));

        public async Task<ServerRun> SubmitAsync(string upload, string sha256, RunRequest request, CancellationToken cancellation = default)
        {
            string user = Tester;
            (string suite, SuiteVersion version) = await KeepAsync(upload, sha256, cancellation).ConfigureAwait(false);
            return server.Queue(user, request with { Suite = suite, Version = version.Version });
        }

        public Task<IReadOnlyList<RunTest>> RunTestsAsync(string run, CancellationToken cancellation = default)
        {
            ServerRun found;
            lock (server._lock)
                found = server._runs.First(each => each.Id == run);
            return Task.FromResult(server.ReadRunTests(found));
        }

        public Task<string> BeginUploadAsync(long size, CancellationToken cancellation = default)
        {
            _ = Tester;
            string name = Guid.NewGuid().ToString("N");
            string path = Path.Combine(server._folder, "uploads", name + ".zip");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, []);
            lock (server._lock)
                server._uploads[name] = (path, size);
            return Task.FromResult(name);
        }

        public async Task UploadPartAsync(string upload, long offset, byte[] part, CancellationToken cancellation = default)
        {
            _ = Tester;
            (string path, long size) = Upload(upload);
            if (offset < 0 || offset + part.Length > size)
                throw new ArgumentException("That part is outside the bundle.");
            // Shared, because a virus scanner opens a new file as it is written and keeps it open between parts.
            await using FileStream file = new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            file.Position = offset;
            await file.WriteAsync(part, cancellation).ConfigureAwait(false);
        }

        /// <summary>An upload's file, once it is whole and its SHA-256 is the one given.</summary>
        private async Task<string> ArrivedAsync(string upload, string sha256, CancellationToken cancellation)
        {
            (string path, long size) = Upload(upload);
            byte[] hash;
            await using (FileStream file = File.OpenRead(path))
            {
                if (file.Length != size)
                    throw new InvalidDataException("The bundle arrived incomplete.");
                hash = await SHA256.HashDataAsync(file, cancellation).ConfigureAwait(false);
            }
            if (!string.Equals(Convert.ToHexString(hash), sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The bundle arrived damaged.");
            return path;
        }

        private (string Path, long Size) Upload(string upload)
        {
            lock (server._lock)
                return server._uploads.TryGetValue(upload, out (string, long) found)
                    ? found
                    : throw new ArgumentException("No such upload.");
        }

        public Task<IReadOnlyList<ServerRun>> RunsAsync(CancellationToken cancellation = default)
        {
            _ = User;
            lock (server._lock)
                return Task.FromResult<IReadOnlyList<ServerRun>>([.. server._runs.OrderByDescending(run => run.Submitted)]);
        }

        public Task<ServerRun> CancelAsync(string run, CancellationToken cancellation = default)
        {
            string user = Tester;
            lock (server._lock)
            {
                ServerRun found = server._runs.FirstOrDefault(each => each.Id == run) ?? throw new ArgumentException("No such run.");
                if (found.State == "Queued")
                    server.Update(
                        run,
                        each => each with { State = "Cancelled", Ended = DateTimeOffset.Now, Message = $"Cancelled by {user}" }
                    );
                else if (server._cancels.TryGetValue(run, out CancellationTokenSource? cancel))
                    cancel.Cancel();
                server.Log($"{user} cancelled {run}");
                return Task.FromResult(server._runs.First(each => each.Id == run));
            }
        }

        public Task<ServerRun> ArchiveRunAsync(string run, bool archived, CancellationToken cancellation = default)
        {
            string user = Tester;
            lock (server._lock)
            {
                ServerRun found = server._runs.FirstOrDefault(each => each.Id == run) ?? throw new ArgumentException("No such run.");
                if (!found.Finished)
                    throw new ArgumentException("Only finished runs can be archived.");
                server.Update(run, each => each with { Archived = archived });
                server.Log($"{user} {(archived ? "archived" : "restored")} {run}");
                return Task.FromResult(server._runs.First(each => each.Id == run));
            }
        }

        public Task DeleteRunAsync(string run, CancellationToken cancellation = default)
        {
            string user = Tester;
            string folder;
            lock (server._lock)
            {
                int at = server._runs.FindIndex(each => each.Id == run);
                if (at < 0)
                    throw new ArgumentException("No such run.");
                if (!server._runs[at].Finished)
                    throw new ArgumentException("Stop the run before deleting it.");
                server._runs.RemoveAt(at);
                server._orders.Remove(run);
                folder = server.RunFolder(run);
            }
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
            catch (IOException)
            {
                // Best-effort cleanup if a file handle is momentarily held.
            }
            server.Log($"{user} deleted {run}");
            return Task.CompletedTask;
        }

        public Task<ServerRun> SetSpeedAsync(string run, RunSpeed speed, CancellationToken cancellation = default)
        {
            string user = Tester;
            if (!Enum.IsDefined(typeof(RunSpeed), speed))
                throw new ArgumentException($"No such speed: {speed}.");
            lock (server._lock)
            {
                ServerRun found = server._runs.FirstOrDefault(each => each.Id == run) ?? throw new ArgumentException("No such run.");
                if (found.Finished)
                    throw new ArgumentException($"{run} has ended.");
                server.WriteSpeed(run, speed);
                server.Update(run, each => each with { Speed = speed });
                server.Log($"{user} set {run} to {speed} speed");
                return Task.FromResult(server._runs.First(each => each.Id == run));
            }
        }

        public Task<IReadOnlyList<LiveComputer>> LiveComputersAsync(CancellationToken cancellation = default)
        {
            _ = Tester;
            lock (server._lock)
            {
                List<LiveComputer> list =
                [
                    .. server._live.Select(each => new LiveComputer(
                        each.Key,
                        each.Value.Run,
                        each.Value.Computer.Key,
                        each.Value.Computer.Fingerprint
                    )),
                ];
                foreach (LabComputer direct in (server._config.Computers ?? []).Where(each => each.DirectHost))
                {
                    if (!server._live.ContainsKey(direct.Name))
                        list.Add(
                            new LiveComputer(direct.Name, "", direct.HostKey ?? server._config.HostKey ?? "", direct.HostFingerprint ?? "")
                        );
                }
                return Task.FromResult<IReadOnlyList<LiveComputer>>(list);
            }
        }

        public Task<string> OpenRelayAsync(string computer, CancellationToken cancellation = default)
        {
            string user = Tester;
            string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            lock (server._lock)
            {
                if (server.ResolveLiveHost(computer) is null)
                    throw new ArgumentException($"{computer} is not in a run now.");
                foreach (string old in server._tickets.Where(each => each.Value.Until < DateTime.UtcNow).Select(each => each.Key).ToList())
                    server._tickets.Remove(old);
                server._tickets[ticket] = (computer, user, DateTime.UtcNow.AddSeconds(15));
            }
            return Task.FromResult(ticket);
        }

        private string Folder(string run)
        {
            _ = User;
            lock (server._lock)
            {
                if (server._runs.All(each => each.Id != run))
                    throw new ArgumentException("No such run.");
            }
            return server.RunFolder(run);
        }

        public Task<IReadOnlyList<RunEvent>> RunEventsAsync(string run, int after, int most, CancellationToken cancellation = default) =>
            Task.FromResult(LiveCollector.Read(Folder(run), after, Math.Clamp(most, 1, 2000)));

        public Task<IReadOnlyList<HostFile>> RunFilesAsync(string run, CancellationToken cancellation = default)
        {
            string folder = Folder(run);
            string skip = Path.Combine(folder, "files") + Path.DirectorySeparatorChar;
            return Task.FromResult<IReadOnlyList<HostFile>>([
                .. new DirectoryInfo(folder)
                    .GetFiles("*", SearchOption.AllDirectories)
                    .Where(file => !file.FullName.StartsWith(skip, StringComparison.OrdinalIgnoreCase) && file.Name != "bundle.zip")
                    .Select(file => new HostFile(
                        Path.GetRelativePath(folder, file.FullName).Replace('\\', '/'),
                        file.Length,
                        file.LastWriteTimeUtc
                    )),
            ]);
        }

        public async Task<byte[]> ReadRunFileAsync(
            string run,
            string path,
            long offset,
            int count,
            CancellationToken cancellation = default
        )
        {
            string folder = Path.GetFullPath(Folder(run)) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(folder, path));
            if (!full.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("That file is not in the run.");
            await using FileStream file = new(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Position = Math.Min(offset, file.Length);
            byte[] part = new byte[Math.Clamp(count, 0, 4 * 1024 * 1024)];
            int read = await file.ReadAtLeastAsync(part, part.Length, false, cancellation).ConfigureAwait(false);
            return part[..read];
        }

        public Task<ScreenMoment> RecordingMomentAsync(
            string run,
            string recording,
            long shownTicks,
            long ticks,
            CancellationToken cancellation = default
        )
        {
            string folder = Folder(run);
            string entry = RecordingPath(folder, recording);
            return server._recordings.MomentAsync(entry, run, server.HostOf, shownTicks, ticks, cancellation, folder);
        }

        private bool IsAdmin => Role == Roles.Admin;

        private void RequireAdmin() => Require(Roles.Admin);

        public Task<ServerInfo> InfoAsync(CancellationToken cancellation = default)
        {
            string user = User;
            IReadOnlyList<ServerSetup> setups = server._setups.List();
            lock (server._lock)
                return Task.FromResult(
                    new ServerInfo(
                        server.Settings.Name,
                        typeof(AutomationServer).Assembly.GetName().Version?.ToString() ?? "",
                        server._config.Local,
                        user,
                        Role,
                        [.. setups.Select(each => each.Name)],
                        [
                            .. (server._config.Vms ?? []).Select(pool => new ServerPool(
                                pool.Name,
                                server.TemplateOs(pool),
                                pool.Max,
                                server._vmsRunning.GetValueOrDefault(pool.Name),
                                pool.RunsOnly,
                                pool.MemoryMb,
                                pool.Cpus,
                                pool.DiskGb
                            )),
                        ],
                        System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
                        [.. (server._config.Computers ?? []).Select(each => each.Name)],
                        [.. (server._config.Apps ?? []).Select(app => app.Name)],
                        server.ThisComputerAllowed,
                        Machine.MachineMonitor.System(),
                        Environment.ProcessorCount,
                        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024,
                        server._started,
                        Environment.MachineName
                    ) { ReducedVideo = server._worker.Capacity > 0 }
                );
        }

        public async Task<IReadOnlyList<PoolCheck>> CheckPoolsAsync(CancellationToken cancellation = default)
        {
            _ = User;
            IReadOnlyList<VirtualMachines.VmPoolConfig> pools;
            lock (server._lock)
                pools = server._config.Vms ?? [];
            List<PoolCheck> checks = [];
            foreach (VirtualMachines.VmPoolConfig pool in pools)
                checks.Add(new PoolCheck(pool.Name, pool.Provider, await VirtualMachines.VmProviders.ProblemAsync(pool, cancellation)));
            return checks;
        }

        public Task<IReadOnlyList<ServerComputer>> ComputersAsync(CancellationToken cancellation = default)
        {
            _ = User;
            lock (server._lock)
            {
                List<ServerComputer> computers = [];
                if (server.ThisComputerAllowed)
                {
                    string? using_ = server._reserved.GetValueOrDefault(ServerSetup.This);
                    computers.Add(
                        new ServerComputer(
                            Environment.MachineName,
                            "this",
                            using_ is null ? "available" : "in run",
                            using_,
                            Live: server._live.ContainsKey(Environment.MachineName)
                        )
                    );
                }
                HashSet<string> seenLabs = new(StringComparer.OrdinalIgnoreCase);
                foreach (LabComputer lab in server._config.Computers ?? [])
                {
                    if (!seenLabs.Add(lab.Name))
                        continue;
                    string? run = server._reserved.GetValueOrDefault(lab.Name);
                    computers.Add(
                        new ServerComputer(
                            lab.Name,
                            "lab",
                            run is null ? "available" : "in run",
                            run,
                            Live: server._live.ContainsKey(lab.Name) || lab.DirectHost
                        )
                    );
                }
                foreach ((string name, (string run, PreparedComputer _)) in server._live.Where(each => !server._held.ContainsKey(each.Key)))
                {
                    if (computers.All(each => !string.Equals(each.Name, name, StringComparison.OrdinalIgnoreCase)))
                        computers.Add(new ServerComputer(name, "vm", "in run", run, name[..Math.Max(0, name.IndexOf('-'))], Live: true));
                }
                foreach (Held held in server._held.Values)
                    computers.Add(
                        new ServerComputer(
                            held.Name,
                            "vm",
                            held.Keep ? "kept" : "in use",
                            held.Owner,
                            held.Pool,
                            held.Until,
                            held.Ready is not null
                        )
                    );
                return Task.FromResult<IReadOnlyList<ServerComputer>>(computers);
            }
        }

        public Task<ServerComputer> GetComputerAsync(
            string pool,
            bool keep,
            double hours,
            MachineSize? size,
            CancellationToken cancellation = default
        ) => server.GetComputerAsync(Tester, pool, keep, hours, size, cancellation);

        public async Task ReleaseComputerAsync(string computer, CancellationToken cancellation = default)
        {
            string user = Tester;
            lock (server._lock)
            {
                if (!server._held.TryGetValue(computer, out Held? held))
                    throw new ArgumentException($"{computer} is not a machine got by hand.");
                if (!string.Equals(held.Owner, user, StringComparison.OrdinalIgnoreCase) && !IsAdmin)
                    throw new UnauthorizedAccessException($"{computer} is {held.Owner}'s.");
            }
            await server.ReleaseAsync(computer, $"released by {user}").ConfigureAwait(false);
        }

        public Task<ServerComputer> ExtendComputerAsync(string computer, double hours, CancellationToken cancellation = default)
        {
            string user = Tester;
            lock (server._lock)
            {
                if (!server._held.TryGetValue(computer, out Held? held))
                    throw new ArgumentException($"{computer} is not a machine got by hand.");
                if (!string.Equals(held.Owner, user, StringComparison.OrdinalIgnoreCase) && !IsAdmin)
                    throw new UnauthorizedAccessException($"{computer} is {held.Owner}'s.");
                held.Until = DateTimeOffset.Now + Limit(held.Keep, hours);
                server.Log($"{user} keeps {computer} until {held.Until:yyyy-MM-dd HH:mm}");
                return Task.FromResult(
                    new ServerComputer(
                        held.Name,
                        "vm",
                        held.Keep ? "kept" : "in use",
                        held.Owner,
                        held.Pool,
                        held.Until,
                        held.Ready is not null
                    )
                );
            }
        }

        // ---- Lab computers ----------------------------------------------------------------------------------------

        public Task<IReadOnlyList<LabComputer>> LabComputersAsync(CancellationToken cancellation = default)
        {
            RequireAdmin();
            lock (server._lock)
                return Task.FromResult<IReadOnlyList<LabComputer>>([.. server._config.Computers ?? []]);
        }

        public Task SetLabComputerAsync(string? replacing, LabComputer computer, CancellationToken cancellation = default)
        {
            RequireAdmin();
            LabComputer cleaned = LabComputers.Clean(computer);
            lock (server._lock)
            {
                List<LabComputer> computers = [.. server._config.Computers ?? []];
                int at = replacing is { Length: > 0 }
                    ? computers.FindIndex(each => string.Equals(each.Name, replacing, StringComparison.OrdinalIgnoreCase))
                    : -1;
                if (replacing is { Length: > 0 } && at < 0)
                    throw new ArgumentException($"The server has no computer {replacing}.");
                if (at >= 0)
                {
                    server.RefuseInRun(computers[at].Name, "changed");
                    computers[at] = cleaned;
                }
                else
                    computers.Add(cleaned);
                LabComputers.Check(computers);
                server.SaveComputers(computers);
            }
            server.Log(
                replacing is { Length: > 0 }
                    ? $"{User} changed the computer {replacing}{(string.Equals(replacing, cleaned.Name, StringComparison.OrdinalIgnoreCase) ? "" : $", now {cleaned.Name}")}"
                    : $"{User} added the computer {cleaned.Name}"
            );
            return Task.CompletedTask;
        }

        public Task RemoveLabComputerAsync(string name, CancellationToken cancellation = default)
        {
            RequireAdmin();
            lock (server._lock)
            {
                List<LabComputer> computers = [.. server._config.Computers ?? []];
                LabComputer known =
                    computers.FirstOrDefault(each => string.Equals(each.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"The server has no computer {name}.");
                server.RefuseInRun(known.Name, "removed");
                computers.Remove(known);
                server.SaveComputers(computers);
            }
            server.Log($"{User} removed the computer {name}");
            return Task.CompletedTask;
        }

        public async Task<LabComputerCheck> CheckLabComputerAsync(LabComputer computer, CancellationToken cancellation = default)
        {
            RequireAdmin();
            LabComputer cleaned = LabComputers.Clean(computer);
            string? labKey = server._config.HostKey;
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(TimeSpan.FromSeconds(75));
            if (cleaned.DirectHost)
            {
                string address = ComputerSetup.DirectAddress(cleaned);
                LabComputerCheck directCheck = await ComputerSetup
                    .CheckDirectHostAsync(address, cleaned.HostKey ?? labKey, cleaned.HostFingerprint, limit.Token)
                    .ConfigureAwait(false);
                if (directCheck.Problem is null)
                    server.Log($"{User} checked direct host {cleaned.Name}: {directCheck.Computer}, {directCheck.Os}");
                return directCheck;
            }
            ComputerSetup setup = ComputerSetup.Of(cleaned);
            ComputerCheck check;
            try
            {
                check = await setup.CheckAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
                when (exception
                        is IOException
                            or JsonException
                            or KeyNotFoundException
                            or InvalidOperationException
                            or System.ComponentModel.Win32Exception
                            or OperationCanceledException
                )
            {
                cancellation.ThrowIfCancellationRequested();
                return new LabComputerCheck(
                    exception switch
                    {
                        OperationCanceledException => "SSH did not answer within a minute.",
                        System.ComponentModel.Win32Exception => "The server's computer has no SSH client (OpenSSH).",
                        IOException => "SSH did not get through: "
                            + System.Text.RegularExpressions.Regex.Replace(exception.Message, @"^ssh failed \(\d+\): (ssh: )?", ""),
                        _ => $"SSH got through, but the computer did not answer as Windows does: {exception.Message}",
                    }
                );
            }
            (bool open, bool? installed, string? refused) = await setup
                .HostAnswersAsync(labKey, cancellation: limit.Token)
                .ConfigureAwait(false);
            server.Log($"{User} checked the computer {cleaned.Name}: {check.Computer}, {check.Os}");
            return new LabComputerCheck(
                null,
                check.Computer,
                check.User,
                check.Os,
                check.SignedIn,
                check.Locked,
                check.FreeGb,
                open,
                installed,
                refused
            );
        }

        public async Task<byte[]> ScreenshotAsync(string computer, CancellationToken cancellation = default)
        {
            _ = User;
            PreparedComputer target = server.ResolveLiveHost(computer) ?? throw new ArgumentException($"{computer}'s host is not up.");
            await using Driver.AutomationSession session = new(
                new Driver.SessionOptions
                {
                    Recordings = ScreenRecordings.Never,
                    ScreenshotSteps = false,
                    ShowFrame = false,
                    PauseWhenControlled = false,
                    ObserveOnly = true,
                }
            );
            Driver.Computer host = await session
                .ConnectAsync(target.Address, target.Key, cancellation, target.Fingerprint)
                .ConfigureAwait(false);
            return await host.ScreenshotAsync(cancellation).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<MachineSample>> SamplesAsync(
            string? computer,
            long afterUtcTicks,
            int most,
            CancellationToken cancellation = default
        )
        {
            _ = User;
            if (computer is null || string.Equals(computer, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(server._watch.Own(afterUtcTicks, most));
            PreparedComputer? Host() => server.ResolveLiveHost(computer);
            if (Host() is null)
                throw new ArgumentException($"{computer}'s host is not up.");
            return Task.FromResult(server._watch.Of(computer, afterUtcTicks, most, Host));
        }

        public Task<IReadOnlyList<ServerUser>> UsersAsync(CancellationToken cancellation = default)
        {
            RequireAdmin();
            List<(string User, string From, DateTimeOffset Since)> connected;
            lock (server._lock)
                connected = [.. server._connected.Values];
            return Task.FromResult<IReadOnlyList<ServerUser>>([
                .. ServerUsers
                    .List(server._folder)
                    .Select(each => new ServerUser(
                        each.Name,
                        each.Role,
                        [
                            .. connected
                                .Where(one => string.Equals(one.User, each.Name, StringComparison.OrdinalIgnoreCase))
                                .Select(one => new UserConnection(one.From, one.Since)),
                        ],
                        each.LastSeen
                    )),
            ]);
        }

        public Task SetUserAsync(string name, string? password, string role, CancellationToken cancellation = default)
        {
            RequireAdmin();
            ServerUsers.Set(server._folder, name, password, role);
            server.Log($"{User} set {name.Trim()} as a {role}{(password is null ? "" : ", with a new password")}");
            return Task.CompletedTask;
        }

        public Task RemoveUserAsync(string name, CancellationToken cancellation = default)
        {
            RequireAdmin();
            ServerUsers.Remove(server._folder, name);
            server.Log($"{User} removed {name}");
            return Task.CompletedTask;
        }

        public Task<string> ConfigAsync(CancellationToken cancellation = default)
        {
            RequireAdmin();
            return Task.FromResult(File.ReadAllText(Path.Combine(server._folder, "server.json")));
        }

        public Task<string> ConfigSchemaAsync(CancellationToken cancellation = default)
        {
            RequireAdmin();
            return Task.FromResult(ConfigSchema.Json);
        }

        public Task SetConfigAsync(string json, CancellationToken cancellation = default)
        {
            RequireAdmin();
            JsonSerializerOptions strict = Rpc.JsonOptions(ServerJson.Default, MachineJson.Default);
            strict.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
            ServerConfig config;
            try
            {
                config =
                    JsonSerializer.Deserialize(json, ServerJson.Info<ServerConfig>(strict))
                    ?? throw new ArgumentException("The configuration is empty.");
            }
            catch (JsonException wrong)
            {
                throw new ArgumentException($"The configuration is not right: {wrong.Message}");
            }
            if (config.Local != server._config.Local)
                throw new ArgumentException("A server cannot change between local and shared while it runs.");
            if (config.Local && config.Guests == true)
                throw new ArgumentException("A local server serves only its own user: it has no guests.");
            _ = VideoWorker.AdapterId(config.VideoAdapter);
            if (config.VideoSessions is < 0 or > 8 || config.VideoIdleSeconds is < 0 or > 600)
                throw new ArgumentException("Choose 0–8 preview sessions and 0–600 idle seconds.");
            if (config.Port is < 0 or > 65535)
                throw new ArgumentException("A port is from 0 to 65535.");
            if (config.Listen is { Length: > 0 } listen && !IPAddress.TryParse(listen, out _))
                throw new ArgumentException($"\"{listen}\" is not an address.");
            List<string> pools = [.. (config.Vms ?? []).Select(pool => pool.Name)];
            if (pools.FirstOrDefault(name => string.IsNullOrWhiteSpace(name)) is not null)
                throw new ArgumentException("Give every pool a name.");
            if (pools.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(same => same.Count() > 1) is { } twice)
                throw new ArgumentException($"Two pools are named {twice.Key}.");
            LabComputers.Check(config.Computers ?? []);
            File.WriteAllText(Path.Combine(server._folder, "server.json"), json);
            bool guestsBefore = server._config.Guests == true;
            lock (server._lock)
                server._config = config;
            server.Log(
                config.Guests == true && !guestsBefore
                    ? $"{User} changed the configuration: guests may now watch without signing in"
                    : $"{User} changed the configuration"
            );
            return Task.CompletedTask;
        }
    }

    // ---- Machines got by hand ---------------------------------------------------------------------------------------

    /// <summary>A machine someone got by hand: its owner, how long they keep it, and its host once it is up.</summary>
    private sealed class Held(string name, string pool, string owner, bool keep, DateTimeOffset until, VirtualMachines.IVmLease lease)
    {
        public string Name { get; } = name;

        public string Pool { get; } = pool;

        public string Owner { get; } = owner;

        public bool Keep { get; } = keep;

        public DateTimeOffset Until { get; set; } = until;

        public VirtualMachines.IVmLease Lease { get; } = lease;

        public PreparedComputer? Ready { get; set; }
    }

    private readonly Dictionary<string, Held> _held = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, VirtualMachines.IVmProvider> _providers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One provider per pool and machine size, so that machines of a pool share what it prepares once, such as a saved
    /// desktop, which only fits machines of its size.
    /// </summary>
    private VirtualMachines.IVmProvider Provider(VirtualMachines.VmPoolConfig pool)
    {
        string key = $"{pool.Name}/{pool.MemoryMb}/{pool.Cpus}/{pool.DiskGb}";
        lock (_lock)
        {
            if (
                !_providers.TryGetValue(key, out VirtualMachines.IVmProvider? provider)
                || !_providerPools.TryGetValue(key, out VirtualMachines.VmPoolConfig? made)
                || made != pool
            )
            {
                provider = VirtualMachines.VmProviders.Create(pool, _folder);
                _providers[key] = provider;
                _providerPools[key] = pool;
            }
            return provider;
        }
    }

    private readonly Dictionary<string, VirtualMachines.VmPoolConfig> _providerPools = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The system of a computer of a setup, known before it is reached: the server's own, or a pool's template's; null
    /// for a lab computer, which says once reached.
    /// </summary>
    private string? SystemOf(string slot, ServerConfig config)
    {
        if (string.Equals(slot, ServerSetup.This, StringComparison.OrdinalIgnoreCase))
            return Machine.MachineMonitor.System();
        int colon = slot.LastIndexOf(':');
        if (colon <= 0)
            return null;
        VirtualMachines.VmPoolConfig? pool = config.Vms?.FirstOrDefault(each =>
            string.Equals(each.Name, slot[..colon], StringComparison.OrdinalIgnoreCase)
        );
        return pool is null ? null
            : TemplateOs(pool) is { Length: > 0 } os ? os
            : null;
    }

    /// <summary>
    /// A pool's machine of the size asked for, within what the server's computer has: processors up to its own, memory up
    /// to three quarters of it, a disk from 16 GB to 2 TB.
    /// </summary>
    private static VirtualMachines.VmPoolConfig Sized(VirtualMachines.VmPoolConfig pool, MachineSize size)
    {
        long memoryMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024;
        if (size.Cpus < 1 || size.Cpus > Environment.ProcessorCount)
            throw new ArgumentException($"A machine has from 1 to {Environment.ProcessorCount} processors here.");
        if (size.MemoryMb < 1024 || size.MemoryMb > memoryMb * 3 / 4)
            throw new ArgumentException($"A machine has from 1 GB to {memoryMb * 3 / 4 / 1024} GB of memory here.");
        if (size.DiskGb is < 16 or > 2048)
            throw new ArgumentException("A machine's disk is from 16 GB to 2 TB.");
        return pool with { MemoryMb = size.MemoryMb, Cpus = size.Cpus, DiskGb = size.DiskGb ?? pool.DiskGb };
    }

    /// <summary>Grows a machine's system partition into the disk it was given, when the disk is larger than its template's.</summary>
    private const string GrowSystemPartition = """
        Update-HostStorageCache
        $partition = Get-Partition -DriveLetter C
        $most = (Get-PartitionSupportedSize -DriveLetter C).SizeMax
        if ($most -gt $partition.Size + 1MB) { Resize-Partition -DriveLetter C -Size $most }
        """;

    private string TemplateOs(VirtualMachines.VmPoolConfig pool)
    {
        try
        {
            return VirtualMachines.VmTemplate.Load(Path.GetFullPath(pool.Template)).Os;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>How long a machine got by hand is kept: up to a day in use, up to a month kept.</summary>
    private static TimeSpan Limit(bool keep, double hours) =>
        TimeSpan.FromHours(Math.Clamp(hours <= 0 ? (keep ? 24 : 2) : hours, 0.25, keep ? 24 * 31 : 24));

    private async Task<ServerComputer> GetComputerAsync(
        string user,
        string poolName,
        bool keep,
        double hours,
        MachineSize? size,
        CancellationToken cancellation
    )
    {
        VirtualMachines.VmPoolConfig pool;
        string name;
        lock (_lock)
        {
            pool =
                _config.Vms?.FirstOrDefault(each => string.Equals(each.Name, poolName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"There is no virtual machine pool \"{poolName}\".");
            if (size is not null)
                pool = Sized(pool, size);
            if (pool.RunsOnly)
                throw new InvalidOperationException($"Only runs may use the pool \"{pool.Name}\".");
            if (_vmsRunning.GetValueOrDefault(pool.Name) >= pool.Max)
                throw new InvalidOperationException($"All {pool.Max} machines of \"{pool.Name}\" are in use; try again later.");
            _vmsRunning[pool.Name] = _vmsRunning.GetValueOrDefault(pool.Name) + 1;
            name = $"{pool.Name}-{user}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant()}";
        }
        Log($"{user} gets {name}{(keep ? " to keep" : "")}");
        VirtualMachines.IVmLease? lease = null;
        try
        {
            lease = await Provider(pool).StartAsync(name, HostProtocol.DefaultPort, cancellation).ConfigureAwait(false);
            Held held = new(name, pool.Name, user, keep, DateTimeOffset.Now + Limit(keep, hours), lease);
            lock (_lock)
                _held[name] = held;
            ComputerSetup setup = await VirtualMachines
                .VmProviders.WaitReadyAsync(lease, TimeSpan.FromMinutes(10), null, cancellation)
                .ConfigureAwait(false);
            if (pool.DiskGb is not null)
                await setup.RunAsync(GrowSystemPartition, cancellation).ConfigureAwait(false);
            PreparedComputer ready = await setup
                .PrepareAsync(
                    _hostFolder,
                    _config.Apps ?? [],
                    HostProtocol.DefaultPort,
                    null,
                    cancellation,
                    Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
                )
                .ConfigureAwait(false);
            if (ready.Problem is not null)
                throw new InvalidOperationException($"{name}: {ready.Problem}");
            lock (_lock)
            {
                held.Ready = ready;
                _live[name] = ($"by hand: {user}", ready);
            }
            Log($"{name} is ready for {user}");
            return new ServerComputer(name, "vm", keep ? "kept" : "in use", user, pool.Name, held.Until, true);
        }
        catch
        {
            if (lease is not null)
                await ReleaseAsync(name, "it did not start").ConfigureAwait(false);
            else
            {
                lock (_lock)
                    _vmsRunning[pool.Name] = Math.Max(0, _vmsRunning.GetValueOrDefault(pool.Name) - 1);
            }
            throw;
        }
    }

    /// <summary>Throws away a machine got by hand.</summary>
    private async Task ReleaseAsync(string name, string why)
    {
        Held? held;
        lock (_lock)
        {
            if (!_held.Remove(name, out held))
                return;
            _live.Remove(name);
            _vmsRunning[held.Pool] = Math.Max(0, _vmsRunning.GetValueOrDefault(held.Pool) - 1);
        }
        try
        {
            await held.Lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            Log($"could not stop {name}: {exception.Message}");
        }
        Log($"{name} thrown away: {why}");
        _wake.Release();
    }

    /// <summary>Throws away machines got by hand whose time is up.</summary>
    private void ReleaseExpired()
    {
        List<string> expired;
        lock (_lock)
            expired = [.. _held.Values.Where(each => each.Until < DateTimeOffset.Now).Select(each => each.Name)];
        foreach (string name in expired)
            _ = Task.Run(() => ReleaseAsync(name, "its time was up"));
    }
}

/// <summary>A run's results as JUnit XML, the format pipelines read.</summary>
public static class Junit
{
    /// <summary>Writes the tests of every <c>results.json</c> under a folder; how many ran and how many failed.</summary>
    public static (int Tests, int Failures) Write(string results, string path)
    {
        List<XElement> suites = [];
        int total = 0;
        int failures = 0;
        int errors = 0;
        int skippedTotal = 0;
        if (Directory.Exists(results))
        {
            foreach (string file in Directory.GetFiles(results, "results.json", SearchOption.AllDirectories))
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
                JsonElement root = document.RootElement;
                string title = root.TryGetProperty("title", out JsonElement named) ? named.GetString() ?? "Automation" : "Automation";
                List<XElement> cases = [];
                int failed = 0;
                int notRun = 0;
                int skipped = 0;
                double seconds = 0;
                foreach (JsonElement test in LastAttempts(root.GetProperty("tests")))
                {
                    string outcome = test.GetProperty("outcome").GetString() ?? "";
                    double took = test.GetProperty("durationMs").GetDouble() / 1000;
                    seconds += took;
                    string? error =
                        test.TryGetProperty("error", out JsonElement why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null;
                    XElement each = new(
                        "testcase",
                        new XAttribute("classname", title),
                        new XAttribute("name", test.GetProperty("name").GetString() ?? ""),
                        new XAttribute("time", took.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))
                    );
                    if (outcome == "Failed")
                    {
                        failed++;
                        each.Add(new XElement("failure", new XAttribute("message", error ?? "It failed."), error ?? ""));
                    }
                    else if (outcome == "Skipped")
                    {
                        skipped++;
                        each.Add(new XElement("skipped", new XAttribute("message", error ?? "")));
                    }
                    else if (outcome == "NotRun")
                    {
                        notRun++;
                        string reason = error ?? "It could not run.";
                        each.Add(
                            new XElement("error", new XAttribute("message", "Not run: " + reason), new XAttribute("type", "NotRun"), reason)
                        );
                    }
                    if (test.TryGetProperty("intervened", out JsonElement intervened) && intervened.ValueKind == JsonValueKind.True)
                        each.Add(new XElement("system-out", "A person took control during this test: its timing may not hold."));
                    if (test.TryGetProperty("attempt", out JsonElement number) && number.TryGetInt32(out int attempts) && attempts > 1)
                    {
                        if (outcome == "Passed")
                            each.Add(new XElement("system-out", $"Passed on attempt {attempts}."));
                        else if (outcome == "Failed")
                            each.Add(new XElement("system-out", $"Failed after {attempts} attempts."));
                    }
                    cases.Add(each);
                }
                total += cases.Count;
                failures += failed;
                errors += notRun;
                skippedTotal += skipped;
                suites.Add(
                    new XElement(
                        "testsuite",
                        new XAttribute("name", title),
                        new XAttribute("tests", cases.Count),
                        new XAttribute("failures", failed),
                        new XAttribute("errors", notRun),
                        new XAttribute("skipped", skipped),
                        new XAttribute("time", seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
                        cases
                    )
                );
            }
        }
        new XDocument(
            new XElement(
                "testsuites",
                new XAttribute("tests", total),
                new XAttribute("failures", failures),
                new XAttribute("errors", errors),
                new XAttribute("skipped", skippedTotal),
                suites
            )
        ).Save(path);
        return (total, failures);
    }

    /// <summary>The tests of a report, a test that ran more than once only by its last attempt, in order of first appearance.</summary>
    private static List<JsonElement> LastAttempts(JsonElement tests)
    {
        List<JsonElement> kept = [];
        Dictionary<string, int> places = [];
        foreach (JsonElement test in tests.EnumerateArray())
        {
            string key =
                test.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String
                    ? id.GetString() ?? ""
                    : test.GetProperty("name").GetString() ?? "";
            if (places.TryGetValue(key, out int place))
                kept[place] = test;
            else
            {
                places[key] = kept.Count;
                kept.Add(test);
            }
        }
        return kept;
    }
}
