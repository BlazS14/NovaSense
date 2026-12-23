using System.IO;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;

namespace NovaSense.Core.Hiding;

/// <summary>
/// Thread-safe direct kernel IOCTL client for the Nefarius HidHide driver (\\.\HidHide).
/// Whitelists NovaSense.exe and cloaks each physical Bluetooth DualSense instance ID individually
/// so multi-controller sessions can connect/disconnect cleanly without double inputs.
/// </summary>
public sealed class HidHideService : IDisposable
{
    private const string DevicePath = @"\\.\HidHide";
    private const uint IOCTL_GET_WHITELIST = 0x80016000;
    private const uint IOCTL_SET_WHITELIST = 0x80016004;
    private const uint IOCTL_GET_BLACKLIST = 0x80016008;
    private const uint IOCTL_SET_BLACKLIST = 0x8001600C;
    private const uint IOCTL_SET_ACTIVE = 0x80016014;
    private const uint IOCTL_SET_WLINVERSE = 0x8001601C;

    private readonly object _lock = new();
    private readonly HashSet<string> _hiddenByUs = new(StringComparer.OrdinalIgnoreCase);
    private string? _whitelistedPath;

    public string StatusText { get; private set; } = "Standby";
    public bool IsCloakingActive { get { lock (_lock) return _hiddenByUs.Count > 0; } }

    /// <summary>
    /// When true (e.g. during a seamless update or restart), Dispose() keeps HidHide cloaks active
    /// so running games cannot hijack the raw Bluetooth DualSense during the brief handoff window.
    /// </summary>
    public bool PreserveCloaksOnDispose { get; set; }

    /// <summary>
    /// Returns true if a HKLM\SYSTEM\CurrentControlSet\Enum\HID subkey name represents a paired
    /// Bluetooth Sony DualSense (054C:0CE6) or DualSense Edge (054C:0DF2) HID device.
    /// </summary>
    public static bool IsPairedBluetoothDualSenseKey(string hidSubKeyName)
    {
        if (string.IsNullOrWhiteSpace(hidSubKeyName))
            return false;

        return hidSubKeyName.Contains("00001124-0000-1000-8000-00805F9B34FB", StringComparison.OrdinalIgnoreCase)
               && hidSubKeyName.Contains("054C", StringComparison.OrdinalIgnoreCase)
               && (hidSubKeyName.Contains("0CE6", StringComparison.OrdinalIgnoreCase)
                   || hidSubKeyName.Contains("0DF2", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Pre-cloaks all paired Bluetooth DualSense / Edge HID instance IDs registered in Windows
    /// BEFORE the controller is even turned on. Eliminates the DBT_DEVICEARRIVAL race where Steam
    /// or a running game opens a raw Bluetooth write handle milliseconds before NovaSense cloaks it!
    /// </summary>
    public int PreCloakPairedBluetoothDualSenses()
    {
        int cloaked = 0;
        try
        {
            using var hidRoot = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\HID");
            if (hidRoot == null)
                return 0;

            foreach (string parentName in hidRoot.GetSubKeyNames())
            {
                if (!IsPairedBluetoothDualSenseKey(parentName))
                    continue;

                using var parentKey = hidRoot.OpenSubKey(parentName);
                if (parentKey == null)
                    continue;

                foreach (string childName in parentKey.GetSubKeyNames())
                {
                    string instanceId = $@"HID\{parentName}\{childName}";
                    if (CloakDevice(instanceId, "paired Bluetooth DualSense (pre-cloak)"))
                        cloaked++;
                }
            }
        }
        catch (Exception ex)
        {
            NovaLog.Warn($"Pre-cloak scan warning: {ex.Message}");
        }
        return cloaked;
    }

    public bool CloakDevice(string instanceId, string reason = "raw Bluetooth DualSense")
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            StatusText = "No instance ID";
            return false;
        }

        string upperId = instanceId.ToUpperInvariant();
        lock (_lock)
        {
            if (_hiddenByUs.Contains(upperId))
                return true;

            using var handle = OpenHidHide(out int err);
            if (handle == null || handle.IsInvalid)
            {
                StatusText = err == 5
                    ? "Blocked (Access Denied)"
                    : err == 2
                        ? "Not installed"
                        : $"Error {err}";
                NovaLog.Warn($"HidHide open failed: {StatusText}");
                return false;
            }

            try
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    string ntPath = ToNtDevicePath(exePath);
                    var whitelist = ReadMultiString(handle, IOCTL_GET_WHITELIST);
                    if (!whitelist.Contains(ntPath, StringComparer.OrdinalIgnoreCase))
                    {
                        whitelist.Add(ntPath);
                        if (WriteMultiString(handle, IOCTL_SET_WHITELIST, whitelist))
                            _whitelistedPath = ntPath;
                    }
                }

                var blacklist = ReadMultiString(handle, IOCTL_GET_BLACKLIST);
                if (!blacklist.Contains(upperId, StringComparer.OrdinalIgnoreCase))
                {
                    blacklist.Add(upperId);
                    if (!WriteMultiString(handle, IOCTL_SET_BLACKLIST, blacklist))
                    {
                        StatusText = "Failed to write blacklist";
                        return false;
                    }
                }

                // Ensure normal whitelist mode (WLINVERSE = 0: ONLY whitelisted apps like NovaSense see cloaked devices).
                byte[] inverseOff = [0];
                Win32Hid.DeviceIoControl(handle, IOCTL_SET_WLINVERSE, inverseOff, 1, null, 0, out _, IntPtr.Zero);

                byte[] active = [1];
                if (!Win32Hid.DeviceIoControl(handle, IOCTL_SET_ACTIVE, active, 1, null, 0, out _, IntPtr.Zero))
                {
                    StatusText = "Failed to enable cloaking";
                    return false;
                }

                _hiddenByUs.Add(upperId);
                StatusText = $"Active ({_hiddenByUs.Count} cloaked)";
                NovaLog.Info($"HidHide cloaked {reason}: {upperId}");
                return true;
            }
            catch (Exception ex)
            {
                StatusText = $"Error: {ex.Message}";
                NovaLog.Warn($"HidHide error: {ex.Message}");
                return false;
            }
        }
    }

    public void UncloakDevice(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return;

        string upperId = instanceId.ToUpperInvariant();
        lock (_lock)
        {
            if (!_hiddenByUs.Remove(upperId))
                return;

            using var handle = OpenHidHide(out _);
            if (handle == null || handle.IsInvalid)
                return;

            try
            {
                var blacklist = ReadMultiString(handle, IOCTL_GET_BLACKLIST);
                blacklist.RemoveAll(id => string.Equals(id, upperId, StringComparison.OrdinalIgnoreCase));
                WriteMultiString(handle, IOCTL_SET_BLACKLIST, blacklist);
                StatusText = _hiddenByUs.Count > 0 ? $"Active ({_hiddenByUs.Count} cloaked)" : "Standby";
                NovaLog.Info($"HidHide uncloaked {upperId}");
            }
            catch (Exception ex)
            {
                NovaLog.Warn($"HidHide uncloak warning: {ex.Message}");
            }
        }
    }

    public void UncloakAll()
    {
        lock (_lock)
        {
            if (_hiddenByUs.Count == 0 && _whitelistedPath == null)
                return;

            using var handle = OpenHidHide(out _);
            if (handle == null || handle.IsInvalid)
            {
                _hiddenByUs.Clear();
                StatusText = "Standby";
                return;
            }

            try
            {
                if (_hiddenByUs.Count > 0)
                {
                    var blacklist = ReadMultiString(handle, IOCTL_GET_BLACKLIST);
                    blacklist.RemoveAll(id => _hiddenByUs.Contains(id));
                    WriteMultiString(handle, IOCTL_SET_BLACKLIST, blacklist);
                    NovaLog.Info($"HidHide uncloaked {_hiddenByUs.Count} device(s).");
                    _hiddenByUs.Clear();
                }

                if (_whitelistedPath != null)
                {
                    var whitelist = ReadMultiString(handle, IOCTL_GET_WHITELIST);
                    whitelist.RemoveAll(p => string.Equals(p, _whitelistedPath, StringComparison.OrdinalIgnoreCase));
                    WriteMultiString(handle, IOCTL_SET_WHITELIST, whitelist);
                    _whitelistedPath = null;
                }
                StatusText = "Standby";
            }
            catch (Exception ex)
            {
                NovaLog.Warn($"HidHide cleanup warning: {ex.Message}");
            }
        }
    }

    private static SafeFileHandle? OpenHidHide(out int error)
    {
        // HidHide's \\.\HidHide control device only allows one client at a time (returns ERROR_ACCESS_DENIED = 5
        // while briefly busy with HidHideWatchdog or CLI). Retry with short backoff before giving up.
        error = 0;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var handle = Win32Hid.CreateFileW(
                DevicePath,
                Win32Hid.GENERIC_READ | Win32Hid.GENERIC_WRITE,
                Win32Hid.FILE_SHARE_READ | Win32Hid.FILE_SHARE_WRITE,
                IntPtr.Zero,
                Win32Hid.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (!handle.IsInvalid)
            {
                error = 0;
                return handle;
            }

            error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error != 5 || attempt == 4)
                return null;

            Thread.Sleep(50 * (attempt + 1));
        }

        return null;
    }

    private static List<string> ReadMultiString(SafeFileHandle handle, uint ioctl)
    {
        Win32Hid.DeviceIoControl(handle, ioctl, null, 0, null, 0, out uint needed, IntPtr.Zero);
        if (needed == 0)
            needed = 65536;

        var buf = new byte[needed];
        if (!Win32Hid.DeviceIoControl(handle, ioctl, null, 0, buf, (uint)buf.Length, out uint returned, IntPtr.Zero))
            return [];

        if (returned < 2)
            return [];

        var text = Encoding.Unicode.GetString(buf, 0, (int)returned);
        return text.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static bool WriteMultiString(SafeFileHandle handle, uint ioctl, List<string> entries)
    {
        var sb = new StringBuilder();
        foreach (var e in entries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(e);
            sb.Append('\0');
        }
        sb.Append('\0');
        var buf = Encoding.Unicode.GetBytes(sb.ToString());
        return Win32Hid.DeviceIoControl(handle, ioctl, buf, (uint)buf.Length, null, 0, out _, IntPtr.Zero);
    }

    private static string ToNtDevicePath(string fullPath)
    {
        string normalized = Path.GetFullPath(fullPath);
        if (normalized.Length >= 2 && normalized[1] == ':')
        {
            string drive = normalized[..2];
            var sb = new StringBuilder(512);
            uint len = Win32Hid.QueryDosDeviceW(drive, sb, (uint)sb.Capacity);
            if (len > 0)
            {
                string target = sb.ToString().Split('\0')[0];
                return target + normalized[2..];
            }
        }
        return normalized;
    }

    public void Dispose()
    {
        if (!PreserveCloaksOnDispose)
            UncloakAll();
    }
}
