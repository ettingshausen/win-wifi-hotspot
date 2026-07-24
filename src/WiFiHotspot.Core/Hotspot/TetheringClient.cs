namespace WiFiHotspot.Core.Hotspot;

public class TetheringClient
{
    public string MacAddress { get; init; } = "";
    public string HostName { get; init; } = "";
    public string IpAddress { get; init; } = "";
    public DateTime ConnectedAt { get; init; } = DateTime.Now;

    public override string ToString() => $"{HostName} ({MacAddress})";
}
