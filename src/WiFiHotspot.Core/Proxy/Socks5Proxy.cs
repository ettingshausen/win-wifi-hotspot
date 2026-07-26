using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using WiFiHotspot.Core.Diagnostics;

namespace WiFiHotspot.Core.Proxy;

/// <summary>
/// SOCKS5 proxy server that runs within the WiFiHotspot process.
/// When pigeon.sys (WFP driver) intercepts outbound connections from this process,
/// traffic is tunneled through the WireGuard VPN — allowing hotspot clients to
/// access enterprise internal resources.
///
/// Protocol: RFC 1928 (SOCKS5) + RFC 1929 (Username/Password Auth, optional)
/// Supported: CONNECT command, NO AUTH method, IPv4/IPv6/Domain addresses
/// </summary>
public class Socks5Proxy : ISocks5Proxy
{
    private const byte SocksVersion = 0x05;
    private const byte AuthNoAuth = 0x00;
    private const byte AuthNoneAccepted = 0xFF;
    private const byte CmdConnect = 0x01;
    private const byte AtypIPv4 = 0x01;
    private const byte AtypDomain = 0x03;
    private const byte AtypIPv6 = 0x04;
    private const byte RepSuccess = 0x00;
    private const byte RepGeneralFailure = 0x01;
    private const byte RepCommandNotSupported = 0x07;
    private const byte RepAddressTypeNotSupported = 0x08;

    private const int BufferSize = 16384;

    private readonly AppLogger _logger;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<long, Socks5ClientInfo> _clients = new();
    private readonly ConcurrentDictionary<long, long> _clientBytes = new();
    private long _nextClientId;
    private long _totalBytesRelayed;

    public bool IsRunning { get; private set; }
    public int ActiveConnections => _clients.Count;
    public long TotalBytesRelayed => Interlocked.Read(ref _totalBytesRelayed);

    public event Action<Socks5ClientInfo>? ClientConnected;
    public event Action<Socks5ClientInfo>? ClientDisconnected;

    public Socks5Proxy(AppLogger logger)
    {
        _logger = logger;
    }

    public async Task StartAsync(string bindAddress, int port, CancellationToken ct = default)
    {
        if (IsRunning)
            throw new InvalidOperationException("SOCKS5 proxy is already running");

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ip = IPAddress.Parse(bindAddress);
        _listener = new TcpListener(new IPEndPoint(ip, port));
        _listener.Start(backlog: 32);

        IsRunning = true;
        _logger.Info("SOCKS5", $"Proxy listening on {bindAddress}:{port}");

        // Accept loop
        _ = Task.Run(async () =>
        {
            try
            {
                while (!_cts.Token.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    client.NoDelay = true;
                    _ = Task.Run(() => HandleClientAsync(client, _cts.Token));
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                _logger.Error("SOCKS5", "Accept loop error", ex);
            }
        }, _cts.Token);

        await Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (!IsRunning) return;

        _logger.Info("SOCKS5", "Stopping proxy...");
        _cts?.Cancel();

        try { _listener?.Stop(); } catch { }

        // Close all active client connections
        foreach (var kvp in _clients)
        {
            try
            {
                // We don't hold the TcpClient reference directly,
                // but cancellation will close the streams
            }
            catch { }
        }
        _clients.Clear();

        IsRunning = false;
        _logger.Info("SOCKS5", "Proxy stopped");
        await Task.CompletedTask;
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var clientId = Interlocked.Increment(ref _nextClientId);
        var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
        var info = new Socks5ClientInfo
        {
            ClientIp = remoteEp?.Address.ToString() ?? "unknown",
            ClientPort = remoteEp?.Port ?? 0,
            ConnectedAt = DateTime.Now,
        };

        NetworkStream? clientStream = null;
        TcpClient? targetClient = null;

        try
        {
            clientStream = client.GetStream();

            // Step 1: Greeting — client sends auth methods
            // Format: VER(1) + NMETHODS(1) + METHODS(N)
            var greeting = await ReadExactAsync(clientStream, 2, ct);
            if (greeting[0] != SocksVersion)
            {
                _logger.Warning("SOCKS5", $"[{clientId}] Invalid SOCKS version: {greeting[0]}");
                client.Close();
                return;
            }

            var nMethods = greeting[1];
            var methods = await ReadExactAsync(clientStream, nMethods, ct);

            // Check if NO AUTH is supported
            bool noAuthSupported = methods.Contains(AuthNoAuth);
            if (!noAuthSupported)
            {
                _logger.Warning("SOCKS5", $"[{clientId}] No acceptable auth method");
                await clientStream.WriteAsync(new byte[] { SocksVersion, AuthNoneAccepted }, ct);
                client.Close();
                return;
            }

            // Respond: VER + selected method (NO AUTH)
            await clientStream.WriteAsync(new byte[] { SocksVersion, AuthNoAuth }, ct);

            // Step 2: Connection request
            // Format: VER(1) + CMD(1) + RSV(1) + ATYP(1) + DSTADDR(variable) + DSTPORT(2)
            var request = await ReadExactAsync(clientStream, 4, ct);
            if (request[0] != SocksVersion)
            {
                _logger.Warning("SOCKS5", $"[{clientId}] Invalid request version");
                client.Close();
                return;
            }

            var cmd = request[1];
            var atyp = request[3];

            if (cmd != CmdConnect)
            {
                _logger.Warning("SOCKS5", $"[{clientId}] Unsupported command: {cmd}");
                await SendReplyAsync(clientStream, RepCommandNotSupported, ct);
                client.Close();
                return;
            }

            // Parse destination address
            string targetHost;
            switch (atyp)
            {
                case AtypIPv4:
                    var ipv4Bytes = await ReadExactAsync(clientStream, 4, ct);
                    targetHost = new IPAddress(ipv4Bytes).ToString();
                    break;

                case AtypDomain:
                    var domainLenBuf = await ReadExactAsync(clientStream, 1, ct);
                    var domainLen = domainLenBuf[0];
                    var domainBytes = await ReadExactAsync(clientStream, domainLen, ct);
                    targetHost = System.Text.Encoding.ASCII.GetString(domainBytes);
                    break;

                case AtypIPv6:
                    var ipv6Bytes = await ReadExactAsync(clientStream, 16, ct);
                    targetHost = new IPAddress(ipv6Bytes).ToString();
                    break;

                default:
                    _logger.Warning("SOCKS5", $"[{clientId}] Unsupported address type: {atyp}");
                    await SendReplyAsync(clientStream, RepAddressTypeNotSupported, ct);
                    client.Close();
                    return;
            }

            // Parse destination port (2 bytes, big-endian)
            var portBytes = await ReadExactAsync(clientStream, 2, ct);
            var targetPort = (portBytes[0] << 8) | portBytes[1];

            info = info with { TargetHost = targetHost, TargetPort = targetPort };
            _clients[clientId] = info;

            _logger.Info("SOCKS5", $"[{clientId}] CONNECT {targetHost}:{targetPort} from {info.ClientIp}:{info.ClientPort}");

            // Step 3: Connect to target
            // This outbound connection is from WiFiHotspot.exe process → pigeon.sys intercepts → VPN tunnel
            targetClient = new TcpClient { NoDelay = true };
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(15));

            try
            {
                await targetClient.ConnectAsync(targetHost, targetPort, connectCts.Token);
            }
            catch (Exception ex)
            {
                _logger.Warning("SOCKS5", $"[{clientId}] Connect to {targetHost}:{targetPort} failed: {ex.Message}");
                await SendReplyAsync(clientStream, RepGeneralFailure, ct);
                client.Close();
                return;
            }

            // Step 4: Send success reply
            // Reply: VER(1) + REP(1) + RSV(1) + ATYP(1) + BND.ADDR(variable) + BND.PORT(2)
            await SendReplyAsync(clientStream, RepSuccess, ct, targetClient);

            ClientConnected?.Invoke(info);

            // Step 5: Bidirectional relay
            var targetStream = targetClient.GetStream();
            var relayTask = Task.WhenAll(
                RelayAsync(clientStream, targetStream, clientId, info, $"[{clientId}] C→T", ct),
                RelayAsync(targetStream, clientStream, clientId, info, $"[{clientId}] T→C", ct)
            );

            await relayTask;
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            _logger.Debug("SOCKS5", $"[{clientId}] Error: {ex.Message}");
        }
        finally
        {
            _clients.TryRemove(clientId, out _);
            _clientBytes.TryRemove(clientId, out var bytes);
            targetClient?.Close();
            client?.Close();

            _logger.Info("SOCKS5",
                $"[{clientId}] Disconnected {info.TargetHost}:{info.TargetPort} " +
                $"(relayed {bytes:N0} bytes)");

            ClientDisconnected?.Invoke(info);
        }
    }

    private async Task RelayAsync(NetworkStream src, NetworkStream dst,
        long clientId, Socks5ClientInfo info, string label, CancellationToken ct)
    {
        var buffer = new byte[BufferSize];
        try
        {
            int bytesRead;
            while ((bytesRead = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                await dst.FlushAsync(ct);

                _clientBytes.AddOrUpdate(clientId, bytesRead, (_, existing) => existing + bytesRead);
                Interlocked.Add(ref _totalBytesRelayed, bytesRead);
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (read == 0) throw new IOException("Connection closed unexpectedly");
            offset += read;
        }
        return buffer;
    }

    private static async Task SendReplyAsync(NetworkStream stream, byte reply,
        CancellationToken ct, TcpClient? targetClient = null)
    {
        // Build reply with bound address from target client
        byte[] replyPacket;

        if (targetClient != null)
        {
            var localEp = targetClient.Client.LocalEndPoint as IPEndPoint;
            if (localEp != null)
            {
                var addrBytes = localEp.Address.GetAddressBytes();
                byte atyp = localEp.Address.AddressFamily == AddressFamily.InterNetwork
                    ? AtypIPv4 : AtypIPv6;

                replyPacket = new byte[4 + addrBytes.Length + 2];
                replyPacket[0] = SocksVersion;
                replyPacket[1] = reply;
                replyPacket[2] = 0x00; // reserved
                replyPacket[3] = atyp;
                Array.Copy(addrBytes, 0, replyPacket, 4, addrBytes.Length);
                replyPacket[4 + addrBytes.Length] = (byte)(localEp.Port >> 8);
                replyPacket[4 + addrBytes.Length + 1] = (byte)(localEp.Port & 0xFF);
            }
            else
            {
                replyPacket = BuildSimpleReply(reply);
            }
        }
        else
        {
            replyPacket = BuildSimpleReply(reply);
        }

        await stream.WriteAsync(replyPacket, ct);
    }

    private static byte[] BuildSimpleReply(byte reply)
    {
        // VER + REP + RSV + ATYP(IPv4) + BND.ADDR(0.0.0.0) + BND.PORT(0)
        return [SocksVersion, reply, 0x00, AtypIPv4, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _listener?.Stop();
        _cts?.Dispose();
    }
}
