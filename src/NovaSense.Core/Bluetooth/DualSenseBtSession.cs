using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;
using NovaSense.Core.Protocol;

namespace NovaSense.Core.Bluetooth;

/// <summary>
/// Manages an overlapped Windows HID handle to a physical Bluetooth DualSense controller.
/// Prefetches calibration feature reports (0x05 switches BT pad to full 78-byte 0x31 input mode),
/// reads input reports with low latency, and serializes outgoing 0x31 / 0x39 reports safely.
/// </summary>
public sealed unsafe class DualSenseBtSession : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly IntPtr _readEvent;
    private readonly IntPtr _writeEvent;
    private readonly object _writeLock = new();
    private readonly object _featureLock = new();
    private byte[] _writeScratch = [];
    private long _lastWriteWarnTicks;

    public ushort ProductId { get; }
    public string DevicePath { get; }
    public string InstanceId { get; }
    public ulong BluetoothMac { get; }
    public string MacFormatted => BluetoothPowerOff.FormatMac(BluetoothMac);
    public string SerialKey => BluetoothMac != 0 ? $"{BluetoothMac:X12}" : InstanceId;
    public int InputLength { get; }
    public int OutputLength { get; }
    public int FeatureLength { get; }
    /// <summary>
    /// True when another process already held an open write handle to the raw Bluetooth DualSense
    /// (for example a game opened before HidHide cloaked it), forcing shared-write fallback.
    /// </summary>
    public bool HasExternalWriterConflict { get; }
    public Dictionary<byte, byte[]> CachedFeatures { get; } = new();
    public ushort FirmwareVersion { get; private set; }
    public string FirmwareDate { get; private set; } = "";
    public string FirmwareDisplayLabel => FirmwareVersion > 0
        ? (string.IsNullOrEmpty(FirmwareDate) ? $"FW 0x{FirmwareVersion:X4}" : $"FW 0x{FirmwareVersion:X4} ({FirmwareDate})")
        : "";

    public bool IsEdge => ProductId == DualSenseDescriptors.PidDualSenseEdge;

    private DualSenseBtSession(
        SafeFileHandle handle,
        string devicePath,
        string instanceId,
        ushort pid,
        ulong btMac,
        int inputLen,
        int outputLen,
        int featureLen,
        bool hasExternalWriterConflict)
    {
        _handle = handle;
        DevicePath = devicePath;
        InstanceId = instanceId;
        ProductId = pid;
        BluetoothMac = btMac;
        InputLength = inputLen;
        OutputLength = outputLen;
        FeatureLength = featureLen;
        HasExternalWriterConflict = hasExternalWriterConflict;
        _readEvent = Win32Hid.CreateEventW(IntPtr.Zero, true, false, null);
        _writeEvent = Win32Hid.CreateEventW(IntPtr.Zero, true, false, null);
    }

    public static DualSenseBtSession? TryOpen(Win32Hid.HidDeviceCandidate candidate)
    {
        // Try exclusive-write open (FILE_SHARE_READ only) first:
        // 1) Prevents any other process from opening a conflicting write handle to the raw BT DualSense.
        // 2) Instantly detects (ERROR_SHARING_VIOLATION = 32) if a running game ALREADY grabbed a write handle
        //    before HidHide cloaked the controller!
        bool hasExternalWriterConflict = false;
        var handle = Win32Hid.CreateFileW(
            candidate.DevicePath,
            Win32Hid.GENERIC_READ | Win32Hid.GENERIC_WRITE,
            Win32Hid.FILE_SHARE_READ,
            IntPtr.Zero,
            Win32Hid.OPEN_EXISTING,
            Win32Hid.FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == 32) // ERROR_SHARING_VIOLATION -> another app holds GENERIC_WRITE!
                hasExternalWriterConflict = true;

            handle.Dispose();
            handle = Win32Hid.CreateFileW(
                candidate.DevicePath,
                Win32Hid.GENERIC_READ | Win32Hid.GENERIC_WRITE,
                Win32Hid.FILE_SHARE_READ | Win32Hid.FILE_SHARE_WRITE,
                IntPtr.Zero,
                Win32Hid.OPEN_EXISTING,
                Win32Hid.FILE_FLAG_OVERLAPPED,
                IntPtr.Zero);
        }

        if (handle.IsInvalid)
            return null;

        try
        {
            if (!Win32Hid.HidD_GetPreparsedData(handle, out var preparsed))
            {
                handle.Dispose();
                return null;
            }

            Win32Hid.HIDP_CAPS caps;
            try
            {
                Win32Hid.HidP_GetCaps(preparsed, out caps);
            }
            finally
            {
                Win32Hid.HidD_FreePreparsedData(preparsed);
            }

            if (caps.InputReportByteLength < 64 || caps.OutputReportByteLength < 48)
            {
                handle.Dispose();
                return null;
            }

            ulong btMac = ReadBluetoothMac(handle, candidate.InstanceId, candidate.DevicePath);

            var session = new DualSenseBtSession(
                handle,
                candidate.DevicePath,
                candidate.InstanceId,
                candidate.ProductId,
                btMac,
                caps.InputReportByteLength,
                caps.OutputReportByteLength,
                caps.FeatureReportByteLength,
                hasExternalWriterConflict);

            session.PrefetchFeatureReports();
            return session;
        }
        catch
        {
            handle.Dispose();
            return null;
        }
    }

    private static ulong ReadBluetoothMac(SafeFileHandle handle, string instanceId, string devicePath)
    {
        try
        {
            var serialBuf = new byte[256];
            if (Win32Hid.HidD_GetSerialNumberString(handle, serialBuf, (uint)serialBuf.Length))
            {
                string serial = System.Text.Encoding.Unicode.GetString(serialBuf).TrimEnd('\0');
                if (BluetoothPowerOff.TryParseMac(serial, out ulong mac))
                    return mac;
            }
        }
        catch { }

        if (BluetoothPowerOff.TryParseMac(instanceId, out ulong mac2))
            return mac2;
        if (BluetoothPowerOff.TryParseMac(devicePath, out ulong mac3))
            return mac3;

        return 0;
    }

    public byte[]? TryGetFeatureReport(byte reportId)
    {
        if (_handle.IsInvalid || _handle.IsClosed)
            return null;

        int usbLen = DualSenseDescriptors.GetFeatureReportLength(reportId, IsEdge);
        if (usbLen <= 0)
            return null;

        lock (_featureLock)
        {
            if (_handle.IsInvalid || _handle.IsClosed)
                return null;

            int bufLen = Math.Max(FeatureLength, usbLen + 4);
            var buf = new byte[bufLen];
            buf[0] = reportId;
            if (!Win32Hid.HidD_GetFeature(_handle, buf, (uint)buf.Length))
                return null;

            // Keep exact USB report length including report ID byte 0 (strip trailing BT CRC-32 if present).
            int take = Math.Min(usbLen, buf.Length);
            var trimmed = new byte[take];
            Array.Copy(buf, 0, trimmed, 0, take);
            return trimmed;
        }
    }

    public bool TrySetFeatureReport(ReadOnlySpan<byte> usbFeatureReport)
    {
        if (_handle.IsInvalid || _handle.IsClosed || usbFeatureReport.IsEmpty)
            return false;

        byte reportId = usbFeatureReport[0];
        int usbLen = DualSenseDescriptors.GetFeatureReportLength(reportId, IsEdge);
        if (usbLen <= 0)
            return false;

        lock (_featureLock)
        {
            if (_handle.IsInvalid || _handle.IsClosed)
                return false;

            // Bluetooth DualSense Feature SET_REPORT carries a 4-byte IEEE CRC-32 (seed 0xA3) immediately after the USB payload.
            int btReportLen = usbLen + 4;
            int bufLen = Math.Max(FeatureLength, btReportLen);
            var buf = new byte[bufLen];
            int copyLen = Math.Min(usbFeatureReport.Length, usbLen);
            usbFeatureReport[..copyLen].CopyTo(buf);
            Crc32DualSense.WriteFeatureCrc(buf.AsSpan(0, btReportLen));

            if (!Win32Hid.HidD_SetFeature(_handle, buf, (uint)buf.Length))
                return false;

            var cached = new byte[usbLen];
            buf.AsSpan(0, usbLen).CopyTo(cached);
            CachedFeatures[reportId] = cached;
            return true;
        }
    }

    private void PrefetchFeatureReports()
    {
        // Reading 0x05 is essential on Bluetooth: it transitions the DualSense into full 0x31 input reporting!
        byte[] ids = IsEdge ? [0x05, 0x09, 0x20, 0x22] : [0x05, 0x09, 0x20];
        foreach (byte id in ids)
        {
            var feat = TryGetFeatureReport(id);
            if (feat != null)
            {
                CachedFeatures[id] = feat;
                if (id == 0x20 && feat.Length >= 46)
                {
                    FirmwareVersion = (ushort)(feat[44] | (feat[45] << 8));
                    FirmwareDate = ParseAsciiField(feat, 1, 11);
                }
            }
            else
            {
                NovaLog.Warn($"BT Feature 0x{id:X2} read failed (err {Marshal.GetLastWin32Error()}); using hardware default.");
            }
        }
    }

    private static string ParseAsciiField(byte[] data, int offset, int maxLen)
    {
        if (offset >= data.Length) return "";
        int end = Math.Min(data.Length, offset + maxLen);
        var chars = new char[end - offset];
        int len = 0;
        for (int i = offset; i < end; i++)
        {
            byte b = data[i];
            if (b == 0) break;
            if (b >= 32 && b < 127) chars[len++] = (char)b;
        }
        return new string(chars, 0, len).Trim();
    }

    public int ReadReport(byte[] buffer, uint timeoutMs = 50)
    {
        if (_handle.IsInvalid || _handle.IsClosed)
            return -1;

        Win32Hid.ResetEvent(_readEvent);
        var ov = new Win32Hid.OVERLAPPED { hEvent = _readEvent };
        fixed (byte* ptr = buffer)
        {
            bool started = Win32Hid.ReadFile(_handle, ptr, (uint)buffer.Length, out uint read, &ov);
            if (started)
                return (int)read;

            int err = Marshal.GetLastWin32Error();
            if (err != Win32Hid.ERROR_IO_PENDING)
                return -1;

            if (Win32Hid.GetOverlappedResultEx(_handle, &ov, out read, timeoutMs, false))
                return (int)read;

            int waitErr = Marshal.GetLastWin32Error();
            Win32Hid.CancelIoEx(_handle, &ov);
            Win32Hid.GetOverlappedResult(_handle, &ov, out _, true);
            return waitErr == Win32Hid.WAIT_TIMEOUT ? 0 : -1;
        }
    }

    public bool WriteReport(ReadOnlySpan<byte> report)
    {
        if (_handle.IsInvalid || _handle.IsClosed)
            return false;

        lock (_writeLock)
        {
            int writeLen = Math.Max(report.Length, OutputLength);
            if (_writeScratch.Length < writeLen)
                _writeScratch = new byte[writeLen];

            report.CopyTo(_writeScratch);
            if (writeLen > report.Length)
                Array.Clear(_writeScratch, report.Length, writeLen - report.Length);

            Win32Hid.ResetEvent(_writeEvent);
            var ov = new Win32Hid.OVERLAPPED { hEvent = _writeEvent };
            fixed (byte* ptr = _writeScratch)
            {
                bool started = Win32Hid.WriteFile(_handle, ptr, (uint)writeLen, out _, &ov);
                if (started)
                    return true;

                int err = Marshal.GetLastWin32Error();
                if (err != Win32Hid.ERROR_IO_PENDING)
                {
                    LogWriteWarning(report.IsEmpty ? (byte)0 : report[0], err);
                    return false;
                }

                if (Win32Hid.GetOverlappedResultEx(_handle, &ov, out _, 100, false))
                    return true;

                int ovErr = Marshal.GetLastWin32Error();
                Win32Hid.CancelIoEx(_handle, &ov);
                Win32Hid.GetOverlappedResult(_handle, &ov, out _, true);
                LogWriteWarning(report.IsEmpty ? (byte)0 : report[0], ovErr);
                return false;
            }
        }
    }

    private void LogWriteWarning(byte reportId, int win32Error)
    {
        long now = Environment.TickCount64;
        if (now - _lastWriteWarnTicks >= 3000)
        {
            _lastWriteWarnTicks = now;
            NovaLog.Warn($"BT HID WriteFile failed for report 0x{reportId:X2} (Win32 error {win32Error}).");
        }
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            _handle.Dispose();
            if (_readEvent != IntPtr.Zero)
                Win32Hid.CloseHandle(_readEvent);
            if (_writeEvent != IntPtr.Zero)
                Win32Hid.CloseHandle(_writeEvent);
        }
    }
}
