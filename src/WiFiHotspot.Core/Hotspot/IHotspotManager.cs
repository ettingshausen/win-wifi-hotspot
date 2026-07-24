using CoreNetworkAdapter = WiFiHotspot.Core.Network.NetworkAdapter;

namespace WiFiHotspot.Core.Hotspot;

public interface IHotspotManager
{
    Task<bool> IsSupportedAsync();
    Task<HotspotState> GetStateAsync();
    Task ConfigureAsync(HotspotConfiguration config);
    Task StartAsync();
    Task StopAsync();
    Task<IReadOnlyList<TetheringClient>> GetConnectedClientsAsync();
    Task<string> GetHotspotAdapterIpAsync();
    IReadOnlyList<CoreNetworkAdapter> GetShareableAdapters();
    event EventHandler<HotspotState>? StateChanged;
}
