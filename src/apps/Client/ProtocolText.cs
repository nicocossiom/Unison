using Unison.Protocol;

namespace Unison.Client;

/// <summary>Formats protocol compatibility diagnostics for Studio and the CLI.</summary>
internal static class ProtocolText
{
    internal static bool Spanish => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";

    /// <summary>Localizes a mismatch reported by the shared protocol contract.</summary>
    /// <param name="local">Protocol versions supported by this client.</param>
    /// <param name="remote">Versions reported by the peer, if available.</param>
    /// <param name="peer">Localized name of the remote component.</param>
    /// <param name="updatePeer">Component to update when the peer is too old.</param>
    /// <param name="updateClient">Component to update when the client is too old.</param>
    /// <returns>A diagnostic in the UI language, or null for compatible versions.</returns>
    internal static string? Mismatch(ProtocolRange local, ProtocolRange? remote, string peer, string updatePeer, string updateClient)
    {
        string? mismatch = local.Mismatch(remote, peer, updatePeer, updateClient);
        if (mismatch is null || !Spanish)
            return mismatch;

        if (remote is null)
            return $"{peer} no indica la versión del protocolo. Se necesita la versión {local.Minimum} o posterior. Actualiza {updatePeer}.";
        if (remote.Current < local.Minimum)
            return $"{peer} usa la versión {remote.Current} del protocolo. Se necesita la versión {local.Minimum} o posterior. Actualiza {updatePeer}.";
        return $"{peer} requiere la versión {remote.Minimum} del protocolo o posterior. Este programa usa la versión {local.Current}. Actualiza {updateClient}.";
    }
}
