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

    /// <summary>
    /// 下拉框/列表中展示的名称：名字 + IP，方便区分同名网卡。
    /// </summary>
    public string DisplayName => string.IsNullOrEmpty(IpAddress) ? Name : $"{Name} ({IpAddress})";

    public override string ToString() => $"{Name} ({Type}, {IpAddress})";
}
