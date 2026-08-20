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
    private string _selectedChannel = "自动";

    [ObservableProperty]
    private bool _proxyEnabled;

    public ObservableCollection<NetworkAdapter> AvailableAdapters { get; } = new();
    public ObservableCollection<string> AvailableBands { get; } = new() { "自动", "2.4 GHz", "5 GHz" };
    public ObservableCollection<string> AvailableChannels { get; } = new() { "自动" };

    public HotspotConfigViewModel()
    {
        UpdateAvailableChannels();
    }

    partial void OnSelectedBandChanged(string value)
    {
        UpdateAvailableChannels();
    }

    private void UpdateAvailableChannels()
    {
        AvailableChannels.Clear();
        AvailableChannels.Add("自动");

        if (SelectedBand == "2.4 GHz")
        {
            AvailableChannels.Add("1");
            AvailableChannels.Add("6");
            AvailableChannels.Add("11");
        }
        else if (SelectedBand == "5 GHz")
        {
            AvailableChannels.Add("36");
            AvailableChannels.Add("40");
            AvailableChannels.Add("44");
            AvailableChannels.Add("48");
            AvailableChannels.Add("149");
            AvailableChannels.Add("153");
            AvailableChannels.Add("157");
            AvailableChannels.Add("161");
        }

        // Reset channel selection if not available in new band
        if (!AvailableChannels.Contains(SelectedChannel))
        {
            SelectedChannel = "自动";
        }
    }

    public WifiBand GetWifiBand() => SelectedBand switch
    {
        "2.4 GHz" => WifiBand.TwoPointFourGhz,
        "5 GHz" => WifiBand.FiveGhz,
        _ => WifiBand.Auto,
    };

    public int? GetChannel()
    {
        if (SelectedChannel == "自动" || string.IsNullOrEmpty(SelectedChannel))
            return null;
        return int.TryParse(SelectedChannel, out var ch) ? ch : null;
    }
}
