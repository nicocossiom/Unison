namespace Unison.Client;

/// <summary>How a readiness check came out.</summary>
public enum ReadinessVerdict
{
    /// <summary>Fine.</summary>
    Ok,

    /// <summary>Worth knowing; nothing is wrong.</summary>
    Note,

    /// <summary>Something may not work as expected.</summary>
    Warning,

    /// <summary>Something does not work.</summary>
    Problem,
}

/// <summary>What a readiness check looked at.</summary>
public enum ReadinessTopic
{
    /// <summary>The unison program.</summary>
    Program,

    /// <summary>The PATH.</summary>
    Path,

    /// <summary>The Studio and the host installed.</summary>
    Installed,

    /// <summary>The desktop to show apps on.</summary>
    Desktop,

    /// <summary>The .NET SDK.</summary>
    Sdk,

    /// <summary>The host's port.</summary>
    Host,

    /// <summary>The computer's own server.</summary>
    Server,

    /// <summary>A virtual machine pool of the computer's own server.</summary>
    Pool,

    /// <summary>The apps running with an automation endpoint.</summary>
    Endpoints,
}

/// <summary>One check of whether a computer is ready for testing.</summary>
/// <param name="Topic">What it looked at.</param>
/// <param name="Verdict">How it came out.</param>
/// <param name="Text">What it found.</param>
/// <param name="Todo">What to do about it; null when nothing needs doing.</param>
public sealed record ReadinessCheck(ReadinessTopic Topic, ReadinessVerdict Verdict, string Text, string? Todo = null);
