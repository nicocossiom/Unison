using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Protocol;

namespace Unison.Client;

/// <summary>A server heard on the local network.</summary>
/// <param name="Announcement">What it says of itself.</param>
/// <param name="Host">Where the announcement came from.</param>
/// <param name="Seen">When it was last heard.</param>
public sealed record FoundServer(ServerAnnouncement Announcement, string Host, DateTimeOffset Seen)
{
    /// <summary>Its address to connect to: where it was heard, and its port.</summary>
    public string Address => $"{Host}:{Announcement.Port}";
}

/// <summary>
/// Listens for servers announcing themselves on the local network (<see cref="ServerAnnouncement"/>), to list them to
/// connect to. What a server says of itself is a hint: its fingerprint is still to be checked with its admins.
/// </summary>
[UnsupportedOSPlatform("browser")]
public sealed class ServerFinder : IDisposable
{
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, FoundServer> _found = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Starts listening on an address and port; the announcements' port on every address by default.</summary>
    public ServerFinder(IPEndPoint? listenOn = null)
    {
        _udp = new UdpClient();
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(listenOn ?? new IPEndPoint(IPAddress.Any, ServerAnnouncement.UdpPort));
        _ = Task.Run(ListenAsync);
    }

    /// <summary>A server was heard, for the first time or again.</summary>
    public event Action<FoundServer>? Heard;

    /// <summary>The servers heard in the last minute, by name.</summary>
    public IReadOnlyList<FoundServer> Found
    {
        get
        {
            lock (_found)
                return
                [
                    .. _found
                        .Values.Where(each => DateTimeOffset.Now - each.Seen < TimeSpan.FromMinutes(1))
                        .OrderBy(each => each.Announcement.Name),
                ];
        }
    }

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await _udp.ReceiveAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            ServerAnnouncement? said;
            try
            {
                said = JsonSerializer.Deserialize(received.Buffer, ClientJson.Default.ServerAnnouncement);
            }
            catch (JsonException)
            {
                continue;
            }
            if (said is null || said.Port is <= 0 or > 65535 || said.Fingerprint.Length == 0)
                continue;
            FoundServer server = new(said, received.RemoteEndPoint.Address.ToString(), DateTimeOffset.Now);
            lock (_found)
                _found[server.Address] = server;
            Heard?.Invoke(server);
        }
    }

    /// <summary>Stops listening.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _udp.Dispose();
        _stop.Dispose();
    }
}
