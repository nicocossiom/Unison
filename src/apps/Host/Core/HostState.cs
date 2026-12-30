using System;

namespace Unison.Host;

/// <summary>A connection to the host: a driver, a screen viewer, a control channel or a relay to an app.</summary>
/// <param name="Kind">Driver, Viewer, Control or Relay.</param>
/// <param name="From">The address and port it came from.</param>
/// <param name="Since">When it connected, in local time.</param>
internal sealed record HostConnection(string Kind, string From, DateTime Since);

/// <summary>
/// Whether the host is paused: it takes no new drivers or viewers and launches nothing, while those connected go on.
/// </summary>
internal static class HostState
{
    private static volatile bool _paused;

    public static bool Paused
    {
        get => _paused;
        set
        {
            if (_paused == value)
                return;
            _paused = value;
            HostLog.Write(value ? "Paused: no new drivers, viewers or launches" : "Resumed");
        }
    }
}
