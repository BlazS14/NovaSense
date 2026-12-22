using System.Runtime.InteropServices;

namespace NovaSense.Core.Native;

/// <summary>
/// Lightweight Windows CoreAudio COM client to read and toggle the default recording microphone mute state,
/// allowing the DualSense Mute button and orange Mute LED to stay in sync with Windows.
/// </summary>
public static class CoreAudioMicSync
{
    private const int ECapture = 1;
    private const int EConsole = 0;
    private const int CLSCTX_ALL = 23;
    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    public static bool TryGetDefaultMicMuted(out bool isMuted)
    {
        isMuted = false;
        object? enumObj = null;
        IMMDevice? dev = null;
        object? volObj = null;
        try
        {
            enumObj = new MMDeviceEnumeratorComObject();
            var enumerator = (IMMDeviceEnumerator)enumObj;
            if (enumerator.GetDefaultAudioEndpoint(ECapture, EConsole, out dev) != 0 || dev == null)
                return false;

            Guid iid = IID_IAudioEndpointVolume;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out volObj) != 0 || volObj is not IAudioEndpointVolume vol)
                return false;

            return vol.GetMute(out isMuted) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (volObj != null) Marshal.ReleaseComObject(volObj);
            if (dev != null) Marshal.ReleaseComObject(dev);
            if (enumObj != null) Marshal.ReleaseComObject(enumObj);
        }
    }

    public static bool TrySetDefaultMicMute(bool muted)
    {
        object? enumObj = null;
        IMMDevice? dev = null;
        object? volObj = null;
        try
        {
            enumObj = new MMDeviceEnumeratorComObject();
            var enumerator = (IMMDeviceEnumerator)enumObj;
            if (enumerator.GetDefaultAudioEndpoint(ECapture, EConsole, out dev) != 0 || dev == null)
                return false;

            Guid iid = IID_IAudioEndpointVolume;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out volObj) != 0 || volObj is not IAudioEndpointVolume vol)
                return false;

            Guid ctx = Guid.Empty;
            return vol.SetMute(muted, ref ctx) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (volObj != null) Marshal.ReleaseComObject(volObj);
            if (dev != null) Marshal.ReleaseComObject(dev);
            if (enumObj != null) Marshal.ReleaseComObject(enumObj);
        }
    }

    public static bool TryToggleDefaultMicMute(out bool newMutedState)
    {
        newMutedState = false;
        object? enumObj = null;
        IMMDevice? dev = null;
        object? volObj = null;
        try
        {
            enumObj = new MMDeviceEnumeratorComObject();
            var enumerator = (IMMDeviceEnumerator)enumObj;
            if (enumerator.GetDefaultAudioEndpoint(ECapture, EConsole, out dev) != 0 || dev == null)
                return false;

            Guid iid = IID_IAudioEndpointVolume;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out volObj) != 0 || volObj is not IAudioEndpointVolume vol)
                return false;

            if (vol.GetMute(out bool current) != 0)
                return false;

            bool target = !current;
            Guid ctx = Guid.Empty;
            if (vol.SetMute(target, ref ctx) != 0)
                return false;

            newMutedState = target;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (volObj != null) Marshal.ReleaseComObject(volObj);
            if (dev != null) Marshal.ReleaseComObject(dev);
            if (enumObj != null) Marshal.ReleaseComObject(enumObj);
        }
    }
}
