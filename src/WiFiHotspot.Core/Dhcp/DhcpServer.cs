using System.Net;
using System.Net.Sockets;
using WiFiHotspot.Core.Diagnostics;

namespace WiFiHotspot.Core.Dhcp;

public class DhcpServer : IDhcpServer
{
    private readonly AppLogger _logger;
    private Socket? _socket;
    private CancellationTokenSource? _cts;
    private LeaseManager? _leaseManager;
    private DhcpStateMachine? _stateMachine;
    private DhcpConfiguration? _config;
    private Task? _receiveTask;
    private Task? _expiryTask;

    public bool IsRunning { get; private set; }

    public event Action<LeaseEntry>? LeaseCreated;
    public event Action<LeaseEntry>? LeaseExpired;

    public DhcpServer(AppLogger logger)
    {
        _logger = logger;
    }

    public async Task StartAsync(DhcpConfiguration config, string bindIp)
    {
        if (IsRunning)
            throw new InvalidOperationException("DHCP server is already running");

        _config = config;
        _leaseManager = new LeaseManager(config);
        _stateMachine = new DhcpStateMachine(config, _leaseManager, _logger);

        // Forward lease events
        _leaseManager.LeaseCreated += lease => LeaseCreated?.Invoke(lease);
        _leaseManager.LeaseExpired += lease => LeaseExpired?.Invoke(lease);

        _cts = new CancellationTokenSource();

        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.EnableBroadcast = true;

        // Bind to the hotspot adapter IP on port 67
        // Retry with delays: hotspot adapter IP may not be fully available yet
        var endpoint = new IPEndPoint(IPAddress.Parse(bindIp), 67);
        const int maxRetries = 5;
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                _socket.Bind(endpoint);
                break;
            }
            catch (SocketException) when (attempt < maxRetries)
            {
                _logger.Debug("DHCP", $"Bind attempt {attempt + 1}/{maxRetries + 1} failed, retrying in 1s...");
                await Task.Delay(1000);
            }
        }

        _logger.Info("DHCP", $"Server listening on {bindIp}:67");

        // Start lease expiry timer
        _expiryTask = Task.Run(async () =>
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(30_000, _cts.Token);
                    _leaseManager?.ExpireLeases();
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _logger.Error("DHCP", "Expiry timer error", ex);
                }
            }
        });

        // Start receive loop
        _receiveTask = Task.Run(() => ReceiveLoop(_cts.Token));

        IsRunning = true;
        _logger.Info("DHCP", "Server started");
    }

    public async Task StopAsync()
    {
        if (!IsRunning) return;

        _cts?.Cancel();

        try
        {
            if (_receiveTask is not null)
                await _receiveTask;
            if (_expiryTask is not null)
                await _expiryTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Error("DHCP", "Error during stop", ex);
        }

        _socket?.Close();
        _socket?.Dispose();
        _socket = null;
        _cts?.Dispose();
        _cts = null;

        IsRunning = false;
        _logger.Info("DHCP", "Server stopped");
    }

    public IReadOnlyList<LeaseEntry> GetActiveLeases()
    {
        return _leaseManager?.GetActiveLeases() ?? Array.Empty<LeaseEntry>();
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[1500];

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _socket!.ReceiveFromAsync(
                    buffer, SocketFlags.None,
                    new IPEndPoint(IPAddress.Any, 0), ct);

                var request = DhcpMessageParser.Parse(buffer, result.ReceivedBytes);

                // Only process client requests (op=1)
                if (request.Op != 1) continue;

                var response = _stateMachine!.ProcessMessage(request);
                if (response is null) continue;

                var responseData = DhcpMessageParser.Serialize(response);

                // Use subnet broadcast address (e.g. 192.168.137.255) - works on virtual adapters
                // whereas 255.255.255.255 may fail on some network interfaces
                var subnetBroadcast = new IPAddress(new byte[] { 192, 168, 137, 255 });
                EndPoint target = new IPEndPoint(subnetBroadcast, 68);

                try
                {
                    await _socket.SendToAsync(responseData, SocketFlags.None, target, ct);
                }
                catch (SocketException)
                {
                    // Broadcast may fail on virtual adapters; try unicast to yiaddr as fallback
                    if (response.YiAddr != System.Net.IPAddress.Any)
                    {
                        await _socket.SendToAsync(responseData, SocketFlags.None,
                            new IPEndPoint(response.YiAddr, 68), ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Error("DHCP", "Receive loop error", ex);
            }
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _socket?.Close();
        _socket?.Dispose();
        _cts?.Dispose();
    }
}
