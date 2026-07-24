using System.Net.NetworkInformation;
using WiFiHotspot.Core.Network;

namespace WiFiHotspot.Core.Diagnostics;

public class DiagnosticCollector
{
    private readonly AppLogger _logger;
    private readonly NetworkAdapterEnumerator _adapterEnum;

    public DiagnosticCollector(AppLogger logger, NetworkAdapterEnumerator adapterEnum)
    {
        _logger = logger;
        _adapterEnum = adapterEnum;
    }

    public string CollectDiagnostics()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== WiFi Hotspot Diagnostics ===");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();

        sb.AppendLine("--- Network Adapters ---");
        foreach (var adapter in _adapterEnum.EnumerateAdapters())
        {
            sb.AppendLine($"  {adapter.Name} ({adapter.Type})");
            sb.AppendLine($"    Status: {adapter.Status}");
            sb.AppendLine($"    IP: {adapter.IpAddress}");
            sb.AppendLine($"    Gateway: {adapter.GatewayAddress}");
            sb.AppendLine($"    MAC: {adapter.MacAddress}");
            sb.AppendLine();
        }

        sb.AppendLine("--- IP Forwarding ---");
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine
                .OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters");
            var value = key?.GetValue("IPEnableRouter");
            sb.AppendLine($"  IPEnableRouter = {value ?? 0}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  Error reading registry: {ex.Message}");
        }

        return sb.ToString();
    }
}
