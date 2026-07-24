using System.Buffers.Binary;
using System.Net;

namespace WiFiHotspot.Core.Dhcp;

/// <summary>
/// Parses and serializes DHCP messages per RFC 2131.
/// </summary>
public static class DhcpMessageParser
{
    private const uint MagicCookie = 0x63825363;

    public static DhcpMessage Parse(byte[] data, int length)
    {
        if (length < 240)
            throw new ArgumentException($"DHCP packet too short: {length} bytes (minimum 240)");

        var msg = new DhcpMessage
        {
            Op = data[0],
            HType = data[1],
            HLen = data[2],
            Hops = data[3],
            Xid = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4)),
            Secs = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8, 2)),
            Flags = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(10, 2)),
            CiAddr = ReadIPv4(data, 12),
            YiAddr = ReadIPv4(data, 16),
            SiAddr = ReadIPv4(data, 20),
            GiAddr = ReadIPv4(data, 24),
            CHAddr = new byte[16],
        };

        Buffer.BlockCopy(data, 28, msg.CHAddr, 0, 16);

        // Validate magic cookie
        uint cookie = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(236, 4));
        if (cookie != MagicCookie)
            throw new ArgumentException($"Invalid DHCP magic cookie: 0x{cookie:X8}");

        // Parse options starting at offset 240
        int offset = 240;
        while (offset < length)
        {
            byte type = data[offset];
            if (type == DhcpOption.End) break;
            if (type == DhcpOption.Pad) { offset++; continue; }

            if (offset + 1 >= length) break;
            byte optLen = data[offset + 1];

            if (offset + 2 + optLen > length) break;

            var optData = new byte[optLen];
            Buffer.BlockCopy(data, offset + 2, optData, 0, optLen);
            msg.Options.Add(new DhcpOptionData(type, optData));

            offset += 2 + optLen;
        }

        return msg;
    }

    public static byte[] Serialize(DhcpMessage msg)
    {
        var options = SerializeOptions(msg.Options);
        var packet = new byte[240 + options.Length];

        packet[0] = msg.Op;
        packet[1] = msg.HType;
        packet[2] = msg.HLen;
        packet[3] = msg.Hops;

        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), msg.Xid);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(8), msg.Secs);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), msg.Flags);

        WriteIPv4(packet, 12, msg.CiAddr);
        WriteIPv4(packet, 16, msg.YiAddr);
        WriteIPv4(packet, 20, msg.SiAddr);
        WriteIPv4(packet, 24, msg.GiAddr);

        Buffer.BlockCopy(msg.CHAddr, 0, packet, 28, 16);

        // Magic cookie
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(236), MagicCookie);

        // Options
        Buffer.BlockCopy(options, 0, packet, 240, options.Length);

        return packet;
    }

    private static byte[] SerializeOptions(List<DhcpOptionData> options)
    {
        using var ms = new MemoryStream();
        foreach (var opt in options)
        {
            ms.WriteByte(opt.Type);
            ms.WriteByte((byte)opt.Data.Length);
            ms.Write(opt.Data);
        }
        ms.WriteByte(DhcpOption.End);
        return ms.ToArray();
    }

    private static IPAddress ReadIPv4(byte[] data, int offset)
    {
        return new IPAddress(BitConverter.ToUInt32(data.AsSpan(offset, 4)));
    }

    private static void WriteIPv4(byte[] buffer, int offset, IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        Buffer.BlockCopy(bytes, 0, buffer, offset, 4);
    }
}
