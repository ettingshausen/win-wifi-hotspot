using System.Net;
using System.Net.NetworkInformation;

namespace WiFiHotspot.Core.Network;

public class NetworkAdapterEnumerator
{
    public IReadOnlyList<NetworkAdapter> EnumerateAdapters()
    {
        var adapters = new List<NetworkAdapter>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            var props = nic.GetIPProperties();
            var ipv4 = props.UnicastAddresses
                .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);

            var gateway = props.GatewayAddresses
                .FirstOrDefault(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);

            adapters.Add(new NetworkAdapter
            {
                Id = nic.Id,
                Name = nic.Name,
                Description = nic.Description,
                Type = GetAdapterType(nic.NetworkInterfaceType),
                Status = nic.OperationalStatus.ToString(),
                IpAddress = ipv4?.Address.ToString() ?? "",
                SubnetMask = ipv4?.IPv4Mask.ToString() ?? "",
                GatewayAddress = gateway?.Address.ToString() ?? "",
                MacAddress = FormatMac(nic.GetPhysicalAddress()),
            });
        }

        return adapters;
    }

    public IReadOnlyList<NetworkAdapter> EnumerateShareableAdapters()
    {
        return EnumerateAdapters()
            .Where(a => a.IsUp
                && !string.IsNullOrEmpty(a.IpAddress)
                && a.Type is "Ethernet" or "WiFi"
                && !a.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                && !a.Name.Contains("Loopback", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static string GetAdapterType(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Ethernet => "Ethernet",
        NetworkInterfaceType.Wireless80211 => "WiFi",
        NetworkInterfaceType.Loopback => "Loopback",
        NetworkInterfaceType.Tunnel => "Tunnel",
        _ => type.ToString()
    };

    private static string FormatMac(PhysicalAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 0) return "";
        return string.Join(":", bytes.Select(b => b.ToString("X2")));
    }
}
