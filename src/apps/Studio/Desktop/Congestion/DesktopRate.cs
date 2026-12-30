using System;
using Agash.StreamTransport.WebRtc;

namespace Unison.Studio.Desktop;

// Guard SCReAM against burst overreaction, 500 kbps probe spikes and 1500 kbps
// resolution oscillation while keeping recovery fast. A resize is never
// requested here and the controller doesn't know the canvas dimensions.
internal sealed class DesktopRate
{
    private const int MinRate = 250_000;
    private const int MaxRate = 4_000_000;
    private const int SlowCapThreshold = 760_000;
    private const int MediumCapLimit = 2_100_000;
    private const int ProbeRate = 680_000; // Keep probes below the 700 kbps low-tier exit.
    private const int ConfirmRate = 610_000;

    // 4-slot sliding window (~50 ms per slot -> ~200 ms window evaluated every 50 ms).
    private readonly long[] winBytes = new long[4];
    private readonly long[] winElapsed = new long[4];
    private int winIndex, winCount;
    private long start = -1, bytes, lastWindowBps, prevWindowBps;

    private long minRttUs = long.MaxValue;
    private long minRttUpdatedUs;
    private long limitedSince = -1;
    private long probeStart = -1, nextProbe;
    private int probeHighQueueTicks;

    private long bottleneckBps;
    private int ceiling;
    private long mediumProbeStart = -1, nextMediumProbe;
    private int mediumProbeHighQueueTicks;
    private int failedMediumProbes;

    private long recoveryBoostUntil;
    private int congestedTicks;
    private long pressureSince = -1;
    private int ramp = 1_500_000;

    public int Update(long nowUs, ReadOnlySpan<PacketResult> packets, long estimate, long queueUs)
    {
        if (start < 0) start = nowUs;

        int lost = 0;
        long batchMaxRtt = 0;
        bool anyReceived = false;
        foreach (var packet in packets)
        {
            if (packet.Received)
            {
                bytes += packet.SizeBytes;
                long rtt = packet.ReceiveTimeMicros - packet.SendTimeMicros;
                if (rtt > 0)
                {
                    anyReceived = true;
                    if (rtt > batchMaxRtt) batchMaxRtt = rtt;
                    if (rtt < minRttUs)
                    {
                        minRttUs = rtt;
                        minRttUpdatedUs = nowUs;
                    }
                }
            }
            else
            {
                lost++;
            }
        }

        // Allow minRttUs to drift up slowly (200 ppm) so clock drift or route changes do not pin it forever.
        if (minRttUs != long.MaxValue && nowUs > minRttUpdatedUs)
        {
            long drift = (nowUs - minRttUpdatedUs) / 5000;
            if (drift > 0)
            {
                minRttUs += drift;
                minRttUpdatedUs += drift * 5000;
            }
        }

        long instQueueUs = anyReceived && minRttUs != long.MaxValue
            ? Math.Max(0, batchMaxRtt - minRttUs)
            : queueUs;

        // Instantaneous queue indicates the bottleneck pipe is actively full right now
        // (unlike smoothed queueUs, which stays elevated while draining after a cut).
        bool pipeFull = instQueueUs >= 70_000 || lost > 0;
        bool congested = queueUs >= 65_000 || instQueueUs >= 85_000;
        if (congested) congestedTicks++;
        else if (queueUs < 45_000 && instQueueUs < 55_000) congestedTicks = 0;

        // Keep responding to the live estimate, but require persistent pressure
        // before latching a low ceiling after a successful upgrade.
        if (!pipeFull && queueUs < 55_000) pressureSince = -1;
        else if (pressureSince < 0) pressureSince = nowUs;
        bool CanLatchCeiling() => nowUs >= recoveryBoostUntil ||
            (pressureSince >= 0 && nowUs - pressureSince >= 200_000);

        long elapsed = nowUs - start;
        if (elapsed > 1_500_000)
        {
            // Reanchor delivery window after an idle pause so silence is not misread as low capacity.
            start = nowUs;
            bytes = 0;
            winCount = 0;
            lastWindowBps = prevWindowBps = 0;
            congestedTicks = 0;
            elapsed = 0;
        }
        if (elapsed >= 50_000)
        {
            long slotBps = bytes * 8_000_000 / elapsed;
            winBytes[winIndex] = bytes;
            winElapsed[winIndex] = elapsed;
            winIndex = (winIndex + 1) % winBytes.Length;
            if (winCount < winBytes.Length) winCount++;

            long sum100B = 0, sum100E = 0, sum200B = 0, sum200E = 0;
            for (int i = 0; i < winCount; i++)
            {
                int idx = (winIndex - 1 - i + winBytes.Length) % winBytes.Length;
                if (sum100E < 95_000)
                {
                    sum100B += winBytes[idx];
                    sum100E += winElapsed[idx];
                }
                sum200B += winBytes[idx];
                sum200E += winElapsed[idx];
                if (sum200E >= 190_000) break;
            }
            bool has200 = sum200E >= 190_000;
            long windowBps = sum200E > 0 ? sum200B * 8_000_000 / sum200E : slotBps;
            long activeBps = sum100E > 0 ? Math.Max(windowBps, sum100B * 8_000_000 / sum100E) : windowBps;

            if (limitedSince < 0 && ceiling == 0 && has200)
            {
                long sustained = Math.Min(prevWindowBps, windowBps);
                // A short SCReAM cut after a keyframe should not resize a stream
                // that was just delivering well above the medium tier.
                if (sustained > MediumCapLimit && !pipeFull && queueUs < 35_000)
                    recoveryBoostUntil = Math.Max(recoveryBoostUntil, nowUs + 1_250_000);
                if (sustained >= ramp * 0.85 || (queueUs < 35_000 && estimate >= ramp && sustained >= ramp * 0.65))
                    ramp = Math.Min(MaxRate, ramp + ramp / 10);
            }

            // Sample bottleneck capacity only while the pipe is actually full so our own
            // drain rate cannot masquerade as a 500 kbps link. Require both the current
            // slot and 200 ms window to fall before resetting downward so light P-frames
            // ahead of a keyframe do not underestimate a 1500 kbps link.
            if (pipeFull && CanLatchCeiling() && has200 && activeBps > 0)
            {
                if (bottleneckBps == 0 || (windowBps < bottleneckBps * 0.72 && slotBps < bottleneckBps * 0.72))
                    bottleneckBps = activeBps;
                else
                    bottleneckBps = (bottleneckBps * 3 + activeBps) / 4;

                if (bottleneckBps < SlowCapThreshold)
                {
                    EnterLimited(nowUs);
                }
                else if (limitedSince < 0 && bottleneckBps <= MediumCapLimit && (congestedTicks >= 2 || ceiling > 0))
                {
                    ApplyMediumCeiling(nowUs);
                }
            }
            else if (pipeFull && CanLatchCeiling() && slotBps > 0 && slotBps < SlowCapThreshold && !has200 && queueUs >= 65_000)
            {
                bottleneckBps = slotBps;
                EnterLimited(nowUs);
            }

            // Confirm recovery over a ~200 ms sliding window when queue delay is low.
            bool clearBurst = activeBps >= 850_000 && windowBps >= 500_000 && queueUs < 35_000 && instQueueUs < 45_000;
            bool sustainedDelivery = queueUs < 50_000 && instQueueUs < 80_000 && estimate >= 800_000 && windowBps >= ConfirmRate;
            if (limitedSince >= 0 && has200 && !pipeFull && (clearBurst || sustainedDelivery))
            {
                limitedSince = -1;
                probeStart = -1;
                probeHighQueueTicks = 0;
                mediumProbeStart = -1;
                failedMediumProbes = 0;
                ceiling = 0;
                bottleneckBps = 0;
                ramp = 1_500_000;
                recoveryBoostUntil = nowUs + 2_000_000;
            }
            else if (ceiling > 0 && mediumProbeStart >= 0 && has200 && queueUs < 45_000 && instQueueUs < 75_000 &&
                windowBps >= bottleneckBps * 1.08)
            {
                ceiling = 0;
                bottleneckBps = 0;
                mediumProbeStart = -1;
                mediumProbeHighQueueTicks = 0;
                failedMediumProbes = 0;
                ramp = (int)Math.Clamp(Math.Max(1_500_000, windowBps), 1_500_000, MaxRate);
            }

            prevWindowBps = lastWindowBps;
            lastWindowBps = windowBps;
            bytes = 0;
            start = nowUs;
        }

        // Handle sudden severe SCReAM cuts before the sliding window updates.
        if (estimate < 500_000 && limitedSince < 0 && CanLatchCeiling())
        {
            long currentBps = elapsed >= 20_000 ? bytes * 8_000_000 / elapsed : 0;
            long observed = bottleneckBps > 0 ? bottleneckBps : Math.Max(lastWindowBps, currentBps);
            if (observed > MediumCapLimit)
            {
                // High-capacity link saw a transient SCReAM cut (e.g. keyframe + jitter);
                // do not trap it in 250 kbps slow mode unless congested delivery actually drops.
            }
            else if (ceiling > 0 && observed >= SlowCapThreshold)
            {
                // Already bounded by a medium ceiling; demote only on full-pipe low delivery.
            }
            else if (observed >= SlowCapThreshold)
            {
                if (bottleneckBps == 0) bottleneckBps = observed;
                ApplyMediumCeiling(nowUs);
            }
            else if (observed > 0 || queueUs >= 65_000 || lost > 0)
            {
                EnterLimited(nowUs);
            }
        }

        // Slow-link state: short 260 ms probes fill a 200 ms sliding window on the first
        // try when restored while keeping 500 kbps probe duty cycle low and queue-aborted.
        if (limitedSince >= 0)
        {
            if (probeStart >= 0)
            {
                if (nowUs - probeStart >= 75_000 && (instQueueUs >= 58_000 || queueUs >= 48_000))
                    probeHighQueueTicks++;
                else
                    probeHighQueueTicks = 0;

                bool queueSpiked = probeHighQueueTicks >= 2 || instQueueUs >= 80_000 || queueUs >= 55_000 || lost > 0;
                if (queueSpiked || nowUs - probeStart >= 260_000)
                {
                    probeStart = -1;
                    probeHighQueueTicks = 0;
                    nextProbe = nowUs + 520_000;
                }
            }
            else if (nowUs >= nextProbe &&
                ((queueUs < 35_000 && instQueueUs < 50_000) || nowUs >= nextProbe + 250_000))
            {
                probeStart = nowUs;
                probeHighQueueTicks = 0;
            }

            int cap = probeStart >= 0 ? ProbeRate : MinRate;
            return (int)Math.Clamp(estimate, MinRate, cap);
        }

        // Medium-link state (e.g. ~1500 kbps): hold cleanly below the bottleneck to absorb
        // periodic keyframes without triggering 540p <-> 720p oscillation, probing briefly
        // every few seconds to detect if bandwidth opens up.
        if (ceiling > 0)
        {
            if (mediumProbeStart >= 0)
            {
                if (nowUs - mediumProbeStart >= 75_000 && (instQueueUs >= 70_000 || queueUs >= 55_000))
                    mediumProbeHighQueueTicks++;
                else
                    mediumProbeHighQueueTicks = 0;

                bool probeCongested = mediumProbeHighQueueTicks >= 2 || queueUs >= 65_000 || lost > 0;
                if (probeCongested || nowUs - mediumProbeStart >= 260_000)
                {
                    mediumProbeStart = -1;
                    mediumProbeHighQueueTicks = 0;
                    failedMediumProbes++;
                    long cooldown = Math.Min(8_000_000, 4_500_000 + failedMediumProbes * 1_000_000L);
                    nextMediumProbe = nowUs + cooldown;
                }
            }
            else if (nowUs >= nextMediumProbe && queueUs < 35_000 && instQueueUs < 55_000)
            {
                mediumProbeStart = nowUs;
                mediumProbeHighQueueTicks = 0;
            }

            if (mediumProbeStart >= 0)
                return (int)Math.Min(MaxRate, Math.Max(ceiling + 300_000, bottleneckBps * 112 / 100));

            int drainFloor = (int)Math.Clamp(bottleneckBps * 55 / 100, 750_000, ceiling);
            if (queueUs >= 60_000 || instQueueUs >= 95_000)
                return Math.Clamp((int)estimate, drainFloor, ceiling);
            return ceiling;
        }

        // Unconstrained state: preserve direct quality and prevent a single keyframe or
        // jitter burst on a high-capacity link from dipping below the Host's 540p threshold.
        int target = (int)Math.Clamp(estimate, MinRate, ramp);
        if (!CanLatchCeiling() && queueUs < 60_000 && !pipeFull)
            target = Math.Max(target, 1_450_000);
        else if (!pipeFull && queueUs < 55_000 && lastWindowBps >= 1_600_000)
            target = Math.Max(target, 1_400_000);
        return target;
    }

    private void EnterLimited(long nowUs)
    {
        if (limitedSince < 0)
        {
            limitedSince = nowUs;
            probeStart = -1;
            probeHighQueueTicks = 0;
            nextProbe = nowUs + 550_000;
            ramp = 1_375_000;
            winCount = 0;
            lastWindowBps = prevWindowBps = 0;
        }
        ceiling = 0;
        mediumProbeStart = -1;
        mediumProbeHighQueueTicks = 0;
        failedMediumProbes = 0;
        recoveryBoostUntil = 0;
    }

    private void ApplyMediumCeiling(long nowUs)
    {
        int nextCeiling = (int)Math.Clamp(bottleneckBps * 72 / 100, 820_000, 1_250_000);
        ceiling = ceiling == 0 ? nextCeiling : (ceiling * 3 + nextCeiling) / 4;
        mediumProbeStart = -1;
        mediumProbeHighQueueTicks = 0;
        if (nextMediumProbe < nowUs + 4_500_000)
            nextMediumProbe = nowUs + 4_500_000;
        recoveryBoostUntil = 0;
    }
}
