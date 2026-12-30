using Agash.StreamTransport.WebRtc;
using Agash.StreamTransport.WebRtc.CongestionControl;
using Unison.Machine;
using System.Runtime.InteropServices;
using System.Diagnostics;

System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
CheckDesktopRate();

static void CheckDesktopRate()
{
    var rate = new DesktopRate();
    int Sample(long time, int estimate, int bytes = 10000) =>
        rate.Update(time, [new PacketResult(0, bytes, time - 35000, time, 0)], estimate);
    if (Sample(0, 250000, 0) != 250000 || Sample(125000, 3000000) >= 750000)
        throw new InvalidOperationException("One delivery burst upgraded the resolution.");
    if (Sample(250000, 3000000) != 1375000)
        throw new InvalidOperationException("Confirmed recovery did not skip the intermediate tier.");
    if (Sample(375000, 3000000, 22000) != 1375000 || Sample(500000, 3000000, 22000) != 1650000)
        throw new InvalidOperationException("The rate ramp must wait for two delivery windows.");
    if (Sample(625000, 250000, 0) != 250000)
        throw new InvalidOperationException("Rate reductions must take effect immediately.");
    for (long t = 875000; t <= 2500000; t += 125000)
        if (Sample(t, 3000000, 7500) >= 750000)
            throw new InvalidOperationException("Low throughput should prevent another upgrade.");
}

bool bursts = args.Contains("--bursts");
foreach (string algorithm in bursts ? new[] { "Before", "After" } : new[] { "Current", "Fast", "SCReAM", "Guarded", "GCC" })
    foreach (string profile in bursts ? new[] { "slow", "medium", "steady", "step", "repeat", "loss" } : new[] { "step", "gradual", "loss", "idle", "repeat", "steady", "deep" })
    {
        var clock = Stopwatch.StartNew();
        var runs = Enumerable.Range(0, 100).Select(seed => Run(algorithm, profile, seed)).ToArray();
        var recovered = runs.Where(x => x.recovery >= 0).Select(x => x.recovery).Order().ToArray();
        Console.WriteLine($"{algorithm,-8} {profile,-8} slowed={runs.Count(x => x.reduced)} recovered={recovered.Length} medianMs={(recovered.Length == 0 ? -1 : (recovered[(recovered.Length - 1) / 2] + recovered[recovered.Length / 2]) / 2d)} within2s={recovered.Count(x => x <= 2000)} queueP95ms={runs.Average(x => x.queue):F0} lossPct={runs.Average(x => x.loss):F2} kbps={runs.Average(x => x.kbps):F0} switches={runs.Average(x => x.switches):F1} wallMs={clock.ElapsedMilliseconds}");
    }

static (int recovery, bool reduced, double queue, double loss, double kbps, int switches) Run(string algorithm, string profile, int seed)
{
    var rng = new Random(seed);
    var losses = new Random(seed + 1000);
    var baseline = new VideoFeedback();
    var sizing = new DesktopResolution();
    var fast = new Fast();
    var guard = algorithm is "Guarded" or "Before" ? new DesktopRate() : null;
    var candidate = algorithm == "After" ? new Unison.Studio.Desktop.DesktopRate() : null;
    bool spikeTest = algorithm is "Before" or "After";
    var scream = algorithm is "SCReAM" or "Guarded" || spikeTest ? new ScreamCongestionController(new ScreamOptions { QueueDelayTargetMs = spikeTest ? 70 : 60, MinBitrateBps = 250000, MaxBitrateBps = 4000000, StartBitrateBps = 1500000 }) : null;
    nint gcc = algorithm == "GCC" ? Native.create() : 0;
    var pending = new Queue<(long due, PacketResult result, int frame, int bytes)>();
    var batch = new List<PacketResult>();
    var delays = new List<double>();
    bool reduced = false;
    long rate = 1500000, seq = 0, lost = 0, total = 0;
    int restore = profile == "repeat" ? 18000 : 12000;
    int stable = -1, recovery = -1, quality = 100, switches = 0, probeMs = 0;
    long probeRate = 0;
    double wire = 0, last = 0;
    try
    {
        for (int t = 0; t < restore + 18000; t++)
        {
            long now = t * 1000L;
            while (pending.TryPeek(out var p) && p.due <= now)
            {
                pending.Dequeue();
                if (gcc != 0) Native.ack(gcc, p.result.ReceiveTimeMicros);
                else if (scream != null) batch.Add(p.result);
                else if (p.bytes > 0)
                {
                    var arrival = TimeSpan.FromTicks(p.result.ReceiveTimeMicros * 10);
                    rate = (algorithm == "Fast" ? fast.Observe(p.frame, arrival.TotalMilliseconds, p.bytes) :
                        baseline.ObserveDesktop((uint)(p.frame * 90), arrival, p.bytes)) ?? rate;
                }
            }
            if (t % 25 == 0)
            {
                if (gcc != 0)
                {
                    rate = Native.tick(gcc, now);
                    if (probeRate == 0) probeRate = Native.probe(gcc, false);
                }
                if (scream != null)
                {
                    if (batch.Count > 0) scream.OnFeedback(CollectionsMarshal.AsSpan(batch), now);
                    scream.OnProcessInterval(now);
                    rate = scream.CurrentEstimate.TargetBitrateBps;
                    if (guard != null) rate = guard.Update(now, CollectionsMarshal.AsSpan(batch), rate);
                    if (candidate != null)
                    {
                        var estimate = scream.CurrentEstimate;
                        rate = candidate.Update(now, CollectionsMarshal.AsSpan(batch), rate, estimate.SmoothedRttMicros - estimate.BaseRttMicros);
                    }
                    batch.Clear();
                }
                rate = Math.Clamp(rate, 250000, 4000000);
            }
            bool idle = profile == "idle" && t >= 9000 && t < restore;
            if (t % (idle ? 330 : 33) == 0) sizing.Observe((int)rate, t);
            int next = sizing.Percent;
            if (next != quality) switches++;
            quality = next;
            if (t >= restore - 5000 && t < restore && rate <= 600000) reduced = true;
            if (t >= restore && recovery < 0 && (reduced || profile == "steady"))
            {
                if (rate < 1350000) stable = -1;
                else if (stable < 0) stable = t;
                else if (t - stable >= 1000) recovery = stable - restore;
            }
            int cap = t >= 4000 && t < restore ? 500 : 10000;
            if (profile == "steady" || profile == "repeat" && t >= 8000 && t < 13000) cap = 10000;
            if (profile == "gradual" && t >= 9000 && t < 12000) cap = 500 + (t - 9000) * 9500 / 3000;
            if (profile == "medium") cap = 1500;
            if (profile == "slow") cap = 500;
            int jitter = spikeTest ? rng.Next(-20, 21) : rng.Next(-12, 13);
            bool probing = probeRate > 0;
            if (!probing && t % 33 != 0) continue;
            if (!probing && idle && t % 330 != 0) continue;
            int bytes = probing ? (int)Math.Ceiling(probeRate / 8000d) : idle ? 200 : (int)(rate * 33 / 8000);
            // Redistribute a fixed frame budget into periodic large frames.
            if (spikeTest) bytes = t % (33 * 60) == 0 ? bytes * 6 : bytes * 54 / 59;
            // Partial frames give the frame controllers no information. Packet controllers still get loss reports.
            bool complete = true;
            for (int remaining = bytes; remaining > 0; remaining -= 1150)
            {
                int size = Math.Min(remaining, 1150) + 40;
                if (gcc != 0) Native.send_packet(gcc, now, size, seq, probing);
                scream?.OnPacketSent(new SentPacketInfo((ushort)seq, size, now));
                bool drop = wire - t > (profile == "deep" ? 1000 : 250) || profile == "loss" && losses.NextDouble() < 0.01;
                if (!drop) wire = Math.Max(t, wire) + size * 8d / cap;
                else { lost++; complete = false; }
                if (!spikeTest || t >= 5000) delays.Add(Math.Max(0, wire - t));
                last = Math.Max(last, wire + 35 + jitter);
                long received = (long)(last * 1000);
                pending.Enqueue((received + 20000, new PacketResult((ushort)seq++, size, now, drop ? -1 : received, 0), t,
                    remaining <= 1150 && complete ? bytes : 0));
                if (!drop && !probing) total += size - 40;
            }
            // Model requested GCC bursts at 1 ms intervals for 20 ms, without a full WebRTC pacer.
            if (probing && ++probeMs >= 20) { probeMs = 0; probeRate = Native.probe(gcc, true); }
        }
        delays.Sort();
        return (recovery, reduced, delays[delays.Count * 95 / 100], 100d * lost / seq, total * 8d / (restore + 18000), switches);
    }
    finally { if (gcc != 0) Native.destroy(gcc); }
}

sealed class Fast
{
    int rate = 1500000, previous = -1, bytes, count;
    double last, queue, start, prior, next;
    public int? Observe(int stamp, double now, int size)
    {
        if (previous >= 0 && stamp - previous >= 66 && stamp - previous < 330 && now - last > 70 && queue > 40)
        {
            rate = Math.Max(250000, rate / 2); next = now + 650;
            start = last = now; previous = stamp; queue = prior = 0; bytes = count = 0; return rate;
        }
        if (previous < 0 || stamp - previous > 500) { start = now; queue = prior = 0; bytes = count = 0; }
        else
        {
            queue = Math.Max(0, queue + now - last - (stamp - previous));
            bytes += size; count++;
        }
        previous = stamp; last = now;
        double span = now - start;
        if (count == 0 || span < 150 && queue - prior < 70) return null;
        double growth = queue - prior, goodput = bytes * 8000d / span;
        prior = queue; start = now; bytes = count = 0;
        if (growth > 45 && queue > 50)
        {
            rate = Math.Max(250000, (int)Math.Min(rate * 0.75, goodput * 0.75));
            next = now + 550;
        }
        else if (now >= next && queue < 32 && growth < 16 && goodput > rate * 0.8)
        {
            rate = Math.Min(4000000, (int)(rate * (rate < 1350000 ? 1.55 : 1.12)));
            next = now + 250;
        }
        else return null;
        return rate;
    }
}

static class Native
{
    [DllImport("gcc_lab")] public static extern nint create();
    [DllImport("gcc_lab")] public static extern void destroy(nint p);
    [DllImport("gcc_lab")] public static extern long tick(nint p, long t);
    [DllImport("gcc_lab")] public static extern long probe(nint p, [MarshalAs(UnmanagedType.I1)] bool done);
    [DllImport("gcc_lab")] public static extern void send_packet(nint p, long t, long size, long seq, [MarshalAs(UnmanagedType.I1)] bool probing);
    [DllImport("gcc_lab")] public static extern void ack(nint p, long t);
}
