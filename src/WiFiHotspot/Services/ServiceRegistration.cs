using Microsoft.Extensions.DependencyInjection;
using WiFiHotspot.Core.Diagnostics;
using WiFiHotspot.Core.Dhcp;
using WiFiHotspot.Core.Hotspot;
using WiFiHotspot.Core.Nat;
using WiFiHotspot.Core.Network;
using WiFiHotspot.Core.Orchestration;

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
