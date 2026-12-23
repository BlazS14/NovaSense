using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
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

    public static bool IsKernelServiceRegistered(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            if (key == null)
                return false;

            // Windows sets DeleteFlag = 1 when a service has been uninstalled and is queued for deletion on reboot.
            object? deleteFlag = key.GetValue("DeleteFlag");
            if (deleteFlag is int df && df != 0)
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Installed, bool NeedsReboot, string Details) EvaluateHidHideState(
        bool deviceHandleOpened,
        int lastWin32Error,
        bool serviceRegistered)
    {
        if (deviceHandleOpened)
            return (true, false, "Active (kernel driver ready)");
        if (lastWin32Error == 5)
            return (true, false, "Active (in use)");
        if (serviceRegistered)
            return (true, true, "Installed — restart Windows to activate");
        return (false, false, "Not installed");
    }

    public static DriverHealthReport Check()
    {
        bool usbipExeExists = File.Exists(UsbIpServer.UsbipExePath);
        bool usbipServiceRegistered = IsKernelServiceRegistered("usbip2_ude") || IsKernelServiceRegistered("usbip2_vhci");
        bool usbipOk = usbipExeExists && usbipServiceRegistered;
        string usbipDetail = "Not installed";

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
        else if (usbipServiceRegistered)
        {
            usbipOk = true;
            usbipDetail = "Driver installed";
        }

        bool hidHideOpened;
        int hidHideErr = 0;
        using (var h = Win32Hid.CreateFileW(
            @"\\.\HidHide",
            Win32Hid.GENERIC_READ,
            Win32Hid.FILE_SHARE_READ | Win32Hid.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Hid.OPEN_EXISTING,
            0,
            IntPtr.Zero))
        {
            hidHideOpened = !h.IsInvalid;
            if (!hidHideOpened)
                hidHideErr = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        }

        // Only treat HidHide as pending-reboot if the Windows kernel service is genuinely registered
        // (prevents an orphaned System32\drivers\HidHide.sys file left after uninstall from getting stuck in reboot state!).
        bool hidHideServiceRegistered = !hidHideOpened && hidHideErr != 5 && IsKernelServiceRegistered("HidHide");
        var (hidHideOk, needsReboot, hidHideDetail) = EvaluateHidHideState(hidHideOpened, hidHideErr, hidHideServiceRegistered);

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
