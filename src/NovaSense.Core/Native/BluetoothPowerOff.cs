using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NovaSense.Core.Logging;

namespace NovaSense.Core.Native;

/// <summary>
/// Cleanly disconnects and powers off a Bluetooth DualSense controller using the Windows
/// Bluetooth radio IOCTL_BTH_DISCONNECT_DEVICE (0x41000C) — no 10-second PS-button hold needed.
/// </summary>
public static partial class BluetoothPowerOff
{
    private const uint IOCTL_BTH_DISCONNECT_DEVICE = 0x0041000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS
    {
        public uint dwSize;
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out IntPtr phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextRadio(IntPtr hFind, out IntPtr phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        ref ulong lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [GeneratedRegex(@"([0-9A-Fa-f]{12})")]
    private static partial Regex Hex12Regex();

    public static bool TryParseMac(string? text, out ulong macAddress)
    {
        macAddress = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string stripped = text.Replace(":", "").Replace("-", "").Trim();
        var m = Hex12Regex().Match(stripped);
        if (!m.Success)
            return false;

        return ulong.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out macAddress)
               && macAddress != 0;
    }

    public static string FormatMac(ulong macAddress)
    {
        if (macAddress == 0) return "Unknown";
        return $"{(macAddress >> 40) & 0xFF:X2}:{(macAddress >> 32) & 0xFF:X2}:{(macAddress >> 24) & 0xFF:X2}:" +
               $"{(macAddress >> 16) & 0xFF:X2}:{(macAddress >> 8) & 0xFF:X2}:{macAddress & 0xFF:X2}";
    }

    public static bool DisconnectBluetoothDevice(ulong macAddress)
    {
        if (macAddress == 0)
            return false;

        var findParams = new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>() };
        IntPtr hFind = BluetoothFindFirstRadio(ref findParams, out IntPtr hRadio);
        if (hFind == IntPtr.Zero)
        {
            NovaLog.Warn($"BluetoothFindFirstRadio failed (err {Marshal.GetLastWin32Error()}).");
            return false;
        }

        bool disconnected = false;
        try
        {
            do
            {
                if (hRadio != IntPtr.Zero)
                {
                    try
                    {
                        ulong addr = macAddress;
                        if (DeviceIoControl(hRadio, IOCTL_BTH_DISCONNECT_DEVICE, ref addr, sizeof(ulong), IntPtr.Zero, 0, out _, IntPtr.Zero))
                        {
                            disconnected = true;
                            NovaLog.Info($"Powered off Bluetooth DualSense ({FormatMac(macAddress)}).");
                            break;
                        }
                    }
                    finally
                    {
                        Win32Hid.CloseHandle(hRadio);
                    }
                }
            }
            while (BluetoothFindNextRadio(hFind, out hRadio));
        }
        finally
        {
            BluetoothFindRadioClose(hFind);
        }

        if (!disconnected)
            NovaLog.Warn($"Could not disconnect Bluetooth device {FormatMac(macAddress)} on local radio(s).");

        return disconnected;
    }
}
