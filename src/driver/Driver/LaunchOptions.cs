using System.Collections.Generic;

namespace Unison.Driver;

/// <summary>How <see cref="Computer.LaunchAsync"/> starts an app.</summary>
public sealed record LaunchOptions
{
    /// <summary>Its own arguments; the endpoint's are added.</summary>
    public IReadOnlyList<string>? Arguments { get; init; }

    /// <summary>Where it runs; the executable's folder when null.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Environment variables set for it.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>Its name in the session's timeline and report; the app's own when null.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// Whether it runs as administrator: as its host does when the host is elevated, otherwise asked of Windows, which
    /// asks the person at the computer unless its account elevates without asking.
    /// </summary>
    public bool Elevated { get; init; }
}
