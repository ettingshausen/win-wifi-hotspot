using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WiFiHotspot.Core.Dhcp;
using WiFiHotspot.Core.Orchestration;

namespace WiFiHotspot.ViewModels;

public partial class ConnectedDevicesViewModel : ObservableObject
{
    private readonly IHotspotOrchestrator _orchestrator;
    private readonly System.Timers.Timer _refreshTimer;

    [ObservableProperty]
    private string _deviceCountText = "";

    public ObservableCollection<DeviceDisplayItem> Devices { get; } = new();

    public ConnectedDevicesViewModel(IHotspotOrchestrator orchestrator)
    {
        _orchestrator = orchestrator;

        // Refresh device list every 5 seconds
        _refreshTimer = new System.Timers.Timer(5000);
        _refreshTimer.Elapsed += (_, _) => RefreshDevices();
        _refreshTimer.Start();
    }

    private void RefreshDevices()
    {
        var leases = _orchestrator.GetConnectedDevices();

        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            Devices.Clear();
            foreach (var lease in leases)
            {
                Devices.Add(new DeviceDisplayItem
                {
                    IpAddress = lease.AssignedIp.ToString(),
                    MacAddress = lease.ClientId,
                    Hostname = string.IsNullOrEmpty(lease.Hostname) ? "(未知)" : lease.Hostname,
                });
            }
            DeviceCountText = $"({Devices.Count} 台设备)";
        });
    }

    public class DeviceDisplayItem
    {
        public string IpAddress { get; init; } = "";
        public string MacAddress { get; init; } = "";
        public string Hostname { get; init; } = "";
    }
}
