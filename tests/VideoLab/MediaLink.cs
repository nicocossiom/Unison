using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

// Test-only single-pair ICE relay. Keep DTLS/SRTP intact and forward only between
// the two explicitly selected host candidates. Shape the downstream datagrams.
internal sealed class MediaLink : IDisposable
{
    private readonly UdpClient socket;
    private readonly IPAddress local, remote;
    private IPEndPoint? sender, receiver;
    private readonly CancellationTokenSource stop = new();
    private Task? pump;
    private readonly int delay, jitter, kbps;
    private readonly bool keepDelay = Environment.GetEnvironmentVariable("VIDEO_KEEP_DELAY") == "1";
    private volatile bool restored;
    internal void Restore() => restored = true;

    private readonly List<(double Time, double Backlog, int Size)> samples = new();
    private int packets;
    private long bytes;
    private double peak;
    public MediaLink(string profile)
    {
        local = IPAddress.Parse(Environment.GetEnvironmentVariable("VIDEO_LOCAL_IP")!);
        remote = IPAddress.Parse(Environment.GetEnvironmentVariable("VIDEO_REMOTE_IP")!);
        int[] values = profile.Split(',').Select(int.Parse).ToArray();
        if (local.Equals(remote)) throw new ArgumentException("Expected two distinct machines.");
        if (values.Length != 3 || values.Any(x => x < 0) || values[1] > values[0] || values[0] > 500)
            throw new ArgumentException("Expected delay_ms,jitter_ms,kbps");
        (delay, jitter, kbps) = (values[0], values[1], values[2]);
        socket = new UdpClient(new IPEndPoint(local, 0));
        socket.Client.ReceiveBufferSize = 2097152;
    }

    public string Rewrite(string sdp, bool offer)
    {
        var lines = sdp.Split("\r\n");
        string[] fields = lines.Where(x => x.StartsWith("a=candidate:")).Select(x => x.Split(' '))
            .First(x => x[2].Equals("udp", StringComparison.OrdinalIgnoreCase) && x[4] == (offer ? remote : local).ToString() && x[7] == "host");
        var endpoint = new IPEndPoint(IPAddress.Parse(fields[4]), int.Parse(fields[5]));
        if (offer) sender = endpoint;
        else
        {
            receiver = endpoint;
            pump = Task.Factory.StartNew(Pump, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        fields[4] = local.ToString();
        fields[5] = ((IPEndPoint)socket.Client.LocalEndPoint!).Port.ToString();
        var output = lines.Where(x => !x.StartsWith("a=candidate:")).ToList();
        output.Insert(Array.FindIndex(lines, x => x.StartsWith("a=candidate:")), string.Join(' ', fields));
        return string.Join("\r\n", output);
    }

    private void Pump()
    {
        var queue = new Queue<(byte[] Data, double Due)>();
        var random = new Random(87);
        var clock = Stopwatch.StartNew();
        int frameBytes = 0;
        double last = 0, wire = 0, burst = 0, previous = -100;
        IPEndPoint? from = null;
        while (!stop.IsCancellationRequested)
        {
            double now = clock.Elapsed.TotalMilliseconds;
            while (queue.TryPeek(out var head) && head.Due <= now)
            {
                var data = queue.Dequeue().Data;
                socket.Send(data, data.Length, receiver);
            }
            int wait = queue.TryPeek(out var next) ? Math.Clamp((int)((next.Due - now) * 1000), 0, 10000) : 10000;
            if (!socket.Client.Poll(wait, SelectMode.SelectRead)) continue;
            byte[] packet;
            try { packet = socket.Receive(ref from); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
            {
                // A delayed UDP packet can reach the peer after it has closed.
                continue;
            }
            if (from.Equals(receiver)) socket.Send(packet, packet.Length, sender);
            if (!from.Equals(sender)) continue;
            packets++;
            bytes += packet.Length;
            now = clock.Elapsed.TotalMilliseconds;
            if (now - previous > 5) burst = delay + random.Next(-jitter, jitter + 1);
            previous = now;
            if (restored && !keepDelay) burst = 0;
            wire = Math.Max(now, wire) + (restored || kbps == 0 ? 0 : (packet.Length + 28) * 8.0 / kbps);
            last = Math.Max(last, wire + burst);
            if (packet.Length >= 12 && (packet[1] & 127) == 96 && (packet[0] >> 6) == 2)
            {
                frameBytes += packet.Length + 28;
                if ((packet[1] & 128) != 0)
                {
                    samples.Add((now, wire - now, frameBytes));
                    frameBytes = 0;
                }
            }
            peak = Math.Max(peak, wire - now);
            if (queue.Count >= 4096) throw new Exception("Test link saturated.");
            queue.Enqueue((packet, last));
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { pump?.GetAwaiter().GetResult(); }
        finally { socket.Dispose(); stop.Dispose(); }
        if (samples.Count > 0)
        {
            var steady = samples.Where(x => x.Time >= samples[0].Time + 5000).ToArray();
            if (steady.Length > 0)
            {
                var ordered = steady.OrderBy(x => x.Backlog).ToArray();
                var peakFrame = ordered[^1];
                Console.WriteLine(FormattableString.Invariant($"Steady n={ordered.Length} queue95={ordered[(int)(ordered.Length * .95)].Backlog:F1} queueMax={peakFrame.Backlog:F1} peakFrame={peakFrame.Size} maxSize={steady.Max(x => x.Size)} kbps={steady.Sum(x => x.Size) * 8.0 / Math.Max(1, steady[^1].Time - steady[0].Time):F0}"));
            }
        }
        Console.WriteLine($"Downstream {packets} packets {bytes} bytes peak serialization backlog {peak:F0} ms");
    }
}
