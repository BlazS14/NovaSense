using System.Text;

namespace NovaSense.Core.Protocol;

/// <summary>
/// Byte-exact Sony DualSense (054C:0CE6) and DualSense Edge (054C:0DF2) USB descriptors
/// verified for High-Speed (480 Mbps) USB/IP virtualization via usbip-win2.
/// </summary>
public static class DualSenseDescriptors
{
    public const ushort VendorSony = 0x054C;
    public const ushort PidDualSense = 0x0CE6;
    public const ushort PidDualSenseEdge = 0x0DF2;
    public const uint UsbSpeedHigh = 3;

    // 227-byte exact configuration descriptor (includes Sony's authentic 9-byte Feature Unit 5 quirk,
    // wTotalLength = 0x00E3 = 227, AudioControl wTotalLength = 0x0049 = 73).
    private static readonly byte[] ConfigDescriptorBase = Convert.FromHexString(
        "0902e300040100c0fa0904000000010100000a2401000149000201020c2402010101060433000000" +
        "0c24060201010300000000000924030301030402000c240204020403020300000009240605040103" +
        "0000092403060101010500090401000001020000090401010101020000072401010101000b240201" +
        "0402100180bb00090501098801040000072501000000000904020000010200000904020101010200" +
        "00072401060101000b2402010202100180bb0009058205c400040000072501000000000904030002" +
        "030000000921110100012221010705840340000607050303400006");

    // 289-byte standard DualSense HID report descriptor
    private static readonly byte[] HidReportDualSense = Convert.FromHexString(
        "05010905a1018501093009310932093509330934150026ff007508950681020600ff092095018102" +
        "05010939150025073500463b016514750495018142650005091901290f150025017501950f810206" +
        "00ff0921950d81020600ff0922150026ff0075089534810285020923952f9102850509339528b102" +
        "85080934952fb102850909249513b102850a0925951ab102850b09419529b102850c09429529b102" +
        "85200926953fb102852109279504b10285220940953fb10285800928953fb10285810929953fb102" +
        "8582092a9509b1028583092b953fb1028584092c953fb1028585092d9502b10285a0092e9501b102" +
        "85e0092f953fb10285f00930953fb10285f10931953fb10285f20932950fb10285f40935953fb102" +
        "85f509369503b102c0");

    // 437-byte DualSense Edge HID report descriptor
    private static readonly byte[] HidReportEdge = Convert.FromHexString(
        "05010905a1018501093009310932093509330934150026ff007508950681020600ff092095018102" +
        "05010939150025073500463b016514750495018142650005091901290f150025017501950f810206" +
        "00ff0921950d81020600ff0922150026ff0075089534810285020923953f9102850509339528b102" +
        "85080934952fb102850909249513b102850a0925951ab102850b09419529b102850c09429529b102" +
        "85200926953fb102852109279504b10285220940953fb10285800928953fb10285810929953fb102" +
        "8582092a9509b1028583092b953fb1028584092c953fb1028585092d9502b10285a0092e9501b102" +
        "85e0092f953fb10285f00930953fb10285f10931953fb10285f209329534b10285f40935953fb102" +
        "85f509369503b10285600941953fb10285610942b10285620943b10285630944b10285640945b102" +
        "85650946b10285680947b10285700948b10285710949b1028572094ab1028573094bb1028574094c" +
        "b1028575094db1028576094eb1028577094fb10285780950b10285790951b102857a0952b102857b" +
        "0953b10285f60937953fb10285f70938953fb10285f80939953fb10285f9093a953fb102c0");

    public static readonly byte[] FallbackFeature05 =
    [
        5, 0, 0, 0, 0, 0, 0, 0, 32, 0, 224, 0, 32, 0, 224, 0, 32, 0, 224, 0,
        2, 0, 2, 0, 32, 0, 224, 0, 32, 0, 224, 0, 32, 0, 224, 0, 0, 0, 0, 0, 0
    ];

    public static readonly byte[] FallbackFeature20DualSense =
    [
        32, 74, 117, 108, 32, 32, 52, 32, 50, 48, 50, 53, 49, 48, 58, 49,
        48, 58, 51, 50, 2, 0, 4, 0, 23, 6, 0, 0, 42, 0, 16, 1,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 48, 6, 0, 0,
        60, 0, 1, 0, 10, 0, 2, 0, 6, 0, 0, 0, 0, 0, 0, 0
    ];

    public static readonly byte[] FallbackFeature20Edge =
    [
        32, 83, 101, 112, 32, 49, 57, 32, 50, 48, 50, 53, 49, 48, 58, 49,
        52, 58, 51, 48, 2, 0, 68, 0, 22, 2, 0, 1, 139, 0, 0, 1,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 23, 2, 0, 0,
        20, 0, 0, 0, 10, 0, 2, 0, 6, 0, 0, 0, 0, 0, 0, 0
    ];

    public static readonly byte[] FallbackFeature22 = CreateZeroFeature(0x22, 64);

    public static byte[] BuildFallbackFeature09(ulong bluetoothMac)
    {
        var buf = new byte[20];
        buf[0] = 0x09;
        // DualSense Feature Report 0x09 stores the 6-byte controller Bluetooth MAC in little-endian at bytes 1..6.
        buf[1] = (byte)(bluetoothMac & 0xFF);
        buf[2] = (byte)((bluetoothMac >> 8) & 0xFF);
        buf[3] = (byte)((bluetoothMac >> 16) & 0xFF);
        buf[4] = (byte)((bluetoothMac >> 24) & 0xFF);
        buf[5] = (byte)((bluetoothMac >> 32) & 0xFF);
        buf[6] = (byte)((bluetoothMac >> 40) & 0xFF);
        // Hardware pairing capability header bytes present on genuine DualSense USB Feature 0x09.
        buf[7] = 0x08;
        buf[8] = 0x25;
        return buf;
    }

    public static byte[]? CreateZeroFeatureReport(byte reportId, bool isEdge = false)
    {
        int len = GetFeatureReportLength(reportId, isEdge);
        return len > 0 ? CreateZeroFeature(reportId, len) : null;
    }

    private static byte[] CreateZeroFeature(byte reportId, int length)
    {
        var buf = new byte[length];
        buf[0] = reportId;
        return buf;
    }

    public static int GetFeatureReportLength(byte reportId, bool isEdge = false) => reportId switch
    {
        0x05 => 41,
        0x08 => 48,
        0x09 => 20,
        0x0A => 27,
        0x0B => 42,
        0x0C => 42,
        0x20 => 64,
        0x21 => 5,
        0x22 => 64,
        0x80 => 64,
        0x81 => 64,
        0x82 => 10,
        0x83 => 64,
        0x84 => 64,
        0x85 => 3,
        0xA0 => 2,
        0xE0 => 64,
        0xF0 => 64,
        0xF1 => 64,
        0xF2 => isEdge ? 53 : 16,
        0xF4 => 64,
        0xF5 => 4,
        // DualSense Edge (0x0DF2) onboard profile & extended diagnostic feature reports
        >= 0x60 and <= 0x65 when isEdge => 64,
        0x68 when isEdge => 64,
        >= 0x70 and <= 0x7B when isEdge => 64,
        >= 0xF6 and <= 0xF9 when isEdge => 64,
        _ => 0
    };

    public static byte[] BuildDeviceDescriptor(ushort pid, bool hasSerial = false)
    {
        var desc = Convert.FromHexString("12010002000000404c05e60c000101020001");
        desc[10] = (byte)(pid & 0xFF);
        desc[11] = (byte)(pid >> 8);
        if (pid == PidDualSenseEdge)
        {
            // Authentic Sony DualSense Edge USB bcdDevice = 0x0101 (also avoids Windows descriptor cache collisions).
            desc[12] = 0x01;
            desc[13] = 0x01;
        }
        if (hasSerial)
            desc[16] = 3; // iSerialNumber = string descriptor index 3
        return desc;
    }

    public static byte[] BuildConfigDescriptor(ushort pid, bool realtime1000Hz)
    {
        var desc = (byte[])ConfigDescriptorBase.Clone();
        // HID class descriptor is bytes 204..212: [09 21 11 01 00 01 22 <lenLo> <lenHi>].
        // Byte 210 MUST remain 0x22 (HID_REPORT_DESCRIPTOR); wDescriptorLength sits at bytes 211..212!
        if (pid == PidDualSenseEdge)
        {
            desc[211] = (byte)(HidReportEdge.Length & 0xFF);
            desc[212] = (byte)(HidReportEdge.Length >> 8);
        }
        // EP 0x84 bInterval sits at byte 219 (06 = 4ms/250Hz, 04 = 1ms/1000Hz in HS encoding 2^(bInterval-1)*125us).
        if (realtime1000Hz)
        {
            desc[219] = 0x04;
        }
        return desc;
    }

    public static byte[] GetHidReportDescriptor(ushort pid) =>
        pid == PidDualSenseEdge ? HidReportEdge : HidReportDualSense;

    public static byte[] BuildStringDescriptor(int index, ushort pid, string? serialNumber = null)
    {
        if (index == 0)
            return [0x04, 0x03, 0x09, 0x04]; // English (United States)

        string? text = index switch
        {
            1 => "Sony Interactive Entertainment",
            2 => pid == PidDualSenseEdge
                ? "DualSense Edge Wireless Controller"
                : "DualSense Wireless Controller",
            3 => string.IsNullOrWhiteSpace(serialNumber) ? null : serialNumber,
            _ => null
        };

        if (text == null)
            return [];

        var utf16 = Encoding.Unicode.GetBytes(text);
        var buf = new byte[2 + utf16.Length];
        buf[0] = (byte)buf.Length;
        buf[1] = 0x03; // USB_DESCRIPTOR_TYPE_STRING
        Array.Copy(utf16, 0, buf, 2, utf16.Length);
        return buf;
    }
}
