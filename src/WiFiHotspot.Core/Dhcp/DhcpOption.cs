namespace WiFiHotspot.Core.Dhcp;

/// <summary>
/// Standard DHCP option codes (RFC 2132).
/// </summary>
public static class DhcpOption
{
    public const byte SubnetMask       = 1;
    public const byte Router           = 3;
    public const byte DnsServer        = 6;
    public const byte HostName         = 12;
    public const byte DomainName       = 15;
    public const byte BroadcastAddr    = 28;
    public const byte RequestedIp      = 50;
    public const byte LeaseTime        = 51;
    public const byte MessageType      = 53;
    public const byte ServerIdentifier = 54;
    public const byte ParameterList    = 55;
    public const byte RenewalTime      = 58;
    public const byte RebindingTime    = 59;
    public const byte ClientIdentifier = 61;
    public const byte Wpad             = 252;  // Web Proxy Auto-Discovery (RFC 8200)
    public const byte End              = 255;
    public const byte Pad              = 0;
}
