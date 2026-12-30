using System;

namespace Unison.Machine;

/// <summary>Lower the Auto ceiling under congestion. Separate recovery thresholds avoid oscillation.</summary>
internal sealed class DesktopDelivery
{
    private double _rampStartMs = -1;
    private int _sentFrames;
    private double _budgetBytes = 12000;
    private double _lastSendMs = -1;

    private readonly DesktopResolution resolution = new();
    internal int Percent => resolution.Percent;

    internal void Observe(int bitrate, double nowMs) => resolution.Observe(bitrate, nowMs);

    internal ScreenRequest Limit(ScreenRequest request)
    {
        int Scale(int value) => value <= 0 ? 0 : Math.Max(1, (int)((long)value * Percent / 100));
        return request.Adaptive ? request with { MaxWidth = Scale(request.MaxWidth), MaxHeight = Scale(request.MaxHeight) } : request;
    }

    /// <summary>
    /// Target encoder bitrate in bits per second. In Auto mode, anchors the initial three-step ramp
    /// to the first sent frame rather than encoder startup so slow hardware initialization cannot
    /// skip the low-rate probe and flood a constrained link.
    /// </summary>
    internal int TargetBitrate(ScreenRequest request, int peerBitrate, double nowMs)
    {
        if (!request.Adaptive)
            return peerBitrate;
        int cap;
        if (_rampStartMs < 0)
        {
            cap = 350000;
        }
        else
        {
            double elapsed = Math.Max(0, nowMs - _rampStartMs);
            if (elapsed < 700 || (_sentFrames < 10 && elapsed < 3000))
                cap = 350000;
            else if (elapsed < 1400 || (_sentFrames < 20 && elapsed < 4000))
                cap = 600000;
            else if (elapsed < 2100 || (_sentFrames < 30 && elapsed < 5000))
                cap = 950000;
            else
                cap = int.MaxValue;
        }
        return Math.Min(peerBitrate, cap);
    }

    /// <summary>
    /// Records an encoded frame sent over the wire and returns any extra pacing delay (ms)
    /// needed only when an adaptive encoder overshoots its target bitrate beyond the burst budget.
    /// Returns 0 for fixed-settings streams and for compliant or direct high-bitrate streams.
    /// </summary>
    internal double RecordSent(ScreenRequest request, int bytes, int targetBitrate, double nowMs)
    {
        if (_rampStartMs < 0)
            _rampStartMs = nowMs;
        _sentFrames++;
        if (!request.Adaptive || targetBitrate <= 0)
            return 0;
        double rateBytesPerSec = targetBitrate / 8.0;
        // Keep tight burst budgets on constrained links so periodic keyframes are paced
        // instead of stacking behind subsequent P-frames, without throttling direct LAN streams.
        double maxBurst = targetBitrate < 1_800_000
            ? Math.Max(6000.0, rateBytesPerSec * 0.14)
            : Math.Max(12000.0, rateBytesPerSec * 0.25);
        if (_lastSendMs < 0)
            _budgetBytes = maxBurst;
        else
        {
            double dtSeconds = Math.Max(0, (nowMs - _lastSendMs) / 1000.0);
            _budgetBytes = Math.Min(maxBurst, _budgetBytes + dtSeconds * rateBytesPerSec);
        }
        _lastSendMs = nowMs;
        _budgetBytes -= bytes;
        if (_budgetBytes >= 0)
            return 0;
        double overshootMs = (-_budgetBytes / rateBytesPerSec) * 1000.0;
        return Math.Min(120.0, overshootMs);
    }
}
