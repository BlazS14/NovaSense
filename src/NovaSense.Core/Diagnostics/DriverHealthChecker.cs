using System.Diagnostics;
using System.IO;
using NovaSense.Core.Native;
using NovaSense.Core.UsbIp;

namespace NovaSense.Core.Diagnostics;

public sealed record DriverHealthReport(
    bool UsbIpInstalled,
    string UsbIpDetails,
    bool HidHideInstalled,
    string HidHideDetails,
    string DotNetVersion);

/// <summary>
/// Checks required Windows kernel driver status (usbip-win2 &amp; HidHide) and runtime health.
/// </summary>
public static class DriverHealthChecker
{
    public static DriverHealthReport Check()
    {
        bool usbipOk = File.Exists(UsbIpServer.UsbipExePath);
        string usbipDetail = "Not installed (run setup-drivers.ps1)";
        if (usbipOk)
        {
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(UsbIpServer.UsbipExePath);
                string ver = !string.IsNullOrWhiteSpace(vi.FileVersion) ? vi.FileVersion : "Installed";
                usbipDetail = $"Ready ({ver})";
            }
            catch
            {
                usbipDetail = "Ready";
            }
        }

        bool hidHideOk = false;
        string hidHideDetail = "Not installed (run setup-drivers.ps1)";
        using (var h = Win32Hid.CreateFileW(
            @"\\.\HidHide",
            Win32Hid.GENERIC_READ,
            Win32Hid.FILE_SHARE_READ | Win32Hid.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Hid.OPEN_EXISTING,
            0,
            IntPtr.Zero))
        {
            if (!h.IsInvalid)
            {
                hidHideOk = true;
                hidHideDetail = "Active (kernel driver ready)";
            }
            else
            {
                int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (err == 5)
                {
                    hidHideOk = true;
                    hidHideDetail = "Installed (in use by another process)";
                }
            }
        }

        return new DriverHealthReport(
            usbipOk,
            usbipDetail,
            hidHideOk,
            hidHideDetail,
            Environment.Version.ToString());
    }
}
