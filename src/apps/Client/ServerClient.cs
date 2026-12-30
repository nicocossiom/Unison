using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Client;

/// <summary>
/// A connection to an automation server over a secure WebSocket. Outside a browser the server is trusted by its
/// certificate's fingerprint, given or remembered from before; in a browser, the browser decides whether to trust it.
/// </summary>
public sealed class ServerClient : IDisposable
{
    /// <summary>The calls the server makes to its clients, as a JSON-RPC target, from their shape generated at build time.</summary>
    private static readonly RpcTargetMetadata? EventsTarget = OperatingSystem.IsBrowser() ? null : RpcTargetMetadata.FromShape<IServerEvents>();

    /// <summary>The port a server listens on unless its configuration says another.</summary>
    public const int DefaultPort = 47950;

    private readonly ClientWebSocket _socket;
    private readonly JsonRpc _rpc;

    private ServerClient(ClientWebSocket socket, JsonRpc rpc, string name, int port, string fingerprint)
    {
        _socket = socket;
        _rpc = rpc;
        Name = name;
        Port = port;
        Fingerprint = fingerprint;
        Server = Rpc.Proxy<IAutomationServer>(rpc);
    }

    /// <summary>Receive complete H.264 pictures from a live application over a dedicated pinned WebSocket.</summary>
    public async Task WatchRecordingAsync(string ticket, Func<ScreenMoment, Task> display, CancellationToken stop)
    {
        try
        {
            await ReceiveVideoAsync(ticket, display, stop).ConfigureAwait(false);
        }
        catch (WebSocketException error) when (stop.IsCancellationRequested)
        {
            throw new OperationCanceledException("Live viewing stopped.", error, stop);
        }
    }

    private async Task ReceiveVideoAsync(string ticket, Func<ScreenMoment, Task> display, CancellationToken stop)
    {
        using var socket = new ClientWebSocket();
        if (!OperatingSystem.IsBrowser())
            Trust(socket, certificate => HostProtocol.Same(certificate, Fingerprint));
        string scheme = OperatingSystem.IsBrowser() && IsSameComputer(Name) ? "ws" : "wss";
        await socket.ConnectAsync(new Uri($"{scheme}://{Name}:{Port}/video"), stop).ConfigureAwait(false);
        await socket.SendAsync(System.Text.Encoding.ASCII.GetBytes(ticket), WebSocketMessageType.Binary, true, stop).ConfigureAwait(false);
        byte[] buffer = new byte[65536], ack = [1];
        using var data = new MemoryStream();
        while (true)
        {
            var header = await socket.ReceiveAsync(buffer.AsMemory(), stop).ConfigureAwait(false);
            if (header.MessageType == WebSocketMessageType.Close)
            {
                if (socket.CloseStatus != WebSocketCloseStatus.NormalClosure)
                    throw new IOException(socket.CloseStatusDescription ?? "Recording preview interrupted.");
                return;
            }
            if (!header.EndOfMessage || header.Count != 4 || header.MessageType != WebSocketMessageType.Binary)
                throw new InvalidDataException("Invalid recording preview header.");
            int count = BitConverter.ToInt32(buffer);
            if (count is < 0 or > 60)
                throw new InvalidDataException("Invalid recording preview batch.");
            if (count > 0)
            {
                var pictures = new ScreenFrame[count];
                long total = 0;
                for (int i = 0; i < count; i++)
                {
                    var part = await socket.ReceiveAsync(buffer.AsMemory(), stop).ConfigureAwait(false);
                    total += part.Count;
                    if (part.MessageType != WebSocketMessageType.Binary || total > 34 * 1024 * 1024)
                        throw new InvalidDataException("Invalid recording preview data.");
                    ReadOnlySpan<byte> bytes;
                    if (part.EndOfMessage)
                        bytes = buffer.AsSpan(0, part.Count);
                    else
                    {
                        data.SetLength(0);
                        data.Write(buffer, 0, part.Count);
                        while (true)
                        {
                            part = await socket.ReceiveAsync(buffer.AsMemory(), stop).ConfigureAwait(false);
                            total += part.Count;
                            if (part.MessageType != WebSocketMessageType.Binary || total > 34 * 1024 * 1024)
                                throw new InvalidDataException("Invalid recording preview data.");
                            data.Write(buffer, 0, part.Count);
                            if (part.EndOfMessage)
                                break;
                        }
                        bytes = data.GetBuffer().AsSpan(0, (int)data.Length);
                    }
                    if (bytes.Length <= 16)
                        throw new InvalidDataException("Missing recording picture.");
                    pictures[i] = new ScreenFrame(BitConverter.ToInt64(bytes), BitConverter.ToInt64(bytes[8..]), bytes[16..].ToArray());
                }
                await display(new ScreenMoment(null, pictures, pictures[0].UtcTicks, pictures[^1].UtcTicks)).ConfigureAwait(false);
            }
            await socket.SendAsync(ack, WebSocketMessageType.Binary, true, stop).ConfigureAwait(false);
        }
    }

    /// <summary>The server's calls.</summary>
    public IAutomationServer Server { get; }

    /// <summary>The server's name or address.</summary>
    public string Name { get; }

    /// <summary>The server's port.</summary>
    public int Port { get; }

    /// <summary>The fingerprint of the certificate the server showed; empty in a browser.</summary>
    public string Fingerprint { get; }

    /// <summary>A run was queued, or changed: it started, ended, or its speed changed. Raised on the connection's thread.</summary>
    public event Action<ServerRun>? RunChanged;

    /// <summary>What the server tells the client, passed on to its events.</summary>
    private sealed class Events(ServerClient client) : IServerEvents
    {
        public Task RunChangedAsync(ServerRun run)
        {
            client.RunChanged?.Invoke(run);
            return Task.CompletedTask;
        }
    }

    private static string KnownFile => Path.Combine(AutomationHome.Folder, "known-servers.json");

    private static readonly object knownLock = new();

    private static Dictionary<string, string> KnownServers() =>
        File.Exists(KnownFile)
            ? JsonSerializer.Deserialize(File.ReadAllText(KnownFile), ClientJson.Default.DictionaryStringString) ?? []
            : [];

    private static void Remember(string key, string seen)
    {
        lock (knownLock)
        {
            // Connections can complete out of order. Merge into the latest file after authentication.
            var known = KnownServers();
            if (known.GetValueOrDefault(key) == seen) return;
            known[key] = seen;
            Directory.CreateDirectory(Path.GetDirectoryName(KnownFile)!);
            string temp = KnownFile + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(known, ClientJson.Default.DictionaryStringString));
                File.Move(temp, KnownFile, true);
            }
            finally { File.Delete(temp); }
        }
    }

    /// <summary>
    /// Connects and, when a name is given, signs in; a server running for its own user alone needs no sign-in. Outside a
    /// browser the server must have the fingerprint given or remembered from before, and a fingerprint given is
    /// remembered; a server never seen is refused, saying the fingerprint to check with whoever runs it.
    /// </summary>
    public static async Task<ServerClient> ConnectAsync(
        string address,
        string? user = null,
        string? password = null,
        string? fingerprint = null,
        CancellationToken cancellation = default
    )
    {
        int colon = address.LastIndexOf(':');
        (string name, int port) =
            colon > 0 && int.TryParse(address[(colon + 1)..], out int given) ? (address[..colon], given) : (address, DefaultPort);
        string key = $"{name}:{port}".ToLowerInvariant();
        bool browser = OperatingSystem.IsBrowser();
        string? expected = fingerprint?.ToLowerInvariant();
        if (!browser && expected == null)
            lock (knownLock)
                expected = KnownServers().GetValueOrDefault(key);
        string seen = "";
        ClientWebSocket socket = new();
        if (!browser)
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        try
        {
            if (!browser)
                Trust(socket, certificate => HostProtocol.Same(seen = certificate, expected ?? ""));
            try
            {
                // A page served from the server's own computer reaches a local server there over a plain WebSocket.
                string scheme = browser && IsSameComputer(name) ? "ws" : "wss";
                await socket.ConnectAsync(new Uri($"{scheme}://{name}:{port}/"), cancellation).ConfigureAwait(false);
            }
            catch (WebSocketException) when (!browser && seen.Length > 0 && !HostProtocol.Same(seen, expected ?? ""))
            {
                throw new InvalidOperationException(
                    expected is null
                        ? $"{address} is not known. Check its fingerprint with whoever runs it, then connect with it: {seen}"
                        : $"{address} does not have the certificate expected. It shows: {seen}"
                );
            }
            SystemTextJsonFormatter formatter = Rpc.Formatter(ClientJson.Default, MachineJson.Default);
            JsonRpc rpc = new(new WebSocketMessageHandler(socket, formatter));
            ServerClient connected = new(socket, rpc, name, port, seen);
            var events = new Events(connected);
            // The WASM interpreter cannot dispatch PolyType's static shape method here.
            if (EventsTarget == null)
                rpc.AddLocalRpcMethod(nameof(IServerEvents.RunChangedAsync), (Func<ServerRun, Task>)events.RunChangedAsync);
            else
                rpc.AddLocalRpcTarget(EventsTarget, events, null);
            rpc.StartListening();
            ProtocolRange? theirs;
            try
            {
                theirs = await connected.Server.ProtocolAsync(cancellation).ConfigureAwait(false);
            }
            catch (RemoteMethodNotFoundException)
            {
                // A server from before protocol numbers.
                theirs = null;
            }
            if (
                ProtocolText.Mismatch(
                    ServerProtocol.Range,
                    theirs,
                    ProtocolText.Spanish ? $"El servidor de {address}" : $"The server at {address}",
                    ProtocolText.Spanish ? "el servidor (Unison.Server)" : "the server (Unison.Server)",
                    ProtocolText.Spanish ? "este programa (Studio o unison)" : "this program (the Studio or unison)"
                ) is
                { } mismatch
            )
            {
                connected.Dispose();
                throw new ServerProtocolException(mismatch, theirs is null || theirs.Current < ServerProtocol.Range.Minimum);
            }
            if (user is not null)
                await connected.Server.SignInAsync(user, password ?? "", cancellation).ConfigureAwait(false);
            if (!browser && fingerprint is not null)
            {
                cancellation.ThrowIfCancellationRequested();
                Remember(key, seen);
            }
            return connected;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsSameComputer(string name) =>
        name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(name.Trim('[', ']'), out IPAddress? ip) && IPAddress.IsLoopback(ip));

    [UnsupportedOSPlatform("browser")]
    private static void Trust(ClientWebSocket socket, Func<string, bool> fingerprintMatches) =>
        socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is not null && fingerprintMatches(HostProtocol.Fingerprint(certificate.GetRawCertData()));

    /// <summary>
    /// A new connection relayed to a computer's host, to run that host's own TLS over. Needs plain sockets, so not in a
    /// browser.
    /// </summary>
    [UnsupportedOSPlatform("browser")]
    public async Task<(Stream Stream, IDisposable Connection)> OpenRelayAsync(string computer, CancellationToken cancellation = default)
    {
        string ticket = await Server.OpenRelayAsync(computer, cancellation).ConfigureAwait(false);
        return await OpenBinaryAsync("RELAY " + ticket, cancellation).ConfigureAwait(false);
    }

    public Task<string> RecordingNameAsync(string run, string path, CancellationToken cancellation = default)
    {
        return Task.FromResult(Path.ChangeExtension(Path.GetFileName(path), ".mp4"));
    }

    /// <summary>Copies a finalized recording directly into the destination without buffering the whole file.</summary>
    [UnsupportedOSPlatform("browser")]
    public async Task DownloadRecordingAsync(string run, string recording, Stream destination, CancellationToken cancellation = default)
    {
        string ticket = await Server.OpenRecordingDownloadAsync(run, recording, cancellation).ConfigureAwait(false);
        var (stream, connection) = await OpenBinaryAsync("RECORDING " + ticket, cancellation).ConfigureAwait(false);
        using (connection)
        await using (stream)
        {
            string header = await HostProtocol.ReadLineAsync(stream, cancellation).ConfigureAwait(false);
            if (
                !long.TryParse(
                    header,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out long remaining
                )
            )
                throw new InvalidDataException("Invalid recording size.");
            byte[] buffer = new byte[128 * 1024];
            while (remaining > 0)
            {
                int read = await stream
                    .ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellation)
                    .ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException("Recording download interrupted. Check that the Host is online.");
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                remaining -= read;
            }
        }
    }

    [UnsupportedOSPlatform("browser")]
    private async Task<(Stream Stream, IDisposable Connection)> OpenBinaryAsync(string request, CancellationToken cancellation)
    {
        TcpClient client = new() { NoDelay = true };
        try
        {
            await client.ConnectAsync(Name, Port, cancellation).ConfigureAwait(false);
            SslStream stream = new(client.GetStream());
            string expected = Fingerprint;
            await stream
                .AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = Name,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                            certificate is not null && HostProtocol.Same(HostProtocol.Fingerprint(certificate.GetRawCertData()), expected),
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            await HostProtocol.WriteLineAsync(stream, request, cancellation).ConfigureAwait(false);
            await stream.FlushAsync(cancellation).ConfigureAwait(false);
            if (await HostProtocol.ReadLineAsync(stream, cancellation).ConfigureAwait(false) != "OK")
                throw new InvalidOperationException("The server refused the transfer ticket.");
            return (stream, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Sends a bundle; the upload's name and the bundle's SHA-256, for the call that uses it.</summary>
    public async Task<(string Upload, string Sha256)> UploadAsync(Stream bundle, CancellationToken cancellation = default)
    {
        string upload = await Server.BeginUploadAsync(bundle.Length, cancellation).ConfigureAwait(false);
        byte[] buffer = new byte[1024 * 1024];
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long at = 0; at < bundle.Length; )
        {
            int read = await bundle.ReadAsync(buffer, cancellation).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("The bundle ended before its length.");
            hash.AppendData(buffer, 0, read);
            await Server.UploadPartAsync(upload, at, buffer[..read], cancellation).ConfigureAwait(false);
            at += read;
        }
        return (upload, Convert.ToHexString(hash.GetHashAndReset()));
    }

    /// <summary>Sends a suite's bundle and keeps it as a version of the suite.</summary>
    public async Task<ServerSuite> AddSuiteAsync(Stream bundle, CancellationToken cancellation = default)
    {
        (string upload, string sha256) = await UploadAsync(bundle, cancellation).ConfigureAwait(false);
        return await Server.AddSuiteAsync(upload, sha256, cancellation).ConfigureAwait(false);
    }

    /// <summary>Sends a suite's bundle, keeps it, and queues a run of its tests as asked; the request's suite is the bundle's.</summary>
    public async Task<ServerRun> SubmitAsync(Stream bundle, RunRequest request, CancellationToken cancellation = default)
    {
        (string upload, string sha256) = await UploadAsync(bundle, cancellation).ConfigureAwait(false);
        return await Server.SubmitAsync(upload, sha256, request, cancellation).ConfigureAwait(false);
    }

    /// <summary>Sends a suite's bundle, keeps it, and queues a run of all its tests on a saved setup.</summary>
    public Task<ServerRun> SubmitAsync(Stream bundle, string setup, CancellationToken cancellation = default) =>
        SubmitAsync(bundle, new RunRequest("", Setup: setup), cancellation);

    /// <summary>Sends a suite's bundle file, keeps it, and queues a run of all its tests on a saved setup.</summary>
    public async Task<ServerRun> SubmitAsync(string bundle, string setup, CancellationToken cancellation = default)
    {
        await using FileStream file = File.OpenRead(bundle);
        return await SubmitAsync(file, setup, cancellation).ConfigureAwait(false);
    }

    /// <summary>Copies a file of a run into a stream.</summary>
    public async Task FetchAsync(string run, string path, Stream into, CancellationToken cancellation = default)
    {
        for (long at = 0; ; )
        {
            byte[] part = await Server.ReadRunFileAsync(run, path, at, 1024 * 1024, cancellation).ConfigureAwait(false);
            if (part.Length == 0)
                return;
            await into.WriteAsync(part, cancellation).ConfigureAwait(false);
            at += part.Length;
        }
    }

    /// <summary>Brings a file of a run.</summary>
    public async Task FetchAsync(string run, string path, string local, CancellationToken cancellation = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(local))!);
        await using FileStream file = File.Create(local);
        await FetchAsync(run, path, file, cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _rpc.Dispose();
        _socket.Dispose();
    }
}

/// <summary>A server whose protocol numbers do not meet this program's; the message names the side to update.</summary>
/// <param name="message">Why they cannot talk.</param>
/// <param name="serverIsOlder">Whether the server is the side to update, rather than this program.</param>
public sealed class ServerProtocolException(string message, bool serverIsOlder) : InvalidOperationException(message)
{
    /// <summary>Whether the server is the side to update, rather than this program.</summary>
    public bool ServerIsOlder { get; } = serverIsOlder;
}
