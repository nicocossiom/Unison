using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

// Local, encrypted UDP only. Each peer is given just the proxy candidate, never the other peer's address.
internal sealed class ImpairedLink : IAsyncDisposable
{
    private readonly UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<(byte[] Bytes, IPEndPoint To, double Due)> queue = Channel.CreateBounded<(byte[], IPEndPoint, double)>(1000);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Task pump;
    private readonly string profile;
    private int sender,
        receiver;
    internal long MediaBytes;
    internal int Media,
        Dropped;

    internal ImpairedLink(string profile)
    {
        // An ICE socket can close while the last delayed RTCP packets are in flight.
        // Ignore the resulting ICMP port-unreachable notifications on this test socket.
        socket.Client.IOControl(unchecked((int)0x9800000C), BitConverter.GetBytes(false), null);
        this.profile = profile;
        pump = Task.WhenAll(Read(), Send());
    }

    internal string Route(string sdp, bool offer)
    {
        var lines = sdp.Split("\r\n").ToList();
        string[] fields = lines
            .First(line =>
                line.StartsWith("a=candidate:")
                && line.Contains(" typ host")
                && line.Split(' ')[2].Equals("UDP", StringComparison.OrdinalIgnoreCase)
                && !line.Split(' ')[4].Contains(':')
            )
            .Split(' ');
        int port = int.Parse(fields[5]);
        if (offer)
            sender = port;
        else
            receiver = port;
        int index = lines.FindIndex(l => l.StartsWith("a=candidate:"));
        lines.RemoveAll(l => l.StartsWith("a=candidate:"));
        fields[4] = "127.0.0.1";
        fields[5] = ((IPEndPoint)socket.Client.LocalEndPoint!).Port.ToString();
        lines.Insert(index, string.Join(" ", fields));
        return string.Join("\r\n", lines);
    }

    private async Task Read()
    {
        var random = new Random(6571);
        double tail = 0;
        while (true)
        {
            var packet = await socket.ReceiveAsync(stop.Token);
            int from = packet.RemoteEndPoint.Port;
            if (from != sender && from != receiver)
                continue;
            int dest = from == sender ? receiver : sender;
            if (dest == 0)
                continue;
            var bytes = packet.Buffer;
            bool rtp = bytes.Length >= 12 && bytes[0] >> 6 == 2 && (bytes[1] & 127) == 96;
            if (rtp)
            {
                Media++;
                Interlocked.Add(ref MediaBytes, bytes.Length);
            }
            if (profile == "poor" && rtp && random.Next(100) == 0)
            {
                Dropped++;
                continue;
            }
            double delay = profile switch
            {
                "lan" => 2.5,
                "vpn" => 25 + random.Next(-5, 6),
                "poor" => 50 + random.Next(-5, 6),
                "limited" or "congested" => 25,
                _ => throw new ArgumentException(profile),
            };
            tail = Math.Max(tail, clock.Elapsed.TotalMilliseconds + delay);
            if (profile is "limited" or "congested")
                tail += bytes.Length * 8d / (profile == "limited" ? 1000 : 250);
            if (!queue.Writer.TryWrite((bytes, new IPEndPoint(IPAddress.Loopback, dest), tail)))
                Dropped++;
        }
    }

    private async Task Send()
    {
        await foreach (var item in queue.Reader.ReadAllAsync(stop.Token))
        {
            double delay = item.Due - clock.Elapsed.TotalMilliseconds;
            if (delay >= 1)
                await Task.Delay((int)delay, stop.Token);
            await socket.SendAsync(item.Bytes, item.To, stop.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try
        {
            await pump;
        }
        catch (OperationCanceledException) { }
        finally
        {
            socket.Dispose();
            stop.Dispose();
        }
    }
}
