using System.Net;
using System.Net.Sockets;
using WiFiHotspot.Core.Diagnostics;

namespace WiFiHotspot.Core.Proxy;

/// <summary>
/// DNS proxy that intercepts DNS queries from hotspot clients.
/// Uses the host's system DNS resolver (Dns.GetHostAddresses) for all lookups,
/// so that VPN clients like YunShu can apply split-DNS and resolve internal domains.
///
/// Binds UDP port 53 via SO_REUSEADDR alongside Windows Dnscache (svchost).
/// When bound to the specific hotspot IP (192.168.137.1), Windows delivers
/// queries for that IP to our socket (most-specific match wins over 0.0.0.0).
///
/// Runs in WiFiHotspot.exe process so pigeon.sys intercepts DNS resolution
/// calls and tunnels them through VPN for enterprise DNS.
/// Also intercepts WPAD DNS queries for automatic proxy discovery.
/// </summary>
public class DnsProxy : IDisposable
{
    private readonly AppLogger _logger;
    private IPAddress _wpadIp;
    private Socket? _udpSocket;
    private Socket? _tcpListener;
    private CancellationTokenSource? _cts;

    public DnsProxy(AppLogger logger, string[]? upstreamDns = null, IPAddress? wpadIp = null)
    {
        _logger = logger;
        _wpadIp = wpadIp ?? IPAddress.Parse("192.168.137.1");
    }

    /// <summary>
    /// Update the WPAD response IP at runtime (after hotspot adapter detection).
    /// </summary>
    public void UpdateWpadIp(IPAddress ip)
    {
        _wpadIp = ip;
    }

    public async Task StartAsync(string bindAddress, int port, CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Bind UDP socket with SO_REUSEADDR to share port 53 with svchost.
        _udpSocket = await BindWithRetryAsync(SocketType.Dgram, bindAddress, port, "UDP", ct);

        // Also bind TCP port 53 (svchost doesn't use TCP 53 on Windows 11)
        try
        {
            _tcpListener = await BindWithRetryAsync(SocketType.Stream, bindAddress, port, "TCP", ct);
            _tcpListener!.Listen(16);
            _logger.Info("DNS", $"TCP DNS listener on {bindAddress}:{port}");
            _ = Task.Run(() => TcpAcceptLoop(_cts.Token), _cts.Token);
        }
        catch (Exception ex)
        {
            _logger.Warning("DNS", $"TCP port {port} unavailable: {ex.Message} (UDP-only, non-critical)");
        }

        _logger.Info("DNS", $"Using system DNS resolver (VPN-aware split DNS)");
        _ = Task.Run(() => UdpReceiveLoop(_cts.Token), _cts.Token);
        await Task.CompletedTask;
    }

    /// <summary>
    /// Bind a socket with SO_REUSEADDR, retrying if the address isn't available yet.
    /// Falls back to IPAddress.Any if the specific bindAddress keeps failing.
    /// </summary>
    private async Task<Socket> BindWithRetryAsync(SocketType socketType, string bindAddress, int port, string label, CancellationToken ct)
    {
        const int maxRetries = 5;
        var endpoint = new IPEndPoint(IPAddress.Parse(bindAddress), port);

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                var socket = new Socket(AddressFamily.InterNetwork, socketType,
                    socketType == SocketType.Dgram ? ProtocolType.Udp : ProtocolType.Tcp);
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                socket.Bind(endpoint);

                _logger.Info("DNS", $"{label} proxy on {bindAddress}:{port} (SO_REUSEADDR, WPAD → {_wpadIp})");
                return socket;
            }
            catch (Exception ex)
            {
                if (attempt < maxRetries)
                {
                    _logger.Debug("DNS", $"{label} bind attempt {attempt + 1}/{maxRetries + 1} failed: {ex.Message}, retrying in 1s...");
                    await Task.Delay(1000, ct);
                }
            }
        }

        // All retries for specific IP failed — fall back to 0.0.0.0
        _logger.Warning("DNS", $"Cannot bind {label} to {bindAddress}:{port}, trying 0.0.0.0:{port}...");
        var fallback = new Socket(AddressFamily.InterNetwork, socketType,
            socketType == SocketType.Dgram ? ProtocolType.Udp : ProtocolType.Tcp);
        fallback.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        fallback.Bind(new IPEndPoint(IPAddress.Any, port));
        _logger.Info("DNS", $"{label} proxy on 0.0.0.0:{port} (fallback, WPAD → {_wpadIp})");
        return fallback;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        _udpSocket?.Close();
        _tcpListener?.Close();
        _cts?.Dispose();
        await Task.CompletedTask;
    }

    private async Task UdpReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udpSocket!.ReceiveFromAsync(buffer, SocketFlags.None,
                    new IPEndPoint(IPAddress.Any, 0), ct);

                var clientEp = result.RemoteEndPoint as IPEndPoint;
                var data = buffer.AsSpan(0, result.ReceivedBytes).ToArray();

                _ = Task.Run(() => ForwardQuery(data, clientEp!, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException ex) when (ct.IsCancellationRequested) { break; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // WSAECONNRESET is expected with SO_REUSEADDR shared port.
                // Occurs when svchost also responds to the same query and the
                // client sends ICMP Port Unreachable for the duplicate.
            }
            catch (Exception ex)
            {
                _logger.Debug("DNS", $"UDP receive error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// TCP DNS accept loop. Handles DNS queries over TCP (large responses, some clients prefer TCP).
    /// </summary>
    private async Task TcpAcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _tcpListener!.AcceptAsync(ct);
                client.NoDelay = true;
                _ = Task.Run(() => HandleTcpQuery(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                _logger.Debug("DNS", $"TCP accept error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Handle a single TCP DNS query. DNS-over-TCP has a 2-byte length prefix.
    /// </summary>
    private async Task HandleTcpQuery(Socket client, CancellationToken ct)
    {
        try
        {
            using var stream = new NetworkStream(client, ownsSocket: true);
            stream.ReadTimeout = 5000;

            // Read 2-byte length prefix (DNS-over-TCP format)
            var lenBuf = new byte[2];
            int read = 0;
            while (read < 2)
            {
                var n = await stream.ReadAsync(lenBuf.AsMemory(read, 2 - read), ct);
                if (n == 0) return;
                read += n;
            }
            int queryLen = (lenBuf[0] << 8) | lenBuf[1];
            if (queryLen > 4096 || queryLen < 12) return;

            var query = new byte[queryLen];
            read = 0;
            while (read < queryLen)
            {
                var n = await stream.ReadAsync(query.AsMemory(read, queryLen - read), ct);
                if (n == 0) return;
                read += n;
            }

            var response = await ProcessQuery(query);

            // Send response with 2-byte length prefix
            var respLen = new byte[] { (byte)(response.Length >> 8), (byte)(response.Length & 0xFF) };
            await stream.WriteAsync(respLen, ct);
            await stream.WriteAsync(response, ct);
            await stream.FlushAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.Debug("DNS", $"TCP query error: {ex.Message}");
        }
    }

    /// <summary>
    /// Process a DNS query using the host's system DNS resolver.
    /// This ensures VPN clients (like YunShu) can apply split-DNS policies
    /// and resolve internal enterprise domains correctly.
    /// </summary>
    private async Task<byte[]> ProcessQuery(byte[] query)
    {
        var domain = ExtractDomain(query);

        if (string.IsNullOrEmpty(domain))
            return BuildServfailResponse(query);

        // Intercept WPAD DNS queries — return our proxy IP directly
        if (IsWpadQuery(domain))
        {
            _logger.Info("DNS", $"WPAD intercept: {domain} → {_wpadIp}");
            return BuildDnsResponse(query, [_wpadIp]);
        }

        // Use system DNS resolver — goes through Windows DNS stack,
        // which VPN clients (YunShu/pigeon.sys) can intercept for
        // enterprise split-DNS resolution.
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(domain, AddressFamily.InterNetwork);

            if (addresses.Length == 0)
            {
                _logger.Debug("DNS", $"No IPv4 addresses for: {domain}");
                return BuildNxDomainResponse(query);
            }

            _logger.Debug("DNS", $"{domain} → {string.Join(", ", addresses.Select(a => a.ToString()))}");
            return BuildDnsResponse(query, addresses);
        }
        catch (SocketException)
        {
            _logger.Debug("DNS", $"Resolution failed: {domain}");
            return BuildNxDomainResponse(query);
        }
        catch (Exception ex)
        {
            _logger.Debug("DNS", $"Resolution error for {domain}: {ex.Message}");
            return BuildServfailResponse(query);
        }
    }

    private async Task ForwardQuery(byte[] query, IPEndPoint client, CancellationToken ct)
    {
        var response = await ProcessQuery(query);
        await _udpSocket!.SendToAsync(response, client, ct);
    }

    /// <summary>
    /// Check if a DNS query domain matches WPAD discovery patterns.
    /// Matches: wpad, wpad.local, wpad.localdomain, wpad.&lt;any-domain&gt;
    /// </summary>
    private static bool IsWpadQuery(string domain)
    {
        var lower = domain.ToLowerInvariant();
        if (lower == "wpad" || lower == "wpad.local") return true;
        if (lower.StartsWith("wpad.")) return true;
        return false;
    }

    /// <summary>
    /// Build a DNS response packet with one or more A record answers.
    /// </summary>
    private static byte[] BuildDnsResponse(byte[] query, IPAddress[] answers)
    {
        // Each answer: 2 (name ptr) + 2 (type) + 2 (class) + 4 (ttl) + 2 (rdlen) + 4 (ip) = 16 bytes
        var response = new byte[query.Length + answers.Length * 16];
        var offset = 0;

        // Copy header (12 bytes)
        for (int i = 0; i < 12; i++)
            response[offset++] = query[i];

        response[2] = (byte)(response[2] | 0x80); // QR = 1 (response)
        response[3] = (byte)(response[3] & 0xF0); // Clear RCODE

        // ANCOUNT
        response[6] = (byte)(answers.Length >> 8);
        response[7] = (byte)(answers.Length & 0xFF);

        // Copy question section
        for (int i = 12; i < query.Length; i++)
            response[offset++] = query[i];

        // Answer section: one A record per IP
        foreach (var ip in answers)
        {
            // Name pointer to question (offset 12)
            response[offset++] = 0xC0;
            response[offset++] = 0x0C;

            // Type A (0x0001), Class IN (0x0001)
            response[offset++] = 0x00; response[offset++] = 0x01;
            response[offset++] = 0x00; response[offset++] = 0x01;

            // TTL = 300 seconds
            response[offset++] = 0x00; response[offset++] = 0x00;
            response[offset++] = 0x01; response[offset++] = 0x2C;

            // RDLENGTH = 4, RDATA = IP address
            response[offset++] = 0x00; response[offset++] = 0x04;
            var ipBytes = ip.GetAddressBytes();
            foreach (var b in ipBytes)
                response[offset++] = b;
        }

        return response.AsSpan(0, offset).ToArray();
    }

    /// <summary>
    /// Build an NXDOMAIN (name does not exist) response.
    /// </summary>
    private static byte[] BuildNxDomainResponse(byte[] query)
    {
        var response = new byte[query.Length];
        Array.Copy(query, response, query.Length);

        response[2] = (byte)(response[2] | 0x80); // QR = 1 (response)
        response[3] = (byte)((response[3] & 0xF0) | 0x03); // RCODE = 3 (NXDOMAIN)

        return response;
    }

    /// <summary>
    /// Build a SERVFAIL (server failure) response.
    /// </summary>
    private static byte[] BuildServfailResponse(byte[] query)
    {
        var response = new byte[query.Length];
        Array.Copy(query, response, query.Length);

        response[2] = (byte)(response[2] | 0x80); // QR = 1 (response)
        response[3] = (byte)((response[3] & 0xF0) | 0x02); // RCODE = 2 (SERVFAIL)

        return response;
    }

    /// <summary>
    /// Extract domain name from DNS query packet (simplified parser).
    /// </summary>
    private static string? ExtractDomain(byte[] packet)
    {
        try
        {
            if (packet.Length < 12) return null;
            int offset = 12;
            var labels = new List<string>();
            while (offset < packet.Length)
            {
                int len = packet[offset];
                if (len == 0) break;
                if (len > 63) break;
                offset++;
                if (offset + len > packet.Length) break;
                labels.Add(System.Text.Encoding.ASCII.GetString(packet, offset, len));
                offset += len;
            }
            return labels.Count > 0 ? string.Join(".", labels) : null;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _udpSocket?.Close();
        _tcpListener?.Close();
        _cts?.Dispose();
    }
}
