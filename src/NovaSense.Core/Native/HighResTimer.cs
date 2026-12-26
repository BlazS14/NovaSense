using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NovaSense.Core.Native;

/// <summary>
/// Native Win32 high-resolution waitable timer (CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, ~0.5 ms accuracy,
/// ZERO CPU spin!) plus Windows 11 Process Power Throttling opt-out so minimizing NovaSense to the system
/// tray never lets EcoQoS degrade USB/IP isochronous audio or Bluetooth pacing to 15.6 ms!
/// </summary>
public sealed class HighResWaitableTimer : IDisposable
{
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
    private const uint PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION = 0x4;
    private const int ProcessPowerThrottling = 4;

    private static int _powerThrottlingConfigured;
    private IntPtr _handle;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        string? lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(
        IntPtr hTimer,
        ref long pDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int ProcessInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE ProcessInformation,
        uint ProcessInformationSize);

    /// <summary>
    /// Tells Windows 11 NOT to apply EcoQoS execution throttling or ignore timeBeginPeriod(1) when
    /// NovaSense is minimized to the tray while a game is running fullscreen.
    /// </summary>
    public static void DisableWindowsPowerThrottling()
    {
        if (Interlocked.Exchange(ref _powerThrottlingConfigured, 1) != 0)
            return;
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED | PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION,
                StateMask = 0 // 0 = explicitly disable both throttles!
            };
            SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch
        {
            // Older Windows 10 builds may not support ProcessPowerThrottling; ignore safely.
        }
    }

    public HighResWaitableTimer()
    {
        DisableWindowsPowerThrottling();
        try
        {
            _handle = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        }
        catch
        {
            _handle = IntPtr.Zero;
        }
    }

    /// <summary>
    /// Sleeps accurately for <paramref name="delayMs"/> milliseconds with ZERO CPU spinning using
    /// Windows' kernel high-resolution waitable timer (~0.5 ms precision).
    /// </summary>
    public void SleepMs(double delayMs)
    {
        if (delayMs <= 0.25)
            return;

        if (_handle != IntPtr.Zero)
        {
            // Negative relative time in 100-nanosecond intervals
            long due100Ns = -(long)(delayMs * 10_000.0);
            if (due100Ns >= 0)
                due100Ns = -1000;
            if (SetWaitableTimer(_handle, ref due100Ns, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                WaitForSingleObject(_handle, (uint)Math.Max(50, (int)delayMs + 50));
                return;
            }
        }

        int whole = (int)delayMs;
        if (whole >= 1)
            Thread.Sleep(whole);
    }

    /// <summary>
    /// Sleeps cleanly until <paramref name="targetStopwatchMs"/> on <paramref name="sw"/> without
    /// busy-spinning CPU cores (never starves Windows mouse/HID or game threads).
    /// </summary>
    public void WaitUntil(Stopwatch sw, double targetStopwatchMs)
    {
        double rem = targetStopwatchMs - sw.Elapsed.TotalMilliseconds;
        if (rem > 0.35)
            SleepMs(rem - 0.15);
    }

    public void Dispose()
    {
        IntPtr h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero)
            CloseHandle(h);
    }
}
