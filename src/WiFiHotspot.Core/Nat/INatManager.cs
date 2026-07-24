namespace WiFiHotspot.Core.Nat;

public interface INatManager : IDisposable
{
    Task EnableIpForwardingAsync();
    Task DisableIpForwardingAsync();
    Task ConfigureNatAsync(string hotspotSubnet);
    Task RemoveNatAsync();
    Task ConfigureFirewallRulesAsync(string hotspotSubnet);
    Task RemoveFirewallRulesAsync();
    bool IsConfigured { get; }
}
