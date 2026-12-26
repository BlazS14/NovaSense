using System.Buffers.Binary;

namespace NovaSense.Core.Protocol;

/// <summary>
/// Decoded Sony DualSense / DualSense Edge hardware &amp; firmware identity parsed from 64-byte Feature Report 0x20.
/// </summary>
public sealed record DualSenseFirmwareInfo
{
    public string BuildDate { get; init; } = "";
    public string BuildTime { get; init; } = "";
    public ushort FwType { get; init; }
    public ushort SwSeries { get; init; }
    public uint HardwareInfo { get; init; }
    public uint MainFwVersion { get; init; }
    public ushort UpdateVersion { get; init; }
    public uint SblFwVersion { get; init; }
    public uint VenomFwVersion { get; init; }
    public string BoardModel { get; init; } = "";

    public string BuildDateTime => string.IsNullOrEmpty(BuildTime) ? BuildDate : $"{BuildDate} {BuildTime}";

    public string ShortLabel => UpdateVersion > 0
        ? (string.IsNullOrEmpty(BoardModel)
            ? $"FW 0x{UpdateVersion:X4}"
            : $"{BoardModel} • FW 0x{UpdateVersion:X4}")
        : BoardModel;

    public string DetailedLabel
    {
        get
        {
            var parts = new List<string>(4);
            if (!string.IsNullOrEmpty(BoardModel)) parts.Add(BoardModel);
            if (UpdateVersion > 0) parts.Add($"FW 0x{UpdateVersion:X4}");
            if (!string.IsNullOrEmpty(BuildDate)) parts.Add(BuildDate);
            if (HardwareInfo > 0) parts.Add($"HW 0x{HardwareInfo:X8}");
            return string.Join("  •  ", parts);
        }
    }

    public static DualSenseFirmwareInfo? ParseFeature20(ReadOnlySpan<byte> feat20, bool isEdge)
    {
        if (feat20.Length < 46 || feat20[0] != 0x20)
            return null;

        string buildDate = ParseAscii(feat20.Slice(1, 11));
        string buildTime = ParseAscii(feat20.Slice(12, 8));
        ushort fwType = BinaryPrimitives.ReadUInt16LittleEndian(feat20.Slice(20, 2));
        ushort swSeries = BinaryPrimitives.ReadUInt16LittleEndian(feat20.Slice(22, 2));
        uint hwInfo = BinaryPrimitives.ReadUInt32LittleEndian(feat20.Slice(24, 4));
        uint mainFw = BinaryPrimitives.ReadUInt32LittleEndian(feat20.Slice(28, 4));
        ushort updVer = BinaryPrimitives.ReadUInt16LittleEndian(feat20.Slice(44, 2));
        uint sblFw = feat20.Length >= 52 ? BinaryPrimitives.ReadUInt32LittleEndian(feat20.Slice(48, 4)) : 0;
        uint venomFw = feat20.Length >= 56 ? BinaryPrimitives.ReadUInt32LittleEndian(feat20.Slice(52, 4)) : 0;

        string board = isEdge ? "DualSense Edge" : DecodeBoardModel(hwInfo);

        return new DualSenseFirmwareInfo
        {
            BuildDate = buildDate,
            BuildTime = buildTime,
            FwType = fwType,
            SwSeries = swSeries,
            HardwareInfo = hwInfo,
            MainFwVersion = mainFw,
            UpdateVersion = updVer,
            SblFwVersion = sblFw,
            VenomFwVersion = venomFw,
            BoardModel = board
        };
    }

    public static string DecodeBoardModel(uint hwInfo) => ((hwInfo >> 8) & 0xFF) switch
    {
        0x03 => "BDM-010",
        0x04 => "BDM-020",
        0x05 => "BDM-030",
        0x06 => "BDM-040",
        0x07 or 0x08 => "BDM-050",
        0x09 => "BDM-060R",
        0x11 => "BDM-060M",
        0x13 => "BDM-060X",
        _ => hwInfo > 0 ? $"HW 0x{(hwInfo >> 8) & 0xFF:X2}" : "Standard"
    };

    private static string ParseAscii(ReadOnlySpan<byte> slice)
    {
        Span<char> chars = stackalloc char[slice.Length];
        int len = 0;
        for (int i = 0; i < slice.Length; i++)
        {
            byte b = slice[i];
            if (b == 0) break;
            if (b >= 32 && b < 127) chars[len++] = (char)b;
        }
        return new string(chars[..len]).Trim();
    }
}
