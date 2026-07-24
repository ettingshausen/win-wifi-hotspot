using System.Net;
using System.Net.NetworkInformation;

namespace WiFiHotspot.Core.Network;

public class NetworkAdapter
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Type { get; init; } = "Unknown";
    public string Status { get; init; } = "Unknown";
    public string IpAddress { get; init; } = "";
    public string SubnetMask { get; init; } = "";
    public string GatewayAddress { get; init; } = "";
    public string MacAddress { get; init; } = "";
    public bool IsUp => Status == "Up";

    public override string ToString() => $"{Name} ({Type}, {IpAddress})";
}
