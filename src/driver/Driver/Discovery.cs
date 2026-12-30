using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>Hears the hosts' announcements on the local network (<see cref="HostProtocol.DiscoveryPort"/>).</summary>
internal static class Discovery
{
    public static async Task<IReadOnlyList<string>> ListenAsync(TimeSpan within)
    {
        SortedSet<string> found = new(StringComparer.OrdinalIgnoreCase);
        using UdpClient udp = new();
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, HostProtocol.DiscoveryPort));
        DateTime until = DateTime.UtcNow + within;
        Task<UdpReceiveResult>? unfinished = null;
        while (true)
        {
            TimeSpan remaining = until - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;
            Task<UdpReceiveResult> receive = udp.ReceiveAsync();
            if (await Task.WhenAny(receive, Task.Delay(remaining)).ConfigureAwait(false) != receive)
            {
                unfinished = receive;
                break;
            }
            UdpReceiveResult datagram = await receive.ConfigureAwait(false);
            try
            {
                using JsonDocument announced = JsonDocument.Parse(Encoding.UTF8.GetString(datagram.Buffer));
                JsonElement root = announced.RootElement;
                if (root.GetProperty("host").GetString() != HostProtocol.Greeting)
                    continue;
                int port = root.GetProperty("port").GetInt32();
                string computer = root.GetProperty("computer").GetString() ?? datagram.RemoteEndPoint.Address.ToString();
                found.Add(port == HostProtocol.DefaultPort ? computer : $"{computer}:{port.ToString(CultureInfo.InvariantCulture)}");
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Something else on that port.
            }
        }
        if (unfinished is not null)
        {
            // Closing the socket ends the receive that was still waiting: its failure is seen to, not left unobserved.
            udp.Dispose();
            try
            {
                await unfinished.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException)
            {
                // Closed.
            }
        }
        return [.. found];
    }
}
