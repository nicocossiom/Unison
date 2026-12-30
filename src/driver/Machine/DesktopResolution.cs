namespace Unison.Machine;

/// <summary>Choose Auto resolution independently of the per-frame encoder target.</summary>
internal sealed class DesktopResolution
{
    internal int Percent { get; private set; } = 100;
    private double last = -1, first = -1, lastUpgradeToFull = -1;
    private double low, constrained, medium, high;
    private int failedFullUpgrades;

    internal void Observe(int bitrate, double nowMs)
    {
        if (first < 0) first = nowMs;
        double elapsed = nowMs - last;
        if (last < 0 || elapsed > 1000)
        {
            // An idle desktop cannot confirm a pending resize.
            low = constrained = medium = high = 0;
            elapsed = 0;
        }
        last = nowMs;
        low = bitrate < 700000 ? low + elapsed : 0;
        constrained = bitrate < 1100000 ? constrained + elapsed : 0;
        medium = bitrate >= 780000 ? medium + elapsed : 0;
        high = bitrate >= 1350000 ? high + elapsed : 0;

        if (Percent == 100 && lastUpgradeToFull >= 0 && nowMs - lastUpgradeToFull >= 8000)
            failedFullUpgrades = 0;

        // A medium link can alternate between sharp cuts and short probes.
        // Prefer 540p until the low or high estimate persists, and lengthen the
        // 540p -> 720p hold after a failed upgrade so marginal links do not oscillate.
        // Bypass 540p on recovery from a long, uninterrupted low-bandwidth period.
        // Pressure during the low-rate startup ramp already establishes that
        // the smallest tier is needed. Avoid opening an intermediate encoder.
        int fullHold = Percent == 50 ? 175 : failedFullUpgrades > 0 ? 4000 : 1750;
        if (low >= 4000 || (nowMs - first < 2100 && low >= 650))
        {
            Percent = 50;
            failedFullUpgrades = 0;
        }
        else if (Percent == 100 && constrained >= 750)
        {
            if (lastUpgradeToFull >= 0 && nowMs - lastUpgradeToFull < 8000)
                failedFullUpgrades++;
            Percent = 75;
            high = 0;
        }
        else if (Percent < 100 && high >= fullHold)
        {
            lastUpgradeToFull = nowMs;
            Percent = 100;
            constrained = 0;
        }
        else if (Percent == 50 && medium >= 900)
        {
            Percent = 75;
        }
    }
}
