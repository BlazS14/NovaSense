using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;
using NovaSense.Core.Protocol;

namespace NovaSense.Core.UsbIp;

/// <summary>
/// Localhost USB/IP v1.1.1 server presenting a byte-exact High-Speed Sony DualSense (054C:0CE6)
/// or DualSense Edge (054C:0DF2) composite device (UAC1 4ch speaker/haptics + 2ch mic + HID)
/// to the installed usbip-win2 kernel VHCI driver.
/// </summary>
public sealed class UsbIpServer : IDisposable
{
    public const string UsbipExePath = @"C:\Program Files\USBip\usbip.exe";
    private const ushort UsbipVersion = 0x0111;
    private const ushort OpReqImport = 0x8003;
    private const ushort OpRepImport = 0x0003;
    private const uint CmdSubmit = 1;
    private const uint CmdUnlink = 2;
    private const uint RetSubmit = 3;
    private const uint RetUnlink = 4;
    private const int ErrStall = -32;
    private const int ErrConnReset = -104;

    private readonly int _port;
    private readonly ushort _pid;
    private readonly bool _realtime1000Hz;
    private readonly string _busId;
    private readonly uint _devNum;
    private readonly string? _serialNumber;
    private readonly byte[] _deviceDesc;
    private readonly byte[] _configDesc;
    private readonly byte[] _hidReportDesc;
    private readonly Dictionary<byte, byte[]> _featureCache = new();
    private readonly object _featureLock = new();
    private readonly HashSet<byte> _loggedFeatureIds = new();
    private readonly HashSet<string> _loggedUnknownRequests = new();
    private readonly Func<byte, byte[]?>? _liveFeatureProvider;
    private readonly Func<byte[], bool>? _liveFeatureSetter;
    private readonly Dictionary<int, short> _uacVolumes = new();
    private readonly Dictionary<int, byte> _uacMutes = new();
    private int _audioOutAltSetting = -1;
    private int _audioInAltSetting = -1;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private NetworkStream? _stream;
    private readonly object _sendLock = new();
    private readonly byte[] _inSubmitBuf = new byte[48 + 64];
    private readonly byte[] _retUnlinkBuf = new byte[48];
    private readonly ConcurrentQueue<(uint Seqnum, uint Length)> _pendingInUrbs = new();

    // Reusable per-connection scratch buffers (eliminates ~1,500+ heap allocations/sec on USB/IP hot path).
    private byte[] _urbOutBuf = [];
    private byte[] _urbIsoBuf = [];
    private byte[] _packedIsoBuf = [];
    private byte[] _silentIsoInBuf = [];

    private long _nextIsoOutTicks;
    private long _lastIsoInDoneTicks;
    private volatile bool _everImported;
    private readonly IsoCompletionScheduler _isoScheduler = new();

    public int AttachedPort { get; private set; }
    public bool IsClientConnected => _stream != null;
    public bool IsAudioOutActive => _audioOutAltSetting == 1;
    public bool IsAudioInActive => _audioInAltSetting == 1;
    public bool IsUacSpeakerMuted => _uacMutes.TryGetValue((2 << 8) | 0, out byte m) && m != 0;
    public float UacSpeakerGainLinear
    {
        get
        {
            if (IsUacSpeakerMuted)
                return 0f;
            if (!_uacVolumes.TryGetValue((2 << 8) | 0, out short v) || v >= 0)
                return 1f;
            if (v <= -7680)
                return 0f;
            double db = v / 256.0;
            return Math.Clamp((float)Math.Pow(10.0, db / 20.0), 0f, 1f);
        }
    }
    public bool IsUacMicMuted => _uacMutes.TryGetValue((5 << 8) | 0, out byte m) && m != 0;
    public int UacMicVolumePercent
    {
        get
        {
            if (!_uacVolumes.TryGetValue((5 << 8) | 0, out short v))
                return 100;
            // UAC1 Feature Unit 5 range: -7680 (-30 dB) .. 0 (0 dB)
            return (int)Math.Round(Math.Clamp((v + 7680.0) / 7680.0, 0.0, 1.0) * 100.0);
        }
    }
    public delegate void MicAudioInFillCallback(Span<byte> destinationStereo16);
    public MicAudioInFillCallback? MicAudioInProvider { get; set; }

    public event Action<byte[]>? GameOutputReportReceived;
    public event Action<byte[]>? IsoAudioOutReceived;
    public event Action<byte[], int>? IsoAudioOutSegmentReceived;
    public event Action<int>? AttachedPortResolved;
    public event Action<IReadOnlyList<int>>? ConflictingExternalPortsDetected;
    public event Action<bool>? AudioOutActiveChanged;
    public event Action<bool>? AudioInActiveChanged;
    public event Action? UacMicControlChanged;

    public UsbIpServer(
        int tcpPort,
        ushort pid,
        bool realtime1000Hz,
        IReadOnlyDictionary<byte, byte[]>? cachedFeatures = null,
        int slotIndex = 0,
        string? serialNumber = null,
        ulong bluetoothMac = 0,
        Func<byte, byte[]?>? liveFeatureProvider = null,
        Func<byte[], bool>? liveFeatureSetter = null)
    {
        _port = tcpPort;
        _pid = pid;
        _realtime1000Hz = realtime1000Hz;
        _devNum = (uint)(slotIndex + 1);
        _busId = $"1-{_devNum}";
        _serialNumber = string.IsNullOrWhiteSpace(serialNumber) ? null : serialNumber;
        _liveFeatureProvider = liveFeatureProvider;
        _liveFeatureSetter = liveFeatureSetter;
        _deviceDesc = DualSenseDescriptors.BuildDeviceDescriptor(pid, _serialNumber != null);
        _configDesc = DualSenseDescriptors.BuildConfigDescriptor(pid, realtime1000Hz);
        _hidReportDesc = DualSenseDescriptors.GetHidReportDescriptor(pid);

        // Seed safe hardware defaults (including valid 0x09 MAC report), then overlay real fetched BT feature reports.
        _featureCache[0x05] = (byte[])DualSenseDescriptors.FallbackFeature05.Clone();
        _featureCache[0x09] = DualSenseDescriptors.BuildFallbackFeature09(bluetoothMac);
        _featureCache[0x20] = pid == DualSenseDescriptors.PidDualSenseEdge
            ? (byte[])DualSenseDescriptors.FallbackFeature20Edge.Clone()
            : (byte[])DualSenseDescriptors.FallbackFeature20DualSense.Clone();
        _featureCache[0x22] = (byte[])DualSenseDescriptors.FallbackFeature22.Clone();

        if (cachedFeatures != null)
        {
            foreach (var kv in cachedFeatures)
            {
                if (kv.Value.Length > 0)
                    _featureCache[kv.Key] = (byte[])kv.Value.Clone();
            }
        }
    }

    /// <summary>
    /// Resolves a HID Feature report for USB GET_REPORT (Feature):
    /// 1) Returns cached prefetched BT feature report if present.
    /// 2) Fetches live from the Bluetooth controller on demand (e.g. DualSense Edge onboard profile reports 0x60..0x7B).
    /// 3) Falls back to a properly-sized zeroed report for any declared HID feature ID instead of STALLing the game/SDK.
    /// </summary>
    public byte[]? ResolveFeatureReport(byte reportId)
    {
        lock (_featureLock)
        {
            if (_featureCache.TryGetValue(reportId, out var cached))
                return cached;
        }

        byte[]? live = null;
        if (_liveFeatureProvider != null)
        {
            try { live = _liveFeatureProvider(reportId); } catch { }
        }

        if (live != null && live.Length > 0)
        {
            lock (_featureLock)
            {
                _featureCache[reportId] = live;
                if (_loggedFeatureIds.Add(reportId))
                    NovaLog.Info($"Served live BT Feature 0x{reportId:X2} ({live.Length}B) to USB host (PID 0x{_pid:X4}).");
            }
            return live;
        }

        bool isEdge = _pid == DualSenseDescriptors.PidDualSenseEdge;
        var zeroFallback = DualSenseDescriptors.CreateZeroFeatureReport(reportId, isEdge);
        if (zeroFallback != null)
        {
            lock (_featureLock)
            {
                _featureCache[reportId] = zeroFallback;
                if (_loggedFeatureIds.Add(reportId))
                    NovaLog.Info($"USB host queried uncached Feature 0x{reportId:X2} (PID 0x{_pid:X4}); replying with {zeroFallback.Length}B default report.");
            }
            return zeroFallback;
        }

        lock (_featureLock)
        {
            if (_loggedFeatureIds.Add(reportId))
                NovaLog.Warn($"USB host queried undeclared Feature 0x{reportId:X2} (PID 0x{_pid:X4}); returning STALL.");
        }
        return null;
    }

    public void StartListening(CancellationToken outerCt)
    {
        if (_listener != null)
            return;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(2);
        NovaLog.Info($"USB/IP server listening on 127.0.0.1:{_port} (PID 0x{_pid:X4}, 480 Mbps High-Speed)");

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token), _cts.Token);
    }

    public async Task<bool> AttachAsync(CancellationToken outerCt)
    {
        StartListening(outerCt);
        var ct = _cts?.Token ?? outerCt;

        // Clean up any stale/zombie VHCI imports left over for this exact loopback slot before attaching.
        DetachStaleLoopbackPorts(_port, _busId);

        // Warn if another virtual USB/IP DualSense is already attached on an external TCP port (can steal game focus/haptics).
        var conflicts = FindConflictingExternalDualSensePorts(3241, 8);
        if (conflicts.Count > 0)
        {
            NovaLog.Warn($"Detected another virtual DualSense already attached on USB/IP VHCI port(s) [{string.Join(", ", conflicts)}] outside NovaSense's port range. Close other virtual USB controller bridges so games bind to NovaSense.");
            try { ConflictingExternalPortsDetected?.Invoke(conflicts); } catch { }
        }

        // Run usbip.exe attach with a bounded wait so a background game holding PnP handles can never deadlock startup.
        AttachedPort = await AttachLoopbackAsync(_port, _busId, ct);
        if (AttachedPort <= 0 && (_everImported || IsClientConnected))
        {
            var discovered = FindLoopbackPorts(_port, _busId);
            if (discovered.Count > 0)
                AttachedPort = discovered[^1];
        }

        if (AttachedPort > 0)
        {
            NovaLog.Info($"usbip-win2 attached virtual DualSense on VHCI port {AttachedPort}.");
            try { AttachedPortResolved?.Invoke(AttachedPort); } catch { }
            return true;
        }

        if (_everImported || IsClientConnected)
        {
            NovaLog.Info("usbip-win2 virtual DualSense stream active (port pending PnP completion).");
            return true;
        }

        NovaLog.Warn("usbip-win2 attach did not report a port number.");
        return false;
    }

    public Task<bool> StartAndAttachAsync(CancellationToken outerCt) => AttachAsync(outerCt);

    public void PushInputReport(ReadOnlySpan<byte> usbReport64)
    {
        var stream = _stream;
        if (stream == null || usbReport64.Length < 64)
            return;

        if (!_pendingInUrbs.TryDequeue(out var urb))
            return;

        int sendLen = (int)Math.Min(urb.Length, 64);
        int total = 48 + sendLen;
        lock (_sendLock)
        {
            var s = _stream;
            if (s == null) return;
            Array.Clear(_inSubmitBuf, 0, 48);
            BinaryPrimitives.WriteUInt32BigEndian(_inSubmitBuf.AsSpan(0, 4), RetSubmit);
            BinaryPrimitives.WriteUInt32BigEndian(_inSubmitBuf.AsSpan(4, 4), urb.Seqnum);
            BinaryPrimitives.WriteInt32BigEndian(_inSubmitBuf.AsSpan(24, 4), sendLen);
            usbReport64[..sendLen].CopyTo(_inSubmitBuf.AsSpan(48, sendLen));
            try
            {
                s.Write(_inSubmitBuf, 0, total);
            }
            catch
            {
                // Client disconnected
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                NovaLog.Info($"USB/IP client connected from {client.Client.RemoteEndPoint}");
                await HandleClientAsync(client, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                NovaLog.Error($"USB/IP accept loop error: {ex.Message}");
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            _stream = stream;
            try
            {
                // Phase 1: OP_REQ_IMPORT (8B header + 32B busid)
                var header = new byte[8];
                if (!await ReadExactAsync(stream, header, ct))
                    return;

                ushort code = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2));
                if (code != OpReqImport)
                {
                    NovaLog.Warn($"Unexpected USB/IP op code: 0x{code:X4}");
                    return;
                }

                var busidBuf = new byte[32];
                if (!await ReadExactAsync(stream, busidBuf, ct))
                    return;

                SendOpRepImport(stream);
                _everImported = true;
                NovaLog.Info($"OP_REQ_IMPORT '{_busId}' accepted; entering URB streaming phase.");

                // Phase 2: URB loop
                var urbHdr = new byte[48];
                while (!ct.IsCancellationRequested)
                {
                    if (!await ReadExactAsync(stream, urbHdr, ct))
                        break;

                    uint command = BinaryPrimitives.ReadUInt32BigEndian(urbHdr.AsSpan(0, 4));
                    uint seqnum = BinaryPrimitives.ReadUInt32BigEndian(urbHdr.AsSpan(4, 4));
                    uint direction = BinaryPrimitives.ReadUInt32BigEndian(urbHdr.AsSpan(12, 4));
                    uint ep = BinaryPrimitives.ReadUInt32BigEndian(urbHdr.AsSpan(16, 4));

                    if (command == CmdUnlink)
                    {
                        uint unlinkSeq = BinaryPrimitives.ReadUInt32BigEndian(urbHdr.AsSpan(20, 4));
                        _isoScheduler.Cancel(unlinkSeq);
                        SendRetUnlink(seqnum, -104); // ECONNRESET
                        continue;
                    }

                    if (command != CmdSubmit)
                        continue;

                    uint transferLen = BinaryPrimitives.ReadUInt32BigEndian(urbHdr.AsSpan(24, 4));
                    int numIsoPackets = BinaryPrimitives.ReadInt32BigEndian(urbHdr.AsSpan(32, 4));

                    int outPayloadLen = 0;
                    if (direction == 0 && transferLen > 0)
                    {
                        outPayloadLen = (int)transferLen;
                        if (_urbOutBuf.Length < outPayloadLen)
                            _urbOutBuf = new byte[outPayloadLen];
                        if (!await ReadExactAsync(stream, _urbOutBuf, outPayloadLen, ct))
                            break;
                    }

                    int isoDescLen = 0;
                    if (numIsoPackets > 0)
                    {
                        isoDescLen = numIsoPackets * 16;
                        if (_urbIsoBuf.Length < isoDescLen)
                            _urbIsoBuf = new byte[isoDescLen];
                        if (!await ReadExactAsync(stream, _urbIsoBuf, isoDescLen, ct))
                            break;
                    }

                    if (ep == 0)
                    {
                        byte[]? ep0Payload = outPayloadLen > 0 ? _urbOutBuf[..outPayloadLen] : null;
                        HandleEp0Control(seqnum, direction, urbHdr.AsSpan(40, 8), ep0Payload, transferLen);
                    }
                    else if (ep == 4 && direction == 1)
                    {
                        // Interrupt IN (HID input reports 0x01)
                        _pendingInUrbs.Enqueue((seqnum, transferLen));
                    }
                    else if (ep == 3 && direction == 0)
                    {
                        // Interrupt OUT (HID output reports 0x02)
                        if (outPayloadLen > 0 && GameOutputReportReceived != null)
                        {
                            try { GameOutputReportReceived.Invoke(_urbOutBuf[..outPayloadLen]); } catch { }
                        }
                        SendRetSubmit(seqnum, 0, (int)transferLen, payload: ReadOnlySpan<byte>.Empty, isoDescs: ReadOnlySpan<byte>.Empty);
                    }
                    else if (ep == 1 && direction == 0 && isoDescLen > 0)
                    {
                        // Isochronous OUT (4ch 48 kHz speaker + haptics)
                        if (outPayloadLen > 0 && (IsoAudioOutSegmentReceived != null || IsoAudioOutReceived != null))
                        {
                            int packedLen = ExtractIsoOutPayloadInto(
                                _urbOutBuf.AsSpan(0, outPayloadLen),
                                _urbIsoBuf.AsSpan(0, isoDescLen),
                                ref _packedIsoBuf);
                            if (packedLen > 0)
                            {
                                if (IsoAudioOutSegmentReceived != null)
                                    try { IsoAudioOutSegmentReceived.Invoke(_packedIsoBuf, packedLen); } catch { }
                                if (IsoAudioOutReceived != null)
                                    try { IsoAudioOutReceived.Invoke(_packedIsoBuf[..packedLen]); } catch { }
                            }
                        }
                        CompleteIsoOut(seqnum, (int)transferLen, _urbIsoBuf.AsSpan(0, isoDescLen), ct);
                    }
                    else if (ep == 2 && direction == 1 && isoDescLen > 0)
                    {
                        // Isochronous IN (2ch 48 kHz microphone — silence fallback)
                        CompleteIsoIn(seqnum, (int)transferLen, _urbIsoBuf.AsSpan(0, isoDescLen), ct);
                    }
                    else
                    {
                        string key = $"ep:{ep}:dir:{direction}:iso:{numIsoPackets}";
                        if (_loggedUnknownRequests.Add(key))
                            NovaLog.Warn($"[USB] Unhandled URB endpoint ep={ep} dir={direction} len={transferLen} iso={numIsoPackets}; returning STALL.");
                        SendRetSubmit(seqnum, ErrStall, 0, payload: ReadOnlySpan<byte>.Empty, isoDescs: ReadOnlySpan<byte>.Empty);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is OperationCanceledException)
            {
                // Normal disconnect
            }
            finally
            {
                _stream = null;
                while (_pendingInUrbs.TryDequeue(out _)) { }
                NovaLog.Info("USB/IP client disconnected.");
            }
        }
    }

    private void HandleEp0Control(uint seqnum, uint direction, ReadOnlySpan<byte> setup, byte[]? outPayload, uint transferLen)
    {
        byte bmRequestType = setup[0];
        byte bRequest = setup[1];
        ushort wValue = BinaryPrimitives.ReadUInt16LittleEndian(setup.Slice(2, 2));
        ushort wIndex = BinaryPrimitives.ReadUInt16LittleEndian(setup.Slice(4, 2));
        ushort wLength = BinaryPrimitives.ReadUInt16LittleEndian(setup.Slice(6, 2));

        // Standard GET_DESCRIPTOR (device)
        if (bmRequestType == 0x80 && bRequest == 0x06)
        {
            byte descType = (byte)(wValue >> 8);
            byte descIndex = (byte)(wValue & 0xFF);
            byte[]? data = descType switch
            {
                0x01 => _deviceDesc,
                0x02 => _configDesc,
                0x03 => DualSenseDescriptors.BuildStringDescriptor(descIndex, _pid, _serialNumber),
                _ => null
            };
            SendControlReply(seqnum, data, wLength);
            return;
        }

        // Standard HID Report Descriptor request (interface)
        if (bmRequestType == 0x81 && bRequest == 0x06 && (wValue >> 8) == 0x22)
        {
            SendControlReply(seqnum, _hidReportDesc, wLength);
            return;
        }

        // Standard SET/CLEAR requests (SET_CONFIGURATION, SET_INTERFACE, CLEAR_FEATURE, SET_FEATURE, SET_ADDRESS)
        if ((bmRequestType & 0x60) == 0x00 && direction == 0 && bRequest is 0x01 or 0x03 or 0x05 or 0x09 or 0x0B)
        {
            if (bRequest == 0x0B) // SET_INTERFACE: track Audio OUT (IF 1) & Audio IN (IF 2) alt-setting transitions
            {
                int iface = wIndex & 0xFF;
                int alt = wValue & 0xFF;
                if (iface == 1 && alt != _audioOutAltSetting)
                {
                    _audioOutAltSetting = alt;
                    NovaLog.Info($"[USB] Audio OUT interface (4ch Speaker+Haptics) {(alt == 1 ? "OPENED (alt=1, 48kHz active)" : $"CLOSED (alt={alt})")}.");
                    try { AudioOutActiveChanged?.Invoke(alt == 1); } catch { }
                }
                else if (iface == 2 && alt != _audioInAltSetting)
                {
                    _audioInAltSetting = alt;
                    NovaLog.Info($"[USB] Audio IN interface (2ch Mic) {(alt == 1 ? "OPENED (alt=1)" : $"CLOSED (alt={alt})")}.");
                    try { AudioInActiveChanged?.Invoke(alt == 1); } catch { }
                }
            }
            SendRetSubmit(seqnum, 0, 0, null, null);
            return;
        }

        // UAC1 Endpoint sampling frequency (0x0100)
        if ((bmRequestType is 0xA2 or 0x22) && (wValue >> 8) == 0x01)
        {
            if (direction == 1)
                SendControlReply(seqnum, [0x80, 0xBB, 0x00], wLength); // 48000 Hz LE24
            else
                SendRetSubmit(seqnum, 0, (int)transferLen, null, null);
            return;
        }

        // UAC1 Interface 0 class requests (mute, volume, unknown -> tracked per unit/channel!)
        if ((bmRequestType is 0xA1 or 0x21) && (wIndex & 0xFF) == 0)
        {
            byte selector = (byte)(wValue >> 8);
            byte channel = (byte)(wValue & 0xFF);
            byte unitId = (byte)(wIndex >> 8);
            int key = (unitId << 8) | channel;
            if (direction == 0)
            {
                if (selector == 0x01 && outPayload != null && outPayload.Length >= 1)
                {
                    byte muted = outPayload[0];
                    if (!_uacMutes.TryGetValue(key, out byte prev) || prev != muted)
                    {
                        _uacMutes[key] = muted;
                        NovaLog.Info($"[USB] UAC1 SET_CUR Mute unit={unitId} ch={channel} muted={muted}");
                        if (unitId == 5)
                            try { UacMicControlChanged?.Invoke(); } catch { }
                    }
                }
                else if (selector == 0x02 && outPayload != null && outPayload.Length >= 2)
                {
                    short vol = BinaryPrimitives.ReadInt16LittleEndian(outPayload);
                    if (!_uacVolumes.TryGetValue(key, out short prev) || prev != vol)
                    {
                        _uacVolumes[key] = vol;
                        if (Math.Abs(vol - prev) >= 512 || vol == 0 || vol <= -7680)
                            NovaLog.Info($"[USB] UAC1 SET_CUR Volume unit={unitId} ch={channel} val={vol} ({vol / 256.0:0.0} dB)");
                        if (unitId == 5)
                            try { UacMicControlChanged?.Invoke(); } catch { }
                    }
                }
                SendRetSubmit(seqnum, 0, (int)transferLen, null, null);
                return;
            }
            if (selector == 0x01) // Mute
            {
                byte muted = _uacMutes.TryGetValue(key, out byte m) ? m : (byte)0x00;
                SendControlReply(seqnum, [muted], wLength);
                return;
            }
            if (selector == 0x02) // Volume (s16)
            {
                short curVol = _uacVolumes.TryGetValue(key, out short v) ? v : (short)0;
                byte[] vol = bRequest switch
                {
                    0x81 => [(byte)(curVol & 0xFF), (byte)((curVol >> 8) & 0xFF)], // GET_CUR
                    0x82 => [0x00, 0xE2], // GET_MIN: -7680 (0xE200)
                    0x83 => [0x00, 0x00], // GET_MAX: 0
                    0x84 => [0x00, 0x01], // GET_RES: 256
                    _ => [0x00, 0x00]
                };
                SendControlReply(seqnum, vol, wLength);
                return;
            }
            SendControlReply(seqnum, new byte[wLength], wLength);
            return;
        }

        // HID Class requests on Interface 3 (GET_REPORT Feature, SET_REPORT Output/Feature, SET_IDLE)
        if (bmRequestType == 0xA1 && bRequest == 0x01 && (wValue >> 8) == 0x03)
        {
            byte reportId = (byte)(wValue & 0xFF);
            var feat = ResolveFeatureReport(reportId);
            if (feat != null)
            {
                SendControlReply(seqnum, feat, wLength);
            }
            else
            {
                SendRetSubmit(seqnum, ErrStall, 0, null, null);
            }
            return;
        }

        if (bmRequestType == 0x21)
        {
            if (bRequest == 0x09 && outPayload != null && outPayload.Length > 0)
            {
                byte reportType = (byte)(wValue >> 8);
                byte reportId = (byte)(wValue & 0xFF);
                if (reportType == 0x02)
                {
                    try { GameOutputReportReceived?.Invoke(outPayload); } catch { }
                }
                else if (reportType == 0x03)
                {
                    bool forwarded = false;
                    if (_liveFeatureSetter != null)
                    {
                        try { forwarded = _liveFeatureSetter(outPayload); } catch { }
                    }
                    lock (_featureLock)
                    {
                        _featureCache[reportId] = (byte[])outPayload.Clone();
                    }
                    string hexPreview = Convert.ToHexString(outPayload.AsSpan(0, Math.Min(outPayload.Length, 16)));
                    NovaLog.Info($"[USB] HID SET_REPORT Feature 0x{reportId:X2} ({outPayload.Length}B, btForwarded={forwarded}, head={hexPreview})");
                }
                else
                {
                    string key = $"setrep:{reportType:X2}:{reportId:X2}";
                    if (_loggedUnknownRequests.Add(key))
                        NovaLog.Warn($"[USB] Unknown HID SET_REPORT type=0x{reportType:X2} id=0x{reportId:X2} len={outPayload.Length}");
                }
            }
            SendRetSubmit(seqnum, 0, (int)transferLen, null, null);
            return;
        }

        string unkKey = $"{bmRequestType:X2}:{bRequest:X2}:{wValue:X4}:{wIndex:X4}";
        if (_loggedUnknownRequests.Add(unkKey))
            NovaLog.Warn($"[USB] Unhandled EP0 control request bmReq=0x{bmRequestType:X2} bReq=0x{bRequest:X2} wVal=0x{wValue:X4} wIdx=0x{wIndex:X4} wLen={wLength}; returning STALL.");
        SendRetSubmit(seqnum, ErrStall, 0, null, null);
    }

    private void SendControlReply(uint seqnum, byte[]? data, ushort wLength)
    {
        if (data == null || data.Length == 0)
        {
            SendRetSubmit(seqnum, ErrStall, 0, null, null);
            return;
        }
        int len = Math.Min(data.Length, wLength);
        var slice = len == data.Length ? data : data[..len];
        SendRetSubmit(seqnum, 0, len, slice, null);
    }

    /// <summary>
    /// Extracts tightly packed PCM bytes from a USB/IP ISO OUT transfer using each descriptor's
    /// exact offset and length (strips any wMaxPacketSize stride padding gaps such as 392B vs 384B).
    /// </summary>
    public static byte[] ExtractIsoOutPayload(byte[] rawPayload, byte[] isoDescs)
    {
        int packets = isoDescs.Length / 16;
        if (packets <= 0 || rawPayload.Length == 0)
            return [];

        int totalLen = 0;
        bool tightlyPacked = true;
        for (int i = 0; i < packets; i++)
        {
            int o = i * 16;
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(isoDescs.AsSpan(o, 4));
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(isoDescs.AsSpan(o + 4, 4));
            if (len <= 0 || offset < 0 || offset >= rawPayload.Length)
                continue;
            int clamped = Math.Min(len, rawPayload.Length - offset);
            if (offset != totalLen)
                tightlyPacked = false;
            totalLen += clamped;
        }

        if (totalLen <= 0)
            return [];
        if (tightlyPacked && totalLen == rawPayload.Length)
            return rawPayload;

        var packed = new byte[totalLen];
        int dst = 0;
        for (int i = 0; i < packets; i++)
        {
            int o = i * 16;
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(isoDescs.AsSpan(o, 4));
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(isoDescs.AsSpan(o + 4, 4));
            if (len <= 0 || offset < 0 || offset >= rawPayload.Length)
                continue;
            int clamped = Math.Min(len, rawPayload.Length - offset);
            Buffer.BlockCopy(rawPayload, offset, packed, dst, clamped);
            dst += clamped;
        }
        return packed;
    }

    public static int ExtractIsoOutPayloadInto(ReadOnlySpan<byte> rawPayload, ReadOnlySpan<byte> isoDescs, ref byte[] scratch)
    {
        int packets = isoDescs.Length / 16;
        if (packets <= 0 || rawPayload.Length == 0)
            return 0;

        int totalLen = 0;
        for (int i = 0; i < packets; i++)
        {
            int o = i * 16;
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(isoDescs.Slice(o, 4));
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(isoDescs.Slice(o + 4, 4));
            if (len <= 0 || offset < 0 || offset >= rawPayload.Length)
                continue;
            totalLen += Math.Min(len, rawPayload.Length - offset);
        }

        if (totalLen <= 0)
            return 0;
        if (scratch.Length < totalLen)
            scratch = new byte[totalLen];

        int dst = 0;
        for (int i = 0; i < packets; i++)
        {
            int o = i * 16;
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(isoDescs.Slice(o, 4));
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(isoDescs.Slice(o + 4, 4));
            if (len <= 0 || offset < 0 || offset >= rawPayload.Length)
                continue;
            int clamped = Math.Min(len, rawPayload.Length - offset);
            rawPayload.Slice(offset, clamped).CopyTo(scratch.AsSpan(dst, clamped));
            dst += clamped;
        }
        return totalLen;
    }

    private void CompleteIsoOut(uint seqnum, int transferLen, ReadOnlySpan<byte> isoDescs, CancellationToken ct)
    {
        int packets = isoDescs.Length / 16;
        // Pace ISO OUT completions on a real-time 1 kHz USB High-Speed frame clock (1.0 ms per ISO packet)
        // OFF the TCP read loop so EP1 never stalls EP2/EP3/EP4 and usbaudio.sys streams at exact 48.000 kHz!
        long now = Stopwatch.GetTimestamp();
        long frameTicks = (long)(Stopwatch.Frequency * (Math.Max(1, packets) * 0.001));
        long maxLagTicks = (long)(Stopwatch.Frequency * 0.060);
        long next = Interlocked.Read(ref _nextIsoOutTicks);
        if (next == 0 || (now - next) > maxLagTicks)
            next = now + frameTicks;
        else
            next += frameTicks;
        Interlocked.Exchange(ref _nextIsoOutTicks, next);

        int isoLen = isoDescs.Length;
        byte[] rentedReply = ArrayPool<byte>.Shared.Rent(isoLen);
        BuildIsoReplyDescs(isoDescs, rentedReply.AsSpan(0, isoLen), packets);

        long remaining = next - now;
        if (remaining <= 0)
        {
            try
            {
                SendRetSubmit(seqnum, 0, transferLen, payload: ReadOnlySpan<byte>.Empty, isoDescs: rentedReply.AsSpan(0, isoLen), errorCount: 0, numberOfPackets: packets);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedReply);
            }
            return;
        }

        _isoScheduler.Schedule(seqnum, next, () =>
        {
            try
            {
                if (!ct.IsCancellationRequested && _stream != null)
                    SendIsoReply(seqnum, transferLen, rentedReply, isoLen, packets, sendInPayload: false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedReply);
            }
        }, onCancel: () => ArrayPool<byte>.Shared.Return(rentedReply));
    }

    private void CompleteIsoIn(uint seqnum, int transferLen, ReadOnlySpan<byte> isoDescs, CancellationToken ct)
    {
        int packets = isoDescs.Length / 16;
        long now = Stopwatch.GetTimestamp();
        long frameTicks = (long)(Stopwatch.Frequency * (Math.Max(1, packets) * 0.001));
        long maxLagTicks = (long)(Stopwatch.Frequency * 0.060);
        long next = Interlocked.Read(ref _lastIsoInDoneTicks);
        if (next == 0 || (now - next) > maxLagTicks)
            next = now + frameTicks;
        else
            next += frameTicks;
        Interlocked.Exchange(ref _lastIsoInDoneTicks, next);

        int isoLen = isoDescs.Length;
        byte[] rentedReply = ArrayPool<byte>.Shared.Rent(isoLen);
        int totalActual = BuildIsoInReplyDescs(isoDescs, rentedReply.AsSpan(0, isoLen), packets);

        if (_silentIsoInBuf.Length < totalActual)
            _silentIsoInBuf = new byte[Math.Max(totalActual, transferLen)];

        long remaining = next - now;
        if (remaining <= 0)
        {
            try
            {
                SendIsoReply(seqnum, totalActual, rentedReply, isoLen, packets, sendInPayload: true);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedReply);
            }
            return;
        }

        _isoScheduler.Schedule(seqnum, next, () =>
        {
            try
            {
                if (!ct.IsCancellationRequested && _stream != null)
                    SendIsoReply(seqnum, totalActual, rentedReply, isoLen, packets, sendInPayload: true);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedReply);
            }
        }, onCancel: () => ArrayPool<byte>.Shared.Return(rentedReply));
    }

    private static void BuildIsoReplyDescs(ReadOnlySpan<byte> isoDescs, Span<byte> replyIso, int packets)
    {
        for (int i = 0; i < packets; i++)
        {
            int o = i * 16;
            uint pktLen = BinaryPrimitives.ReadUInt32BigEndian(isoDescs.Slice(o + 4, 4));
            isoDescs.Slice(o, 8).CopyTo(replyIso.Slice(o, 8)); // offset, length
            BinaryPrimitives.WriteUInt32BigEndian(replyIso.Slice(o + 8, 4), pktLen); // actual_length
            BinaryPrimitives.WriteUInt32BigEndian(replyIso.Slice(o + 12, 4), 0); // status = OK
        }
    }

    /// <summary>
    /// Builds ISO IN (48 kHz 2ch 16-bit Mic, EP 0x82 wMaxPacketSize=196) reply descriptors with exact
    /// 48-frame (192-byte) 1 ms packets so Windows usbaudio.sys receives exact 48,000 Hz audio with zero clock drift.
    /// Returns the total packed actual_length across all packets.
    /// </summary>
    private static int BuildIsoInReplyDescs(ReadOnlySpan<byte> isoDescs, Span<byte> replyIso, int packets)
    {
        int totalActual = 0;
        for (int i = 0; i < packets; i++)
        {
            int o = i * 16;
            uint pktLen = BinaryPrimitives.ReadUInt32BigEndian(isoDescs.Slice(o + 4, 4));
            uint pktActual = Math.Min(pktLen, 192u) & ~3u; // exact 48 stereo 16-bit samples per 1 ms frame
            isoDescs.Slice(o, 8).CopyTo(replyIso.Slice(o, 8)); // preserve offset & requested length
            BinaryPrimitives.WriteUInt32BigEndian(replyIso.Slice(o + 8, 4), pktActual);
            BinaryPrimitives.WriteUInt32BigEndian(replyIso.Slice(o + 12, 4), 0); // status = OK
            totalActual += (int)pktActual;
        }
        return totalActual;
    }

    /// <summary>
    /// Dedicated strictly-ordered high-resolution ISO completion scheduler backed by Win32
    /// CREATE_WAITABLE_TIMER_HIGH_RESOLUTION (0.0% CPU spin, immune to .NET ThreadPool starvation
    /// and Windows 11 minimized EcoQoS timer throttling), keeping Windows usbaudio.sys locked at exact 48,000 Hz.
    /// </summary>
    private sealed class IsoCompletionScheduler : IDisposable
    {
        private readonly PriorityQueue<(uint Seq, Action Run, Action? Cancel), long> _queue = new();
        private readonly HashSet<uint> _active = new();
        private readonly object _gate = new();
        private readonly AutoResetEvent _wake = new(false);
        private readonly Thread _thread;
        private volatile bool _disposed;

        public IsoCompletionScheduler()
        {
            HighResWaitableTimer.DisableWindowsPowerThrottling();
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "NovaSense.UsbIsoScheduler",
                Priority = ThreadPriority.AboveNormal
            };
            _thread.Start();
        }

        public void Schedule(uint seq, long deadlineTicks, Action run, Action? onCancel = null)
        {
            if (_disposed)
            {
                onCancel?.Invoke();
                return;
            }
            lock (_gate)
            {
                if (_disposed)
                {
                    onCancel?.Invoke();
                    return;
                }
                _queue.Enqueue((seq, run, onCancel), deadlineTicks);
                _active.Add(seq);
            }
            _wake.Set();
        }

        public bool Cancel(uint seq)
        {
            lock (_gate)
                return _active.Remove(seq);
        }

        private void Loop()
        {
            using var timer = new HighResWaitableTimer();
            double ticksToMs = 1000.0 / Stopwatch.Frequency;

            while (!_disposed)
            {
                long nextDue;
                bool hasItem;
                lock (_gate)
                    hasItem = _queue.TryPeek(out _, out nextDue);

                if (!hasItem)
                {
                    _wake.WaitOne(100);
                    continue;
                }

                long remTicks = nextDue - Stopwatch.GetTimestamp();
                if (remTicks > 0)
                {
                    double waitMs = remTicks * ticksToMs;
                    if (waitMs > 0.35)
                        timer.SleepMs(Math.Min(waitMs - 0.15, 2.0));
                    else
                        Thread.Yield();
                    continue;
                }

                (uint Seq, Action Run, Action? Cancel) item;
                bool runIt;
                lock (_gate)
                {
                    if (!_queue.TryDequeue(out item, out _))
                        continue;
                    runIt = _active.Remove(item.Seq);
                }

                try
                {
                    if (runIt) item.Run();
                    else item.Cancel?.Invoke();
                }
                catch { }
            }

            // Drain any queued buffers cleanly on shutdown
            lock (_gate)
            {
                while (_queue.TryDequeue(out var rem, out _))
                {
                    _active.Remove(rem.Seq);
                    try { rem.Cancel?.Invoke(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _wake.Set();
            try { _thread.Join(500); } catch { }
            _wake.Dispose();
        }
    }

    private void SendIsoReply(uint seqnum, int transferLen, byte[] replyIso, int isoLen, int packets, bool sendInPayload)
    {
        if (!sendInPayload)
        {
            SendRetSubmit(seqnum, 0, transferLen, payload: ReadOnlySpan<byte>.Empty, isoDescs: replyIso.AsSpan(0, isoLen), errorCount: 0, numberOfPackets: packets);
            return;
        }

        var micProvider = MicAudioInProvider;
        if (micProvider == null)
        {
            SendRetSubmit(seqnum, 0, transferLen, payload: _silentIsoInBuf.AsSpan(0, Math.Min(transferLen, _silentIsoInBuf.Length)), isoDescs: replyIso.AsSpan(0, isoLen), errorCount: 0, numberOfPackets: packets);
            return;
        }

        byte[] rentedPcm = ArrayPool<byte>.Shared.Rent(transferLen);
        try
        {
            // USB/IP ISO IN RET_SUBMIT transmits packed payload bytes matching sum(iso[i].actual_length) == transferLen.
            var pcmSpan = rentedPcm.AsSpan(0, transferLen);
            pcmSpan.Clear();
            if (transferLen >= 4)
                micProvider(pcmSpan.Slice(0, transferLen & ~3));
            SendRetSubmit(seqnum, 0, transferLen, payload: pcmSpan, isoDescs: replyIso.AsSpan(0, isoLen), errorCount: 0, numberOfPackets: packets);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedPcm);
        }
    }

    private void SendOpRepImport(NetworkStream stream)
    {
        var resp = new byte[8 + 312];
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), UsbipVersion);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), OpRepImport);
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(4, 4), 0); // ST_OK

        // usbip_usb_device (312 bytes)
        var pathBytes = System.Text.Encoding.ASCII.GetBytes($"/sys/devices/novasense/{_busId}");
        pathBytes.CopyTo(resp.AsSpan(8));
        var busidBytes = System.Text.Encoding.ASCII.GetBytes(_busId);
        busidBytes.CopyTo(resp.AsSpan(8 + 256));

        int meta = 8 + 256 + 32; // offset 296
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(meta + 0, 4), 1); // busnum
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(meta + 4, 4), _devNum); // devnum
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(meta + 8, 4), DualSenseDescriptors.UsbSpeedHigh); // High Speed (480 Mbps)!
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(meta + 12, 2), DualSenseDescriptors.VendorSony);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(meta + 14, 2), _pid);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(meta + 16, 2), 0x0100); // bcdDevice
        resp[meta + 18] = 0; // bDeviceClass
        resp[meta + 19] = 0; // bDeviceSubClass
        resp[meta + 20] = 0; // bDeviceProtocol
        resp[meta + 21] = 1; // bConfigurationValue
        resp[meta + 22] = 1; // bNumConfigurations
        resp[meta + 23] = 4; // bNumInterfaces

        stream.Write(resp);
        stream.Flush();
    }

    private void SendRetSubmit(uint seqnum, int status, int actualLength, byte[]? payload, byte[]? isoDescs, int errorCount = 0, int numberOfPackets = 0) =>
        SendRetSubmit(seqnum, status, actualLength, payload.AsSpan(), isoDescs.AsSpan(), errorCount, numberOfPackets);

    private void SendRetSubmit(uint seqnum, int status, int actualLength, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> isoDescs, int errorCount = 0, int numberOfPackets = 0)
    {
        var stream = _stream;
        if (stream == null)
            return;

        int total = 48 + payload.Length + isoDescs.Length;
        byte[] rented = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            Array.Clear(rented, 0, 48);
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(0, 4), RetSubmit);
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(4, 4), seqnum);
            BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(20, 4), status);
            BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(24, 4), actualLength);
            BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(32, 4), numberOfPackets);
            BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(36, 4), errorCount);

            int offset = 48;
            if (!payload.IsEmpty)
            {
                payload.CopyTo(rented.AsSpan(offset));
                offset += payload.Length;
            }
            if (!isoDescs.IsEmpty)
            {
                isoDescs.CopyTo(rented.AsSpan(offset));
            }

            lock (_sendLock)
            {
                try
                {
                    stream.Write(rented, 0, total);
                }
                catch
                {
                    // Client disconnected
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void SendRetUnlink(uint seqnum, int status)
    {
        var stream = _stream;
        if (stream == null)
            return;

        lock (_sendLock)
        {
            Array.Clear(_retUnlinkBuf, 0, 48);
            BinaryPrimitives.WriteUInt32BigEndian(_retUnlinkBuf.AsSpan(0, 4), RetUnlink);
            BinaryPrimitives.WriteUInt32BigEndian(_retUnlinkBuf.AsSpan(4, 4), seqnum);
            BinaryPrimitives.WriteInt32BigEndian(_retUnlinkBuf.AsSpan(20, 4), status);
            try { stream.Write(_retUnlinkBuf, 0, 48); } catch { }
        }
    }

    private static Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct) =>
        ReadExactAsync(stream, buffer, buffer.Length, ct);

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int length, CancellationToken ct)
    {
        int read = 0;
        while (read < length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read, length - read), ct);
            if (n <= 0)
                return false;
            read += n;
        }
        return true;
    }

    private static async Task<int> AttachLoopbackAsync(int tcpPort, string busId, CancellationToken ct)
    {
        if (!System.IO.File.Exists(UsbipExePath))
        {
            NovaLog.Error($"usbip.exe not found at {UsbipExePath}");
            return 0;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = UsbipExePath,
                Arguments = $"--tcp-port {tcpPort} attach -r 127.0.0.1 -b {busId} --terse --once",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return 0;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // usbip.exe attach occasionally stays open if a running game immediately grabs the new HID device mid-PnP.
                // Detach its CLI wrapper cleanly while leaving the live VHCI kernel connection running!
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                NovaLog.Info($"usbip attach CLI wait timed out after 8s; checking active VHCI port for {busId}…");
                var ports = FindLoopbackPorts(tcpPort, busId);
                return ports.Count > 0 ? ports[^1] : 0;
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            if (proc.ExitCode == 0)
            {
                var line = stdout.Trim();
                if (int.TryParse(line, out int portNum) && portNum > 0)
                    return portNum;
                var digits = new string(line.Where(char.IsDigit).ToArray());
                if (int.TryParse(digits, out int parsed) && parsed > 0)
                    return parsed;
                return 1;
            }

            NovaLog.Warn($"usbip attach exit {proc.ExitCode}: {stderr.Trim()} {stdout.Trim()}");
            return 0;
        }
        catch (Exception ex)
        {
            NovaLog.Warn($"usbip attach exception: {ex.Message}");
            return 0;
        }
    }

    public static List<int> ParseLoopbackPortNumbers(string usbipPortOutput, int tcpPort, string busId)
    {
        var result = new List<int>();
        if (string.IsNullOrWhiteSpace(usbipPortOutput))
            return result;

        string target = $"usbip://127.0.0.1:{tcpPort}/{busId}";
        int currentPort = -1;
        foreach (var rawLine in usbipPortOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Port ", StringComparison.OrdinalIgnoreCase))
            {
                currentPort = -1;
                int colon = line.IndexOf(':');
                if (colon > 5 && int.TryParse(line.Substring(5, colon - 5).Trim(), out int p) && p > 0)
                    currentPort = p;
            }
            else if (currentPort > 0 && line.Contains(target, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(currentPort);
                currentPort = -1;
            }
        }
        return result;
    }

    public static List<int> FindLoopbackPorts(int tcpPort, string busId)
    {
        if (!System.IO.File.Exists(UsbipExePath))
            return [];

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = UsbipExePath,
                Arguments = "port",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (proc == null) return [];
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return [];
            }
            string stdout = stdoutTask.GetAwaiter().GetResult();
            return ParseLoopbackPortNumbers(stdout, tcpPort, busId);
        }
        catch
        {
            return [];
        }
    }

    public static List<int> ParseConflictingExternalDualSensePorts(string usbipPortOutput, int ownedBaseTcpPort, int ownedSlotCount)
    {
        var result = new List<int>();
        if (string.IsNullOrWhiteSpace(usbipPortOutput))
            return result;

        int currentPort = -1;
        bool isDualSense = false;
        foreach (var rawLine in usbipPortOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Port ", StringComparison.OrdinalIgnoreCase))
            {
                currentPort = -1;
                isDualSense = false;
                int colon = line.IndexOf(':');
                if (colon > 5 && int.TryParse(line.Substring(5, colon - 5).Trim(), out int p) && p > 0)
                    currentPort = p;
            }
            else if (currentPort > 0 && (line.Contains("054c:0ce6", StringComparison.OrdinalIgnoreCase)
                                         || line.Contains("054c:0df2", StringComparison.OrdinalIgnoreCase)))
            {
                isDualSense = true;
            }
            else if (currentPort > 0 && isDualSense && line.Contains("usbip://", StringComparison.OrdinalIgnoreCase))
            {
                bool owned = false;
                for (int i = 0; i < ownedSlotCount; i++)
                {
                    if (line.Contains($"usbip://127.0.0.1:{ownedBaseTcpPort + i}/", StringComparison.OrdinalIgnoreCase))
                    {
                        owned = true;
                        break;
                    }
                }
                if (!owned)
                    result.Add(currentPort);
                currentPort = -1;
                isDualSense = false;
            }
        }
        return result;
    }

    public static List<int> FindConflictingExternalDualSensePorts(int ownedBaseTcpPort, int ownedSlotCount)
    {
        if (!System.IO.File.Exists(UsbipExePath))
            return [];

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = UsbipExePath,
                Arguments = "port",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (proc == null) return [];
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return [];
            }
            return ParseConflictingExternalDualSensePorts(stdoutTask.GetAwaiter().GetResult(), ownedBaseTcpPort, ownedSlotCount);
        }
        catch
        {
            return [];
        }
    }

    public static void DetachStaleLoopbackPorts(int tcpPort, string busId)
    {
        var stale = FindLoopbackPorts(tcpPort, busId);
        foreach (int p in stale)
        {
            NovaLog.Info($"Detaching stale USB/IP VHCI port {p} (127.0.0.1:{tcpPort}/{busId})…");
            DetachPort(p);
        }
    }

    public static void DetachPort(int port)
    {
        if (port <= 0 || !System.IO.File.Exists(UsbipExePath))
            return;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = UsbipExePath,
                Arguments = $"detach -p {port}",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc != null && !proc.WaitForExit(3000))
            {
                // Avoid leaking hung usbip.exe detach processes when a running game holds an open PnP handle.
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch { }
    }

    public static void DetachAllPorts()
    {
        if (!System.IO.File.Exists(UsbipExePath))
            return;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = UsbipExePath,
                Arguments = "detach --all",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc != null && !proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        // Stop TCP listener FIRST so rapid Bluetooth power-cycle/reconnect never hits WSAEADDRINUSE while DetachPort finishes!
        try { _listener?.Stop(); } catch { }
        if (AttachedPort > 0)
        {
            DetachPort(AttachedPort);
            AttachedPort = 0;
        }
        else if (_everImported)
        {
            DetachStaleLoopbackPorts(_port, _busId);
        }
        try { _acceptTask?.Wait(1000); } catch { }
        _isoScheduler.Dispose();
        _cts?.Dispose();
    }
}
