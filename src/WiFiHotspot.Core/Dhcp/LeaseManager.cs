using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;

namespace WiFiHotspot.Core.Dhcp;

public class LeaseManager
{
    private readonly ConcurrentDictionary<string, LeaseEntry> _leases = new();
    private readonly DhcpConfiguration _config;
    private readonly object _allocLock = new();
    private uint _nextIpOffset;

    public event Action<LeaseEntry>? LeaseCreated;
    public event Action<LeaseEntry>? LeaseExpired;

    public LeaseManager(DhcpConfiguration config)
    {
        _config = config;
        var startBytes = config.RangeStart.GetAddressBytes();
        _nextIpOffset = 0;
    }

    public LeaseEntry? GetByMac(string mac)
    {
        return _leases.GetValueOrDefault(mac.ToUpperInvariant());
    }

    public LeaseEntry? GetByIp(IPAddress ip)
    {
        return _leases.Values.FirstOrDefault(l => l.AssignedIp.Equals(ip));
    }

    public bool IsIpInPool(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4) return false;

        uint value = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        uint start = BinaryPrimitives.ReadUInt32BigEndian(_config.RangeStart.GetAddressBytes());
        uint end = BinaryPrimitives.ReadUInt32BigEndian(_config.RangeEnd.GetAddressBytes());
        return value >= start && value <= end;
    }

    /// <summary>
    /// True when <paramref name="ip"/> is inside the pool and not currently held
    /// by a different, unexpired lease. A lease belonging to the same MAC may be reused.
    /// </summary>
    public bool IsIpAvailableFor(IPAddress ip, string mac)
    {
        if (!IsIpInPool(ip)) return false;

        var key = mac.ToUpperInvariant();
        return !_leases.Values.Any(l =>
            l.AssignedIp.Equals(ip)
            && !string.Equals(l.ClientId, key, StringComparison.OrdinalIgnoreCase)
            && !l.IsExpired);
    }

    public IPAddress AllocateIp(string mac)
    {
        lock (_allocLock)
        {
            var startBytes = _config.RangeStart.GetAddressBytes();
            // Use big-endian for IP address arithmetic (network byte order)
            uint startInt = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(startBytes);
            int rangeSize = _config.RangeSize;

            // Try to find a free IP starting from next offset
            for (int i = 0; i < rangeSize; i++)
            {
                uint offset = (_nextIpOffset + (uint)i) % (uint)rangeSize;
                uint candidateInt = startInt + offset;
                var candidateBytes = new byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(candidateBytes, candidateInt);
                var candidateIp = new IPAddress(candidateBytes);

                // Check if already leased and not expired
                var existing = _leases.Values
                    .FirstOrDefault(l => l.AssignedIp.Equals(candidateIp) && !l.IsExpired);

                if (existing is null)
                {
                    _nextIpOffset = offset + 1;
                    return candidateIp;
                }
            }

            throw new InvalidOperationException("No free IP addresses in pool");
        }
    }

    public LeaseEntry CreateOffer(string mac, IPAddress ip, TimeSpan duration)
    {
        var lease = new LeaseEntry
        {
            ClientId = mac.ToUpperInvariant(),
            AssignedIp = ip,
            LeaseStart = DateTime.UtcNow,
            LeaseExpiry = DateTime.UtcNow.AddMinutes(5), // Short offer expiry
            State = LeaseState.Offered,
        };

        _leases[lease.ClientId] = lease;
        LeaseCreated?.Invoke(lease);
        return lease;
    }

    public LeaseEntry ConfirmLease(string mac, IPAddress ip, TimeSpan duration)
    {
        var lease = _leases.GetValueOrDefault(mac.ToUpperInvariant());
        if (lease is null || !lease.AssignedIp.Equals(ip))
        {
            // New lease or IP changed
            lease = new LeaseEntry
            {
                ClientId = mac.ToUpperInvariant(),
                AssignedIp = ip,
            };
        }

        lease.LeaseStart = DateTime.UtcNow;
        lease.LeaseExpiry = DateTime.UtcNow.Add(duration);
        lease.State = LeaseState.Active;

        _leases[lease.ClientId] = lease;
        LeaseCreated?.Invoke(lease);
        return lease;
    }

    public void ReleaseLease(string mac)
    {
        var key = mac.ToUpperInvariant();
        if (_leases.TryRemove(key, out var lease))
        {
            lease.State = LeaseState.Expired;
        }
    }

    public void ExpireLeases()
    {
        foreach (var kvp in _leases)
        {
            if (kvp.Value.IsExpired && kvp.Value.State != LeaseState.Expired)
            {
                kvp.Value.State = LeaseState.Expired;
                LeaseExpired?.Invoke(kvp.Value);
            }
        }
    }

    public IReadOnlyList<LeaseEntry> GetActiveLeases()
    {
        return _leases.Values
            .Where(l => l.State == LeaseState.Active && !l.IsExpired)
            .ToList();
    }
}
