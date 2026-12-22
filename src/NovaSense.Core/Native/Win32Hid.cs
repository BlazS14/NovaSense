using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NovaSense.Core.Native;

public static class Win32Hid
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 0x00000001;
    public const uint FILE_SHARE_WRITE = 0x00000002;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    public const uint ERROR_IO_PENDING = 997;
    public const uint WAIT_OBJECT_0 = 0;
    public const uint WAIT_TIMEOUT = 258;

    public const uint DIGCF_PRESENT = 0x00000002;
    public const uint DIGCF_DEVICEINTERFACE = 0x00000010;

    public const uint INPUT_MOUSE = 0;
    public const uint INPUT_KEYBOARD = 1;
    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const ushort VK_TAB = 0x09;
    public const ushort VK_RETURN = 0x0D;
    public const ushort VK_LSHIFT = 0xA0;
    public const ushort VK_LCONTROL = 0xA2;
    public const ushort VK_RCONTROL = 0xA3;
    public const ushort VK_LMENU = 0xA4;
    public const ushort VK_ESCAPE = 0x1B;
    public const ushort VK_SNAPSHOT = 0x2C;
    public const ushort VK_D = 0x44;
    public const ushort VK_G = 0x47;
    public const ushort VK_T = 0x54;
    public const ushort VK_V = 0x56;
    public const ushort VK_LWIN = 0x5B;
    public const ushort VK_F4 = 0x73;
    public const ushort VK_F11 = 0x7A;
    public const ushort VK_F13 = 0x7C;
    public const ushort VK_F14 = 0x7D;
    public const ushort VK_VOLUME_MUTE = 0xAD;
    public const ushort VK_VOLUME_DOWN = 0xAE;
    public const ushort VK_VOLUME_UP = 0xAF;
    public const ushort VK_MEDIA_NEXT_TRACK = 0xB0;
    public const ushort VK_MEDIA_PREV_TRACK = 0xB1;
    public const ushort VK_MEDIA_PLAY_PAUSE = 0xB3;
    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const uint MOUSEEVENTF_HWHEEL = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    public struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OVERLAPPED
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr hEvent;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public int mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct INPUT_UNION
    {
        [FieldOffset(0)]
        public MOUSEINPUT mi;
        [FieldOffset(0)]
        public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public INPUT_UNION u;
    }

    [DllImport("hid.dll", SetLastError = true)]
    public static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool HidD_GetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool HidD_GetSerialNumberString(SafeFileHandle hidDeviceObject, byte[] buffer, uint bufferLength);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiGetDeviceInstanceIdW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool ReadFile(SafeFileHandle hFile, byte* lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, OVERLAPPED* lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool WriteFile(SafeFileHandle hFile, byte* lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, OVERLAPPED* lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool GetOverlappedResultEx(SafeFileHandle hFile, OVERLAPPED* lpOverlapped, out uint lpNumberOfBytesTransferred, uint dwMilliseconds, [MarshalAs(UnmanagedType.Bool)] bool bAlertable);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool GetOverlappedResult(SafeFileHandle hFile, OVERLAPPED* lpOverlapped, out uint lpNumberOfBytesTransferred, [MarshalAs(UnmanagedType.Bool)] bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool CancelIoEx(SafeFileHandle hFile, OVERLAPPED* lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateEventW(IntPtr lpEventAttributes, [MarshalAs(UnmanagedType.Bool)] bool bManualReset, [MarshalAs(UnmanagedType.Bool)] bool bInitialState, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ResetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, byte[]? lpInBuffer, uint nInBufferSize, byte[]? lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern uint QueryDosDeviceW(string lpDeviceName, StringBuilder lpTargetPath, uint ucchMax);

    [DllImport("winmm.dll")]
    public static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    public static extern uint timeEndPeriod(uint uPeriod);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void EnableDarkTitleBar(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        int dark = 1;
        // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE (Win10 2004+ / Win11), 19 = older Win10 fallback
        if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
    }

    public static void TrimWorkingSet()
    {
        try { K32EmptyWorkingSet(GetCurrentProcess()); } catch { }
    }

    private static IntPtr _cachedFgHwnd;
    private static long _cachedFgTicks;
    private static string _cachedFgProcess = string.Empty;

    public static unsafe string GetForegroundProcessName()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                _cachedFgHwnd = IntPtr.Zero;
                _cachedFgProcess = string.Empty;
                return string.Empty;
            }

            long now = Environment.TickCount64;
            if (hwnd == _cachedFgHwnd && (now - _cachedFgTicks) < 2000)
                return _cachedFgProcess;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0)
                return string.Empty;

            // Lightweight Win32 query (avoids allocating System.Diagnostics.Process snapshots 4x/sec).
            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
                return string.Empty;

            try
            {
                char* buf = stackalloc char[260];
                uint len = 260;
                if (!QueryFullProcessImageNameW(hProc, 0, buf, ref len) || len == 0)
                    return string.Empty;

                var fullPath = new ReadOnlySpan<char>(buf, (int)len);
                var nameSpan = System.IO.Path.GetFileNameWithoutExtension(fullPath);
                string procName = nameSpan.ToString();
                _cachedFgHwnd = hwnd;
                _cachedFgTicks = now;
                _cachedFgProcess = procName;
                return procName;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }
        catch
        {
            return string.Empty;
        }
    }

    [DllImport("user32.dll")]
    public static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    private static INPUT MakeKeyInput(ushort vk, bool keyUp)
    {
        uint flags = keyUp ? KEYEVENTF_KEYUP : 0;
        if (vk is VK_LWIN or VK_SNAPSHOT or VK_RCONTROL)
            flags |= KEYEVENTF_EXTENDEDKEY;
        ushort scan = (ushort)MapVirtualKeyW(vk, 0);
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUT_UNION
            {
                ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags }
            }
        };
    }

    public static void SendKeyDown(ushort vk)
    {
        var inputs = new[] { MakeKeyInput(vk, keyUp: false) };
        SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    public static void SendKeyUp(ushort vk)
    {
        var inputs = new[] { MakeKeyInput(vk, keyUp: true) };
        SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    public static void SendVirtualKeyPress(ushort vk) => SendKeyCombo([], vk);

    public static void SendKeyCombo(ReadOnlySpan<ushort> modifiers, ushort key)
    {
        var inputs = new INPUT[modifiers.Length * 2 + 2];
        int idx = 0;
        for (int i = 0; i < modifiers.Length; i++)
            inputs[idx++] = MakeKeyInput(modifiers[i], keyUp: false);
        inputs[idx++] = MakeKeyInput(key, keyUp: false);
        inputs[idx++] = MakeKeyInput(key, keyUp: true);
        for (int i = modifiers.Length - 1; i >= 0; i--)
            inputs[idx++] = MakeKeyInput(modifiers[i], keyUp: true);
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    public static void SendScreenshotShortcut() =>
        SendKeyCombo([VK_LWIN, VK_LMENU], VK_SNAPSHOT);

    public sealed record HidDeviceCandidate(string DevicePath, string InstanceId, ushort VendorId, ushort ProductId, bool IsBluetooth);

    /// <summary>
    /// Probes whether another process currently holds an open GENERIC_WRITE handle to the given HID device path
    /// by attempting an exclusive-write open (FILE_SHARE_READ only). Returns true on ERROR_SHARING_VIOLATION (32).
    /// </summary>
    public static bool HasExternalWriterHandle(string devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
            return false;

        using var handle = CreateFileW(
            devicePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (!handle.IsInvalid)
            return false;

        return Marshal.GetLastWin32Error() == 32; // ERROR_SHARING_VIOLATION
    }

    /// <summary>
    /// Reads the USB serial string and Sony Feature Report 0x09 hardware Bluetooth MAC from a DualSense HID device.
    /// Used to distinguish NovaSense's virtual USB/IP device (which exposes its 12-hex MAC as USB serial)
    /// from a duplicate physical USB-C cable connection to the exact same Bluetooth controller.
    /// </summary>
    public static bool TryReadDualSenseIdentity(string devicePath, out string usbSerial, out ulong hardwareBtMac)
    {
        usbSerial = string.Empty;
        hardwareBtMac = 0;

        using var handle = CreateFileW(
            devicePath,
            0, // Query-only access works even while another app holds the HID device open
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return false;

        try
        {
            var serialBuf = new byte[256];
            if (HidD_GetSerialNumberString(handle, serialBuf, (uint)serialBuf.Length))
            {
                usbSerial = Encoding.Unicode.GetString(serialBuf).TrimEnd('\0').Trim();
            }
        }
        catch { }

        try
        {
            var feat09 = new byte[64];
            feat09[0] = 0x09;
            if (HidD_GetFeature(handle, feat09, 20) || HidD_GetFeature(handle, feat09, 64))
            {
                hardwareBtMac = ParseFeature09Mac(feat09);
            }
        }
        catch { }

        return !string.IsNullOrEmpty(usbSerial) || hardwareBtMac != 0;
    }

    public static ulong ParseFeature09Mac(ReadOnlySpan<byte> feature09)
    {
        if (feature09.Length < 7 || feature09[0] != 0x09)
            return 0;

        // DualSense Feature Report 0x09 stores the 6-byte controller Bluetooth MAC in little-endian at bytes 1..6.
        return ((ulong)feature09[6] << 40)
             | ((ulong)feature09[5] << 32)
             | ((ulong)feature09[4] << 24)
             | ((ulong)feature09[3] << 16)
             | ((ulong)feature09[2] << 8)
             | feature09[1];
    }

    public static List<HidDeviceCandidate> EnumerateDualSenseDevices()
    {
        var results = new List<HidDeviceCandidate>();
        HidD_GetHidGuid(out var hidGuid);
        var set = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == new IntPtr(-1) || set == IntPtr.Zero)
            return results;

        try
        {
            var iface = new SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            for (uint index = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref iface); index++)
            {
                var devInfo = new SP_DEVINFO_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>()
                };

                SetupDiGetDeviceInterfaceDetailW(set, ref iface, IntPtr.Zero, 0, out var requiredSize, ref devInfo);
                if (requiredSize < 8)
                    continue;

                var detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    // On x64, SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize is 8.
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref iface, detailBuf, requiredSize, out _, ref devInfo))
                        continue;

                    var path = Marshal.PtrToStringUni(detailBuf + 4) ?? string.Empty;
                    if (!path.Contains("054c", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var isDualSense = path.Contains("0ce6", StringComparison.OrdinalIgnoreCase) ||
                                      path.Contains("0df2", StringComparison.OrdinalIgnoreCase);
                    if (!isDualSense)
                        continue;

                    var sbId = new StringBuilder(512);
                    var instanceId = SetupDiGetDeviceInstanceIdW(set, ref devInfo, sbId, (uint)sbId.Capacity, out _)
                        ? sbId.ToString().ToUpperInvariant()
                        : string.Empty;

                    // DualSense Bluetooth HID interface contains the HID service GUID {00001124-...}.
                    var isBt = path.Contains("{00001124-", StringComparison.OrdinalIgnoreCase) ||
                               instanceId.Contains("{00001124-", StringComparison.OrdinalIgnoreCase);
                    var pid = path.Contains("0df2", StringComparison.OrdinalIgnoreCase)
                        ? (ushort)0x0DF2
                        : (ushort)0x0CE6;

                    results.Add(new HidDeviceCandidate(path, instanceId, 0x054C, pid, isBt));
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return results;
    }
}
