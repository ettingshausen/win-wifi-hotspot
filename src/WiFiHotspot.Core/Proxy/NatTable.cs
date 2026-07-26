using System.Collections.Concurrent;
using System.Net;

namespace WiFiHotspot.Core.Proxy;

public enum TcpConnState
{
    SynSent,
    Established,
    FinWait,
    Closed
}

public record NatEntry
{
    public required IPAddress OriginalDstIp { get; init; }
    public required int OriginalDstPort { get; init; }
    public TcpConnState State { get; set; } = TcpConnState.SynSent;
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime LastActivity { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// NAT connection tracking table for transparent TCP proxying.
/// Maps (clientIp, clientPort) to original destination (enterprise server IP:port).
/// Used by both WinDivert interceptor (adds entries on SYN) and ProxyServer (looks up on connection).
/// </summary>
public class NatTable
{
    private readonly ConcurrentDictionary<(IPAddress, int), NatEntry> _entries = new();
    private readonly TimeSpan _synTimeout = TimeSpan.FromMinutes(5);
    private readonly TimeSpan _establishedTimeout = TimeSpan.FromMinutes(30);
    private readonly TimeSpan _finTimeout = TimeSpan.FromMinutes(2);
    private Timer? _cleanupTimer;

    public void AddOrUpdate(IPAddress clientIp, int clientPort,
        IPAddress originalDstIp, int originalDstPort, TcpConnState state)
    {
        _entries.AddOrUpdate(
            (clientIp, clientPort),
            _ => new NatEntry
            {
                OriginalDstIp = originalDstIp,
                OriginalDstPort = originalDstPort,
                State = state,
                CreatedAt = DateTime.UtcNow,
                LastActivity = DateTime.UtcNow
            },
            (_, existing) =>
            {
                existing.State = state;
                existing.LastActivity = DateTime.UtcNow;
                return existing;
            });
    }

    public NatEntry? Lookup(IPAddress clientIp, int clientPort)
    {
        if (_entries.TryGetValue((clientIp, clientPort), out var entry))
        {
            entry.LastActivity = DateTime.UtcNow;
            return entry;
        }
        return null;
    }

    public bool Remove(IPAddress clientIp, int clientPort)
    {
        return _entries.TryRemove((clientIp, clientPort), out _);
    }

    public void UpdateState(IPAddress clientIp, int clientPort, TcpConnState newState)
    {
        if (_entries.TryGetValue((clientIp, clientPort), out var entry))
        {
            entry.State = newState;
            entry.LastActivity = DateTime.UtcNow;
        }
    }

    public int Count => _entries.Count;

    public void StartCleanup(TimeSpan interval)
    {
        _cleanupTimer = new Timer(CleanupStale, null, interval, interval);
    }

    public void StopCleanup()
    {
        _cleanupTimer?.Dispose();
        _cleanupTimer = null;
    }

    private void CleanupStale(object? state)
    {
        var now = DateTime.UtcNow;
        var toRemove = new List<(IPAddress, int)>();

        foreach (var kvp in _entries)
        {
            var timeout = kvp.Value.State == TcpConnState.SynSent ? _synTimeout
                        : kvp.Value.State == TcpConnState.Established ? _establishedTimeout
                        : _finTimeout;

            if (now - kvp.Value.LastActivity > timeout)
                toRemove.Add(kvp.Key);
        }

        foreach (var key in toRemove)
            _entries.TryRemove(key, out _);
    }
}
