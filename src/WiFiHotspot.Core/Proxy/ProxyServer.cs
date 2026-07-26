using System.Net;
using System.Net.Sockets;
using System.Text;
using WiFiHotspot.Core.Diagnostics;

namespace WiFiHotspot.Core.Proxy;

/// <summary>
/// Combined HTTP server providing:
/// 1. WPAD PAC file on port 80 (for DNS-based WPAD discovery: wpad → 192.168.137.1 → /wpad.dat)
/// 2. HTTP proxy on proxyPort (8080) — transparent forwarding via CONNECT
/// 3. HTTPS proxy (CONNECT tunnel) on proxyPort
/// 4. Setup wizard / captive portal on port 80
///
/// Runs in WiFiHotspot.exe process → pigeon.sys intercepts outbound connections → VPN tunnel.
/// </summary>
public class ProxyServer : IDisposable
{
    private readonly AppLogger _logger;
    private string _proxyHost;
    private readonly int _proxyPort;
    private readonly NatTable? _natTable;
    private TcpListener? _listener;
    private TcpListener? _portalListener;
    private CancellationTokenSource? _cts;
    private long _requestCount;
    private int _socksPort = 1080;

    /// <summary>
    /// Enterprise IP ranges that should be routed through VPN.
    /// </summary>
    private static readonly (string prefix, int cidr)[] EnterpriseRanges =
    [
        ("10.0.0.0", 8),
        ("172.16.0.0", 12),
        ("192.168.0.0", 16),
    ];

    public long RequestCount => Interlocked.Read(ref _requestCount);

    public ProxyServer(AppLogger logger, string proxyHost, int proxyPort, NatTable? natTable = null)
    {
        _logger = logger;
        _proxyHost = proxyHost;
        _proxyPort = proxyPort;
        _natTable = natTable;
    }

    /// <summary>
    /// Update the proxy host IP and SOCKS port at runtime (after hotspot adapter detection).
    /// Windows Mobile Hotspot always uses 192.168.137.1, but this ensures
    /// correctness if the platform behavior ever changes.
    /// </summary>
    public void UpdateProxyHost(string host, int socksPort = 1080)
    {
        _proxyHost = host;
        _socksPort = socksPort;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Port 8080: HTTP/HTTPS proxy
        _listener = new TcpListener(new IPEndPoint(IPAddress.Any, _proxyPort));
        _listener.Start(backlog: 64);
        _logger.Info("Proxy", $"HTTP proxy on 0.0.0.0:{_proxyPort}");

        _ = Task.Run(AcceptLoop, _cts.Token);

        // Port 80: WPAD + setup wizard (captive portal)
        try
        {
            _portalListener = new TcpListener(new IPEndPoint(IPAddress.Any, 80));
            _portalListener.Start(backlog: 32);
            _logger.Info("Proxy", $"Setup portal + WPAD on 0.0.0.0:80");
            _ = Task.Run(PortalAcceptLoop, _cts.Token);
        }
        catch (Exception ex)
        {
            _logger.Warning("Proxy", $"Port 80 portal unavailable: {ex.Message}");
        }

        await Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        _listener?.Stop();
        _portalListener?.Stop();
        _cts?.Dispose();
        await Task.CompletedTask;
    }

    private async Task AcceptLoop()
    {
        while (!_cts!.Token.IsCancellationRequested)
        {
            try
            {
                var client = await _listener!.AcceptTcpClientAsync(_cts.Token);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, _cts.Token), _cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                _logger.Debug("Proxy", $"Accept error: {ex.Message}");
            }
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Port 80: WPAD PAC + Setup wizard / captive portal
    // ─────────────────────────────────────────────────────────────

    private async Task PortalAcceptLoop()
    {
        while (!_cts!.Token.IsCancellationRequested)
        {
            try
            {
                var client = await _portalListener!.AcceptTcpClientAsync(_cts.Token);
                client.NoDelay = true;
                _ = Task.Run(() => HandlePortalClient(client, _cts.Token), _cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                _logger.Debug("Portal", $"Accept error: {ex.Message}");
            }
        }
    }

    private async Task HandlePortalClient(TcpClient client, CancellationToken ct)
    {
        try
        {
            using var stream = client.GetStream();
            stream.ReadTimeout = 5_000;

            var firstLine = await ReadLineAsync(stream, ct);
            if (string.IsNullOrEmpty(firstLine)) return;

            _logger.Debug("Portal", $"Request: {firstLine}");

            // WPAD / PAC file requests (DNS-based WPAD: wpad → 192.168.137.1 → GET /wpad.dat)
            if (firstLine.StartsWith("GET /wpad.dat") || firstLine.StartsWith("GET /proxy.pac"))
            {
                await ServePacFile(stream, ct);
                return;
            }

            // Health check
            if (firstLine.StartsWith("GET /health"))
            {
                await SendHttp(stream, "200 OK", "text/plain", "OK", ct);
                return;
            }

            // Terminal proxy setup script (one-line curl | bash)
            if (firstLine.StartsWith("GET /setup-terminal.sh"))
            {
                await ServeTerminalSetupScript(stream, ct);
                return;
            }

            // iOS/macOS captive portal detection endpoints
            if (IsCaptivePortalCheck(firstLine))
            {
                _logger.Info("Portal", $"Captive portal check from {client.Client.RemoteEndPoint}");
                await ServeSetupWizard(stream, ct);
                return;
            }

            // Root URL or anything else → setup wizard
            if (firstLine.StartsWith("GET / ") || firstLine.StartsWith("GET /setup"))
            {
                await ServeSetupWizard(stream, ct);
                return;
            }

            // Default: setup wizard
            await ServeSetupWizard(stream, ct);
        }
        catch (Exception ex)
        {
            _logger.Debug("Portal", $"Error: {ex.Message}");
        }
        finally
        {
            client.Close();
        }
    }

    /// <summary>
    /// Detect iOS/macOS captive portal check URLs.
    /// These are well-known URLs that devices probe when connecting to a new network.
    /// </summary>
    private static bool IsCaptivePortalCheck(string requestLine)
    {
        // iOS: http://captive.apple.com/hotspot-detect.html
        // macOS: http://captive.apple.com/hotspot-detect.html
        // Android: http://connectivitycheck.gstatic.com/generate_204
        // Windows: http://www.msftconnecttest.com/connecttest.txt
        var cpPaths = new[]
        {
            "captive.apple.com",
            "connectivitycheck.gstatic.com",
            "connectivitycheck.android.com",
            "www.msftconnecttest.com",
            "detectportal.firefox.com",
        };
        foreach (var p in cpPaths)
        {
            if (requestLine.Contains(p, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private async Task ServeSetupWizard(NetworkStream stream, CancellationToken ct)
    {
        var html = GenerateSetupWizardHtml();
        var response = $"HTTP/1.1 200 OK\r\n" +
                       $"Content-Type: text/html; charset=utf-8\r\n" +
                       $"Content-Length: {Encoding.UTF8.GetByteCount(html)}\r\n" +
                       $"Cache-Control: no-cache\r\n" +
                       $"Connection: close\r\n\r\n{html}";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(response), ct);
        _logger.Info("Portal", "Served setup wizard");
    }

    private async Task ServeTerminalSetupScript(NetworkStream stream, CancellationToken ct)
    {
        var script = GenerateTerminalSetupScript();
        var response = $"HTTP/1.1 200 OK\r\n" +
                       $"Content-Type: text/x-shellscript; charset=utf-8\r\n" +
                       $"Content-Length: {Encoding.UTF8.GetByteCount(script)}\r\n" +
                       $"Content-Disposition: inline; filename=\"setup-proxy.sh\"\r\n" +
                       $"Cache-Control: no-cache\r\n" +
                       $"Connection: close\r\n\r\n{script}";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(response), ct);
        _logger.Info("Portal", "Served terminal setup script");
    }

    private string GenerateTerminalSetupScript()
    {
        var httpProxy = $"http://{_proxyHost}:{_proxyPort}";
        return $"""
            #!/bin/bash
            # WiFi VPN Hotspot — Terminal Proxy Setup
            # Usage: curl -s http://{_proxyHost}/setup-terminal.sh | bash

            PROXY="{httpProxy}"
            PROFILE="$HOME/.zshrc"

            # Detect shell
            if [ -n "$BASH_VERSION" ]; then
                PROFILE="$HOME/.bash_profile"
                [ -f "$HOME/.bashrc" ] && PROFILE="$HOME/.bashrc"
            elif [ -n "$ZSH_VERSION" ]; then
                PROFILE="$HOME/.zshrc"
            fi

            echo "=== WiFi VPN Hotspot — Terminal Proxy Setup ==="
            echo ""
            echo "Proxy: $PROXY"
            echo "Config: $PROFILE"
            echo ""

            # Set for current session
            export http_proxy="$PROXY"
            export https_proxy="$PROXY"
            export all_proxy="$PROXY"
            export no_proxy="localhost,127.0.0.1,192.168.137.1"

            # Persist to shell profile
            MARKER="# WiFiHotspot Proxy"
            if grep -q "$MARKER" "$PROFILE" 2>/dev/null; then
                echo "[✓] Proxy already configured in $PROFILE"
            else
                cat >> "$PROFILE" << EOF

            $MARKER
            export http_proxy="$PROXY"
            export https_proxy="$PROXY"
            export all_proxy="$PROXY"
            export no_proxy="localhost,127.0.0.1,192.168.137.1"
            EOF
                echo "[✓] Proxy settings added to $PROFILE"
            fi

            echo ""
            echo "Done! Open a new terminal or run: source $PROFILE"
            echo ""
            echo "Test: curl http://172.16.6.114:3000/"
            echo ""
            echo "To remove: grep -v '$MARKER' $PROFILE | grep -v 'proxy' > /tmp/rc && mv /tmp/rc $PROFILE"
            """;
    }

    private string GenerateSetupWizardHtml()
    {
        // Use regular string building to avoid raw-string-literal conflicts with CSS braces
        var sb = new StringBuilder(8192);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"zh-CN\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine("<title>WiFi VPN 热点 - 配置向导</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("* { box-sizing: border-box; margin: 0; padding: 0; }");
        sb.AppendLine("body { font-family: -apple-system, 'SF Pro', 'Helvetica Neue', sans-serif; background: #f5f5f7; color: #1d1d1f; padding: 20px; }");
        sb.AppendLine(".container { max-width: 600px; margin: 40px auto; }");
        sb.AppendLine("h1 { font-size: 28px; margin-bottom: 8px; }");
        sb.AppendLine(".subtitle { color: #86868b; margin-bottom: 32px; }");
        sb.AppendLine(".card { background: #fff; border-radius: 16px; padding: 24px; margin-bottom: 16px; box-shadow: 0 2px 12px rgba(0,0,0,0.08); }");
        sb.AppendLine(".card h2 { font-size: 20px; margin-bottom: 16px; }");
        sb.AppendLine(".step { display: flex; gap: 12px; margin-bottom: 16px; align-items: flex-start; }");
        sb.AppendLine(".step-num { width: 28px; height: 28px; border-radius: 50%; background: #0071e3; color: #fff; display: flex; align-items: center; justify-content: center; font-size: 14px; font-weight: 600; flex-shrink: 0; }");
        sb.AppendLine(".step-content { flex: 1; }");
        sb.AppendLine(".step-content p { margin-bottom: 4px; line-height: 1.5; }");
        sb.AppendLine(".proxy-addr { background: #f5f5f7; border-radius: 8px; padding: 12px; font-family: 'SF Mono', monospace; font-size: 16px; text-align: center; margin: 12px 0; color: #0071e3; font-weight: 600; letter-spacing: 0.5px; }");
        sb.AppendLine(".badge { display: inline-block; padding: 4px 12px; border-radius: 20px; font-size: 12px; font-weight: 600; }");
        sb.AppendLine(".badge-ok { background: #34c759; color: #fff; }");
        sb.AppendLine(".tabs { display: flex; gap: 8px; margin-bottom: 20px; }");
        sb.AppendLine(".tab { padding: 8px 16px; border-radius: 8px; background: #f5f5f7; cursor: pointer; font-size: 14px; font-weight: 500; border: none; }");
        sb.AppendLine(".tab.active { background: #0071e3; color: #fff; }");
        sb.AppendLine(".tab-content { display: none; }");
        sb.AppendLine(".tab-content.active { display: block; }");
        sb.AppendLine(".note { font-size: 13px; color: #86868b; margin-top: 8px; }");
        sb.AppendLine(".code-block { background: #1d1d1f; color: #30d158; border-radius: 8px; padding: 12px 16px; font-family: 'SF Mono', 'Menlo', monospace; font-size: 13px; margin: 8px 0; line-height: 1.6; overflow-x: auto; user-select: all; }");
        sb.AppendLine("a { color: #0071e3; text-decoration: none; }");
        sb.AppendLine("</style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("<div class=\"container\">");
        sb.AppendLine("  <h1>🌐 WiFi VPN 热点</h1>");
        sb.AppendLine("  <p class=\"subtitle\">连接企业内网 VPN 共享热点 <span class=\"badge badge-ok\">已连接</span></p>");
        sb.AppendLine("  <div class=\"card\">");
        sb.AppendLine("    <h2>📱 配置代理</h2>");
        sb.AppendLine("    <p style=\"margin-bottom:16px;color:#86868b;\">此热点通过主机 VPN 隧道转发流量。需要在设备上配置代理才能访问内网资源。</p>");
        sb.AppendLine("    <div class=\"tabs\">");
        sb.AppendLine("      <button class=\"tab active\" onclick=\"showTab('ios')\">iPhone/iPad</button>");
        sb.AppendLine("      <button class=\"tab\" onclick=\"showTab('mac')\">Mac</button>");
        sb.AppendLine("      <button class=\"tab\" onclick=\"showTab('terminal')\">终端</button>");
        sb.AppendLine("      <button class=\"tab\" onclick=\"showTab('auto')\">自动配置</button>");
        sb.AppendLine("    </div>");
        // iOS tab
        sb.AppendLine("    <div id=\"tab-ios\" class=\"tab-content active\">");
        sb.AppendLine("      <div class=\"step\"><div class=\"step-num\">1</div><div class=\"step-content\"><p><b>设置 → Wi-Fi → 点击当前网络旁的 ⓘ</b></p></div></div>");
        sb.AppendLine("      <div class=\"step\"><div class=\"step-num\">2</div><div class=\"step-content\"><p><b>配置代理 → 手动</b></p></div></div>");
        sb.AppendLine($"      <div class=\"step\"><div class=\"step-num\">3</div><div class=\"step-content\"><p>填写以下信息：</p><div class=\"proxy-addr\">{_proxyHost}</div><div class=\"proxy-addr\">{_proxyPort}</div></div></div>");
        sb.AppendLine("      <div class=\"step\"><div class=\"step-num\">4</div><div class=\"step-content\"><p><b>存储</b> — 完成！现在可以访问内网资源了。</p></div></div>");
        sb.AppendLine("    </div>");
        // Mac tab
        sb.AppendLine("    <div id=\"tab-mac\" class=\"tab-content\">");
        sb.AppendLine("      <div class=\"step\"><div class=\"step-num\">1</div><div class=\"step-content\"><p><b>系统设置 → 网络 → Wi-Fi → 详细信息 → 代理</b></p></div></div>");
        sb.AppendLine($"      <div class=\"step\"><div class=\"step-num\">2</div><div class=\"step-content\"><p>勾选 <b>Web 代理 (HTTP)</b> 和 <b>安全 Web 代理 (HTTPS)</b></p><div class=\"proxy-addr\">{_proxyHost}:{_proxyPort}</div></div></div>");
        sb.AppendLine("      <div class=\"step\"><div class=\"step-num\">3</div><div class=\"step-content\"><p><b>好 → 应用</b> — 完成！</p><p class=\"note\">💡 Mac 也支持自动代理发现：勾选「自动代理发现」即可通过 WPAD 自动配置。</p></div></div>");
        sb.AppendLine("    </div>");
        // Terminal tab
        sb.AppendLine("    <div id=\"tab-terminal\" class=\"tab-content\">");
        sb.AppendLine("      <div class=\"step\"><div class=\"step-num\">1</div><div class=\"step-content\"><p><b>一键配置（推荐）</b></p><p>在终端中运行以下命令：</p>");
        sb.AppendLine($"        <div class=\"code-block\">curl -s http://{_proxyHost}/setup-terminal.sh | bash</div>");
        sb.AppendLine("      </div></div>");
        sb.AppendLine("      <div class=\"step\"><div class=\"step-num\">2</div><div class=\"step-content\"><p><b>或手动设置</b></p><p>临时生效（当前终端）：</p>");
        sb.AppendLine($"        <div class=\"code-block\">export http_proxy=http://{_proxyHost}:{_proxyPort}<br/>export https_proxy=http://{_proxyHost}:{_proxyPort}</div>");
        sb.AppendLine("        <p>永久生效：</p>");
        sb.AppendLine($"        <div class=\"code-block\">echo 'export http_proxy=http://{_proxyHost}:{_proxyPort}' &gt;&gt; ~/.zshrc<br/>echo 'export https_proxy=http://{_proxyHost}:{_proxyPort}' &gt;&gt; ~/.zshrc<br/>source ~/.zshrc</div>");
        sb.AppendLine("      </div></div>");
        sb.AppendLine("      <div class=\"note\">💡 系统代理设置（浏览器用）不影响终端。终端需要单独配置环境变量。</div>");
        sb.AppendLine("    </div>");
        // Auto tab
        sb.AppendLine("    <div id=\"tab-auto\" class=\"tab-content\">");
        sb.AppendLine($"      <div class=\"step\"><div class=\"step-num\">¶</div><div class=\"step-content\"><p><b>PAC 自动配置文件</b></p><p>如果设备支持 PAC 文件，使用以下 URL：</p><div class=\"proxy-addr\">http://{_proxyHost}:{_proxyPort}/wpad.dat</div><p class=\"note\">适用于 Mac「自动代理配置 URL」和部分 Android 设备。</p></div></div>");
        sb.AppendLine("      <div class=\"step\"><div class=\"step-num\">⟳</div><div class=\"step-content\"><p><b>WPAD 自动发现</b></p><p>本热点通过 DHCP 和 DNS 广播 WPAD 配置。Mac 开启「自动代理发现」即可自动配置。</p><p class=\"note\">⚠️ iOS 不支持在热点网络上进行 WPAD 自动发现，需手动配置。</p></div></div>");
        sb.AppendLine("    </div>");
        sb.AppendLine("  </div>");
        // SOCKS5 card
        sb.AppendLine("  <div class=\"card\">");
        sb.AppendLine("    <h2>🔌 SOCKS5 代理</h2>");
        sb.AppendLine("    <p>支持非 HTTP 流量的 SOCKS5 代理：</p>");
        sb.AppendLine($"    <div class=\"proxy-addr\">{_proxyHost}:{_socksPort}</div>");
        sb.AppendLine("  </div>");
        // Footer
        sb.AppendLine("  <div class=\"card\" style=\"background:#f5f5f7;box-shadow:none;\">");
        sb.AppendLine("    <p class=\"note\"><b>工作原理：</b>配置代理后，设备的网络请求通过本机的云枢 VPN 隧道转发到企业内网。无需在客户端安装任何软件。</p>");
        sb.AppendLine("  </div>");
        sb.AppendLine("</div>");
        sb.AppendLine("<script>");
        sb.AppendLine("function showTab(name) {");
        sb.AppendLine("  document.querySelectorAll('.tab-content').forEach(el => el.classList.remove('active'));");
        sb.AppendLine("  document.querySelectorAll('.tab').forEach(el => el.classList.remove('active'));");
        sb.AppendLine("  document.getElementById('tab-' + name).classList.add('active');");
        sb.AppendLine("  event.target.classList.add('active');");
        sb.AppendLine("}");
        sb.AppendLine("</script>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var reqId = Interlocked.Increment(ref _requestCount);
        var clientEp = client.Client.RemoteEndPoint as System.Net.IPEndPoint;
        var clientIp = clientEp?.Address;
        var clientPort = clientEp?.Port ?? 0;
        _logger.Debug("Proxy", $"[{reqId}] Connection from {clientIp}:{clientPort}");

        // Check NAT table for transparent proxy mode (WinDivert redirect)
        var natEntry = _natTable is not null && clientIp is not null
            ? _natTable.Lookup(clientIp, clientPort) : null;

        if (natEntry is not null)
        {
            _logger.Info("Proxy", $"[{reqId}] TRANSPARENT: {clientIp}:{clientPort} → {natEntry.OriginalDstIp}:{natEntry.OriginalDstPort}");
            await HandleTransparentAsync(client, natEntry, reqId, ct);
            return;
        }

        try
        {
            using var stream = client.GetStream();
            stream.ReadTimeout = 10_000;

            // Read the first line to determine request type
            var firstLine = await ReadLineAsync(stream, ct);
            if (string.IsNullOrEmpty(firstLine))
            {
                client.Close();
                return;
            }

            // Check if it's a WPAD/PAC request
            if (firstLine.StartsWith("GET /wpad.dat") || firstLine.StartsWith("GET /proxy.pac"))
            {
                await ServePacFile(stream, ct);
                return;
            }

            // Check if it's a health check
            if (firstLine.StartsWith("GET /health") || firstLine.StartsWith("GET / "))
            {
                await SendHttp(stream, "200 OK", "text/plain", "WiFiHotspot Proxy OK");
                return;
            }

            // CONNECT method (HTTPS proxy)
            if (firstLine.StartsWith("CONNECT "))
            {
                await HandleConnect(firstLine, stream, client, ct);
                return;
            }

            // HTTP proxy request (GET/POST/PUT/DELETE with full URL)
            if (firstLine.StartsWith("GET ") || firstLine.StartsWith("POST ") ||
                firstLine.StartsWith("PUT ") || firstLine.StartsWith("DELETE ") ||
                firstLine.StartsWith("HEAD ") || firstLine.StartsWith("OPTIONS "))
            {
                await HandleHttpRequest(firstLine, stream, ct);
                return;
            }

            client.Close();
        }
        catch (Exception ex)
        {
            _logger.Debug("Proxy", $"[{reqId}] Error: {ex.Message}");
        }
        finally
        {
            client.Close();
        }
    }

    private async Task ServePacFile(NetworkStream stream, CancellationToken ct)
    {
        // Generate PAC file that routes enterprise ranges through our proxy
        var pac = GeneratePacFile();
        var headers = $"HTTP/1.1 200 OK\r\n" +
                      $"Content-Type: application/x-ns-proxy-autoconfig\r\n" +
                      $"Content-Length: {Encoding.UTF8.GetByteCount(pac)}\r\n" +
                      $"Cache-Control: max-age=3600\r\n" +
                      $"Connection: close\r\n\r\n";

        var headerBytes = Encoding.ASCII.GetBytes(headers);
        var pacBytes = Encoding.UTF8.GetBytes(pac);

        await stream.WriteAsync(headerBytes, ct);
        await stream.WriteAsync(pacBytes, ct);
        await stream.FlushAsync(ct);

        _logger.Info("Proxy", "Served WPAD PAC file");
    }

    private string GeneratePacFile()
    {
        var proxy = $"PROXY {_proxyHost}:{_proxyPort}";
        var sb = new StringBuilder();
        sb.AppendLine("function FindProxyForURL(url, host) {");
        sb.AppendLine("  if (isPlainHostName(host)) return 'DIRECT';");
        sb.AppendLine($"  if (shExpMatch(host, '*.local') || shExpMatch(host, '*.internal')) return '{proxy}';");
        sb.AppendLine($"  if (isInNet(host, '10.0.0.0', '255.0.0.0')) return '{proxy}';");
        sb.AppendLine($"  if (isInNet(host, '172.16.0.0', '255.240.0.0')) return '{proxy}';");
        sb.AppendLine($"  if (isInNet(host, '192.168.0.0', '255.255.0.0')) return '{proxy}';");
        sb.AppendLine("  return 'DIRECT';");
        sb.AppendLine("}");

        return sb.ToString();
    }

    private static string CidrToMask(int cidr)
    {
        uint mask = cidr == 0 ? 0 : 0xFFFFFFFF << (32 - cidr);
        return $"{(mask >> 24) & 0xFF}.{(mask >> 16) & 0xFF}.{(mask >> 8) & 0xFF}.{mask & 0xFF}";
    }

    /// <summary>
    /// Handle HTTP CONNECT for HTTPS proxying.
    /// Creates outbound connection from our process → pigeon intercepts → VPN tunnel.
    /// </summary>
    private async Task HandleConnect(string firstLine, NetworkStream clientStream,
        TcpClient client, CancellationToken ct)
    {
        // Parse: CONNECT host:port HTTP/1.1
        var parts = firstLine.Split(' ');
        if (parts.Length < 2)
        {
            client.Close();
            return;
        }

        var hostPort = parts[1].Split(':');
        var host = hostPort[0];
        var port = hostPort.Length > 1 ? int.Parse(hostPort[1]) : 443;

        _logger.Info("Proxy", $"CONNECT {host}:{port}");

        // Consume remaining headers
        await ConsumeHeaders(clientStream, ct);

        // Create outbound connection from our process → pigeon intercepts
        using var target = new TcpClient();
        target.NoDelay = true;
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(15_000);

        try
        {
            await target.ConnectAsync(host, port, connectCts.Token);
        }
        catch (Exception ex)
        {
            _logger.Warning("Proxy", $"CONNECT {host}:{port} failed: {ex.Message}");
            var errMsg = "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n";
            await clientStream.WriteAsync(Encoding.ASCII.GetBytes(errMsg), ct);
            return;
        }

        // Send 200 Connection Established
        var ok = "HTTP/1.1 200 Connection Established\r\n\r\n";
        await clientStream.WriteAsync(Encoding.ASCII.GetBytes(ok), ct);
        await clientStream.FlushAsync(ct);

        // Bidirectional relay
        var targetStream = target.GetStream();
        await Task.WhenAll(
            RelayStream(clientStream, targetStream, ct),
            RelayStream(targetStream, clientStream, ct)
        );
    }

    /// <summary>
    /// Handle HTTP proxy request (GET/POST with full URL).
    /// Creates outbound connection from our process → pigeon intercepts → VPN tunnel.
    /// </summary>
    private async Task HandleHttpRequest(string firstLine, NetworkStream clientStream, CancellationToken ct)
    {
        // Parse: GET http://host:port/path HTTP/1.1
        var parts = firstLine.Split(' ');
        if (parts.Length < 3)
        {
            clientStream.Close();
            return;
        }

        var method = parts[0];
        var fullUrl = parts[1];
        if (!Uri.TryCreate(fullUrl, UriKind.Absolute, out var uri))
        {
            var err = "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n";
            await clientStream.WriteAsync(Encoding.ASCII.GetBytes(err), ct);
            return;
        }

        _logger.Info("Proxy", $"{method} {uri.Host}:{uri.Port}{uri.PathAndQuery}");

        // Read remaining headers and request body
        var headers = new StringBuilder();
        int contentLength = 0;
        string? line;
        while ((line = await ReadLineAsync(clientStream, ct)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) break;
            // Skip hop-by-hop and headers we reconstruct ourselves
            if (line.StartsWith("Proxy-Connection", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.StartsWith("Host", StringComparison.OrdinalIgnoreCase))
                continue; // we add our own Host header below
            if (line.StartsWith("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                var val = line.Split(':', 2)[1].Trim();
                int.TryParse(val, out contentLength);
                headers.AppendLine(line);
            }
            else
                headers.AppendLine(line);
        }

        // Connect to target from our process → pigeon intercepts → VPN
        var host = uri.Host;
        var port = uri.Port > 0 ? uri.Port : 80;

        using var target = new TcpClient();
        target.NoDelay = true;
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(15_000);

        try
        {
            await target.ConnectAsync(host, port, connectCts.Token);
        }
        catch (Exception ex)
        {
            _logger.Warning("Proxy", $"Proxy to {host}:{port} failed: {ex.Message}");
            var errMsg = "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await clientStream.WriteAsync(Encoding.ASCII.GetBytes(errMsg), ct);
            return;
        }

        var targetStream = target.GetStream();

        // Build and forward request
        // Use HTTP/1.1 for better server compatibility; Connection: close ensures
        // target closes after response so our relay terminates cleanly.
        var hostHeader = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        var requestHeader = $"{method} {uri.PathAndQuery} HTTP/1.1\r\n" +
                           $"Host: {hostHeader}\r\n" +
                           $"Connection: close\r\n" +
                           headers + "\r\n";
        var requestBytes = Encoding.UTF8.GetBytes(requestHeader);
        await targetStream.WriteAsync(requestBytes, ct);

        // Forward request body if present
        if (contentLength > 0)
        {
            var bodyBuf = new byte[contentLength];
            int totalRead = 0;
            while (totalRead < contentLength)
            {
                var read = await clientStream.ReadAsync(bodyBuf.AsMemory(totalRead, contentLength - totalRead), ct);
                if (read == 0) break;
                totalRead += read;
            }
            await targetStream.WriteAsync(bodyBuf.AsMemory(0, totalRead), ct);
        }
        await targetStream.FlushAsync(ct);

        // Relay response back to client (HTTP/1.0 ensures target closes → relay ends)
        try
        {
            await RelayStream(targetStream, clientStream, ct);
        }
        catch { }
    }

    /// <summary>
    /// Handle transparent proxy connection (WinDivert redirected).
    /// Client connected to what it thinks is the enterprise server, but was redirected to us.
    /// Simply relay all traffic to the original destination through VPN tunnel.
    /// </summary>
    private async Task HandleTransparentAsync(TcpClient client, NatEntry natEntry,
        long reqId, CancellationToken ct)
    {
        try
        {
            using var stream = client.GetStream();
            stream.ReadTimeout = 30_000;

            // Connect to original destination from our process → pigeon intercepts → VPN
            using var target = new TcpClient();
            target.NoDelay = true;
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(15_000);

            try
            {
                await target.ConnectAsync(natEntry.OriginalDstIp, natEntry.OriginalDstPort, connectCts.Token);
                _logger.Info("Proxy", $"[{reqId}] Connected to {natEntry.OriginalDstIp}:{natEntry.OriginalDstPort}");
            }
            catch (Exception ex)
            {
                _logger.Warning("Proxy", $"[{reqId}] Transparent connect to {natEntry.OriginalDstIp}:{natEntry.OriginalDstPort} failed: {ex.Message}");
                return;
            }

            var targetStream = target.GetStream();

            // Bidirectional relay (handles HTTP, HTTPS/TLS, and any TCP protocol)
            await Task.WhenAll(
                RelayStream(stream, targetStream, ct),
                RelayStream(targetStream, stream, ct)
            );
        }
        catch (Exception ex)
        {
            _logger.Debug("Proxy", $"[{reqId}] Transparent error: {ex.Message}");
        }
        finally
        {
            // Remove NAT entry when connection closes
            var ep = client.Client.RemoteEndPoint as System.Net.IPEndPoint;
            if (ep is not null && _natTable is not null)
                _natTable.Remove(ep.Address, ep.Port);
            client.Close();
        }
    }

    private static async Task RelayStream(NetworkStream src, NetworkStream dst, CancellationToken ct)
    {
        var buffer = new byte[16384];
        try
        {
            int bytesRead;
            while ((bytesRead = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                await dst.FlushAsync(ct);
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }

    private static async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new byte[1];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buf, ct);
                if (read == 0) return sb.Length > 0 ? sb.ToString() : null;
                if (buf[0] == '\n') return sb.ToString().TrimEnd('\r');
                sb.Append((char)buf[0]);
                if (sb.Length > 8192) return sb.ToString(); // Safety limit
            }
        }
        catch (IOException) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    private static async Task ConsumeHeaders(NetworkStream stream, CancellationToken ct)
    {
        string? line;
        while ((line = await ReadLineAsync(stream, ct)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) break;
        }
    }

    private static async Task SendHttp(NetworkStream stream, string status, string contentType, string body, CancellationToken ct = default)
    {
        var response = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _listener?.Stop();
        _portalListener?.Stop();
        _cts?.Dispose();
    }
}
