using System.Net;

namespace WiFiHotspot.Core.Dhcp;

public record DhcpConfiguration
{
    public IPAddress ServerIp { get; init; } = IPAddress.Parse("192.168.137.1");
    public IPAddress SubnetMask { get; init; } = IPAddress.Parse("255.255.255.0");
    public IPAddress RangeStart { get; init; } = IPAddress.Parse("192.168.137.2");
    public IPAddress RangeEnd { get; init; } = IPAddress.Parse("192.168.137.254");
    public IPAddress Gateway { get; init; } = IPAddress.Parse("192.168.137.1");
    public IPAddress[] DnsServers { get; init; } = new[] { IPAddress.Parse("8.8.8.8") };
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromHours(8);

    /// <summary>
    /// WPAD (Web Proxy Auto-Discovery) URL for automatic proxy configuration.
    /// </summary>
    public string? WpadUrl { get; init; }

    /// <summary>
    /// Domain name (DHCP option 15) for WPAD DNS discovery.
    /// Clients will query "wpad.&lt;domain&gt;" to find the proxy.
    /// </summary>
    public string? DomainName { get; init; }

    public byte[] SubnetMaskBytes => SubnetMask.GetAddressBytes();

    /// <summary>
    /// Calculate total number of IPs in the range.
    /// </summary>
    public int RangeSize
    {
        get
        {
            var start = RangeStart.GetAddressBytes();
            var end = RangeEnd.GetAddressBytes();
            uint startInt = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(start);
            uint endInt = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(end);
            return (int)(endInt - startInt + 1);
        }
    }
}
