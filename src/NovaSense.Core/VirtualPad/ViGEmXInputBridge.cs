using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;

namespace NovaSense.Core.VirtualPad;

/// <summary>
/// Clean-room direct kernel IOCTL client for Nefarius ViGEmBus (Xbox 360 XInput emulation).
/// Enables optional XInput fallback for older PC games that do not support Sony DualSense controllers
/// natively, translating shaped DualSense inputs (sticks, gyro, triggers, buttons) into XUSB_REPORT
/// and forwarding incoming Xbox 360 rumble back into DualSense haptics.
/// </summary>
public sealed class ViGEmXInputBridge : IDisposable
{
    // Official Nefarius ViGEmBus device interface GUID & IOCTL contract (BusShared.h)
    public static readonly Guid GuidDevInterfaceViGEm = new("96E42B22-F5E9-42F8-B043-ED0F932F014F");

    private const uint VIGEM_COMMON_VERSION = 0x0001;
    private const uint IOCTL_VIGEM_PLUGIN_TARGET = 0x002AA004;
    private const uint IOCTL_VIGEM_UNPLUG_TARGET = 0x002AA008;
    private const uint IOCTL_VIGEM_CHECK_VERSION = 0x002AA00C;
    private const uint IOCTL_VIGEM_WAIT_DEVICE_READY = 0x002AA010;
    private const uint IOCTL_XUSB_REQUEST_NOTIFICATION = 0x002AE804;
    private const uint IOCTL_XUSB_SUBMIT_REPORT = 0x002AA808;

    private const ushort XUSB_DPAD_UP = 0x0001;
    private const ushort XUSB_DPAD_DOWN = 0x0002;
    private const ushort XUSB_DPAD_LEFT = 0x0004;
    private const ushort XUSB_DPAD_RIGHT = 0x0008;
    private const ushort XUSB_START = 0x0010;
    private const ushort XUSB_BACK = 0x0020;
    private const ushort XUSB_LEFT_THUMB = 0x0040;
    private const ushort XUSB_RIGHT_THUMB = 0x0080;
    private const ushort XUSB_LEFT_SHOULDER = 0x0100;
    private const ushort XUSB_RIGHT_SHOULDER = 0x0200;
    private const ushort XUSB_GUIDE = 0x0400;
    private const ushort XUSB_A = 0x1000;
    private const ushort XUSB_B = 0x2000;
    private const ushort XUSB_X = 0x4000;
    private const ushort XUSB_Y = 0x8000;

    private readonly object _lock = new();
    private SafeFileHandle? _busHandle;
    private uint _serialNo;
    private bool _pluggedIn;
    private CancellationTokenSource? _notifCts;
    private Thread? _notifThread;
    private readonly byte[] _submitBuf = new byte[20];

    public bool IsActive => _pluggedIn && _busHandle != null && !_busHandle.IsInvalid && !_busHandle.IsClosed;

    public event Action<byte, byte>? RumbleReceived;

    public static bool IsDriverInstalled() => !string.IsNullOrEmpty(FindViGEmBusDevicePath());

    public static string? FindViGEmBusDevicePath()
    {
        Guid guid = GuidDevInterfaceViGEm;
        IntPtr set = Win32Hid.SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, Win32Hid.DIGCF_PRESENT | Win32Hid.DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
            return null;

        try
        {
            var iface = new Win32Hid.SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<Win32Hid.SP_DEVICE_INTERFACE_DATA>()
            };
            if (!Win32Hid.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, 0, ref iface))
                return null;

            var devInfo = new Win32Hid.SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<Win32Hid.SP_DEVINFO_DATA>() };
            Win32Hid.SetupDiGetDeviceInterfaceDetailW(set, ref iface, IntPtr.Zero, 0, out uint reqSize, ref devInfo);
            if (reqSize < 8)
                return null;

            IntPtr buf = Marshal.AllocHGlobal((int)reqSize);
            try
            {
                Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                if (!Win32Hid.SetupDiGetDeviceInterfaceDetailW(set, ref iface, buf, reqSize, out _, ref devInfo))
                    return null;
                return Marshal.PtrToStringUni(buf + 4);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            Win32Hid.SetupDiDestroyDeviceInfoList(set);
        }
    }

    public bool TryStart(uint serialNo)
    {
        lock (_lock)
        {
            if (IsActive) return true;

            string? path = FindViGEmBusDevicePath();
            if (string.IsNullOrEmpty(path))
                return false;

            var handle = Win32Hid.CreateFileW(
                path,
                Win32Hid.GENERIC_READ | Win32Hid.GENERIC_WRITE,
                Win32Hid.FILE_SHARE_READ | Win32Hid.FILE_SHARE_WRITE,
                IntPtr.Zero,
                Win32Hid.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                handle.Dispose();
                return false;
            }

            // 1. Verify bus ABI version (0x0001)
            var verBuf = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(verBuf.AsSpan(0, 4), 8);
            BinaryPrimitives.WriteUInt32LittleEndian(verBuf.AsSpan(4, 4), VIGEM_COMMON_VERSION);
            if (!Win32Hid.DeviceIoControl(handle, IOCTL_VIGEM_CHECK_VERSION, verBuf, 8, null, 0, out _, IntPtr.Zero))
            {
                handle.Dispose();
                NovaLog.Warn("ViGEmBus version check failed.");
                return false;
            }

            // 2. Plug in wired Xbox 360 target (TargetType = 0, VID 0x045E, PID 0x028E)
            var plugBuf = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(plugBuf.AsSpan(0, 4), 16);
            BinaryPrimitives.WriteUInt32LittleEndian(plugBuf.AsSpan(4, 4), serialNo);
            BinaryPrimitives.WriteInt32LittleEndian(plugBuf.AsSpan(8, 4), 0); // Xbox360Wired
            BinaryPrimitives.WriteUInt16LittleEndian(plugBuf.AsSpan(12, 2), 0x045E);
            BinaryPrimitives.WriteUInt16LittleEndian(plugBuf.AsSpan(14, 2), 0x028E);

            if (!Win32Hid.DeviceIoControl(handle, IOCTL_VIGEM_PLUGIN_TARGET, plugBuf, 16, null, 0, out _, IntPtr.Zero))
            {
                handle.Dispose();
                NovaLog.Warn($"ViGEmBus Xbox 360 target plugin failed (err {Marshal.GetLastWin32Error()}).");
                return false;
            }

            // Optional wait-ready (ignored on older ViGEmBus builds that return ERROR_INVALID_FUNCTION)
            var waitBuf = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(waitBuf.AsSpan(0, 4), 8);
            BinaryPrimitives.WriteUInt32LittleEndian(waitBuf.AsSpan(4, 4), serialNo);
            Win32Hid.DeviceIoControl(handle, IOCTL_VIGEM_WAIT_DEVICE_READY, waitBuf, 8, null, 0, out _, IntPtr.Zero);

            _busHandle = handle;
            _serialNo = serialNo;
            _pluggedIn = true;
            NovaLog.Info($"ViGEmBus XInput fallback active (Virtual Xbox 360 Controller #{serialNo}).");

            // Start rumble notification reader thread on a separate overlapped handle
            _notifCts = new CancellationTokenSource();
            var ct = _notifCts.Token;
            _notifThread = new Thread(() => NotificationLoop(path, serialNo, ct))
            {
                IsBackground = true,
                Name = $"NovaSense-XInputRumble-{serialNo}"
            };
            _notifThread.Start();
            return true;
        }
    }

    public void SubmitFromDualSenseUsb01(ReadOnlySpan<byte> usbReport64)
    {
        if (!IsActive || usbReport64.Length < 11)
            return;

        lock (_lock)
        {
            if (!IsActive || _busHandle == null) return;
            BinaryPrimitives.WriteUInt32LittleEndian(_submitBuf.AsSpan(0, 4), 20);
            BinaryPrimitives.WriteUInt32LittleEndian(_submitBuf.AsSpan(4, 4), _serialNo);
            BuildXusbReport(usbReport64, _submitBuf.AsSpan(8, 12));
            Win32Hid.DeviceIoControl(_busHandle, IOCTL_XUSB_SUBMIT_REPORT, _submitBuf, 20, null, 0, out _, IntPtr.Zero);
        }
    }

    /// <summary>
    /// Converts a 64-byte shaped virtual DualSense USB 0x01 report into a 12-byte XUSB_REPORT
    /// (wButtons, bLeftTrigger, bRightTrigger, sThumbLX, sThumbLY, sThumbRX, sThumbRY).
    /// </summary>
    public static void BuildXusbReport(ReadOnlySpan<byte> usbReport64, Span<byte> xusb12)
    {
        xusb12[..12].Clear();
        if (usbReport64.Length < 11)
            return;

        byte lx = usbReport64[1];
        byte ly = usbReport64[2];
        byte rx = usbReport64[3];
        byte ry = usbReport64[4];
        byte l2 = usbReport64[5];
        byte r2 = usbReport64[6];
        byte btn0 = usbReport64[8];
        byte btn1 = usbReport64[9];
        byte btn2 = usbReport64[10];

        ushort wButtons = 0;
        byte dpad = (byte)(btn0 & 0x0F);
        if (dpad is 0 or 1 or 7) wButtons |= XUSB_DPAD_UP;
        if (dpad is 1 or 2 or 3) wButtons |= XUSB_DPAD_RIGHT;
        if (dpad is 3 or 4 or 5) wButtons |= XUSB_DPAD_DOWN;
        if (dpad is 5 or 6 or 7) wButtons |= XUSB_DPAD_LEFT;

        if ((btn0 & 0x10) != 0) wButtons |= XUSB_X;              // Square -> X
        if ((btn0 & 0x20) != 0) wButtons |= XUSB_A;              // Cross  -> A
        if ((btn0 & 0x40) != 0) wButtons |= XUSB_B;              // Circle -> B
        if ((btn0 & 0x80) != 0) wButtons |= XUSB_Y;              // Triangle -> Y
        if ((btn1 & 0x01) != 0) wButtons |= XUSB_LEFT_SHOULDER;  // L1 -> LB
        if ((btn1 & 0x02) != 0) wButtons |= XUSB_RIGHT_SHOULDER; // R1 -> RB
        if ((btn1 & 0x10) != 0) wButtons |= XUSB_BACK;           // Create -> Back
        if ((btn1 & 0x20) != 0) wButtons |= XUSB_START;          // Options -> Start
        if ((btn1 & 0x40) != 0) wButtons |= XUSB_LEFT_THUMB;     // L3 -> LS
        if ((btn1 & 0x80) != 0) wButtons |= XUSB_RIGHT_THUMB;    // R3 -> RS
        if ((btn2 & 0x01) != 0) wButtons |= XUSB_GUIDE;          // PS -> Guide

        BinaryPrimitives.WriteUInt16LittleEndian(xusb12.Slice(0, 2), wButtons);
        xusb12[2] = l2;
        xusb12[3] = r2;
        BinaryPrimitives.WriteInt16LittleEndian(xusb12.Slice(4, 2), ByteToAxisX(lx));
        BinaryPrimitives.WriteInt16LittleEndian(xusb12.Slice(6, 2), ByteToAxisY(ly));
        BinaryPrimitives.WriteInt16LittleEndian(xusb12.Slice(8, 2), ByteToAxisX(rx));
        BinaryPrimitives.WriteInt16LittleEndian(xusb12.Slice(10, 2), ByteToAxisY(ry));
    }

    private static short ByteToAxisX(byte v) =>
        (short)Math.Clamp((v - 128) * 257, short.MinValue, short.MaxValue);

    private static short ByteToAxisY(byte v) =>
        (short)Math.Clamp((127 - v) * 257, short.MinValue, short.MaxValue); // XInput +Y is UP (inverted from HID)

    private void NotificationLoop(string busPath, uint serialNo, CancellationToken ct)
    {
        // Note: ViGEmBus ties notifications to the same bus handle; poll lightly using a shared handle only while active.
        // Because synchronous DeviceIoControl blocks until rumble changes, we safely exit when the handle is unplugged/closed.
        var req = new byte[12];
        var resp = new byte[12];
        while (!ct.IsCancellationRequested && IsActive)
        {
            var h = _busHandle;
            if (h == null || h.IsInvalid || h.IsClosed)
                break;

            BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(0, 4), 12);
            BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(4, 4), serialNo);
            if (!Win32Hid.DeviceIoControl(h, IOCTL_XUSB_REQUEST_NOTIFICATION, req, 12, resp, 12, out uint ret, IntPtr.Zero))
                break;

            if (ret >= 10)
            {
                byte largeMotor = resp[8];
                byte smallMotor = resp[9];
                try { RumbleReceived?.Invoke(largeMotor, smallMotor); } catch { }
            }
        }
        _ = busPath;
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (!_pluggedIn && _busHandle == null)
                return;

            try { _notifCts?.Cancel(); } catch { }
            if (_pluggedIn && _busHandle != null && !_busHandle.IsInvalid && !_busHandle.IsClosed)
            {
                var unplug = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(unplug.AsSpan(0, 4), 8);
                BinaryPrimitives.WriteUInt32LittleEndian(unplug.AsSpan(4, 4), _serialNo);
                Win32Hid.DeviceIoControl(_busHandle, IOCTL_VIGEM_UNPLUG_TARGET, unplug, 8, null, 0, out _, IntPtr.Zero);
                NovaLog.Info($"ViGEmBus XInput fallback unplugged (Virtual Xbox 360 Controller #{_serialNo}).");
            }
            _pluggedIn = false;
            try { _busHandle?.Dispose(); } catch { }
            _busHandle = null;
            try { _notifThread?.Join(300); } catch { }
            _notifThread = null;
            _notifCts?.Dispose();
            _notifCts = null;
        }
    }

    public void Dispose() => Stop();
}
