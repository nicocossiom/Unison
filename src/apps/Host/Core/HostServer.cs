using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Host;

/// <summary>
/// The host on the network: a TCP port where each connection begins with <see cref="HostProtocol"/>'s handshake and is
/// then either the host's service (JSON-RPC) or a relay to an app's endpoint on this computer's loopback address; and an
/// announcement of the host on the local network every few seconds.
/// </summary>
internal sealed class HostServer : IDisposable
{
    private readonly IDesktop? _desktop;
    private readonly HostSettings _settings;
    private readonly HostService _service;
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate = HostCertificate.Create();
    private readonly string _fingerprint;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Tracked, (HostConnection Connection, Action Disconnect, string RemoteIp)> _open = new();
    private readonly ConcurrentDictionary<string, byte> _approvedIps = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _approvalLock = new(1, 1);
    private readonly object _runLock = new();
    private volatile HostRun? _run;
    private int _drivers;

    /// <summary>How long a connection has to get through its handshake: a driver that is slower, or sends nothing, is dropped.</summary>
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The SHA-256 fingerprint of this host's TLS certificate.</summary>
    public string Fingerprint => _fingerprint;

    /// <summary>
    /// Called when <see cref="HostSettings.RequireApproval"/> is enabled and a remote computer connects for the first time
    /// in this session. Arguments: remote IP/endpoint and connection kind (e.g. "RPC", "SCREEN").
    /// </summary>
    public Func<string, string, Task<bool>>? ApproveConnection { get; set; }

    /// <summary>Starts listening; throws <see cref="SocketException"/> when another program has the port.</summary>
    public HostServer(HostSettings settings, IDesktop? desktop)
    {
        _settings = settings;
        _desktop = desktop;
        _service = new HostService(settings, desktop, reserved: () => _run is not null);
        _fingerprint = HostProtocol.Fingerprint(_certificate.RawData);
        Directory.CreateDirectory(Path.GetDirectoryName(HostProtocol.FingerprintFile(settings.Port))!);
        _listener = new TcpListener(IPAddress.Any, settings.Port);
        _listener.Start();
        File.WriteAllText(HostProtocol.FingerprintFile(settings.Port), _fingerprint);
        HostProtocol.RemoveStaleFingerprints();
        _ = Task.Run(AcceptAsync);
        _ = Task.Run(AnnounceAsync);
    }

    /// <summary>The drivers, viewers and relays connected now, the oldest first.</summary>
    public IReadOnlyList<HostConnection> Connections => [.. _open.Values.Select(each => each.Connection).OrderBy(each => each.Since)];

    private int _connectionVersion;
    public int ConnectionVersion => Volatile.Read(ref _connectionVersion);
    public bool HasConnections => !_open.IsEmpty;

    /// <summary>Disconnects a single active connection and clears session approval for its remote IP.</summary>
    public void Disconnect(HostConnection connection)
    {
        foreach (KeyValuePair<Tracked, (HostConnection Connection, Action Disconnect, string RemoteIp)> entry in _open.ToArray())
        {
            if (entry.Value.Connection != connection)
                continue;
            _approvedIps.TryRemove(entry.Value.RemoteIp, out _);
            HostLog.Write($"Disconnecting {entry.Value.Connection.Kind} from {entry.Value.Connection.From}");
            CloseSafely(entry.Value.Disconnect);
        }
    }

    /// <summary>Disconnects every active connection and clears all session approvals.</summary>
    public void DisconnectAll()
    {
        _approvedIps.Clear();
        KeyValuePair<Tracked, (HostConnection Connection, Action Disconnect, string RemoteIp)>[] snapshot = _open.ToArray();
        if (snapshot.Length > 0)
            HostLog.Write($"Disconnecting all {snapshot.Length} active connection(s)");
        foreach (KeyValuePair<Tracked, (HostConnection Connection, Action Disconnect, string RemoteIp)> entry in snapshot)
            CloseSafely(entry.Value.Disconnect);
    }

    private static void CloseSafely(Action disconnect)
    {
        try
        {
            disconnect();
        }
        catch (Exception exception) when (exception is ObjectDisposedException or IOException or SocketException)
        {
            // Already closed.
        }
    }

    /// <summary>Lists a connection until it is disposed.</summary>
    private Tracked Track(string kind, string from, Action disconnect, string remoteIp)
    {
        Tracked tracked = new(this);
        _open[tracked] = (new HostConnection(kind, from, DateTime.Now), disconnect, remoteIp);
        Interlocked.Increment(ref _connectionVersion);
        return tracked;
    }

    private sealed class Tracked(HostServer server) : IDisposable
    {
        public void Dispose()
        {
            if (server._open.TryRemove(this, out _))
                Interlocked.Increment(ref server._connectionVersion);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        DisconnectAll();
        _listener.Stop();
        if (_run is { } run)
            ReleaseRun(run);
        _service.Dispose();
        if (_desktop is IVideoPlatform video)
            video.ReleaseIdleVideo();
        _approvalLock.Dispose();
        try
        {
            File.Delete(HostProtocol.FingerprintFile(_settings.Port));
        }
        catch (IOException)
        {
            // Replaced by the next host on the port.
        }
        _certificate.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException or InvalidOperationException)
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
                TcpKeepAlive.Enable(client.Client);
                using SslStream stream = new(client.GetStream(), leaveInnerStreamOpen: false);
                string challenge = HostProtocol.Challenge();
                string[] request;
                using (CancellationTokenSource handshake = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    handshake.CancelAfter(HandshakeTimeout);
                    // The TLS stream of .NET Framework ignores tokens: closing the connection ends what it waits for, so that a
                    // client that sends nothing, before or after the TLS handshake, does not hold the host's resources.
                    using (handshake.Token.Register(client.Close))
                    {
                        await stream.AuthenticateAsServerAsync(_certificate, false, SslProtocols.Tls12, false).ConfigureAwait(false);
                        await HostProtocol
                            .WriteLineAsync(stream, $"{HostProtocol.Greeting} {HostProtocol.Range.Current} {challenge}", handshake.Token)
                            .ConfigureAwait(false);
                        request = (await HostProtocol.ReadLineAsync(stream, handshake.Token).ConfigureAwait(false)).Split(' ');
                    }
                }
                bool local = client.Client.RemoteEndPoint is IPEndPoint { Address: var address } && IPAddress.IsLoopback(address);
                string remoteIp = client.Client.RemoteEndPoint is IPEndPoint remoteEndpoint ? remoteEndpoint.Address.ToString() : from;
                string proof = request[request.Length - 1];
                HostRun? run = _run;
                bool forRun =
                    local
                    && request[0] != HostProtocol.LocalRunOwner
                    && run is { Configured: true }
                    && HostProtocol.Same(proof, HostProtocol.Proof(run.Token, challenge, _fingerprint));
                string? key = forRun ? run!.Token : _settings.Key;
                string? refusal =
                    request.Length < 2 ? "a line the host does not know"
                    : proof == "-"
                        ? (
                            !local ? "this host takes drivers of other computers with its key only"
                            : string.IsNullOrEmpty(_settings.Key) ? null
                            : $"this host has a key, which drivers of this computer give too (UNISON_KEY, or \"key\" in {_settings.File})"
                        )
                    : string.IsNullOrEmpty(key) ? "this host has no key"
                    : !forRun && !HostProtocol.Same(proof, HostProtocol.Proof(key, challenge, _fingerprint)) ? "the key is not this host's"
                    : null;
                // While paused, drivers and viewers already connected go on, with the relays to their apps; nobody new.
                if (_desktop is null && request[0] is "CONTROL" or "SCREEN")
                    refusal ??= "desktop services unavailable on this Host";
                bool followOn = request[0] is "RELAY" or "RECORDING";
                refusal ??= HostState.Paused && !followOn ? "this host is paused" : null;
                if (refusal is null && _settings.RequireApproval && !local && !_approvedIps.ContainsKey(remoteIp))
                {
                    // Approval is asked in the notification area: a host without one (--console) cannot ask, so it takes
                    // nobody else's computer rather than everybody's. A relay follows a driver's connection, approved already.
                    if (followOn)
                        refusal = "the person at this computer has not approved this computer";
                    else if (ApproveConnection is not { } approve)
                        refusal =
                            "this host needs the person at its computer to approve connections, which a host started with --console cannot ask";
                    else if (!await RequestApprovalAsync(remoteIp, request[0], approve).ConfigureAwait(false))
                        refusal = "the person at this computer did not approve the connection";
                }
                // The host's minimum protocol follows its proof.
                string ok =
                    "OK " + (proof == "-" ? "-" : HostProtocol.HostProof(key, challenge, _fingerprint)) + $" {HostProtocol.Range.Minimum}";
                // A line to the driver, which takes it within the handshake's time as well.
                async Task SayAsync(string line)
                {
                    using CancellationTokenSource reply = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    reply.CancelAfter(HandshakeTimeout);
                    using (reply.Token.Register(client.Close))
                        await HostProtocol.WriteLineAsync(stream, line, reply.Token).ConfigureAwait(false);
                }
                if (refusal is not null)
                {
                    HostLog.Write($"Refused {from}: {refusal}");
                    await SayAsync("NO " + refusal).ConfigureAwait(false);
                    return;
                }
                using CancellationTokenRegistration runConnection = forRun ? run!.RegisterConnection(client.Close) : default;
                switch (request[0])
                {
                    case "RECORDING" when request.Length == 3 && (forRun ? run!.Service : _service).TryStream(request[1], out var queue):
                        await SayAsync(ok).ConfigureAwait(false);
                        using (Track("Recording", from, client.Close, remoteIp))
                            await queue!.SendAsync(stream, _stop.Token).ConfigureAwait(false);
                        break;
                    case "RPC":
                        if (!forRun)
                            lock (_runLock)
                                _drivers++;
                        try
                        {
                            await SayAsync(ok).ConfigureAwait(false);
                            HostLog.Write($"Driver connected from {from}");
                            using (Track("Driver", from, client.Close, remoteIp))
                            {
                                // Run credentials share the process registry, but a viewer leaves
                                // independently of the driver and must release its own sender.
                                using var connection = (forRun ? run!.Service : _service).ForConnection();
                                await ServeRpcAsync(stream, connection).ConfigureAwait(false);
                            }
                            HostLog.Write($"Driver left: {from}");
                        }
                        finally
                        {
                            if (!forRun)
                                lock (_runLock)
                                    _drivers--;
                        }
                        break;
                    case HostProtocol.LocalRunOwner when local && request.Length == 3 && Guid.TryParseExact(request[1], "N", out _):
                        await ServeLocalRunAsync(request[1], stream, ok, SayAsync, from, client.Close, remoteIp).ConfigureAwait(false);
                        break;
                    case "SCREEN":
                        await SayAsync(ok).ConfigureAwait(false);
                        HostLog.Write($"Screen viewer connected from {from}");
                        using (Track("Viewer", from, client.Close, remoteIp))
                            await _desktop!.WatchAsync(stream, _stop.Token).ConfigureAwait(false);
                        HostLog.Write($"Screen viewer left: {from}");
                        break;
                    case "CONTROL":
                        await SayAsync(ok).ConfigureAwait(false);
                        using (Track("Control", from, client.Close, remoteIp))
                            await _desktop!.ControlAsync(stream, _stop.Token).ConfigureAwait(false);
                        break;
                    case "RELAY"
                        when request.Length == 3
                            && int.TryParse(request[1], NumberStyles.None, CultureInfo.InvariantCulture, out int port)
                            && port is >= 1 and <= 65535:
                        using (Track("Relay", from, client.Close, remoteIp))
                            await RelayAsync(stream, port, from, ok, SayAsync).ConfigureAwait(false);
                        break;
                    default:
                        await SayAsync("NO a line the host does not know").ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception exception)
            when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The driver went away.
        }
    }

    private async Task<bool> RequestApprovalAsync(string remoteIp, string kind, Func<string, string, Task<bool>> approve)
    {
        await _approvalLock.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (_approvedIps.ContainsKey(remoteIp))
                return true;
            Task<bool> decision = approve(remoteIp, kind);
            Task completed = await Task.WhenAny(decision, Task.Delay(TimeSpan.FromSeconds(60), _stop.Token)).ConfigureAwait(false);
            if (completed == decision && await decision.ConfigureAwait(false))
            {
                _approvedIps[remoteIp] = 0;
                HostLog.Write($"Approved {remoteIp} ({kind}) for this session");
                return true;
            }
            return false;
        }
        finally
        {
            _approvalLock.Release();
        }
    }

    private async Task ServeLocalRunAsync(
        string token,
        Stream stream,
        string ok,
        Func<string, Task> say,
        string from,
        Action disconnect,
        string remoteIp
    )
    {
        HostRun? run;
        lock (_runLock)
        {
            run =
                _run is not null || _drivers > 0 || _desktop?.Controlled == true
                    ? null
                    : _run = new HostRun(_settings, _desktop, token, ReleaseRun);
        }
        if (run is null)
        {
            await say("NO the host is busy with another driver, run or desktop controller").ConfigureAwait(false);
            return;
        }
        try
        {
            await say(ok).ConfigureAwait(false);
            using (Track("Driver", from, disconnect, remoteIp))
                await ServeRpcAsync(stream, run.Service, run).ConfigureAwait(false);
        }
        finally
        {
            ReleaseRun(run);
        }
    }

    private void ReleaseRun(HostRun run)
    {
        lock (_runLock)
        {
            if (_run != run)
                return;
            try
            {
                run.Finish();
            }
            finally
            {
                _run = null;
            }
        }
    }

    private static readonly RpcTargetMetadata HostTarget = RpcTargetMetadata.FromShape<IAutomationHost>();
    private static readonly RpcTargetMetadata RunTarget = RpcTargetMetadata.FromShape<ILocalHostRun>();

    private async Task ServeRpcAsync(Stream stream, HostService service, HostRun? run = null)
    {
        SystemTextJsonFormatter formatter = Rpc.Formatter(MachineJson.Default);
        using JsonRpc rpc = new(new HeaderDelimitedMessageHandler(stream, stream, formatter));
        rpc.AddLocalRpcTarget(
            HostTarget,
            service,
            new JsonRpcTargetOptions { MethodNameTransform = CommonMethodNameTransforms.Prepend(ProtocolInfo.Prefix(HostProtocol.Service)) }
        );
        if (run is not null)
            rpc.AddLocalRpcTarget(
                RunTarget,
                run,
                new JsonRpcTargetOptions
                {
                    MethodNameTransform = CommonMethodNameTransforms.Prepend(ProtocolInfo.Prefix(HostProtocol.LocalRunService)),
                }
            );
        rpc.StartListening();
        using (_stop.Token.Register(rpc.Dispose))
            await rpc.Completion.ConfigureAwait(false);
    }

    private sealed class HostRun : ILocalHostRun
    {
        private readonly HostSettings _installed;
        private readonly HostSettings _settings;
        private readonly Action<HostRun> _release;
        private readonly object _lock = new();
        private readonly CancellationTokenSource _ended = new();
        private volatile bool _configured;

        public HostRun(HostSettings installed, IDesktop? desktop, string token, Action<HostRun> release)
        {
            _installed = installed;
            _settings = new HostSettings
            {
                Port = installed.Port,
                WinDivert = installed.WinDivert,
                Files = installed.Files,
            };
            _release = release;
            Token = token;
            Service = new HostService(_settings, desktop, forRun: true);
        }

        public string Token { get; }
        public bool Configured => _configured;
        public HostService Service { get; }

        public CancellationTokenRegistration RegisterConnection(Action disconnect) => _ended.Token.Register(() => CloseSafely(disconnect));

        public void Finish()
        {
            try
            {
                Service.Dispose();
            }
            finally
            {
                _ended.Cancel();
            }
        }

        public Task ConfigureAsync(string files, IReadOnlyList<CatalogueApp> apps, CancellationToken cancellation = default)
        {
            lock (_lock)
            {
                if (Configured)
                    throw new InvalidOperationException("The desktop run is already configured.");
                _settings.Files = Path.GetFullPath(files);
                Directory.CreateDirectory(HostPath.ForIO(_settings.Files));
                _settings.Catalogue =
                [
                    .. apps,
                    .. _installed.Catalogue.Where(app =>
                        !apps.Any(run => string.Equals(run.Name, app.Name, StringComparison.OrdinalIgnoreCase))
                    ),
                ];
                _configured = true;
            }
            return Task.CompletedTask;
        }

        public Task FinishAsync(CancellationToken cancellation = default)
        {
            _release(this);
            return Task.CompletedTask;
        }
    }

    /// <summary>Joins the driver's connection to an endpoint of this computer, byte for byte, until either side closes.</summary>
    private async Task RelayAsync(Stream driver, int port, string from, string ok, Func<string, Task> say)
    {
        using TcpClient endpoint = new() { NoDelay = true };
        try
        {
            using CancellationTokenSource connecting = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            connecting.CancelAfter(HandshakeTimeout);
            using (connecting.Token.Register(endpoint.Close))
                await endpoint.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            await say($"NO no endpoint on port {port}: {exception.Message}").ConfigureAwait(false);
            return;
        }
        await say(ok).ConfigureAwait(false);
        HostLog.Write($"Relaying {from} to port {port}");
        NetworkStream app = endpoint.GetStream();
        Task up = CopyAsync(driver, app);
        Task down = CopyAsync(app, driver);
        await Task.WhenAny(up, down).ConfigureAwait(false);
        HostLog.Write($"Relay of {from} to port {port} ended");
    }

    private static async Task CopyAsync(Stream from, Stream to)
    {
        byte[] buffer = new byte[64 * 1024];
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                await to.WriteAsync(buffer, 0, read).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // One side closed.
        }
        finally
        {
            try
            {
                to.Close();
            }
            catch (IOException)
            {
                // Closed already.
            }
        }
    }

    /// <summary>Says on the local network, every 3 s, that this host is here: a small JSON datagram to the broadcast address.</summary>
    private async Task AnnounceAsync()
    {
        using UdpClient udp = new() { EnableBroadcast = true };
        byte[] message = JsonSerializer.SerializeToUtf8Bytes(
            new HostAnnouncement(HostProtocol.Greeting, Environment.MachineName, _settings.Port, HostProtocol.Range.Current),
            HostJson.Default.HostAnnouncement
        );
        IPEndPoint everyone = new(IPAddress.Broadcast, HostProtocol.DiscoveryPort);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await udp.SendAsync(message, message.Length, everyone).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                // No network now.
            }
            try
            {
                await Task.Delay(3000, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
