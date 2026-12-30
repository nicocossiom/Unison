namespace Unison.Protocol;

/// <summary>
/// The protocol numbers of one side of a connection. <see cref="Current"/> goes up when something is added to what the
/// two sides say; <see cref="Minimum"/> goes up with it when something is renamed or removed, so that the other side must
/// speak at least that.
/// </summary>
public sealed record ProtocolRange(int Current, int Minimum)
{
    /// <summary>Why this side and <paramref name="theirs"/> cannot talk, naming what to update; null when they can.</summary>
    /// <param name="theirs">The other side's numbers; null from a side older than protocol numbers.</param>
    /// <param name="them">The other side, as the sentence begins: "The endpoint of Sample.Demo".</param>
    /// <param name="updateThem">What to update when the other side is too old.</param>
    /// <param name="updateUs">What to update when this side is too old.</param>
    public string? Mismatch(ProtocolRange? theirs, string them, string updateThem, string updateUs) =>
        theirs is null ? $"{them} is older than protocol numbers, and this side needs protocol {Minimum} or newer: update {updateThem}."
        : theirs.Current < Minimum
            ? $"{them} speaks protocol {theirs.Current}, and this side needs {Minimum} or newer: update {updateThem}."
        : Current < theirs.Minimum ? $"{them} needs protocol {theirs.Minimum} or newer, and this side speaks {Current}: update {updateUs}."
        : null;
}
