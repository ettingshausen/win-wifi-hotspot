using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WiFiHotspot.Core.Dhcp;
using WiFiHotspot.Core.Hotspot;
using WiFiHotspot.Core.Network;
using WiFiHotspot.Core.Orchestration;
using Windows.Networking.Connectivity;
using CoreNetworkAdapter = WiFiHotspot.Core.Network.NetworkAdapter;

namespace WiFiHotspot.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly IHotspotOrchestrator _orchestrator;

    [ObservableProperty]
    private HotspotConfigViewModel _config;

    [ObservableProperty]
    private StatusViewModel _status;

    [ObservableProperty]
    private ConnectedDevicesViewModel _devices;

    [ObservableProperty]
    private LogViewModel _log;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private string _statusText = "就绪";

    [ObservableProperty]
    private string _startStopButtonText = "启动热点";

    public MainWindowViewModel(
        IHotspotOrchestrator orchestrator,
        HotspotConfigViewModel config,
        StatusViewModel status,
        ConnectedDevicesViewModel devices,
        LogViewModel log,
        WiFiHotspot.Core.Diagnostics.AppLogger logger)
    {
        _orchestrator = orchestrator;
        _config = config;
        _status = status;
        _devices = devices;
        _log = log;

        // Load available adapters (wrapped in try-catch for WinRT failures)
        try
        {
            var adapters = orchestrator.GetAvailableAdapters();
            foreach (var adapter in adapters)
                config.AvailableAdapters.Add(adapter);

            if (config.AvailableAdapters.Count > 0)
                config.SelectedAdapter = GetPreferredAdapter(adapters) ?? config.AvailableAdapters[0];
        }
        catch (Exception ex)
        {
            logger.Error("UI", "Failed to enumerate adapters", ex);
            log.AddEntry($"枚举网络适配器失败: {ex.Message}");
        }

        // Wire up events
        _orchestrator.StateChanged += OnOrchestratorStateChanged;
        _orchestrator.LogMessage += msg => log.AddEntry(msg);
    }

    [RelayCommand]
    private async Task StartStopAsync()
    {
        if (IsRunning)
        {
            await _orchestrator.StopAsync();
        }
        else
        {
            var hotspotConfig = new HotspotConfiguration
            {
                Ssid = Config.Ssid,
                Password = Config.Password,
                Band = Config.GetWifiBand(),
                Channel = Config.GetChannel(),
                SourceAdapterId = Config.SelectedAdapter?.Id ?? "",
                SourceAdapterName = Config.SelectedAdapter?.Name ?? "",
                ProxyEnabled = Config.ProxyEnabled,
            };

            try
            {
                await _orchestrator.StartAsync(hotspotConfig);
            }
            catch (Exception ex)
            {
                Log.AddEntry($"启动失败: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 优先选择系统当前实际在用的互联网适配器（默认路由所在网卡），找不到再退回首项。
    /// </summary>
    private static CoreNetworkAdapter? GetPreferredAdapter(IReadOnlyList<CoreNetworkAdapter> adapters)
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            var id = profile?.NetworkAdapter?.NetworkAdapterId.ToString();
            if (!string.IsNullOrEmpty(id))
                return adapters.FirstOrDefault(a => a.Id == id);
        }
        catch (Exception)
        {
            // WinRT 不可用（权限/平台差异）时退回默认选择
        }
        return null;
    }

    private void OnOrchestratorStateChanged(OrchestratorState state)
    {
        IsRunning = state == OrchestratorState.Running;
        StatusText = state switch
        {
            OrchestratorState.Idle => "就绪",
            OrchestratorState.Starting => "正在启动...",
            OrchestratorState.Running => "热点运行中",
            OrchestratorState.Stopping => "正在停止...",
            OrchestratorState.Error => "发生错误",
            _ => "未知"
        };
        StartStopButtonText = IsRunning ? "停止热点" : "启动热点";
        Status.IsRunning = IsRunning;
        Status.AdapterName = IsRunning ? (Config.SelectedAdapter?.Name ?? "-") : "-";
        Status.ClientCountText = IsRunning ? "0" : "-";

        // SOCKS5 proxy status (only when proxy is enabled)
        Status.Socks5ProxyRunning = _orchestrator.Socks5ProxyRunning;
        Status.Socks5ProxyAddress = _orchestrator.Socks5ProxyAddress;
        Status.Socks5ActiveConnections = _orchestrator.Socks5ProxyActiveConnections;
        Status.ProxyEnabled = IsRunning && Config.ProxyEnabled;
    }
}
