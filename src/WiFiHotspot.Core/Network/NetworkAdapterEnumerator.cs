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
            .Where(IsShareableSource)
            .ToList();
    }

    private static bool IsShareableSource(NetworkAdapter a)
    {
        if (!a.IsUp) return false;
        if (string.IsNullOrEmpty(a.IpAddress)) return false;
        // APIPA (169.254.x.x) 表示链路正常但没有 IP（无 DHCP），不是可分享的互联网源
        if (a.IpAddress.StartsWith("169.254.", StringComparison.Ordinal)) return false;
        if (a.Type is not ("Ethernet" or "WiFi")) return false;

        // Hyper-V 内部交换机（vEthernet (Default Switch)）只服务虚拟机，没有互联网，不作为共享源
        if (a.Name.Contains("Default Switch", StringComparison.OrdinalIgnoreCase)) return false;
        // Wi-Fi Direct / 虚拟 AP 适配器（名录 "Local Area Connection*"、Microsoft Wi-Fi Direct Virtual Adapter），不是互联网源
        if (a.Name.StartsWith("Local Area Connection", StringComparison.OrdinalIgnoreCase)) return false;
        if (a.Description.Contains("Virtual Adapter", StringComparison.OrdinalIgnoreCase)) return false;
        // 蓝牙 PAN 链路不可靠，不作为共享源
        if (a.Name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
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
