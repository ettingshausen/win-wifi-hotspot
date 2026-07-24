using System.Net;
using System.Net.NetworkInformation;

namespace WiFiHotspot.Core.Dhcp;

public class LeaseEntry
{
    public string ClientId { get; set; } = "";
    public PhysicalAddress? MacAddress { get; set; }
    public IPAddress AssignedIp { get; set; } = IPAddress.None;
    public string Hostname { get; set; } = "";
    public DateTime LeaseStart { get; set; }
    public DateTime LeaseExpiry { get; set; }
    public LeaseState State { get; set; }

    public bool IsExpired => DateTime.UtcNow >= LeaseExpiry;
}

public enum LeaseState
{
    Offered,
    Active,
    Expired
}
