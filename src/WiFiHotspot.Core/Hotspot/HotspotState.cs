namespace WiFiHotspot.Core.Hotspot;

public class HotspotState
{
    public bool IsRunning { get; set; }
    public string Ssid { get; set; } = "";
    public string AdapterName { get; set; } = "";
    public int ConnectedClients { get; set; }
    public string HotspotAdapterIp { get; set; } = "";
    public string HotspotAdapterName { get; set; } = "";

    public static HotspotState Stopped => new() { IsRunning = false };
}
