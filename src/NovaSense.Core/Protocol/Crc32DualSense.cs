namespace NovaSense.Core.Protocol;

/// <summary>
/// IEEE 802.3 CRC-32 with DualSense Bluetooth prefix seed byte:
/// 0xA1 for input reports, 0xA2 for output reports, 0xA3 for feature reports.
/// </summary>
public static class Crc32DualSense
{
    public const byte InputSeed = 0xA1;
    public const byte OutputSeed = 0xA2;
    public const byte FeatureSeed = 0xA3;

    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        const uint poly = 0xEDB88320u;
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int j = 0; j < 8; j++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ poly : (crc >> 1);
            }
            table[i] = crc;
        }
        return table;
    }

    public static uint Compute(byte seed, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        crc = Table[(crc ^ seed) & 0xFF] ^ (crc >> 8);
        for (int i = 0; i < data.Length; i++)
        {
            crc = Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    public static void WriteOutputCrc(Span<byte> packet)
    {
        if (packet.Length < 5)
            throw new ArgumentException("Packet too short for CRC-32.", nameof(packet));
        int payloadLen = packet.Length - 4;
        uint crc = Compute(OutputSeed, packet[..payloadLen]);
        BitConverter.TryWriteBytes(packet[payloadLen..], crc);
    }

    public static void WriteFeatureCrc(Span<byte> packet)
    {
        if (packet.Length < 5)
            throw new ArgumentException("Packet too short for CRC-32.", nameof(packet));
        int payloadLen = packet.Length - 4;
        uint crc = Compute(FeatureSeed, packet[..payloadLen]);
        BitConverter.TryWriteBytes(packet[payloadLen..], crc);
    }

    public static bool VerifyInputCrc(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 5)
            return false;
        int payloadLen = packet.Length - 4;
        uint expected = Compute(InputSeed, packet[..payloadLen]);
        uint actual = BitConverter.ToUInt32(packet[payloadLen..]);
        return expected == actual;
    }
}
