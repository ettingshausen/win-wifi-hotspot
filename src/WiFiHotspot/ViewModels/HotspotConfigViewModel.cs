using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WiFiHotspot.Core.Hotspot;
using WiFiHotspot.Core.Network;

namespace WiFiHotspot.ViewModels;

public partial class HotspotConfigViewModel : ObservableObject
{
    [ObservableProperty]
    private string _ssid = "WiFiHotspot";

    [ObservableProperty]
    private string _password = "12345678";

    [ObservableProperty]
    private NetworkAdapter? _selectedAdapter;

    [ObservableProperty]
    private string _selectedBand = "自动";

    [ObservableProperty]
    private bool _proxyEnabled;

    public ObservableCollection<NetworkAdapter> AvailableAdapters { get; } = new();
    public ObservableCollection<string> AvailableBands { get; } = new() { "自动", "2.4 GHz", "5 GHz" };
}
