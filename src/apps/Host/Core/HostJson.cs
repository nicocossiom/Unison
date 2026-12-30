using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unison.Machine;

namespace Unison.Host;

internal sealed record HostAnnouncement(string Host, string Computer, int Port, int Version);

internal sealed record HostConnectionInfo(string Name, string Address, string Key, string Fingerprint)
{
    /// <summary>This computer's IPv4 addresses on networks that are up, loopback left out.</summary>
    internal static string[] Addresses() =>
        [
            .. NetworkInterface
                .GetAllNetworkInterfaces()
                .Where(network =>
                    network.OperationalStatus == OperationalStatus.Up && network.NetworkInterfaceType != NetworkInterfaceType.Loopback
                )
                .SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address.Address))
                .Select(address => address.Address.ToString()),
        ];

    internal static string Export(HostSettings settings, HostServer server, bool indented, string? address = null)
    {
        var info = new HostConnectionInfo(
            Environment.MachineName,
            address ?? $"{Environment.MachineName}:{settings.Port}",
            settings.Key ?? "",
            server.Fingerprint
        );
        return JsonSerializer.Serialize(info, indented ? HostJson.Default.HostConnectionInfo : Compact.HostConnectionInfo);
    }

    private static readonly HostJson Compact = new(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true
)]
[JsonSerializable(typeof(HostConnectionInfo))]
[JsonSerializable(typeof(HostSettings))]
[JsonSerializable(typeof(List<CatalogueApp>))]
[JsonSerializable(typeof(HostAnnouncement))]
internal partial class HostJson : JsonSerializerContext { }
