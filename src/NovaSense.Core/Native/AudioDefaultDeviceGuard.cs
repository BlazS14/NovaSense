using System.Runtime.InteropServices;
using NovaSense.Core.Logging;

namespace NovaSense.Core.Native;

/// <summary>
/// Prevents Windows from hijacking your default speakers/headphones or microphone when a virtual
/// USB DualSense attaches via usbip-win2, while keeping the DualSense 4-channel playback endpoint
/// active &amp; unmuted at 100% so games can stream HD haptics and controller speaker audio to it.
/// </summary>
public sealed class AudioDefaultDeviceGuard
{
    private const int ERender = 0;
    private const int ECapture = 1;
    private const int DeviceStateActive = 1;
    private const int CLSCTX_ALL = 23;

    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14
    };

    private string? _savedRenderId;
    private string? _savedRenderName;
    private string? _savedCaptureId;
    private string? _savedCaptureName;

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClientCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out int pdwState);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        int GetDeviceFormat(string pszDeviceName, int bDefault, IntPtr ppFormat);
        int ResetDeviceFormat(string pszDeviceName);
        int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr pMixFormat);
        int GetProcessingPeriod(string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        int GetShareMode(string pszDeviceName, IntPtr pMode);
        int SetShareMode(string pszDeviceName, IntPtr mode);
        int GetPropertyValue(string pszDeviceName, ref PROPERTYKEY key, IntPtr pv);
        int SetPropertyValue(string pszDeviceName, ref PROPERTYKEY key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int role);
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bVisible);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public IntPtr p1;
        public IntPtr p2;
    }

    public static bool IsDualSenseEndpointName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("DualSense", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Snapshots your current non-DualSense Windows default speakers/headphones and microphone
    /// right before attaching a virtual DualSense controller.
    /// </summary>
    public void SnapshotCurrentNonDualSenseDefaults()
    {
        if (TryGetDefaultEndpoint(ERender, out string rId, out string rName) && !IsDualSenseEndpointName(rName))
        {
            _savedRenderId = rId;
            _savedRenderName = rName;
        }
        if (TryGetDefaultEndpoint(ECapture, out string cId, out string cName) && !IsDualSenseEndpointName(cName))
        {
            _savedCaptureId = cId;
            _savedCaptureName = cName;
        }
    }

    /// <summary>
    /// Checks shortly after virtual USB/IP attach if Windows hijacked the default playback or recording
    /// device to the DualSense, restores your real headphones/speakers/mic, and ensures the virtual
    /// DualSense playback endpoint stays unmuted at 100% for HD haptics.
    /// </summary>
    public async Task GuardAfterAttachAsync(CancellationToken ct)
    {
        int[] delaysMs = [600, 1200, 2200];
        foreach (int delay in delaysMs)
        {
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            RestoreIfStolen();
            EnsureDualSenseRenderReady();
        }
    }

    public void RestoreIfStolen()
    {
        if (!string.IsNullOrEmpty(_savedRenderId) &&
            TryGetDefaultEndpoint(ERender, out string curRId, out string curRName) &&
            IsDualSenseEndpointName(curRName) &&
            !string.Equals(curRId, _savedRenderId, StringComparison.OrdinalIgnoreCase))
        {
            if (TrySetDefaultEndpoint(_savedRenderId))
                NovaLog.Info($"Audio Guard: Restored Windows default playback to '{_savedRenderName}' (prevented DualSense hijack).");
        }

        if (!string.IsNullOrEmpty(_savedCaptureId) &&
            TryGetDefaultEndpoint(ECapture, out string curCId, out string curCName) &&
            IsDualSenseEndpointName(curCName) &&
            !string.Equals(curCId, _savedCaptureId, StringComparison.OrdinalIgnoreCase))
        {
            if (TrySetDefaultEndpoint(_savedCaptureId))
                NovaLog.Info($"Audio Guard: Restored Windows default microphone to '{_savedCaptureName}' (prevented DualSense mic hijack).");
        }
    }

    private static void EnsureDualSenseRenderReady()
    {
        object? enumObj = null;
        IMMDeviceCollection? col = null;
        try
        {
            enumObj = new MMDeviceEnumeratorCom();
            var enumerator = (IMMDeviceEnumerator)enumObj;
            if (enumerator.EnumAudioEndpoints(ERender, DeviceStateActive, out col) != 0 || col == null)
                return;

            col.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                object? volObj = null;
                try
                {
                    if (col.Item(i, out dev) != 0 || dev == null) continue;
                    string name = GetFriendlyName(dev);
                    if (!IsDualSenseEndpointName(name)) continue;

                    Guid iid = IID_IAudioEndpointVolume;
                    if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out volObj) == 0 && volObj is IAudioEndpointVolume vol)
                    {
                        Guid ctx = Guid.Empty;
                        if (vol.GetMute(out bool muted) == 0 && muted)
                            vol.SetMute(false, ref ctx);
                        if (vol.GetMasterVolumeLevelScalar(out float lvl) == 0 && lvl < 0.99f)
                            vol.SetMasterVolumeLevelScalar(1.0f, ref ctx);
                    }
                }
                finally
                {
                    if (volObj != null) Marshal.ReleaseComObject(volObj);
                    if (dev != null) Marshal.ReleaseComObject(dev);
                }
            }
        }
        catch { }
        finally
        {
            if (col != null) Marshal.ReleaseComObject(col);
            if (enumObj != null) Marshal.ReleaseComObject(enumObj);
        }
    }

    private static bool TryGetDefaultEndpoint(int dataFlow, out string id, out string friendlyName)
    {
        id = string.Empty;
        friendlyName = string.Empty;
        object? enumObj = null;
        IMMDevice? dev = null;
        try
        {
            enumObj = new MMDeviceEnumeratorCom();
            var enumerator = (IMMDeviceEnumerator)enumObj;
            if (enumerator.GetDefaultAudioEndpoint(dataFlow, 0, out dev) != 0 || dev == null)
                return false;

            if (dev.GetId(out string rawId) != 0 || string.IsNullOrWhiteSpace(rawId))
                return false;

            id = rawId;
            friendlyName = GetFriendlyName(dev);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (dev != null) Marshal.ReleaseComObject(dev);
            if (enumObj != null) Marshal.ReleaseComObject(enumObj);
        }
    }

    private static string GetFriendlyName(IMMDevice dev)
    {
        IPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(0, out store) != 0 || store == null)
                return string.Empty;

            var key = PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out var pv) == 0 && pv.vt == 31 && pv.p1 != IntPtr.Zero)
            {
                string result = Marshal.PtrToStringUni(pv.p1) ?? string.Empty;
                Marshal.FreeCoTaskMem(pv.p1);
                return result;
            }
        }
        catch { }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store);
        }
        return string.Empty;
    }

    private static bool TrySetDefaultEndpoint(string deviceId)
    {
        object? pcObj = null;
        try
        {
            pcObj = new PolicyConfigClientCom();
            var pc = (IPolicyConfig)pcObj;
            int r0 = pc.SetDefaultEndpoint(deviceId, 0); // eConsole
            pc.SetDefaultEndpoint(deviceId, 1);          // eMultimedia
            pc.SetDefaultEndpoint(deviceId, 2);          // eCommunications
            return r0 == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pcObj != null) Marshal.ReleaseComObject(pcObj);
        }
    }
}
