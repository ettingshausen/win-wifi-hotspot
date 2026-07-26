namespace WiFiHotspot.Core.Proxy;

public interface ISocks5Proxy : IDisposable
{
    Task StartAsync(string bindAddress, int port, CancellationToken ct = default);
    Task StopAsync();
    bool IsRunning { get; }
    int ActiveConnections { get; }
    long TotalBytesRelayed { get; }
    event Action<Socks5ClientInfo>? ClientConnected;
    event Action<Socks5ClientInfo>? ClientDisconnected;
}

public record Socks5ClientInfo
{
    public string ClientIp { get; init; } = "";
    public int ClientPort { get; init; }
    public string TargetHost { get; init; } = "";
    public int TargetPort { get; init; }
    public DateTime ConnectedAt { get; init; }
    public long BytesRelayed { get; set; }
}
