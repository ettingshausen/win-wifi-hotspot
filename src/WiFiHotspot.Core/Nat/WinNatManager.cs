using WiFiHotspot.Core.Diagnostics;
using WiFiHotspot.Core.Infrastructure;

namespace WiFiHotspot.Core.Nat;

public class WinNatManager : INatManager
{
    private const string NatName = "WiFiHotspotNat";
    private readonly AppLogger _logger;
    private readonly RoutingManager _routing;

    public bool IsConfigured { get; private set; }

    public WinNatManager(AppLogger logger, RoutingManager routing)
    {
        _logger = logger;
        _routing = routing;
    }

    public async Task EnableIpForwardingAsync()
    {
        await _routing.EnableIpForwardingAsync();
    }

    public async Task DisableIpForwardingAsync()
    {
        _routing.DisableIpForwarding();
        await Task.CompletedTask;
    }

    public async Task ConfigureNatAsync(string hotspotSubnet)
    {
        _logger.Info("NAT", $"Configuring WinNAT for subnet {hotspotSubnet}...");

        // Remove existing NAT rule first (idempotent)
        await RemoveNatInternalAsync();

        // Create new NAT rule
        var cmd = $"New-NetNat -Name \"{NatName}\" -InternalIPInterfaceAddressPrefix \"{hotspotSubnet}\"";
        var result = await ProcessRunner.RunPowerShellAsync(cmd);

        if (result.Success)
        {
            IsConfigured = true;
            _logger.Info("NAT", $"WinNAT configured: {hotspotSubnet}");
        }
        else
        {
            _logger.Error("NAT", $"WinNAT configuration failed: {result.StandardError}");
            throw new NatConfigurationException(result.StandardError);
        }
    }

    public async Task RemoveNatAsync()
    {
        await RemoveNatInternalAsync();
        IsConfigured = false;
    }

    public async Task ConfigureFirewallRulesAsync(string hotspotSubnet)
    {
        _logger.Info("Firewall", "Configuring firewall rules...");

        // Extract just the subnet (e.g., "192.168.137.0/24")
        var subnetForRule = hotspotSubnet.Contains('/')
            ? hotspotSubnet.Split('/')[0]
            : hotspotSubnet;

        // Allow DHCP (UDP 67) inbound
        var dhcpResult = await ProcessRunner.RunAsync("netsh",
            $"advfirewall firewall add rule name=\"WiFiHotspotDHCP\" dir=in action=allow protocol=UDP localport=67");

        if (!dhcpResult.Success)
            _logger.Warning("Firewall", $"DHCP rule: {dhcpResult.StandardError}");

        // Allow traffic from hotspot subnet (use CIDR notation for proper subnet matching)
        var fwdResult = await ProcessRunner.RunAsync("netsh",
            $"advfirewall firewall add rule name=\"WiFiHotspotForward\" dir=in action=allow protocol=any remoteip={hotspotSubnet}");

        if (!fwdResult.Success)
            _logger.Warning("Firewall", $"Forward rule: {fwdResult.StandardError}");

        _logger.Info("Firewall", "Firewall rules configured");
    }

    public async Task RemoveFirewallRulesAsync()
    {
        _logger.Info("Firewall", "Removing firewall rules...");

        await ProcessRunner.RunAsync("netsh",
            "advfirewall firewall delete rule name=\"WiFiHotspotDHCP\"");
        await ProcessRunner.RunAsync("netsh",
            "advfirewall firewall delete rule name=\"WiFiHotspotForward\"");

        _logger.Info("Firewall", "Firewall rules removed");
    }

    private async Task RemoveNatInternalAsync()
    {
        var cmd = $"Remove-NetNat -Name \"{NatName}\" -Confirm:$false";
        var result = await ProcessRunner.RunPowerShellAsync(cmd);

        if (result.Success)
            _logger.Info("NAT", "WinNAT rule removed");
        else
            _logger.Debug("NAT", $"Remove-NetNat: {result.StandardError}");
    }

    public void Dispose()
    {
        // Cleanup is handled by RemoveNatAsync/RemoveFirewallRulesAsync
    }
}

public class NatConfigurationException : Exception
{
    public NatConfigurationException(string message) : base(message) { }
}
