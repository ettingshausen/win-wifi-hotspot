using System.Net;
using WindivertDotnet;
using WiFiHotspot.Core.Diagnostics;

namespace WiFiHotspot.Core.Proxy;

/// <summary>
/// WinDivert-based transparent TCP proxy that intercepts hotspot client traffic
/// destined for enterprise IP ranges and redirects it to the local proxy process.
///
/// Architecture: Bidirectional NAT
/// - Forward (Forward layer): captures forwarded packets from hotspot clients
///   to enterprise IPs, redirects dst to local proxy (before WinNAT)
/// - Reverse (Network layer outbound): captures proxy responses to hotspot clients,
///   rewrites src back to original enterprise server address
///
/// Since WinDivert re-injected packets are attributed to WiFiHotspot.exe,
/// pigeon.sys intercepts the proxy's outbound connections → VPN tunnel.
/// </summary>
public class TransparentProxy : IDisposable
{
    private readonly AppLogger _logger;
    private readonly NatTable _natTable;
    private readonly IPAddress _proxyIp;
    private readonly int _proxyPort;
    private CancellationTokenSource? _cts;
    private Task? _forwardTask;
    private Task? _reverseTask;

    private WinDivert? _forwardDivert;
    private WinDivert? _reverseDivert;

    // Pre-allocated packet/address objects (reuse across loop iterations)
    private readonly WinDivertPacket _forwardPacket = new();
    private readonly WinDivertAddress _forwardAddr = new();
    private readonly WinDivertPacket _reversePacket = new();
    private readonly WinDivertAddress _reverseAddr = new();

    public NatTable NatTable => _natTable;

    public TransparentProxy(AppLogger logger, NatTable natTable, IPAddress proxyIp, int proxyPort)
    {
        _logger = logger;
        _natTable = natTable;
        _proxyIp = proxyIp;
        _proxyPort = proxyPort;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        _logger.Info("TransparentProxy", $"Starting: proxy {_proxyIp}:{_proxyPort}");

        var forwardFilter = BuildForwardFilter();
        var reverseFilter = BuildReverseFilter();

        _logger.Info("TransparentProxy", $"Forward filter: {forwardFilter}");
        _logger.Info("TransparentProxy", $"Reverse filter: {reverseFilter}");

        try
        {
            _forwardDivert = new WinDivert(forwardFilter, WinDivertLayer.Network, 100, WinDivertFlag.None);
            _reverseDivert = new WinDivert(reverseFilter, WinDivertLayer.Network, 100, WinDivertFlag.None);
            _logger.Info("TransparentProxy", "WinDivert handles initialized");
        }
        catch (Exception ex)
        {
            _logger.Error("TransparentProxy", $"WinDivert init failed: {ex.Message}", ex);
            throw;
        }

        _natTable.StartCleanup(TimeSpan.FromMinutes(1));

        _forwardTask = ForwardLoop(_cts.Token);
        _reverseTask = ReverseLoop(_cts.Token);

        _logger.Info("TransparentProxy", "Started - intercepting enterprise traffic → proxy → VPN");
        await Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _logger.Info("TransparentProxy", "Stopping...");
        _cts?.Cancel();

        try
        {
            if (_forwardTask is not null) await _forwardTask;
            if (_reverseTask is not null) await _reverseTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Warning("TransparentProxy", $"Loop stop error: {ex.Message}");
        }

        _forwardDivert?.Shutdown(WinDivertShutdown.Both);
        _reverseDivert?.Shutdown(WinDivertShutdown.Both);
        _forwardDivert?.Dispose();
        _reverseDivert?.Dispose();
        _forwardDivert = null;
        _reverseDivert = null;

        _natTable.StopCleanup();
        _cts?.Dispose();
        _cts = null;

        _logger.Info("TransparentProxy", "Stopped");
        await Task.CompletedTask;
    }

    /// <summary>
    /// Forward filter: captures inbound TCP packets from hotspot clients (192.168.137.x)
    /// destined for enterprise IP ranges, arriving on the hotspot virtual adapter.
    /// Uses NETWORK layer inbound (captures BEFORE routing/WinNAT).
    /// After modifying dst to local proxy, the packet is locally delivered instead of forwarded.
    /// </summary>
    private string BuildForwardFilter()
    {
        return "inbound and ip and tcp and " +
               "ip.SrcAddr >= 192.168.137.2 and ip.SrcAddr <= 192.168.137.254 and " +
               "(" +
               "  (ip.DstAddr >= 10.0.0.0 and ip.DstAddr <= 10.255.255.255) or " +
               "  (ip.DstAddr >= 172.16.0.0 and ip.DstAddr <= 172.31.255.255) or " +
               "  (ip.DstAddr >= 192.168.0.0 and ip.DstAddr <= 192.168.255.255) " +
               ") and " +
               "ip.DstAddr != 192.168.137.1 and ip.DstAddr != 192.168.137.255 and " +
               "ip.DstAddr != 192.168.137.0 and " +
               "tcp.DstPort != " + _proxyPort;
    }

    private string BuildReverseFilter()
    {
        return "outbound and ip and tcp and " +
               $"ip.SrcAddr == {_proxyIp} and tcp.SrcPort == {_proxyPort} and " +
               "ip.DstAddr >= 192.168.137.2 and ip.DstAddr <= 192.168.137.254";
    }

    private async Task ForwardLoop(CancellationToken ct)
    {
        _logger.Info("TransparentProxy", "Forward loop started");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _forwardDivert!.RecvAsync(_forwardPacket, _forwardAddr, ct);

                // Process packet synchronously (ref struct / unsafe not allowed in async)
                var action = ProcessForwardPacket();

                if (action == PacketAction.Send)
                    await _forwardDivert.SendAsync(_forwardPacket, _forwardAddr, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                _logger.Debug("TransparentProxy", $"Forward error: {ex.Message}");
                try { await Task.Delay(100, ct); } catch { break; }
            }
        }
        _logger.Info("TransparentProxy", "Forward loop ended");
    }

    private async Task ReverseLoop(CancellationToken ct)
    {
        _logger.Info("TransparentProxy", "Reverse loop started");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _reverseDivert!.RecvAsync(_reversePacket, _reverseAddr, ct);

                var action = ProcessReversePacket();

                if (action == PacketAction.Send)
                    await _reverseDivert.SendAsync(_reversePacket, _reverseAddr, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                _logger.Debug("TransparentProxy", $"Reverse error: {ex.Message}");
                try { await Task.Delay(100, ct); } catch { break; }
            }
        }
        _logger.Info("TransparentProxy", "Reverse loop ended");
    }

    private enum PacketAction { Send, Drop }

    /// <summary>
    /// Synchronous packet processing for forward (outbound redirect).
    /// Accesses WinDivertParseResult (ref struct) and IPV4Header/TcpHeader (pointers)
    /// which are not allowed in async methods in C# 12.
    /// </summary>
    private unsafe PacketAction ProcessForwardPacket()
    {
        var result = _forwardPacket.GetParseResult();

        if (result.IPV4Header == null || result.TcpHeader == null)
            return PacketAction.Send; // Pass through non-IPv4/non-TCP

        var ip = result.IPV4Header;
        var tcp = result.TcpHeader;

        IPAddress srcIp = ip->SrcAddr;
        IPAddress dstIp = ip->DstAddr;
        int srcPort = tcp->SrcPort;
        int dstPort = tcp->DstPort;

        if (!IsEnterpriseIp(dstIp))
            return PacketAction.Send; // Not enterprise, pass through

        bool isSyn = tcp->Syn && !tcp->Ack;
        bool isFin = tcp->Fin;
        bool isRst = tcp->Rst;

        if (isSyn)
        {
            _natTable.AddOrUpdate(srcIp, srcPort, dstIp, dstPort, TcpConnState.SynSent);
            _logger.Info("TransparentProxy",
                $"SYN: {srcIp}:{srcPort} → {dstIp}:{dstPort} → proxy {_proxyIp}:{_proxyPort}");
        }
        else if (isFin || isRst)
        {
            _natTable.UpdateState(srcIp, srcPort,
                isRst ? TcpConnState.Closed : TcpConnState.FinWait);
        }
        else
        {
            if (_natTable.Lookup(srcIp, srcPort) is null)
                return PacketAction.Send; // No NAT entry, pass through
            _natTable.UpdateState(srcIp, srcPort, TcpConnState.Established);
        }

        // Redirect destination to proxy
        ip->DstAddr = _proxyIp;
        tcp->DstPort = (ushort)_proxyPort;

        // Recalculate checksums
        _forwardPacket.CalcChecksums(_forwardAddr, ChecksumsFlag.All);

        return PacketAction.Send;
    }

    /// <summary>
    /// Synchronous packet processing for reverse NAT (inbound src rewrite).
    /// </summary>
    private unsafe PacketAction ProcessReversePacket()
    {
        var result = _reversePacket.GetParseResult();

        if (result.IPV4Header == null || result.TcpHeader == null)
            return PacketAction.Send;

        var ip = result.IPV4Header;
        var tcp = result.TcpHeader;

        var clientIp = ip->DstAddr;
        int clientPort = tcp->DstPort;

        var natEntry = _natTable.Lookup(clientIp, clientPort);

        if (natEntry is null)
            return PacketAction.Send; // No NAT entry, pass through

        // Reverse NAT: rewrite source from proxy to original enterprise server
        ip->SrcAddr = natEntry.OriginalDstIp;
        tcp->SrcPort = (ushort)natEntry.OriginalDstPort;

        _reversePacket.CalcChecksums(_reverseAddr, ChecksumsFlag.All);

        return PacketAction.Send;
    }

    private static bool IsEnterpriseIp(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4) return false;

        if (bytes[0] == 10) return true;
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
        if (bytes[0] == 192 && bytes[1] == 168)
        {
            if (bytes[2] == 137) return false;
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _forwardDivert?.Shutdown(WinDivertShutdown.Both);
        _reverseDivert?.Shutdown(WinDivertShutdown.Both);
        _forwardDivert?.Dispose();
        _reverseDivert?.Dispose();
        _cts?.Dispose();
    }
}
