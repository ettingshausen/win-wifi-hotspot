using System.Buffers.Binary;
using System.Net;

namespace WiFiHotspot.Core.Dhcp;

/// <summary>
/// Handles DHCP message processing: DISCOVER→OFFER, REQUEST→ACK.
/// </summary>
public class DhcpStateMachine
{
    private readonly LeaseManager _leases;
    private readonly DhcpConfiguration _config;
    private readonly Core.Diagnostics.AppLogger _logger;

    public DhcpStateMachine(DhcpConfiguration config, LeaseManager leases, Core.Diagnostics.AppLogger logger)
    {
        _config = config;
        _leases = leases;
        _logger = logger;
    }

    public DhcpMessage? ProcessMessage(DhcpMessage request)
    {
        var msgType = request.GetMessageType();
        if (msgType is null) return null;

        return msgType switch
        {
            DhcpMessageType.Discover => HandleDiscover(request),
            DhcpMessageType.Request => HandleRequest(request),
            DhcpMessageType.Release => HandleRelease(request),
            DhcpMessageType.Decline => HandleDecline(request),
            _ => null
        };
    }

    private DhcpMessage HandleDiscover(DhcpMessage request)
    {
        var mac = request.GetMacString();
        _logger.Info("DHCP", $"DISCOVER from {mac}");

        // Check if client already has a lease
        var existing = _leases.GetByMac(mac);
        var ip = existing?.AssignedIp ?? _leases.AllocateIp(mac);

        // Create an offer
        _leases.CreateOffer(mac, ip, _config.LeaseDuration);
        _logger.Info("DHCP", $"OFFER {ip} to {mac}");

        return BuildResponse(request, DhcpMessageType.Offer, ip);
    }

    private DhcpMessage? HandleRequest(DhcpMessage request)
    {
        var mac = request.GetMacString();

        // Check if request is for us (server identifier matches)
        var serverIdOpt = request.Options.FirstOrDefault(o => o.Type == DhcpOption.ServerIdentifier);
        if (serverIdOpt is not null)
        {
            var requestedServer = new IPAddress(serverIdOpt.Data);
            if (!requestedServer.Equals(_config.ServerIp))
            {
                _logger.Debug("DHCP", $"REQUEST from {mac} for different server {requestedServer}, ignoring");
                return null;
            }
        }

        // Get requested IP
        var reqIpOpt = request.Options.FirstOrDefault(o => o.Type == DhcpOption.RequestedIp);
        IPAddress requestedIp;
        if (reqIpOpt is not null)
        {
            requestedIp = new IPAddress(reqIpOpt.Data);
        }
        else if (request.CiAddr != IPAddress.Any)
        {
            requestedIp = request.CiAddr;
        }
        else
        {
            // No IP requested, try existing lease
            var existing = _leases.GetByMac(mac);
            requestedIp = existing?.AssignedIp ?? _leases.AllocateIp(mac);
        }

        // Confirm the lease
        var lease = _leases.ConfirmLease(mac, requestedIp, _config.LeaseDuration);

        // Extract hostname if provided
        var hostOpt = request.Options.FirstOrDefault(o => o.Type == DhcpOption.HostName);
        if (hostOpt is not null)
        {
            lease.Hostname = System.Text.Encoding.ASCII.GetString(hostOpt.Data);
        }

        _logger.Info("DHCP", $"ACK {requestedIp} to {mac}" +
            (string.IsNullOrEmpty(lease.Hostname) ? "" : $" ({lease.Hostname})"));

        return BuildResponse(request, DhcpMessageType.Ack, requestedIp);
    }

    private DhcpMessage? HandleRelease(DhcpMessage request)
    {
        var mac = request.GetMacString();
        _logger.Info("DHCP", $"RELEASE from {mac}");
        _leases.ReleaseLease(mac);
        return null; // No response for RELEASE
    }

    private DhcpMessage? HandleDecline(DhcpMessage request)
    {
        var mac = request.GetMacString();
        _logger.Warning("DHCP", $"DECLINE from {mac}");
        _leases.ReleaseLease(mac);
        return null;
    }

    private DhcpMessage BuildResponse(DhcpMessage request, DhcpMessageType type, IPAddress yiaddr)
    {
        var resp = new DhcpMessage
        {
            Op = 2,  // Reply
            HType = request.HType,
            HLen = request.HLen,
            Xid = request.Xid,
            Flags = request.Flags,
            YiAddr = yiaddr,
            SiAddr = _config.ServerIp,
            CHAddr = request.CHAddr,
        };

        // If client already knows its IP (renewal), set ciaddr
        if (request.CiAddr != IPAddress.Any && type == DhcpMessageType.Ack)
            resp.CiAddr = request.CiAddr;

        // Message type
        resp.Options.Add(new DhcpOptionData(DhcpOption.MessageType, new[] { (byte)type }));

        // Server identifier
        resp.Options.Add(new DhcpOptionData(DhcpOption.ServerIdentifier, _config.ServerIp.GetAddressBytes()));

        // Subnet mask
        resp.Options.Add(new DhcpOptionData(DhcpOption.SubnetMask, _config.SubnetMaskBytes));

        // Gateway / Router
        resp.Options.Add(new DhcpOptionData(DhcpOption.Router, _config.Gateway.GetAddressBytes()));

        // DNS servers
        var dnsData = _config.DnsServers.SelectMany(d => d.GetAddressBytes()).ToArray();
        if (dnsData.Length > 0)
            resp.Options.Add(new DhcpOptionData(DhcpOption.DnsServer, dnsData));

        // Domain Name (option 15) — enables WPAD DNS discovery (wpad.<domain>)
        if (!string.IsNullOrEmpty(_config.DomainName))
        {
            var domainData = System.Text.Encoding.ASCII.GetBytes(_config.DomainName);
            resp.Options.Add(new DhcpOptionData(DhcpOption.DomainName, domainData));
            _logger.Info("DHCP", $"Including Domain Name option 15: {_config.DomainName}");
        }

        // Lease time
        var leaseBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(leaseBytes, (uint)_config.LeaseDuration.TotalSeconds);
        resp.Options.Add(new DhcpOptionData(DhcpOption.LeaseTime, leaseBytes));

        // Renewal time (T1 = 50% of lease)
        var renewalBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(renewalBytes, (uint)(_config.LeaseDuration.TotalSeconds * 0.5));
        resp.Options.Add(new DhcpOptionData(DhcpOption.RenewalTime, renewalBytes));

        // Rebinding time (T2 = 87.5% of lease)
        var rebindingBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(rebindingBytes, (uint)(_config.LeaseDuration.TotalSeconds * 0.875));
        resp.Options.Add(new DhcpOptionData(DhcpOption.RebindingTime, rebindingBytes));

        // WPAD (Web Proxy Auto-Discovery) option 252
        if (!string.IsNullOrEmpty(_config.WpadUrl))
        {
            var wpadData = System.Text.Encoding.ASCII.GetBytes(_config.WpadUrl);
            resp.Options.Add(new DhcpOptionData(DhcpOption.Wpad, wpadData));
            _logger.Info("DHCP", $"Including WPAD option 252: {_config.WpadUrl} ({wpadData.Length} bytes)");
        }
        else
        {
            _logger.Warning("DHCP", "WPAD URL is empty, skipping option 252");
        }

        return resp;
    }
}
