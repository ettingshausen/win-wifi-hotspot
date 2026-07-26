using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace WiFiHotspot.ViewModels;

public partial class StatusViewModel : ObservableObject
{
    private static readonly Brush RunningBrush;
    private static readonly Brush StoppedBrush;

    static StatusViewModel()
    {
        RunningBrush = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
        RunningBrush.Freeze();
        StoppedBrush = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        StoppedBrush.Freeze();
    }

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private string _adapterName = "-";

    [ObservableProperty]
    private string _clientCountText = "0";

    [ObservableProperty]
    private string _socks5ProxyAddress = "";

    [ObservableProperty]
    private bool _socks5ProxyRunning;

    [ObservableProperty]
    private int _socks5ActiveConnections;

    [ObservableProperty]
    private bool _proxyEnabled;

    public Brush IndicatorBrush => IsRunning ? RunningBrush : StoppedBrush;
    public Brush Socks5IndicatorBrush => Socks5ProxyRunning ? RunningBrush : StoppedBrush;
}
