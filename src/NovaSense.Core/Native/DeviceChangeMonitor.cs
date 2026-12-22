using System.Runtime.InteropServices;

namespace NovaSense.Core.Native;

/// <summary>
/// Headless Win32 HID device arrival/removal watcher using RegisterDeviceNotificationW.
/// Blocks in GetMessageW at 0.00% CPU when idle and wakes NovaBridgeController in &lt;5 ms
/// whenever a Bluetooth or USB-C DualSense connects/disconnects — even when MainWindow is not created!
/// </summary>
public sealed class DeviceChangeMonitor : IDisposable
{
    private const uint WM_DEVICECHANGE = 0x0219;
    private const uint WM_QUIT = 0x0012;
    private const uint DBT_DEVICEARRIVAL = 0x8000;
    private const uint DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const uint DBT_DEVNODES_CHANGED = 0x0007;
    private const uint DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
    private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEV_BROADCAST_DEVICEINTERFACE
    {
        public uint dbcc_size;
        public uint dbcc_devicetype;
        public uint dbcc_reserved;
        public Guid dbcc_classguid;
        public short dbcc_name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterDeviceNotificationW(IntPtr hRecipient, ref DEV_BROADCAST_DEVICEINTERFACE notificationFilter, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterDeviceNotification(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpmsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    private readonly Action _onDeviceChanged;
    private readonly WndProcDelegate _wndProc;
    private readonly string _className = $"NovaSense_DevMon_{Guid.NewGuid():N}";
    private Thread? _thread;
    private IntPtr _hwnd;
    private volatile bool _disposed;

    public DeviceChangeMonitor(Action onDeviceChanged)
    {
        _onDeviceChanged = onDeviceChanged;
        _wndProc = WndProc;
        _thread = new Thread(MessageLoop)
        {
            Name = "NovaSense-DevChangeMon",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        _thread.Start();
    }

    private void MessageLoop()
    {
        IntPtr hInst = GetModuleHandleW(null);
        IntPtr devNotify = IntPtr.Zero;
        ushort atom = 0;

        try
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInst,
                lpszClassName = _className
            };
            atom = RegisterClassExW(ref wc);
            if (atom == 0)
                return;

            // Hidden top-level window receives broadcast WM_DEVICECHANGE + targeted HID interface notifications.
            _hwnd = CreateWindowExW(0, _className, "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
                return;

            Win32Hid.HidD_GetHidGuid(out var hidGuid);
            var filter = new DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = (uint)Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
                dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
                dbcc_classguid = hidGuid
            };
            devNotify = RegisterDeviceNotificationW(_hwnd, ref filter, DEVICE_NOTIFY_WINDOW_HANDLE);

            while (!_disposed && GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                DispatchMessageW(ref msg);
            }
        }
        catch
        {
            // Graceful fallback to periodic discovery loop if window creation fails.
        }
        finally
        {
            if (devNotify != IntPtr.Zero)
                UnregisterDeviceNotification(devNotify);
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            if (atom != 0)
                UnregisterClassW(_className, hInst);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_DEVICECHANGE)
        {
            uint ev = (uint)wParam.ToInt64();
            if (ev is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE or DBT_DEVNODES_CHANGED)
            {
                try { _onDeviceChanged(); } catch { }
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var hwnd = _hwnd;
        if (hwnd != IntPtr.Zero)
            PostMessageW(hwnd, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try { _thread?.Join(500); } catch { }
        _thread = null;
    }
}
