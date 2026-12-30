using System;
using Agash.StreamTransport.WebRtc;

// Lab-only rate policy. Limit the duration of a probe on a slow link. A resize
// is never requested here and the controller doesn't know the canvas dimensions.
internal sealed class DesktopRate
{
    private long start, bytes, previous, priorBytes, priorElapsed;
    private long limitedSince = -1;
    private int ramp = 1_500_000;

    public int Update(long nowUs, ReadOnlySpan<PacketResult> packets, long estimate)
    {
        foreach (var packet in packets)
            if (packet.Received) bytes += packet.SizeBytes;

        if (estimate < 500_000 && limitedSince < 0)
        {
            limitedSince = nowUs;
            ramp = 1_375_000;
            previous = priorElapsed = 0;
        }
        long elapsed = nowUs - start;
        if (elapsed >= 100_000)
        {
            long delivered = bytes * 8_000_000 / elapsed;
            long sustained = Math.Min(previous, delivered);
            if (sustained >= ramp * 0.85)
                ramp = Math.Min(4_000_000, ramp + ramp / 5);
            // Combine adjacent windows so frame boundaries do not split a probe.
            if (priorElapsed > 0 && (bytes + priorBytes) * 8_000_000 >= 560_000 * (elapsed + priorElapsed) && estimate >= 800_000)
                limitedSince = -1;
            priorBytes = bytes;
            priorElapsed = elapsed;
            previous = delivered;
            bytes = 0;
            start = nowUs;
        }

        // Give the bottleneck time to drain between probes. Always honour a
        // lower SCReAM estimate, including during a probe.
        int cap = limitedSince < 0 ? ramp :
            (nowUs - limitedSince) % 800_000 < 300_000 ? 600_000 : 250_000;
        return (int)Math.Clamp(estimate, 250_000, cap);
    }
}
