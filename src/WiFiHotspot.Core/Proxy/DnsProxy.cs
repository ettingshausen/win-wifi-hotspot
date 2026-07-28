using System.Net;
using System.Net.Sockets;
using WiFiHotspot.Core.Diagnostics;

namespace WiFiHotspot.Core.Proxy;

/// <summary>
/// DNS proxy that intercepts DNS queries from hotspot clients.
/// Uses SO_REUSEADDR to bind UDP port 53 alongside Windows Dnscache (svchost).
/// When bound to the specific hotspot IP (192.168.137.1), Windows delivers
/// queries for that IP to our socket (most-specific match wins over 0.0.0.0).
///
/// Runs in WiFiHotspot.exe process so pigeon.sys intercepts outbound DNS
/// and tunnels through VPN for enterprise DNS resolution.
/// Also intercepts WPAD DNS queries for automatic proxy discovery.
/// </summary>
public class DnsProxy : IDisposable
{
    private readonly AppLogger _logger;
    private readonly string[] _upstreamDns;
    private IPAddress _wpadIp;
    private Socket? _udpSocket;
    private Socket? _tcpListener;
    private CancellationTokenSource? _cts;

    public DnsProxy(AppLogger logger, string[] upstreamDns, IPAddress? wpadIp = null)
    {
        _logger = logger;
        _upstreamDns = upstreamDns.Length > 0 ? upstreamDns : ["8.8.8.8", "114.114.114.114"];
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
        // When binding to a specific IP (hotspot adapter), Windows delivers
        // queries for that IP to us (most-specific match).
        // Retry with delays: hotspot adapter IP may not be fully available yet.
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
        Exception? lastEx = null;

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
                lastEx = ex;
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
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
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
    /// Process a DNS query: intercept WPAD queries, forward everything else to upstream.
    /// Shared by both UDP and TCP paths.
    /// </summary>
    private async Task<byte[]> ProcessQuery(byte[] query)
    {
        var domain = ExtractDomain(query);

        // Intercept WPAD DNS queries — return our proxy IP directly
        if (!string.IsNullOrEmpty(domain) && IsWpadQuery(domain))
        {
            _logger.Info("DNS", $"WPAD intercept: {domain} → {_wpadIp}");
            return BuildDnsResponse(query, _wpadIp);
        }

        // Forward to upstream DNS (per-query socket — UDP has no connection overhead)
        foreach (var upstream in _upstreamDns)
        {
            try
            {
                using var upstreamSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                upstreamSocket.ReceiveTimeout = 5000;
                upstreamSocket.SendTimeout = 3000;

                var upstreamEp = new IPEndPoint(IPAddress.Parse(upstream), 53);
                await upstreamSocket.SendToAsync(query, upstreamEp);

                var response = new byte[4096];
                var received = await upstreamSocket.ReceiveAsync(response);

                if (!string.IsNullOrEmpty(domain))
                    _logger.Debug("DNS", $"Resolved: {domain} → {upstream}");

                return response.AsSpan(0, received).ToArray();
            }
            catch (Exception ex)
            {
                _logger.Debug("DNS", $"Upstream {upstream} failed: {ex.Message}, trying next...");
            }
        }

        _logger.Warning("DNS", "All upstream DNS failed, returning SERVFAIL");
        return BuildServfailResponse(query);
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
    /// Build a DNS response packet that resolves the queried domain to the given IP.
    /// Reuses the query packet's header and question section, adds an A record answer.
    /// </summary>
    private static byte[] BuildDnsResponse(byte[] query, IPAddress answerIp)
    {
        var response = new byte[query.Length + 16];
        var offset = 0;

        // Copy header (12 bytes), set QR=1 (response), ANCOUNT=1
        for (int i = 0; i < 12; i++)
            response[offset++] = query[i];

        response[2] = (byte)(response[2] | 0x80); // QR = 1
        response[3] = (byte)(response[3] & 0xF0); // Clear RCODE
        response[6] = 0; // ANCOUNT high byte
        response[7] = 1; // ANCOUNT low byte = 1

        // Copy question section
        for (int i = 12; i < query.Length; i++)
            response[offset++] = query[i];

        // Answer section: name pointer (0xC0 0x0C = offset 12 = question name)
        response[offset++] = 0xC0;
        response[offset++] = 0x0C;

        // Type A (0x0001), Class IN (0x0001)
        response[offset++] = 0x00; response[offset++] = 0x01;
        response[offset++] = 0x00; response[offset++] = 0x01;

        // TTL = 300 seconds (write as 4 bytes)
        response[offset++] = 0x00; response[offset++] = 0x00;
        response[offset++] = 0x01; response[offset++] = 0x2C;

        // RDLENGTH = 4, RDATA = IP address
        response[offset++] = 0x00; response[offset++] = 0x04;
        var ipBytes = answerIp.GetAddressBytes();
        foreach (var b in ipBytes)
            response[offset++] = b;

        return response.AsSpan(0, offset).ToArray();
    }

    /// <summary>
    /// Build a DNS response with SERVFAIL (server failure) RCODE.
    /// Used when all upstream DNS servers fail.
    /// </summary>
    private static byte[] BuildServfailResponse(byte[] query)
    {
        var response = new byte[query.Length];
        Array.Copy(query, response, query.Length);

        // Set QR=1 (response), RCODE=2 (SERVFAIL)
        response[2] = (byte)(response[2] | 0x80); // QR = 1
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
