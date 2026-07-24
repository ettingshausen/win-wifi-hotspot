namespace WiFiHotspot.Core.Dhcp;

public interface IDhcpServer : IDisposable
{
    Task StartAsync(DhcpConfiguration config, string bindIp);
    Task StopAsync();
    IReadOnlyList<LeaseEntry> GetActiveLeases();
    bool IsRunning { get; }
    event Action<LeaseEntry>? LeaseCreated;
    event Action<LeaseEntry>? LeaseExpired;
}
