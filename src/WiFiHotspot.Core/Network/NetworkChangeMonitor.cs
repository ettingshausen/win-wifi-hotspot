using System.Net.NetworkInformation;

namespace WiFiHotspot.Core.Network;

public class NetworkChangeMonitor : IDisposable
{
    private bool _disposed;

    public event Action<NetworkAdapter>? AdapterConnected;
    public event Action<NetworkAdapter>? AdapterDisconnected;
    public event Action? NetworkAvailabilityChanged;

    public NetworkChangeMonitor()
    {
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
    }

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        NetworkAvailabilityChanged?.Invoke();
    }

    private void OnAddressChanged(object? sender, EventArgs e)
    {
        // Re-enumerate and fire events for changes
        // Simplified: just notify that something changed
        NetworkAvailabilityChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
    }
}
