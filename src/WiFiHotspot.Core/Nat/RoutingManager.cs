using Microsoft.Win32;
using WiFiHotspot.Core.Diagnostics;
using WiFiHotspot.Core.Infrastructure;

namespace WiFiHotspot.Core.Nat;

public class RoutingManager
{
    private const string RouterKeyPath = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters";
    private readonly AppLogger _logger;

    public RoutingManager(AppLogger logger)
    {
        _logger = logger;
    }

    public async Task EnableIpForwardingAsync()
    {
        _logger.Info("Routing", "Enabling IP forwarding...");

        // Set registry key for persistence across reboots
        using var key = Registry.LocalMachine.OpenSubKey(RouterKeyPath, true);
        if (key is not null)
        {
            key.SetValue("IPEnableRouter", 1, RegistryValueKind.DWord);
            _logger.Info("Routing", "Registry IPEnableRouter set to 1");
        }
        else
        {
            _logger.Warning("Routing", $"Registry key not found: {RouterKeyPath}");
        }

        // Also enable for current session via netsh
        var result = await ProcessRunner.RunAsync("netsh",
            "interface ipv4 set interface forwarding=enabled");

        if (result.Success)
            _logger.Info("Routing", "IP forwarding enabled");
        else
            _logger.Warning("Routing", $"netsh forwarding result: {result.StandardError}");
    }

    public void DisableIpForwarding()
    {
        _logger.Info("Routing", "Disabling IP forwarding...");

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(RouterKeyPath, true);
            key?.SetValue("IPEnableRouter", 0, RegistryValueKind.DWord);
            _logger.Info("Routing", "IP forwarding disabled");
        }
        catch (Exception ex)
        {
            _logger.Error("Routing", "Failed to disable IP forwarding", ex);
        }
    }
}
