using WiFiHotspot.Core.Diagnostics;
using WiFiHotspot.Core.Infrastructure;

namespace WiFiHotspot.Core.Nat;

public class FirewallManager
{
    private readonly AppLogger _logger;

    public FirewallManager(AppLogger logger)
    {
        _logger = logger;
    }

    public async Task AddRuleAsync(string name, string direction, string protocol,
        string? localPort = null, string? remoteIp = null)
    {
        var args = $"advfirewall firewall add rule name=\"{name}\" dir={direction} action=allow protocol={protocol}";
        if (localPort is not null) args += $" localport={localPort}";
        if (remoteIp is not null) args += $" remoteip={remoteIp}";

        var result = await ProcessRunner.RunAsync("netsh", args);
        if (!result.Success)
            _logger.Warning("Firewall", $"Rule '{name}' error: {result.StandardError}");
    }

    public async Task RemoveRuleAsync(string name)
    {
        var result = await ProcessRunner.RunAsync("netsh",
            $"advfirewall firewall delete rule name=\"{name}\"");

        if (!result.Success)
            _logger.Debug("Firewall", $"Remove rule '{name}': {result.StandardError}");
    }
}
