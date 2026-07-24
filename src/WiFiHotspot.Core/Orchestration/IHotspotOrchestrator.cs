using WiFiHotspot.Core.Dhcp;
using WiFiHotspot.Core.Hotspot;
using WiFiHotspot.Core.Network;

namespace WiFiHotspot.Core.Orchestration;

public interface IHotspotOrchestrator : IDisposable
{
    OrchestratorState State { get; }
    Task StartAsync(HotspotConfiguration config, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    IReadOnlyList<NetworkAdapter> GetAvailableAdapters();
    IReadOnlyList<LeaseEntry> GetConnectedDevices();
    event Action<OrchestratorState>? StateChanged;
    event Action<string>? LogMessage;
}
