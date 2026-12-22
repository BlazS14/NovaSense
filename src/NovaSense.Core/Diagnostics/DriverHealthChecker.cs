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
    string DotNetVersion,
    bool NeedsReboot = false,
    bool ViGEmInstalled = false,
    string ViGEmDetails = "Not installed (optional for XInput fallback)")
{
    public bool AllInstalled => UsbIpInstalled && HidHideInstalled;
    public bool AllReady => UsbIpInstalled && HidHideInstalled && !NeedsReboot;

    public string MissingSummary
    {
        get
        {
            if (AllInstalled) return string.Empty;
            if (!UsbIpInstalled && !HidHideInstalled) return "usbip-win2 and Nefarius HidHide";
            return !UsbIpInstalled ? "usbip-win2" : "Nefarius HidHide";
        }
    }
}

/// <summary>
/// Checks required Windows kernel driver status (usbip-win2 &amp; HidHide) and runtime health.
/// </summary>
public static class DriverHealthChecker
{
    public const string UsbipDriverSysPath = @"C:\Windows\System32\drivers\usbip2_ude.sys";
    public const string HidHideCliPath = @"C:\Program Files\Nefarius Software Solutions\HidHide\x64\HidHideCLI.exe";
    public const string HidHideSysPath = @"C:\Windows\System32\drivers\HidHide.sys";

    public static DriverHealthReport Check()
    {
        bool usbipExeExists = File.Exists(UsbIpServer.UsbipExePath);
        bool usbipSysExists = File.Exists(UsbipDriverSysPath);
        bool usbipOk = usbipExeExists || usbipSysExists;
        string usbipDetail = "Not installed";

        if (usbipExeExists)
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
        else if (usbipSysExists)
        {
            usbipDetail = "Driver installed";
        }

        bool hidHideOk = false;
        bool needsReboot = false;
        string hidHideDetail = "Not installed";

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
                    hidHideDetail = "Active (in use)";
                }
                else if (File.Exists(HidHideSysPath) || File.Exists(HidHideCliPath))
                {
                    hidHideOk = true;
                    needsReboot = true;
                    hidHideDetail = "Installed — restart Windows to activate";
                }
            }
        }

        bool vigemInstalled = NovaSense.Core.VirtualPad.ViGEmXInputBridge.IsDriverInstalled();
        string vigemDetails = vigemInstalled
            ? "Ready (Xbox 360 XInput fallback available)"
            : "Not installed (optional — needed only for XInput fallback)";

        return new DriverHealthReport(
            usbipOk,
            usbipDetail,
            hidHideOk,
            hidHideDetail,
            Environment.Version.ToString(),
            needsReboot,
            vigemInstalled,
            vigemDetails);
    }
}
