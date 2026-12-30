using System;

namespace Unison.Machine;

/// <summary>Benchmark baseline for a 90 kHz video clock. Measure growing queue delay without assuming synchronized clocks.</summary>
internal sealed class VideoFeedback
{
    private uint? previous;
    private double lastArrival;
    private double backlog;
    private double nextChange;
    private int rate = 1500000;

    private double windowStart, windowDelay;
    private double nextBackoff;
    private long delivered;
    private int frames, cleanWindows, elevatedWindows;

    /// <summary>Estimate throughput while a continuous desktop stream is falling behind.</summary>
    public int? ObserveDesktop(uint timestamp, TimeSpan arrival, int bytes)
    {
        double now = arrival.TotalMilliseconds;
        uint delta = unchecked(timestamp - previous.GetValueOrDefault(timestamp));
        if (previous != null && (delta == 0 || delta > int.MaxValue))
            return null;
        bool reset = previous == null || delta > 90000;
        previous = timestamp;
        double elapsed = now - lastArrival;
        lastArrival = now;
        if (reset)
        {
            backlog = windowDelay = 0;
            windowStart = now;
            delivered = frames = cleanWindows = elevatedWindows = 0;
            return null;
        }
        backlog = Math.Max(0, backlog + elapsed - delta / 90d);
        delivered += bytes;
        frames++;
        double span = now - windowStart;
        if (span < 220 || frames < 3) return null;
        double goodput = delivered * 8000d / span;
        double growth = backlog - windowDelay;
        cleanWindows = backlog < 20 && growth < 12 && frames >= 5 ? Math.Min(3, cleanWindows + 1) : 0;
        elevatedWindows = backlog >= 100 && growth >= 15 ? elevatedWindows + 1 : 0;
        windowDelay = backlog;
        windowStart = now;
        delivered = frames = 0;
        int target = rate;
        bool severe = growth >= 65 && backlog >= 85;
        // A one-off stall can leave a permanent offset between the two clocks.
        // Only continued growth is evidence that the sender still exceeds capacity.
        bool sustained = elevatedWindows >= 2;
        if (severe || (sustained && now >= nextBackoff))
        {
            // Reserve capacity for packet headers, bursts and draining queued frames.
            // Dampen repeated reductions within one RTT unless measured goodput is sharply lower.
            if (severe && now < nextBackoff)
            {
                int proposed = Math.Max(250000, (int)(goodput * 0.72));
                if (proposed < rate * 0.85)
                    target = proposed;
            }
            else
            {
                target = Math.Max(250000, (int)Math.Min(rate * 0.75, goodput * 0.72));
            }
            if (target < rate)
            {
                nextChange = now + 2000;
                nextBackoff = now + 450;
                elevatedWindows = 0;
            }
        }
        else if (now >= nextChange && backlog < 35)
        {
            // Use fixed recovery steps below the full-resolution threshold, speeding up
            // only after several clean windows without jitter or queue growth.
            bool recovering = rate < 1350000 && cleanWindows >= 3;
            target = Math.Min(4000000, rate + (recovering ? 100000 : rate / 10));
            nextChange = now + (recovering ? 750 : 1500);
        }
        if (target == rate) return null;
        rate = target;
        return target;
    }

    /// <summary>Returns a new target in bits per second when feedback is due. Supply monotonic arrival times.</summary>
    public int? Observe(uint timestamp, TimeSpan arrival)
    {
        double now = arrival.TotalMilliseconds;
        uint delta = unchecked(timestamp - previous.GetValueOrDefault(timestamp));
        if (previous != null && (delta == 0 || delta > int.MaxValue))
            return null;
        bool reset = previous == null || delta > 90000 * 3;
        previous = timestamp;
        double elapsed = now - lastArrival;
        lastArrival = now;
        if (reset)
        {
            backlog = 0;
            nextChange = now + 1000;
            return null;
        }
        backlog = Math.Max(0, backlog + elapsed - delta / 90d);
        if (now < nextChange)
            return null;

        int target = rate;
        if (backlog >= 120)
            target = Math.Max(250000, rate * 2 / 3);
        else if (backlog <= 30)
            target = Math.Min(4000000, rate + rate / 10);
        nextChange = now + (target < rate ? 500 : 1500);
        if (target == rate)
            return null;
        rate = target;
        return target;
    }
}
