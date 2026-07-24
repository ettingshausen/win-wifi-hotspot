namespace WiFiHotspot.Core.Dhcp;

public class DhcpMessage
{
    public byte Op { get; set; }             // 1 = request, 2 = reply
    public byte HType { get; set; } = 1;     // 1 = Ethernet
    public byte HLen { get; set; } = 6;      // MAC-48 = 6
    public byte Hops { get; set; }
    public uint Xid { get; set; }            // Transaction ID
    public ushort Secs { get; set; }
    public ushort Flags { get; set; }
    public System.Net.IPAddress CiAddr { get; set; } = System.Net.IPAddress.Any;  // Client IP
    public System.Net.IPAddress YiAddr { get; set; } = System.Net.IPAddress.Any;  // Your IP (assigned)
    public System.Net.IPAddress SiAddr { get; set; } = System.Net.IPAddress.Any;  // Server IP
    public System.Net.IPAddress GiAddr { get; set; } = System.Net.IPAddress.Any;  // Gateway IP
    public byte[] CHAddr { get; set; } = new byte[16];  // Client hardware address (MAC + padding)

    /// <summary>
    /// DHCP options (type-value pairs).
    /// </summary>
    public List<DhcpOptionData> Options { get; set; } = new();

    /// <summary>
    /// Get the DHCP message type from options.
    /// </summary>
    public DhcpMessageType? GetMessageType()
    {
        var opt = Options.FirstOrDefault(o => o.Type == DhcpOption.MessageType);
        if (opt is null || opt.Data.Length < 1) return null;
        return (DhcpMessageType)opt.Data[0];
    }

    /// <summary>
    /// Get the client MAC address as a formatted string.
    /// </summary>
    public string GetMacString()
    {
        return string.Join(":", CHAddr.Take(6).Select(b => b.ToString("X2")));
    }
}

public class DhcpOptionData
{
    public byte Type { get; }
    public byte[] Data { get; }

    public DhcpOptionData(byte type, byte[] data)
    {
        Type = type;
        Data = data;
    }
}
