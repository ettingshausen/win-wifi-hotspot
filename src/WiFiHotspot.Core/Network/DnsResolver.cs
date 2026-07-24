using System.Net;
using System.Net.NetworkInformation;

namespace WiFiHotspot.Core.Network;

public class DnsResolver
{
    public IReadOnlyList<IPAddress> GetDnsServers(string adapterId)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => n.Id == adapterId);

        if (nic is null) return Array.Empty<IPAddress>();

        var dnsAddresses = nic.GetIPProperties().DnsAddresses;
        return dnsAddresses
            .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .ToList();
    }

    public IReadOnlyList<IPAddress> GetDefaultDnsServers()
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .OrderByDescending(n => n.Speed)
            .FirstOrDefault();

        if (nic is null)
        {
            // Fallback to public DNS
            return new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("114.114.114.114") };
        }

        return GetDnsServers(nic.Id);
    }
}
