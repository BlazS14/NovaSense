using System.Runtime.InteropServices;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;

namespace NovaSense.Core.Audio;

/// <summary>
/// Captures Windows desktop/game audio via WASAPI Loopback on your real speakers/headphones,
/// extracts punchy stereo sub-bass &amp; impact frequencies (30-165 Hz) through a clean 2nd-order
/// Butterworth bandpass filter, and feeds stereo HD haptics to DualSense controllers for games
/// that do not natively support DualSense 4-channel audio haptics.
/// Automatically skips if the default audio device is a DualSense to avoid feedback loops.
/// </summary>
public sealed class WasapiLoopbackHaptics : IDisposable
{
    private const int ERender = 0;
    private const int EConsole = 0;
    private const int CLSCTX_ALL = 23;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14
    };

    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private volatile bool _running;

    public event Action<short[], int>? HapticsFramesCaptured; // interleaved stereo 48 kHz shorts, frameCount

    public bool IsRunning => _running;

    public void Start()
    {
        if (_running) return;
        _cts = new CancellationTokenSource();
        _running = true;
        var token = _cts.Token;
        _thread = new Thread(() => CaptureLoop(token))
        {
            IsBackground = true,
            Name = "NovaSense-WasapiLoopback",
            Priority = ThreadPriority.AboveNormal
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        try { _cts?.Cancel(); } catch { }
        try { _thread?.Join(800); } catch { }
        _thread = null;
        _cts?.Dispose();
        _cts = null;
    }

    /// <summary>
    /// Simple 2nd-order stereo Butterworth biquad filter (used for 165 Hz low-pass &amp; 28 Hz DC/sub-sonic cut).
    /// </summary>
    public sealed class StereoBiquad
    {
        private readonly float _b0, _b1, _b2, _a1, _a2;
        private float _x1L, _x2L, _y1L, _y2L;
        private float _x1R, _x2R, _y1R, _y2R;

        private StereoBiquad(float b0, float b1, float b2, float a1, float a2)
        {
            _b0 = b0; _b1 = b1; _b2 = b2; _a1 = a1; _a2 = a2;
        }

        public static StereoBiquad LowPass(double sampleRate, double cutoffHz, double q = 0.70710678)
        {
            double w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
            double cos = Math.Cos(w0);
            double sin = Math.Sin(w0);
            double alpha = sin / (2.0 * q);
            double a0 = 1.0 + alpha;
            return new StereoBiquad(
                (float)(((1.0 - cos) * 0.5) / a0),
                (float)((1.0 - cos) / a0),
                (float)(((1.0 - cos) * 0.5) / a0),
                (float)((-2.0 * cos) / a0),
                (float)((1.0 - alpha) / a0));
        }

        public static StereoBiquad HighPass(double sampleRate, double cutoffHz, double q = 0.70710678)
        {
            double w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
            double cos = Math.Cos(w0);
            double sin = Math.Sin(w0);
            double alpha = sin / (2.0 * q);
            double a0 = 1.0 + alpha;
            return new StereoBiquad(
                (float)(((1.0 + cos) * 0.5) / a0),
                (float)(-(1.0 + cos) / a0),
                (float)(((1.0 + cos) * 0.5) / a0),
                (float)((-2.0 * cos) / a0),
                (float)((1.0 - alpha) / a0));
        }

        public (float L, float R) Process(float inL, float inR)
        {
            float yL = _b0 * inL + _b1 * _x1L + _b2 * _x2L - _a1 * _y1L - _a2 * _y2L;
            _x2L = _x1L; _x1L = inL; _y2L = _y1L; _y1L = yL;

            float yR = _b0 * inR + _b1 * _x1R + _b2 * _x2R - _a1 * _y1R - _a2 * _y2R;
            _x2R = _x1R; _x1R = inR; _y2R = _y1R; _y1R = yR;
            return (yL, yR);
        }
    }

    private void CaptureLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            object? enumObj = null;
            IMMDevice? dev = null;
            object? clientObj = null;
            object? capObj = null;
            IntPtr fmtPtr = IntPtr.Zero;

            try
            {
                enumObj = new MMDeviceEnumeratorCom();
                var enumerator = (IMMDeviceEnumerator)enumObj;
                if (enumerator.GetDefaultAudioEndpoint(ERender, EConsole, out dev) != 0 || dev == null)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                string name = GetFriendlyName(dev);
                if (AudioDefaultDeviceGuard.IsDualSenseEndpointName(name))
                {
                    // Avoid capturing the DualSense's own output to prevent feedback loops
                    Thread.Sleep(1500);
                    continue;
                }

                Guid iidClient = IID_IAudioClient;
                if (dev.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out clientObj) != 0 || clientObj is not IAudioClient client)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                if (client.GetMixFormat(out fmtPtr) != 0 || fmtPtr == IntPtr.Zero)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                var fmt = Marshal.PtrToStructure<WAVEFORMATEX>(fmtPtr);
                int channels = Math.Max(1, (int)fmt.nChannels);
                int sampleRate = Math.Max(8000, (int)fmt.nSamplesPerSec);
                int bits = fmt.wBitsPerSample;
                bool isFloat = fmt.wFormatTag == 3 || (fmt.wFormatTag == 0xFFFE && bits == 32);

                const long bufferDuration100ns = 400_000; // 40 ms
                int hrInit = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, bufferDuration100ns, 0, fmtPtr, Guid.Empty);
                if (hrInit != 0)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                Guid iidCap = IID_IAudioCaptureClient;
                if (client.GetService(ref iidCap, out capObj) != 0 || capObj is not IAudioCaptureClient capture)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                if (client.Start() != 0)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                NovaLog.Info($"Audio-to-Haptics WASAPI loopback started on '{name}' ({sampleRate} Hz, {channels}ch, {bits}-bit).");

                var lpf = StereoBiquad.LowPass(sampleRate, 165.0);
                var hpf = StereoBiquad.HighPass(sampleRate, 28.0);
                var outBuf = new short[4096 * 2];
                double resamplePos = 0.0;
                double ratio = sampleRate / 48000.0;

                while (!ct.IsCancellationRequested)
                {
                    if (capture.GetNextPacketSize(out uint packetFrames) != 0)
                        break;

                    if (packetFrames == 0)
                    {
                        Thread.Sleep(5);
                        continue;
                    }

                    int hrGet = capture.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
                    if (hrGet != 0)
                        break;

                    try
                    {
                        bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;
                        if (!silent && numFrames > 0)
                        {
                            int outCount = ProcessCapturedPacket(
                                dataPtr, (int)numFrames, channels, bits, isFloat,
                                lpf, hpf, ratio, ref resamplePos, outBuf);

                            if (outCount > 0)
                                HapticsFramesCaptured?.Invoke(outBuf, outCount);
                        }
                    }
                    finally
                    {
                        capture.ReleaseBuffer(numFrames);
                    }
                }

                try { client.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    NovaLog.Warn($"Audio-to-Haptics loopback reconnecting: {ex.Message}");
                    Thread.Sleep(1500);
                }
            }
            finally
            {
                if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
                if (capObj != null) Marshal.ReleaseComObject(capObj);
                if (clientObj != null) Marshal.ReleaseComObject(clientObj);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (enumObj != null) Marshal.ReleaseComObject(enumObj);
            }
        }
    }

    private static unsafe int ProcessCapturedPacket(
        IntPtr dataPtr,
        int numFrames,
        int channels,
        int bits,
        bool isFloat,
        StereoBiquad lpf,
        StereoBiquad hpf,
        double ratio,
        ref double resamplePos,
        short[] out48kStereo)
    {
        Span<float> filtL = numFrames <= 2048 ? stackalloc float[numFrames] : new float[numFrames];
        Span<float> filtR = numFrames <= 2048 ? stackalloc float[numFrames] : new float[numFrames];

        if (isFloat && bits == 32)
        {
            float* ptr = (float*)dataPtr;
            for (int i = 0; i < numFrames; i++)
            {
                int baseIdx = i * channels;
                float sL = ptr[baseIdx];
                float sR = channels >= 2 ? ptr[baseIdx + 1] : sL;
                // Add LFE subwoofer channel (index 3) in 5.1/7.1 mixes if present
                if (channels >= 6)
                {
                    float lfe = ptr[baseIdx + 3] * 0.85f;
                    sL += lfe;
                    sR += lfe;
                }
                var (lpL, lpR) = lpf.Process(sL, sR);
                var (bpL, bpR) = hpf.Process(lpL, lpR);
                filtL[i] = bpL;
                filtR[i] = bpR;
            }
        }
        else if (bits == 16)
        {
            short* ptr = (short*)dataPtr;
            for (int i = 0; i < numFrames; i++)
            {
                int baseIdx = i * channels;
                float sL = ptr[baseIdx] / 32768f;
                float sR = channels >= 2 ? ptr[baseIdx + 1] / 32768f : sL;
                var (lpL, lpR) = lpf.Process(sL, sR);
                var (bpL, bpR) = hpf.Process(lpL, lpR);
                filtL[i] = bpL;
                filtR[i] = bpR;
            }
        }
        else
        {
            return 0;
        }

        // Resample to 48 kHz stereo shorts with subtle bass boost (1.8x) for tactile feel
        int outFrames = 0;
        int maxOut = out48kStereo.Length / 2;
        while (resamplePos < numFrames && outFrames < maxOut)
        {
            int idx = (int)resamplePos;
            float vL = Math.Clamp(filtL[idx] * 1.85f, -1f, 1f);
            float vR = Math.Clamp(filtR[idx] * 1.85f, -1f, 1f);
            out48kStereo[outFrames * 2] = (short)(vL * 32767f);
            out48kStereo[outFrames * 2 + 1] = (short)(vR * 32767f);
            outFrames++;
            resamplePos += ratio;
        }
        resamplePos -= numFrames;
        if (resamplePos < 0) resamplePos = 0;
        return outFrames;
    }

    private static string GetFriendlyName(IMMDevice dev)
    {
        IPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(0, out store) != 0 || store == null) return string.Empty;
            var key = PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out var pv) == 0 && pv.vt == 31 && pv.p1 != IntPtr.Zero)
            {
                string s = Marshal.PtrToStringUni(pv.p1) ?? string.Empty;
                Marshal.FreeCoTaskMem(pv.p1);
                return s;
            }
        }
        catch { }
        finally { if (store != null) Marshal.ReleaseComObject(store); }
        return string.Empty;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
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

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int ShareMode, int StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, Guid AudioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT { public ushort vt; public ushort r1, r2, r3; public IntPtr p1; public IntPtr p2; }

    public void Dispose() => Stop();
}
