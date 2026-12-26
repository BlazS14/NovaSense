using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;
using NovaSense.Core.Protocol;

namespace NovaSense.Core.Calibration;

public sealed record WiredDualSenseDevice(
    string DevicePath,
    ushort ProductId,
    bool IsEdge,
    string DisplayName,
    DualSenseFirmwareInfo? Firmware);

public sealed record NvsOpResult(bool Ok, string Message, uint RawHeader = 0);

/// <summary>
/// Safe wired-USB helper for Sony DualSense factory NVS calibration commands (Feature Reports 0x80/0x81/0x82/0x83).
/// Automatically filters out NovaSense's own virtual USB/IP DualSense devices and warns/guards against
/// DualSense Edge removable-module hardware flash write protection.
/// </summary>
public static class DualSenseUsbNvsCalibrator
{
    public static List<WiredDualSenseDevice> FindPhysicalWiredDualSenses(IReadOnlySet<string>? excludeVirtualSerials = null)
    {
        var results = new List<WiredDualSenseDevice>();
        foreach (var c in Win32Hid.EnumerateDualSenseDevices())
        {
            if (c.IsBluetooth)
                continue;

            // Never touch NovaSense's own virtual USB/IP emulated controller!
            if (excludeVirtualSerials != null && excludeVirtualSerials.Count > 0 &&
                Win32Hid.TryReadDualSenseIdentity(c.DevicePath, out string usbSerial, out _) &&
                !string.IsNullOrEmpty(usbSerial) &&
                excludeVirtualSerials.Contains(usbSerial))
            {
                continue;
            }

            bool isEdge = c.ProductId == DualSenseDescriptors.PidDualSenseEdge;
            DualSenseFirmwareInfo? fw = null;
            using (var probe = TryOpen(c.DevicePath, c.ProductId))
            {
                if (probe != null)
                    fw = probe.ReadFirmwareInfo();
            }

            string label = isEdge
                ? $"DualSense Edge (Wired USB{(fw != null ? " • " + fw.ShortLabel : "")})"
                : $"DualSense (Wired USB{(fw != null ? " • " + fw.ShortLabel : "")})";

            results.Add(new WiredDualSenseDevice(c.DevicePath, c.ProductId, isEdge, label, fw));
        }
        return results;
    }

    public static DualSenseUsbNvsSession? TryOpen(string devicePath, ushort pid)
    {
        var handle = Win32Hid.CreateFileW(
            devicePath,
            Win32Hid.GENERIC_READ | Win32Hid.GENERIC_WRITE,
            Win32Hid.FILE_SHARE_READ | Win32Hid.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Hid.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        return new DualSenseUsbNvsSession(handle, pid);
    }

    public static byte[] BuildNvsCommandReport(byte reportId, params byte[] payload)
    {
        var buf = new byte[64];
        buf[0] = reportId;
        int len = Math.Min(payload.Length, 63);
        Array.Copy(payload, 0, buf, 1, len);
        return buf;
    }

    public static bool MatchesCalibrationResponse(ReadOnlySpan<byte> response, uint expectedBigEndianHeader) =>
        response.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(response.Slice(0, 4)) == expectedBigEndianHeader;
}

public sealed class DualSenseUsbNvsSession : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly ushort _pid;
    public bool IsEdge => _pid == DualSenseDescriptors.PidDualSenseEdge;

    internal DualSenseUsbNvsSession(SafeFileHandle handle, ushort pid)
    {
        _handle = handle;
        _pid = pid;
    }

    public DualSenseFirmwareInfo? ReadFirmwareInfo()
    {
        var buf = new byte[64];
        buf[0] = 0x20;
        if (!Win32Hid.HidD_GetFeature(_handle, buf, (uint)buf.Length))
            return null;
        return DualSenseFirmwareInfo.ParseFeature20(buf, IsEdge);
    }

    public NvsOpResult QueryNvsStatus()
    {
        if (!SendFeature(0x80, 0x03, 0x03))
            return Fail("Failed to query NVS status (0x80 [3,3]).");
        if (!GetFeature(0x81, out var resp))
            return Fail("Failed to read NVS status response (0x81).");

        uint ret = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(1, 4));
        if (ret == 0x15010100)
            return new NvsOpResult(true, "Pending reboot (unplug/replug USB-C)", ret);
        if (resp[1] == 0x03 && resp[2] == 0x03 && resp[3] == 0x02)
        {
            string state = resp[4] switch
            {
                0 => "Unlocked (temporary RAM edits active)",
                1 => "Locked (factory protected)",
                _ => $"State 0x{resp[4]:X2}"
            };
            return new NvsOpResult(true, state, ret);
        }
        return new NvsOpResult(true, $"NVS status 0x{ret:X8}", ret);
    }

    public NvsOpResult BeginCenterCalibration()
    {
        if (!SendFeature(0x82, 0x01, 0x01, 0x01))
            return Fail("Failed to start hardware center calibration (0x82 [1,1,1]).");
        if (!GetFeature(0x83, out var resp))
            return Fail("Failed to read 0x83 ack for center begin.");
        uint hdr = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(0, 4));
        if (hdr != 0x83010101)
            return new NvsOpResult(false, $"Controller rejected center calibration start (0x{hdr:X8}).", hdr);
        NovaLog.Info("[USB NVS] Hardware stick center calibration started.");
        return new NvsOpResult(true, "Hardware center calibration started. Move sticks to each corner, release gently, and click Sample.", hdr);
    }

    public NvsOpResult SampleCenterCalibration()
    {
        if (!SendFeature(0x82, 0x03, 0x01, 0x01))
            return Fail("Failed to capture hardware center sample (0x82 [3,1,1]).");
        if (!GetFeature(0x83, out var resp))
            return Fail("Failed to read 0x83 ack for center sample.");
        uint hdr = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(0, 4));
        if (hdr != 0x83010101)
            return new NvsOpResult(false, $"Center sample rejected (0x{hdr:X8}).", hdr);
        return new NvsOpResult(true, "Hardware center sample captured!", hdr);
    }

    public NvsOpResult EndCenterCalibration()
    {
        if (!SendFeature(0x82, 0x02, 0x01, 0x01))
            return Fail("Failed to finish hardware center calibration (0x82 [2,1,1]).");
        if (!GetFeature(0x83, out var resp))
            return Fail("Failed to read 0x83 ack for center end.");
        uint hdr = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(0, 4));
        if (hdr != 0x83010102)
            return new NvsOpResult(false, $"Center calibration commit failed (0x{hdr:X8}).", hdr);
        NovaLog.Info("[USB NVS] Hardware stick center calibration applied in controller RAM.");
        return new NvsOpResult(true, "Center calibration applied in controller RAM! Click 'Save Permanently to Flash' when ready.", hdr);
    }

    public NvsOpResult BeginRangeCalibration()
    {
        if (!SendFeature(0x82, 0x01, 0x01, 0x02))
            return Fail("Failed to start hardware range calibration (0x82 [1,1,2]).");
        if (!GetFeature(0x83, out var resp))
            return Fail("Failed to read 0x83 ack for range begin.");
        uint hdr = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(0, 4));
        if (hdr != 0x83010201)
            return new NvsOpResult(false, $"Controller rejected range calibration start (0x{hdr:X8}).", hdr);
        NovaLog.Info("[USB NVS] Hardware stick range calibration started.");
        return new NvsOpResult(true, "Rotate BOTH sticks slowly 2–3 full circles along the outer rim, then click Finish Hardware Range.", hdr);
    }

    public NvsOpResult EndRangeCalibration()
    {
        if (!SendFeature(0x82, 0x02, 0x01, 0x02))
            return Fail("Failed to finish hardware range calibration (0x82 [2,1,2]).");
        if (!GetFeature(0x83, out var resp))
            return Fail("Failed to read 0x83 ack for range end.");
        uint hdr = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(0, 4));
        if (hdr != 0x83010202)
            return new NvsOpResult(false, $"Range calibration commit failed (0x{hdr:X8}).", hdr);
        NovaLog.Info("[USB NVS] Hardware stick range calibration applied in controller RAM.");
        return new NvsOpResult(true, "Range calibration applied in controller RAM! Click 'Save Permanently to Flash' when ready.", hdr);
    }

    /// <summary>
    /// Unlocks and re-locks DualSense NVS flash so temporary RAM calibrations are written permanently.
    /// Blocked on DualSense Edge (0x0DF2) because Sony hardware-write-protects Edge removable stick modules.
    /// </summary>
    public NvsOpResult SavePermanentlyToNvs()
    {
        if (IsEdge)
        {
            return new NvsOpResult(false,
                "Blocked on DualSense Edge: Edge stick modules have hardware flash write-protection. Use Tabs 1–3 (NovaSense Wireless Calibration) to save permanently without hardware mods.");
        }

        // Standard Sony DualSense NVS unlock sequence (0x80 [3, 2, 101, 50, 64, 12]) followed by NVS lock (0x80 [3, 1])
        if (!SendFeature(0x80, 0x03, 0x02, 101, 50, 64, 12))
            return Fail("NVS unlock failed (0x80 [3,2,...]).");
        GetFeature(0x81, out _);
        Thread.Sleep(50);

        if (!SendFeature(0x80, 0x03, 0x01))
            return Fail("NVS lock/save failed (0x80 [3,1]).");
        GetFeature(0x81, out _);

        NovaLog.Info("[USB NVS] Permanent hardware calibration saved & NVS re-locked on standard DualSense.");
        return new NvsOpResult(true, "Saved permanently to DualSense NVS flash and re-locked! Unplug USB-C to resume wireless play.");
    }

    private bool SendFeature(byte reportId, params byte[] payload)
    {
        var buf = DualSenseUsbNvsCalibrator.BuildNvsCommandReport(reportId, payload);
        return Win32Hid.HidD_SetFeature(_handle, buf, (uint)buf.Length);
    }

    private bool GetFeature(byte reportId, out byte[] response)
    {
        response = new byte[64];
        response[0] = reportId;
        return Win32Hid.HidD_GetFeature(_handle, response, (uint)response.Length);
    }

    private static NvsOpResult Fail(string msg) =>
        new(false, $"{msg} (Win32 error {Marshal.GetLastWin32Error()})");

    public void Dispose() => _handle.Dispose();
}
