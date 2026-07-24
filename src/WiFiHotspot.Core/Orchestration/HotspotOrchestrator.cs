using WiFiHotspot.Core.Diagnostics;
using WiFiHotspot.Core.Dhcp;
using WiFiHotspot.Core.Hotspot;
using WiFiHotspot.Core.Nat;
using WiFiHotspot.Core.Network;

namespace WiFiHotspot.Core.Orchestration;

public class HotspotOrchestrator : IHotspotOrchestrator
{
    private readonly AppLogger _logger;
    private readonly IHotspotManager _hotspot;
    private readonly IDhcpServer _dhcp;
    private readonly INatManager _nat;
    private readonly NetworkAdapterEnumerator _adapters;
    private readonly DnsResolver _dns;

    private readonly Stack<Func<Task>> _cleanupActions = new();
    private bool _disposed;

    public OrchestratorState State { get; private set; } = OrchestratorState.Idle;

    public event Action<OrchestratorState>? StateChanged;
    public event Action<string>? LogMessage;

    public HotspotOrchestrator(
        AppLogger logger,
        IHotspotManager hotspot,
        IDhcpServer dhcp,
        INatManager nat,
        NetworkAdapterEnumerator adapters,
        DnsResolver dns)
    {
        _logger = logger;
        _hotspot = hotspot;
        _dhcp = dhcp;
        _nat = nat;
        _adapters = adapters;
        _dns = dns;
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

            // Step 2: Start WiFi hotspot
            OnLog($"Starting hotspot: SSID={config.Ssid}...");
            await _hotspot.ConfigureAsync(config);
            await _hotspot.StartAsync();
            _cleanupActions.Push(() => _hotspot.StopAsync());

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

            // Step 4: Configure DHCP
            var dnsServers = _dns.GetDnsServers(config.SourceAdapterId);
            if (dnsServers.Count == 0)
                dnsServers = _dns.GetDefaultDnsServers();

            var dhcpConfig = new DhcpConfiguration
            {
                ServerIp = System.Net.IPAddress.Parse(hotspotIp),
                Gateway = System.Net.IPAddress.Parse(hotspotIp),
                DnsServers = dnsServers.ToArray(),
            };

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
