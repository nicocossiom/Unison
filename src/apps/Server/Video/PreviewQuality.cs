namespace Unison.Server;

// One controller per viewer. Acknowledgements include delivery, decode and display.
// Only switch between complete batches. Rejoining a tier starts at its latest keyframe.
internal sealed class PreviewQuality
{
    internal int Height { get; private set; }
    private int slow, fast;
    private long healthySince, retryAfter;
    private bool first = true, disabled;

    internal void Disable()
    {
        disabled = true;
        Height = 0;
    }

    internal bool Observe(long milliseconds, long now)
    {
        if (disabled) return false;
        // The first batch may contain a full group and initialize a decoder.
        if (first)
        {
            first = false;
            return false;
        }
        slow = milliseconds >= 220 ? slow + 1 : 0;
        if (milliseconds <= 80)
        {
            if (fast++ == 0) healthySince = now;
        }
        else fast = 0;

        if (slow >= 3 && Height != 480)
        {
            Height = Height == 0 ? 720 : 480;
            retryAfter = now + 15000;
        }
        else if (Height != 0 && fast >= 24 && now - healthySince >= 8000 && now >= retryAfter)
        {
            Height = Height == 480 ? 720 : 0;
        }
        else return false;
        slow = fast = 0;
        first = true;
        return true;
    }
}
