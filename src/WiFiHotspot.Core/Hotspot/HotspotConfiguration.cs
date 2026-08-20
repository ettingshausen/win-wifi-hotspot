namespace WiFiHotspot.Core.Hotspot;

public record HotspotConfiguration
{
    public string Ssid { get; init; } = "WiFiHotspot";
    public string Password { get; init; } = "12345678";
    public WifiBand Band { get; init; } = WifiBand.Auto;
    public int? Channel { get; init; } = null;
    public string SourceAdapterId { get; init; } = "";
    public string SourceAdapterName { get; init; } = "";
    public bool ProxyEnabled { get; init; } = false;
}

public enum WifiBand
{
    Auto,
    TwoPointFourGhz,
    FiveGhz
}
