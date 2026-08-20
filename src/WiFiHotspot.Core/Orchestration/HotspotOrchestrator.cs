using WiFiHotspot.Core.Diagnostics;
using WiFiHotspot.Core.Dhcp;
using WiFiHotspot.Core.Hotspot;
using WiFiHotspot.Core.Nat;
using WiFiHotspot.Core.Network;
using WiFiHotspot.Core.Proxy;

namespace WiFiHotspot.Core.Orchestration;

public class HotspotOrchestrator : IHotspotOrchestrator
{
    private readonly AppLogger _logger;
    private readonly IHotspotManager _hotspot;
    private readonly IDhcpServer _dhcp;
    private readonly INatManager _nat;
    private readonly NetworkAdapterEnumerator _adapters;
    private readonly DnsResolver _dns;
    private readonly ISocks5Proxy _socks5;
    private readonly DnsProxy _dnsProxy;
    private readonly ProxyServer _proxyServer;
    private readonly ChannelDetector _channelDetector;
    private readonly ChannelConfigurator _channelConfigurator;

    private readonly Stack<Func<Task>> _cleanupActions = new();
    private bool _disposed;

    public OrchestratorState State { get; private set; } = OrchestratorState.Idle;

    // SOCKS5 proxy properties
    public bool Socks5ProxyRunning => _socks5.IsRunning;
    public string Socks5ProxyAddress { get; private set; } = "";
    public int Socks5ProxyActiveConnections => _socks5.ActiveConnections;

    public event Action<OrchestratorState>? StateChanged;
    public event Action<string>? LogMessage;

    public HotspotOrchestrator(
        AppLogger logger,
        IHotspotManager hotspot,
        IDhcpServer dhcp,
        INatManager nat,
        NetworkAdapterEnumerator adapters,
        DnsResolver dns,
        ISocks5Proxy socks5,
        DnsProxy dnsProxy,
        ProxyServer proxyServer,
        ChannelDetector channelDetector,
        ChannelConfigurator channelConfigurator)
    {
        _logger = logger;
        _hotspot = hotspot;
        _dhcp = dhcp;
        _nat = nat;
        _adapters = adapters;
        _dns = dns;
        _socks5 = socks5;
        _dnsProxy = dnsProxy;
        _proxyServer = proxyServer;
        _channelDetector = channelDetector;
        _channelConfigurator = channelConfigurator;
    }

    public async Task StartAsync(HotspotConfiguration config, CancellationToken ct = default)
    {
        if (State == OrchestratorState.Running)
            throw new InvalidOperationException("Hotspot is already running");

        SetState(OrchestratorState.Starting);

        try
        {
            // Step 1: Enable IP forwarding
            OnLog("Enabling IP forwarding...");
            await _nat.EnableIpForwardingAsync();
            _cleanupActions.Push(() => _nat.DisableIpForwardingAsync());

            // Step 1.5: Stop ICS service to prevent DHCP conflict
            OnLog("Stopping ICS service...");
            await StopIcsServiceAsync();
            _cleanupActions.Push(() => StartIcsServiceAsync());

            // Step 1.6: Configure channel BEFORE hotspot starts (so WlanSvc reads it)
            if (config.Channel.HasValue)
            {
                OnLog($"Configuring channel: {config.Channel.Value} (before hotspot start)...");
                if (_channelConfigurator.WriteChannel(config.Channel.Value))
                {
                    _cleanupActions.Push(() =>
                    {
                        _channelConfigurator.ResetChannel();
                        return Task.CompletedTask;
                    });
                }
            }

            // Step 2: Start WiFi hotspot
            OnLog($"Starting hotspot: SSID={config.Ssid}...");
            await _hotspot.ConfigureAsync(config);
            await _hotspot.StartAsync();
            _cleanupActions.Push(() => _hotspot.StopAsync());

            // Step 2.5: Detect current channel after start
            {
                var currentChannel = await _channelDetector.GetHotspotChannelAsync();
                if (currentChannel.HasValue)
                    OnLog($"Current channel: {currentChannel.Value}" +
                        (config.Channel.HasValue ? $" (requested: {config.Channel.Value})" : " (auto)"));
            }

            // Step 3: Detect hotspot virtual adapter IP
            OnLog("Detecting hotspot adapter...");
            string hotspotIp;
            try
            {
                hotspotIp = await WaitForHotspotAdapterAsync(ct);
                OnLog($"Hotspot adapter IP: {hotspotIp}");
            }
            catch (Exception ex)
            {
                _logger.Error("Orchestrator", "Hotspot adapter not detected", ex);
                hotspotIp = "192.168.137.1"; // Fallback
                OnLog($"Using default hotspot IP: {hotspotIp}");
            }

            // Wait for adapter IP to be fully configured on the network stack.
            // The hotspot virtual adapter needs a moment after tethering starts
            // before its IP address is available for socket binding.
            OnLog("Waiting for adapter to stabilize...");
            await Task.Delay(2000, ct);

            // Update proxy components with the detected hotspot IP.
            // Windows Mobile Hotspot always uses 192.168.137.1, but this ensures
            // correctness if the platform behavior ever changes.
            _proxyServer.UpdateProxyHost(hotspotIp);
            _dnsProxy.UpdateWpadIp(System.Net.IPAddress.Parse(hotspotIp));

            // Step 3.5: WPAD HOSTS + DHCP config (only when proxy is enabled)
            var upstreamDns = _dns.GetDnsServers(config.SourceAdapterId);
            if (upstreamDns.Count == 0)
                upstreamDns = _dns.GetDefaultDnsServers();

            if (config.ProxyEnabled)
            {
                // Add "wpad" to HOSTS file for DNS-based WPAD discovery
                OnLog("Configuring WPAD DNS resolution...");
                await AddWpadHostEntryAsync(hotspotIp);
                _cleanupActions.Push(() => RemoveWpadHostEntryAsync());
            }

            // Step 4: Configure DHCP
            DhcpConfiguration dhcpConfig;
            if (config.ProxyEnabled)
            {
                // DNS points to our gateway — DNS proxy intercepts queries → VPN tunnel
                dhcpConfig = new DhcpConfiguration
                {
                    ServerIp = System.Net.IPAddress.Parse(hotspotIp),
                    Gateway = System.Net.IPAddress.Parse(hotspotIp),
                    DnsServers = [System.Net.IPAddress.Parse(hotspotIp)],
                    DomainName = "local",
                    WpadUrl = $"http://{hotspotIp}/wpad.dat",
                };
            }
            else
            {
                // No proxy — pass upstream DNS directly to clients
                dhcpConfig = new DhcpConfiguration
                {
                    ServerIp = System.Net.IPAddress.Parse(hotspotIp),
                    Gateway = System.Net.IPAddress.Parse(hotspotIp),
                    DnsServers = upstreamDns.ToArray(),
                };
            }

            OnLog("Starting DHCP server...");
            await _dhcp.StartAsync(dhcpConfig, hotspotIp);
            _cleanupActions.Push(() => _dhcp.StopAsync());

            // Step 5: Configure WinNAT
            OnLog("Configuring NAT...");
            await _nat.ConfigureNatAsync("192.168.137.0/24");
            _cleanupActions.Push(() => _nat.RemoveNatAsync());

            // Step 6: Configure firewall rules
            OnLog("Configuring firewall rules...");
            await _nat.ConfigureFirewallRulesAsync("192.168.137.0/24");
            _cleanupActions.Push(() => _nat.RemoveFirewallRulesAsync());

            // Steps 7-10: Proxy components (only when proxy is enabled)
            if (config.ProxyEnabled)
            {
                // Step 7: DNS proxy (SO_REUSEADDR, WPAD intercept)
                try
                {
                    await _dnsProxy.StartAsync(hotspotIp, 53, ct);
                    _cleanupActions.Push(() => _dnsProxy.StopAsync());
                    OnLog($"DNS proxy: {hotspotIp}:53 → upstream (WPAD DNS intercept active)");
                }
                catch (Exception ex)
                {
                    _logger.Warning("Orchestrator", $"DNS proxy failed: {ex.Message}");
                    OnLog($"DNS proxy: unavailable ({ex.Message})");
                }

                // Step 9: HTTP proxy + setup wizard (port 8080 proxy, port 80 portal)
                try
                {
                    await _proxyServer.StartAsync(ct);
                    _cleanupActions.Push(() => _proxyServer.StopAsync());
                    OnLog($"HTTP proxy: 0.0.0.0:8080 + setup portal: 0.0.0.0:80");
                }
                catch (Exception ex)
                {
                    _logger.Warning("Orchestrator", $"HTTP proxy failed: {ex.Message}");
                    OnLog($"HTTP proxy: unavailable ({ex.Message})");
                }

                // Step 10: SOCKS5 proxy (fallback for non-HTTP traffic)
                try
                {
                    await _socks5.StartAsync("0.0.0.0", 1080, ct);
                    Socks5ProxyAddress = $"{hotspotIp}:1080";
                    _cleanupActions.Push(() => _socks5.StopAsync());
                    OnLog($"SOCKS5 proxy: {hotspotIp}:1080");
                }
                catch (Exception ex)
                {
                    _logger.Warning("Orchestrator", $"SOCKS5 proxy failed: {ex.Message}");
                }
            }
            else
            {
                OnLog("Proxy disabled — hotspot-only mode (no DNS/HTTP/SOCKS5 proxy)");
            }

            SetState(OrchestratorState.Running);
            OnLog("Hotspot is running!");
        }
        catch (Exception ex)
        {
            _logger.Error("Orchestrator", "Startup failed", ex);
            OnLog($"Error: {ex.Message}");

            // Rollback all completed steps
            await RollbackAsync();
            SetState(OrchestratorState.Error);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (State == OrchestratorState.Idle)
            return;

        SetState(OrchestratorState.Stopping);
        OnLog("Stopping hotspot...");

        await RollbackAsync();

        SetState(OrchestratorState.Idle);
        OnLog("Hotspot stopped.");
    }

    public IReadOnlyList<NetworkAdapter> GetAvailableAdapters()
    {
        return _adapters.EnumerateShareableAdapters();
    }

    public IReadOnlyList<LeaseEntry> GetConnectedDevices()
    {
        return _dhcp.GetActiveLeases();
    }

    private async Task RollbackAsync()
    {
        while (_cleanupActions.Count > 0)
        {
            var cleanup = _cleanupActions.Pop();
            try
            {
                await cleanup();
            }
            catch (Exception ex)
            {
                _logger.Warning("Orchestrator", $"Cleanup step failed: {ex.Message}");
            }
        }
    }

    private async Task<string> WaitForHotspotAdapterAsync(CancellationToken ct)
    {
        // Poll for the hotspot virtual adapter (up to 10 seconds)
        for (int i = 0; i < 20; i++)
        {
            ct.ThrowIfCancellationRequested();
            var ip = await _hotspot.GetHotspotAdapterIpAsync();
            // Return as soon as we find a valid hotspot adapter IP
            if (ip.StartsWith("192.168.137."))
                return ip;
            await Task.Delay(500, ct);
        }
        return "192.168.137.1";
    }

    private async Task StopIcsServiceAsync()
    {
        try
        {
            var result = await Infrastructure.ProcessRunner.RunAsync("net", "stop SharedAccess");
            if (result.Success)
                _logger.Info("Orchestrator", "ICS service stopped");
            else
                _logger.Debug("Orchestrator", $"ICS stop: {result.StandardError}");
        }
        catch (Exception ex)
        {
            _logger.Warning("Orchestrator", $"Failed to stop ICS: {ex.Message}");
        }
    }

    private async Task StartIcsServiceAsync()
    {
        try
        {
            await Infrastructure.ProcessRunner.RunAsync("net", "start SharedAccess");
            _logger.Info("Orchestrator", "ICS service restarted");
        }
        catch (Exception ex)
        {
            _logger.Warning("Orchestrator", $"Failed to restart ICS: {ex.Message}");
        }
    }

    private async Task StopDnsClientAsync()
    {
        try
        {
            var result = await Infrastructure.ProcessRunner.RunAsync("net", "stop Dnscache");
            if (result.Success)
                _logger.Info("Orchestrator", "DNS Client service stopped");
            else
                _logger.Debug("Orchestrator", $"DNS Client stop: {result.StandardError}");
        }
        catch (Exception ex)
        {
            _logger.Warning("Orchestrator", $"Failed to stop DNS Client: {ex.Message}");
        }
    }

    private async Task StartDnsClientAsync()
    {
        try
        {
            await Infrastructure.ProcessRunner.RunAsync("net", "start Dnscache");
            _logger.Info("Orchestrator", "DNS Client service restarted");
        }
        catch (Exception ex)
        {
            _logger.Warning("Orchestrator", $"Failed to restart DNS Client: {ex.Message}");
        }
    }

    private const string HostsWpadMarker = "# WiFiHotspot WPAD";

    private Task AddWpadHostEntryAsync(string ip)
    {
        try
        {
            var hostsPath = @"C:\Windows\System32\drivers\etc\hosts";
            var content = File.ReadAllText(hostsPath);

            // Remove any existing WPAD entry first
            var lines = content.Split('\n')
                .Where(l => !l.Contains(HostsWpadMarker))
                .ToList();

            // Add WPAD entries
            lines.Add($"{ip}\twpad {HostsWpadMarker}");
            lines.Add($"{ip}\twpad.local {HostsWpadMarker}");

            File.WriteAllText(hostsPath, string.Join('\n', lines));

            // Flush DNS cache so the new entry takes effect
            _ = Infrastructure.ProcessRunner.RunAsync("ipconfig", "/flushdns");

            _logger.Info("Orchestrator", $"Added WPAD entries to HOSTS: wpad → {ip}");
        }
        catch (Exception ex)
        {
            _logger.Warning("Orchestrator", $"Failed to add HOSTS entry: {ex.Message}");
        }
        return Task.CompletedTask;
    }

    private Task RemoveWpadHostEntryAsync()
    {
        try
        {
            var hostsPath = @"C:\Windows\System32\drivers\etc\hosts";
            var content = File.ReadAllText(hostsPath);
            var lines = content.Split('\n')
                .Where(l => !l.Contains(HostsWpadMarker))
                .ToList();

            File.WriteAllText(hostsPath, string.Join('\n', lines));
            _ = Infrastructure.ProcessRunner.RunAsync("ipconfig", "/flushdns");

            _logger.Info("Orchestrator", "Removed WPAD entries from HOSTS");
        }
        catch (Exception ex)
        {
            _logger.Warning("Orchestrator", $"Failed to remove HOSTS entry: {ex.Message}");
        }
        return Task.CompletedTask;
    }

    private void SetState(OrchestratorState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    private void OnLog(string message)
    {
        _logger.Info("Orchestrator", message);
        LogMessage?.Invoke(message);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dhcp.Dispose();
        _nat.Dispose();
    }
}
