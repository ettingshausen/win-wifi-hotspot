using System.Net.NetworkInformation;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;
using WiFiHotspot.Core.Diagnostics;
using WiFiHotspot.Core.Network;
using CoreNetworkAdapter = WiFiHotspot.Core.Network.NetworkAdapter;
using CoreTetheringClient = WiFiHotspot.Core.Hotspot.TetheringClient;

namespace WiFiHotspot.Core.Hotspot;

public class WinRtHotspotManager : IHotspotManager
{
    private readonly AppLogger _logger;
    private readonly NetworkAdapterEnumerator _adapterEnum;
    private NetworkOperatorTetheringManager? _tetheringManager;
    private HotspotConfiguration? _currentConfig;
    private bool _isRunning;

    public event EventHandler<HotspotState>? StateChanged;

    public WinRtHotspotManager(AppLogger logger, NetworkAdapterEnumerator adapterEnum)
    {
        _logger = logger;
        _adapterEnum = adapterEnum;
    }

    public async Task<bool> IsSupportedAsync()
    {
        try
        {
            var profile = GetSourceConnectionProfile();
            if (profile is null) return false;

            var manager = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            // Try to check supported bands as a proxy for support
            var config = manager.GetCurrentAccessPointConfiguration();
            return config is not null;
        }
        catch (Exception ex)
        {
            _logger.Error("Hotspot", "Support check failed", ex);
            return false;
        }
    }

    public Task<HotspotState> GetStateAsync()
    {
        return Task.FromResult(new HotspotState
        {
            IsRunning = _isRunning,
            Ssid = _currentConfig?.Ssid ?? "",
            AdapterName = _currentConfig?.SourceAdapterName ?? "",
        });
    }

    public async Task ConfigureAsync(HotspotConfiguration config)
    {
        _logger.Info("Hotspot", $"Configuring: SSID={config.Ssid}, Band={config.Band}");

        _currentConfig = config;
        var profile = GetSourceConnectionProfile();
        if (profile is null)
            throw new InvalidOperationException("Cannot find source network adapter");

        _tetheringManager = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);

        var apConfig = _tetheringManager.GetCurrentAccessPointConfiguration();
        apConfig.Ssid = config.Ssid;
        apConfig.Passphrase = config.Password;

        // Set band if explicitly selected (not Auto)
        if (config.Band != WifiBand.Auto)
        {
            var tetheringBand = config.Band switch
            {
                WifiBand.TwoPointFourGhz => TetheringWiFiBand.TwoPointFourGigahertz,
                WifiBand.FiveGhz => TetheringWiFiBand.FiveGigahertz,
                _ => TetheringWiFiBand.Auto,
            };

            try
            {
                if (apConfig.IsBandSupported(tetheringBand))
                {
                    apConfig.Band = tetheringBand;
                    _logger.Info("Hotspot", $"Band set to: {tetheringBand}");
                }
                else
                {
                    _logger.Warning("Hotspot", $"Band {tetheringBand} not supported, using Auto");
                }
            }
            catch (Exception ex)
            {
                _logger.Warning("Hotspot", $"Band configuration failed: {ex.Message}, using Auto");
            }
        }

        await _tetheringManager.ConfigureAccessPointAsync(apConfig);
        _logger.Info("Hotspot", "Configuration applied");

        // 共享源是 Wi-Fi 时，软 AP 频道必须跟随母网络（同一射频卡），设置频道不会生效
        if (config.Channel.HasValue && profile.IsWlanConnectionProfile)
        {
            _logger.Warning("Hotspot",
                $"分享源是无线网络（{profile.ProfileName}），热点频道跟随母网络，请求频道 {config.Channel.Value} 不会生效");
        }
    }

    public async Task StartAsync()
    {
        if (_tetheringManager is null)
            throw new InvalidOperationException("Hotspot not configured. Call ConfigureAsync first.");

        _logger.Info("Hotspot", "Starting tethering...");
        var result = await _tetheringManager.StartTetheringAsync();

        if (result.Status != TetheringOperationStatus.Success)
        {
            _logger.Error("Hotspot", $"Start failed with status: {result.Status}");
            throw new InvalidOperationException($"Failed to start hotspot: {result.Status}");
        }

        _isRunning = true;
        _logger.Info("Hotspot", "Tethering started successfully");
        NotifyStateChanged();
    }

    public async Task StopAsync()
    {
        if (_tetheringManager is null || !_isRunning) return;

        _logger.Info("Hotspot", "Stopping tethering...");
        var result = await _tetheringManager.StopTetheringAsync();

        if (result.Status != TetheringOperationStatus.Success)
        {
            _logger.Warning("Hotspot", $"Stop returned status: {result.Status}");
        }

        _isRunning = false;
        _tetheringManager = null;
        _logger.Info("Hotspot", "Tethering stopped");
        NotifyStateChanged();
    }

    public Task<IReadOnlyList<CoreTetheringClient>> GetConnectedClientsAsync()
    {
        // WinRT TetheringManager client enumeration may not be available on all versions.
        // We rely on DHCP lease information instead (see Orchestrator.GetConnectedDevices).
        return Task.FromResult<IReadOnlyList<CoreTetheringClient>>(Array.Empty<CoreTetheringClient>());
    }

    public Task<string> GetHotspotAdapterIpAsync()
    {
        // Find the virtual WiFi adapter created by tethering
        var nics = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);

        foreach (var nic in nics)
        {
            var props = nic.GetIPProperties();
            var ipv4 = props.UnicastAddresses
                .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);

            if (ipv4 is not null && ipv4.Address.ToString().StartsWith("192.168.137."))
            {
                _logger.Info("Hotspot", $"Found hotspot adapter: {nic.Name} ({ipv4.Address})");
                return Task.FromResult(ipv4.Address.ToString());
            }
        }

        return Task.FromResult("192.168.137.1");
    }

    public IReadOnlyList<CoreNetworkAdapter> GetShareableAdapters()
    {
        return _adapterEnum.EnumerateShareableAdapters();
    }

    private ConnectionProfile? GetSourceConnectionProfile()
    {
        var allProfiles = NetworkInformation.GetConnectionProfiles()
            .Where(p => p.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess)
            .ToList();

        _logger.Info("Hotspot", $"Found {allProfiles.Count} internet-connected profile(s): " +
            string.Join(", ", allProfiles.Select(p => p.ProfileName)));

        // Try to match by adapter name (from user's selection)
        var selectedName = _currentConfig?.SourceAdapterName;
        if (!string.IsNullOrEmpty(selectedName))
        {
            var match = allProfiles.FirstOrDefault(p =>
                p.ProfileName.Equals(selectedName, StringComparison.OrdinalIgnoreCase) ||
                (p.NetworkAdapter?.NetworkAdapterId.ToString() == _currentConfig!.SourceAdapterId));

            if (match is not null)
            {
                _logger.Info("Hotspot", $"Matched profile: {match.ProfileName}");
                return match;
            }
            _logger.Warning("Hotspot", $"No profile matched adapter name '{selectedName}', using default internet profile");
        }

        // Fallback: use any internet-connected profile
        var defaultProfile = allProfiles.FirstOrDefault();
        if (defaultProfile is not null)
        {
            _logger.Info("Hotspot", $"Using default profile: {defaultProfile.ProfileName}");
        }
        return defaultProfile;
    }

    private void NotifyStateChanged()
    {
        var state = new HotspotState
        {
            IsRunning = _isRunning,
            Ssid = _currentConfig?.Ssid ?? "",
            AdapterName = _currentConfig?.SourceAdapterName ?? "",
        };
        StateChanged?.Invoke(this, state);
    }
}
