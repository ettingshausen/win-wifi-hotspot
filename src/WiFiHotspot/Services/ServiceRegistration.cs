using Microsoft.Extensions.DependencyInjection;
using WiFiHotspot.Core.Diagnostics;
using WiFiHotspot.Core.Dhcp;
using WiFiHotspot.Core.Hotspot;
using WiFiHotspot.Core.Nat;
using WiFiHotspot.Core.Network;
using WiFiHotspot.Core.Orchestration;
using WiFiHotspot.Core.Proxy;

namespace WiFiHotspot.Services;

public static class ServiceRegistration
{
    public static IServiceCollection AddCoreServices(this IServiceCollection services)
    {
        // Infrastructure
        services.AddSingleton<AppLogger>();
        services.AddSingleton<DiagnosticCollector>();

        // Network
        services.AddSingleton<NetworkAdapterEnumerator>();
        services.AddSingleton<NetworkChangeMonitor>();
        services.AddSingleton<DnsResolver>();

        // Core components
        services.AddSingleton<IHotspotManager, WinRtHotspotManager>();
        services.AddSingleton<IDhcpServer, DhcpServer>();
        services.AddSingleton<INatManager, WinNatManager>();
        services.AddSingleton<ISocks5Proxy, Socks5Proxy>();

        // NAT table (shared between TransparentProxy and ProxyServer)
        services.AddSingleton<NatTable>();

        // Transparent proxy (WinDivert packet-level interception for zero-config VPN sharing)
        services.AddSingleton<TransparentProxy>(sp =>
            new TransparentProxy(
                sp.GetRequiredService<AppLogger>(),
                sp.GetRequiredService<NatTable>(),
                System.Net.IPAddress.Parse("192.168.137.1"),
                8080));

        services.AddSingleton<DnsProxy>(sp =>
            new DnsProxy(
                sp.GetRequiredService<AppLogger>(),
                new[] { "8.8.8.8", "114.114.114.114" },
                System.Net.IPAddress.Parse("192.168.137.1")));
        services.AddSingleton<ProxyServer>(sp =>
            new ProxyServer(
                sp.GetRequiredService<AppLogger>(),
                "192.168.137.1", 8080,
                sp.GetRequiredService<NatTable>()));
        services.AddSingleton<RoutingManager>();
        services.AddSingleton<FirewallManager>();

        // Orchestrator
        services.AddSingleton<IHotspotOrchestrator, HotspotOrchestrator>();

        return services;
    }

    public static IServiceCollection AddUiServices(this IServiceCollection services)
    {
        services.AddSingleton<ViewModels.MainWindowViewModel>();
        services.AddTransient<ViewModels.HotspotConfigViewModel>();
        services.AddTransient<ViewModels.ConnectedDevicesViewModel>();
        services.AddTransient<ViewModels.StatusViewModel>();
        services.AddTransient<ViewModels.LogViewModel>();

        return services;
    }
}
