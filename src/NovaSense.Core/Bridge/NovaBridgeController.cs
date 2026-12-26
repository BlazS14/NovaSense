using System.Collections.Concurrent;
using System.Diagnostics;
using NovaSense.Core.Audio;
using NovaSense.Core.Bluetooth;
using NovaSense.Core.Config;
using NovaSense.Core.Features;
using NovaSense.Core.Hiding;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;
using NovaSense.Core.Protocol;
using NovaSense.Core.UsbIp;
using NovaSense.Core.VirtualPad;

namespace NovaSense.Core.Bridge;

public sealed record ControllerSlotSnapshot
{
    public int SlotIndex { get; init; }
    public bool IsConnected { get; init; }
    public bool IsUsbAttached { get; init; }
    public int UsbPort { get; init; }
    public string ControllerName { get; init; } = "Disconnected";
    public string MacAddress { get; init; } = "";
    public string FirmwareInfo { get; init; } = "";
    public string FirmwareDetailedInfo { get; init; } = "";
    public bool IsEdgeController { get; init; }
    public int BatteryPercent { get; init; }
    public bool IsCharging { get; init; }
    public bool IsFull { get; init; }
    public bool IsPluggedInHold { get; init; }
    public bool IsChargeFault { get; init; }
    public string EstimatedTimeRemaining { get; init; } = "";
    public bool HeadphonesPlugged { get; init; }
    public bool HeadsetMicPlugged { get; init; }
    public int PollingRateHz { get; init; }
    public double InputLatencyAvgMs { get; init; }
    public double InputLatencyMinMs { get; init; }
    public double InputLatencyMaxMs { get; init; }
    public double InputJitterMs { get; init; }
    public bool IsHapticsStreaming { get; init; }
    public bool IsSpeakerStreaming { get; init; }
    public bool IsMicUsbOpen { get; init; }
    public bool IsMicStreaming { get; init; }
    public float MicPeak { get; init; }
    public bool UsingCompact33Mode { get; init; }
    public bool IsMicMuted { get; init; }
    public int IdleSeconds { get; init; }
    public byte ActiveLightR { get; init; }
    public byte ActiveLightG { get; init; }
    public byte ActiveLightB { get; init; }
    public byte ActivePlayerLedMask { get; init; }
    public byte ActivePlayerLedBrightness { get; init; }
    public float HapticsPeakLeft { get; init; }
    public float HapticsPeakRight { get; init; }
    public float SpeakerPeakLeft { get; init; }
    public float SpeakerPeakRight { get; init; }
    public string ActiveTriggerSource { get; init; } = "Standby (Off)";
    public double GyroOutputStickX { get; init; }
    public double GyroOutputStickY { get; init; }
    public bool HasExternalWriterConflict { get; init; }
    public bool IsGyroCalibrating { get; init; }
    public bool IsStickCalibrating { get; init; }
    public bool HasGyroFactoryCalibration { get; init; }
    public bool HasGyroDeskCalibration { get; init; }
    public bool IsLoopbackHapticsActive { get; init; }
    public bool IsXInputActive { get; init; }
    public DualSenseInputState? LiveInput { get; init; }
}

public sealed record BridgeStatusSnapshot
{
    // Primary / Selected controller convenience properties
    public bool IsConnected { get; init; }
    public bool IsUsbAttached { get; init; }
    public int UsbPort { get; init; }
    public string ControllerName { get; init; } = "Disconnected";
    public string MacAddress { get; init; } = "";
    public string FirmwareInfo { get; init; } = "";
    public string FirmwareDetailedInfo { get; init; } = "";
    public bool IsEdgeController { get; init; }
    public int BatteryPercent { get; init; }
    public bool IsCharging { get; init; }
    public bool IsFull { get; init; }
    public bool IsPluggedInHold { get; init; }
    public bool IsChargeFault { get; init; }
    public string EstimatedTimeRemaining { get; init; } = "";
    public bool HeadphonesPlugged { get; init; }
    public bool HeadsetMicPlugged { get; init; }
    public int PollingRateHz { get; init; }
    public double InputLatencyAvgMs { get; init; }
    public double InputLatencyMinMs { get; init; }
    public double InputLatencyMaxMs { get; init; }
    public double InputJitterMs { get; init; }
    public bool IsHapticsStreaming { get; init; }
    public bool IsSpeakerStreaming { get; init; }
    public bool IsMicUsbOpen { get; init; }
    public bool IsMicStreaming { get; init; }
    public float MicPeak { get; init; }
    public bool UsingCompact33Mode { get; init; }
    public bool IsTouchpadMouseEnabled { get; init; }
    public bool IsGyroMouseActive { get; init; }
    public bool IsMicMuted { get; init; }
    public int IdleSeconds { get; init; }
    public string HidHideStatus { get; init; } = "Standby";
    public byte ActiveLightR { get; init; }
    public byte ActiveLightG { get; init; }
    public byte ActiveLightB { get; init; }
    public byte ActivePlayerLedMask { get; init; }
    public byte ActivePlayerLedBrightness { get; init; }
    public string StateLabel { get; init; } = "Searching for Bluetooth DualSense…";

    // Multi-controller & diagnostics telemetry
    public int ConnectedCount { get; init; }
    public int SelectedSlotIndex { get; init; }
    public int EstimatedBluetoothKbps { get; init; }
    public string AudioBandwidthLabel { get; init; } = "Standby";
    public string ActiveProfileName { get; init; } = "Default";
    public string ForegroundProcessName { get; init; } = "";
    public float HapticsPeakLeft { get; init; }
    public float HapticsPeakRight { get; init; }
    public float SpeakerPeakLeft { get; init; }
    public float SpeakerPeakRight { get; init; }
    public string ActiveTriggerSource { get; init; } = "Standby (Off)";
    public double GyroOutputStickX { get; init; }
    public double GyroOutputStickY { get; init; }
    public bool HasExternalWriterConflict { get; init; }
    public bool HasDuplicateUsbWriterConflict { get; init; }
    public bool IsGyroCalibrating { get; init; }
    public bool IsStickCalibrating { get; init; }
    public bool HasGyroFactoryCalibration { get; init; }
    public bool HasGyroDeskCalibration { get; init; }
    public bool IsLoopbackHapticsActive { get; init; }
    public bool IsXInputActive { get; init; }
    public DualSenseInputState? LiveInput { get; init; }
    public IReadOnlyList<ControllerSlotSnapshot> Slots { get; init; } = [];
}

/// <summary>
/// Multi-controller orchestrator for NovaSense v2:
/// - Automatically discovers &amp; bridges up to 5 simultaneous Bluetooth DualSense / Edge pads
/// - Assigns independent USB/IP ports (TcpPort + slot) and unique USB serial numbers per pad
/// - Smart Multi-Pad Bluetooth Bandwidth Manager (automatic 206-byte 0x33 compact HD haptics
///   and staggered phase slots when 3-5 controllers run concurrently on one BT radio)
/// - Runs Adaptive Triggers, Stick Shaping, Gyro-to-Mouse, Laptop Trackpad Mouse,
///   Couch Media Shortcuts, Idle Auto-Sleep / Quick Power-Off, Windows Mic Mute Sync,
///   Per-App Auto-Profiles, and Audio-Reactive Lightbar Studio.
/// </summary>
public sealed class NovaBridgeController : IDisposable
{
    public const int MaxSupportedSlots = 5;

    private readonly NovaSettings _settings;
    private readonly HidHideService _hidHide = new();
    private readonly ProfileManager _profiles = new();
    private readonly AudioDefaultDeviceGuard _audioGuard = new();
    private readonly WasapiLoopbackHaptics _loopbackHaptics = new();
    private readonly ConcurrentDictionary<string, ActivePadSlot> _activeByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ulong> _cloakedDuplicateUsb = new(StringComparer.OrdinalIgnoreCase);
    private readonly ActivePadSlot?[] _slots = new ActivePadSlot?[MaxSupportedSlots];
    private readonly object _slotsLock = new();
    private readonly SemaphoreSlim _deviceChangeSignal = new(0, 1);
    private readonly SemaphoreSlim _uiWakeSignal = new(0, 1);

    private DeviceChangeMonitor? _deviceMonitor;
    private CancellationTokenSource? _cts;
    private Task? _discoveryLoop;
    private Task? _uiLoop;
    private volatile int _selectedSlotIndex;
    private volatile bool _hasDuplicateUsbWriterConflict;
    private volatile bool _isUiVisible = true;
    private int _highResTimerActive;
    private string _lastHiddenTrayKey = string.Empty;

    public NovaSettings Settings => _settings;
    public BridgeStatusSnapshot CurrentStatus { get; private set; } = new();
    public bool PreserveHidHideOnDispose
    {
        get => _hidHide.PreserveCloaksOnDispose;
        set => _hidHide.PreserveCloaksOnDispose = value;
    }

    public event Action<BridgeStatusSnapshot>? StatusChanged;
    public event Action<int, DualSenseInputState>? RawInputSampled;
    public event Action<int>? LowBatteryAlert;
    public event Action<bool>? TouchpadMouseToggled;
    public event Action<bool>? GyroMouseToggled;
    public event Action<string>? NotificationRequested;

    public NovaBridgeController(NovaSettings settings)
    {
        _settings = settings;
        _loopbackHaptics.HapticsFramesCaptured += (stereo48k, frameCount) =>
        {
            var eff = _profiles.ResolveEffectiveSettings(_settings, Environment.TickCount64);
            if (!eff.EnableAudioHaptics || !eff.AudioToHapticsEnabled)
                return;
            float gain = (float)eff.AudioToHapticsGain;
            lock (_slotsLock)
            {
                for (int i = 0; i < MaxSupportedSlots; i++)
                    _slots[i]?.PushLoopbackHaptics(stereo48k, frameCount, gain);
            }
        };
    }

    public void Start()
    {
        if (_discoveryLoop != null)
            return;

        if (_settings.PreventDefaultAudioSteal)
            _audioGuard.SnapshotCurrentNonDualSenseDefaults();
        if (_settings.EnableHidHide)
            _hidHide.PreCloakPairedBluetoothDualSenses();
        _deviceMonitor = new DeviceChangeMonitor(NotifyDeviceTopologyChanged);
        _cts = new CancellationTokenSource();
        _discoveryLoop = Task.Run(() => DiscoveryLoopAsync(_cts.Token), _cts.Token);
        _uiLoop = Task.Run(() => UiBroadcastLoopAsync(_cts.Token), _cts.Token);
        NovaLog.Info($"NovaSense v2 bridge started (up to {_settings.MaxControllers} simultaneous wireless DualSense pads).");
    }

    /// <summary>
    /// Tells the bridge whether the WPF UI window is currently visible on screen.
    /// When hidden in the tray, status broadcasts slow down 12x and skip redundant UI ticks for near-zero idle CPU.
    /// </summary>
    public void SetUiVisible(bool visible)
    {
        _isUiVisible = visible;
        if (visible)
        {
            _lastHiddenTrayKey = string.Empty;
            WakeUiLoop();
        }
    }

    private void WakeUiLoop()
    {
        try
        {
            if (_uiWakeSignal.CurrentCount == 0)
                _uiWakeSignal.Release();
        }
        catch { }
    }

    private void UpdateHighResTimerState(int connectedCount)
    {
        if (connectedCount > 0)
        {
            if (Interlocked.Exchange(ref _highResTimerActive, 1) == 0)
                Win32Hid.timeBeginPeriod(1);
        }
        else
        {
            if (Interlocked.Exchange(ref _highResTimerActive, 0) == 1)
                Win32Hid.timeEndPeriod(1);
        }
    }

    public void NotifySettingsChanged()
    {
        _profiles.InvalidateCache();
        lock (_slotsLock)
        {
            foreach (var slot in _slots)
            {
                if (slot == null) continue;
                slot.MarkDirty();
                if (slot.NeedsVirtualPidReconnect(_settings.SpoofEdgeAsStandardDualSense))
                    slot.RequestReconnect("DualSense Edge PID mode changed");
            }
        }
    }

    /// <summary>
    /// Wakes the discovery/cloaking loop immediately (triggered by WM_DEVICECHANGE) so newly plugged
    /// USB-C charging cables get cloaked in milliseconds instead of waiting for the next poll tick.
    /// </summary>
    public void NotifyDeviceTopologyChanged()
    {
        try
        {
            if (_deviceChangeSignal.CurrentCount == 0)
                _deviceChangeSignal.Release();
        }
        catch { }
    }

    public void SelectSlot(int slotIndex)
    {
        if (slotIndex >= 0 && slotIndex < MaxSupportedSlots)
        {
            _selectedSlotIndex = slotIndex;
            PublishCombinedStatus();
        }
    }

    public void TriggerTestPulse(int? slotIndex = null)
    {
        var slot = GetSlotOrFirst(slotIndex ?? _selectedSlotIndex);
        slot?.TriggerTestPulse();
    }

    public void TriggerHapticsTestPulse(int? slotIndex = null)
    {
        var slot = GetSlotOrFirst(slotIndex ?? _selectedSlotIndex);
        slot?.TriggerHapticsTestPulse();
    }

    public bool CalibrateGyroOnDesk(int? slotIndex = null)
    {
        var slot = GetSlotOrFirst(slotIndex ?? _selectedSlotIndex);
        if (slot == null) return false;
        slot.StartGyroDeskCalibration();
        return true;
    }

    public bool CalibrateStickCenters(int? slotIndex = null)
    {
        var slot = GetSlotOrFirst(slotIndex ?? _selectedSlotIndex);
        if (slot == null) return false;
        slot.StartStickCenterCalibration();
        return true;
    }

    public void ResetStickCenterCalibration()
    {
        _settings.LeftStickCenterOffsetX = 0;
        _settings.LeftStickCenterOffsetY = 0;
        _settings.RightStickCenterOffsetX = 0;
        _settings.RightStickCenterOffsetY = 0;
        _settings.LeftStickCalibration.Reset();
        _settings.RightStickCalibration.Reset();
        _settings.Save();
        NotifySettingsChanged();
        NovaLog.Info("Stick center & range calibration reset to factory defaults.");
    }

    public void FlashSlotLightbar(byte r, byte g, byte b, int durationMs = 300, int? slotIndex = null)
    {
        var slot = GetSlotOrFirst(slotIndex ?? _selectedSlotIndex);
        slot?.FlashLightbar(r, g, b, durationMs);
    }

    public HashSet<string> GetActiveVirtualSerials()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_slotsLock)
        {
            for (int i = 0; i < MaxSupportedSlots; i++)
            {
                if (_slots[i] != null && !string.IsNullOrEmpty(_slots[i]!.SerialKey))
                    set.Add(_slots[i]!.SerialKey);
            }
        }
        return set;
    }

    public bool PowerOffSlot(int? slotIndex = null)
    {
        var slot = GetSlotOrFirst(slotIndex ?? _selectedSlotIndex);
        if (slot == null)
            return false;

        return slot.RequestPowerOff("Manual power-off");
    }

    public void PowerOffAll()
    {
        lock (_slotsLock)
        {
            foreach (var s in _slots)
                s?.RequestPowerOff("Power-off all");
        }
    }

    private ActivePadSlot? GetSlotOrFirst(int preferred)
    {
        lock (_slotsLock)
        {
            if (preferred >= 0 && preferred < MaxSupportedSlots && _slots[preferred] != null)
                return _slots[preferred];
            return _slots.FirstOrDefault(s => s != null);
        }
    }

    private int ConnectedSlotCount()
    {
        lock (_slotsLock)
            return ConnectedSlotCountUnlocked();
    }

    private int ConnectedSlotCountUnlocked()
    {
        int count = 0;
        for (int i = 0; i < MaxSupportedSlots; i++)
            if (_slots[i] != null) count++;
        return count;
    }

    private async Task DiscoveryLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var allCandidates = Win32Hid.EnumerateDualSenseDevices();
                int maxPads = Math.Clamp(_settings.MaxControllers, 1, MaxSupportedSlots);
                if (ConnectedSlotCount() < maxPads)
                {
                    var btCandidates = allCandidates.Where(c => c.IsBluetooth).ToList();

                    foreach (var c in btCandidates)
                    {
                        if (ct.IsCancellationRequested || ConnectedSlotCount() >= maxPads)
                            break;

                        if (_activeByPath.ContainsKey(c.DevicePath))
                            continue;

                        int freeSlot = FindFreeSlot(maxPads);
                        if (freeSlot < 0)
                            break;

                        // Cloak in HidHide BEFORE opening so other apps are blocked immediately on connect/reconnect!
                        if (_settings.EnableHidHide)
                            _hidHide.CloakDevice(c.InstanceId);

                        var bt = DualSenseBtSession.TryOpen(c);
                        if (bt == null)
                            continue;

                        var padSlot = new ActivePadSlot(this, freeSlot, bt);
                        int countNow;
                        lock (_slotsLock)
                        {
                            _slots[freeSlot] = padSlot;
                            countNow = ConnectedSlotCountUnlocked();
                        }
                        UpdateHighResTimerState(countNow);
                        _activeByPath[c.DevicePath] = padSlot;

                        // Auto-select first connected controller if current selection is empty
                        if (_slots[_selectedSlotIndex] == null)
                            _selectedSlotIndex = freeSlot;

                        WakeUiLoop();
                        _ = Task.Run(() => RunPadSlotAsync(padSlot, ct), ct);
                    }
                }

                // If the user explicitly disabled HidHide in Settings, release all cloaks immediately.
                if (!_settings.EnableHidHide && _hidHide.IsCloakingActive)
                {
                    _hidHide.UncloakAll();
                    _cloakedDuplicateUsb.Clear();
                }

                // If an active Bluetooth DualSense is ALSO plugged into a PC USB-C port to charge,
                // cloak its duplicate physical USB HID (never touching NovaSense's own virtual USB/IP
                // device or unrelated wired-only controllers!) so games don't fight over LEDs/inputs.
                SyncDuplicateChargingUsbCloaking(allCandidates);

                // Headless Win32 DeviceChangeMonitor wakes _deviceChangeSignal in <5ms on any HID plug/unplug,
                // so the periodic fallback scan only needs to run every 5 seconds (25x lower background CPU!).
                await _deviceChangeSignal.WaitAsync(5000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                NovaLog.Error($"Discovery loop error: {ex.Message}");
                await Task.Delay(1500, ct);
            }
        }
    }

    private void SyncDuplicateChargingUsbCloaking(List<Win32Hid.HidDeviceCandidate> allCandidates)
    {
        var activeMacs = new HashSet<ulong>();
        var activeVirtualSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_slotsLock)
        {
            for (int i = 0; i < MaxSupportedSlots; i++)
            {
                var s = _slots[i];
                if (s != null && s.BluetoothMac != 0)
                {
                    activeMacs.Add(s.BluetoothMac);
                    activeVirtualSerials.Add(s.SerialKey);
                }
            }
        }

        if (!_settings.EnableHidHide)
        {
            _hasDuplicateUsbWriterConflict = false;
            foreach (var id in _cloakedDuplicateUsb.Keys.ToList())
            {
                _hidHide.UncloakDevice(id);
                _cloakedDuplicateUsb.Remove(id);
            }
            return;
        }

        if (activeMacs.Count == 0)
        {
            _hasDuplicateUsbWriterConflict = false;
            return; // Keep duplicate USB-C charging cables cloaked across brief BT power-cycles while NovaSense is running!
        }

        bool anyUsbWriterConflict = false;
        foreach (var c in allCandidates)
        {
            if (c.IsBluetooth || string.IsNullOrWhiteSpace(c.InstanceId))
                continue;

            if (_cloakedDuplicateUsb.ContainsKey(c.InstanceId))
            {
                if (Win32Hid.HasExternalWriterHandle(c.DevicePath))
                    anyUsbWriterConflict = true;
                continue;
            }

            if (!Win32Hid.TryReadDualSenseIdentity(c.DevicePath, out string usbSerial, out ulong hwMac))
                continue;

            // CRITICAL: Never cloak NovaSense's own virtual USB/IP DualSense (it exposes SerialKey as USB serial)!
            if (!string.IsNullOrEmpty(usbSerial) && activeVirtualSerials.Contains(usbSerial))
                continue;

            // Only cloak a physical USB-C DualSense whose hardware MAC matches an actively bridged Bluetooth pad!
            if (hwMac != 0 && activeMacs.Contains(hwMac))
            {
                if (_hidHide.CloakDevice(c.InstanceId, $"duplicate USB-C charging cable ({BluetoothPowerOff.FormatMac(hwMac)})"))
                {
                    _cloakedDuplicateUsb[c.InstanceId] = hwMac;
                    if (Win32Hid.HasExternalWriterHandle(c.DevicePath))
                    {
                        anyUsbWriterConflict = true;
                        NovaLog.Warn($"Another running app grabbed the newly plugged USB-C charging cable ({c.InstanceId}) before HidHide cloaked it. Unplug and replug the USB-C cable once (it is now cloaked!) to stop LED flickering.");
                    }
                }
            }
        }
        _hasDuplicateUsbWriterConflict = anyUsbWriterConflict;
    }

    private int FindFreeSlot(int maxPads)
    {
        lock (_slotsLock)
        {
            for (int i = 0; i < maxPads; i++)
                if (_slots[i] == null)
                    return i;
            return -1;
        }
    }

    private async Task RunPadSlotAsync(ActivePadSlot slot, CancellationToken ct)
    {
        bool hadSessionError = false;
        try
        {
            await slot.RunAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            hadSessionError = true;
            NovaLog.Error($"[P{slot.SlotIndex + 1}] Session error: {ex.Message}");
        }
        finally
        {
            _activeByPath.TryRemove(slot.DevicePath, out _);
            int remaining;
            lock (_slotsLock)
            {
                if (_slots[slot.SlotIndex] == slot)
                    _slots[slot.SlotIndex] = null;
                remaining = ConnectedSlotCountUnlocked();
            }
            UpdateHighResTimerState(remaining);
            slot.Dispose();
            PublishCombinedStatus(forceEmit: true);
            if (hadSessionError && !ct.IsCancellationRequested)
            {
                // Brief backoff after socket/transport errors so OS releases TCP ports cleanly before re-opening.
                try { await Task.Delay(350, ct); } catch { }
            }
            NotifyDeviceTopologyChanged();
        }
    }

    private async Task UiBroadcastLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                PublishCombinedStatus(forceEmit: false);
                // 8 Hz (120 ms) while window is open for live VU/stick graphs; 0.67 Hz (1500 ms) when minimized/hidden in tray!
                int waitMs = _isUiVisible ? 120 : 1500;
                await _uiWakeSignal.WaitAsync(waitMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    private void PublishCombinedStatus(bool forceEmit = true)
    {
        var slotSnaps = new List<ControllerSlotSnapshot>(MaxSupportedSlots);
        ActivePadSlot? primary = null;
        int totalKbps = 0;
        int connectedCount = 0;

        lock (_slotsLock)
        {
            for (int i = 0; i < MaxSupportedSlots; i++)
            {
                var s = _slots[i];
                if (s != null)
                {
                    connectedCount++;
                    var snap = s.CreateSnapshot();
                    slotSnaps.Add(snap);
                    // Estimate BT airtime: ~156 kbps HID input + 0x39 (~205 kbps) or 0x33 (~77 kbps)
                    int padKbps = 156;
                    if (snap.IsHapticsStreaming || snap.IsSpeakerStreaming)
                        padKbps += snap.UsingCompact33Mode ? 77 : 205;
                    totalKbps += padKbps;
                }
            }

            if (_selectedSlotIndex >= 0 && _selectedSlotIndex < MaxSupportedSlots && _slots[_selectedSlotIndex] != null)
                primary = _slots[_selectedSlotIndex];
            else
                primary = _slots.FirstOrDefault(s => s != null);
        }

        var primarySnap = primary?.CreateSnapshot();
        var effectiveSettings = _profiles.ResolveEffectiveSettings(_settings, Environment.TickCount64);
        int selectedIdx = primary?.SlotIndex ?? 0;

        // Dynamically manage shared WASAPI Audio-to-Haptics loopback capture
        bool wantLoopback = connectedCount > 0 && effectiveSettings.EnableAudioHaptics && effectiveSettings.AudioToHapticsEnabled;
        if (wantLoopback && !_loopbackHaptics.IsRunning)
            _loopbackHaptics.Start();
        else if (!wantLoopback && _loopbackHaptics.IsRunning)
            _loopbackHaptics.Stop();

        string bwLabel = connectedCount == 0
            ? "Standby"
            : totalKbps < 900
                ? $"Optimal ({totalKbps} kbps)"
                : totalKbps < 1550
                    ? $"Moderate ({totalKbps} kbps)"
                    : $"High Load ({totalKbps} kbps)";

        var combined = new BridgeStatusSnapshot
        {
            IsConnected = primarySnap != null,
            IsUsbAttached = primarySnap?.IsUsbAttached ?? false,
            UsbPort = primarySnap?.UsbPort ?? 0,
            ControllerName = primarySnap?.ControllerName ?? "Searching for DualSense…",
            MacAddress = primarySnap?.MacAddress ?? "",
            FirmwareInfo = primarySnap?.FirmwareInfo ?? "",
            FirmwareDetailedInfo = primarySnap?.FirmwareDetailedInfo ?? "",
            IsEdgeController = primarySnap?.IsEdgeController ?? false,
            BatteryPercent = primarySnap?.BatteryPercent ?? 0,
            IsCharging = primarySnap?.IsCharging ?? false,
            IsFull = primarySnap?.IsFull ?? false,
            IsPluggedInHold = primarySnap?.IsPluggedInHold ?? false,
            IsChargeFault = primarySnap?.IsChargeFault ?? false,
            EstimatedTimeRemaining = primarySnap?.EstimatedTimeRemaining ?? "",
            HeadphonesPlugged = primarySnap?.HeadphonesPlugged ?? false,
            HeadsetMicPlugged = primarySnap?.HeadsetMicPlugged ?? false,
            PollingRateHz = primarySnap?.PollingRateHz ?? 0,
            InputLatencyAvgMs = primarySnap?.InputLatencyAvgMs ?? 0,
            InputLatencyMinMs = primarySnap?.InputLatencyMinMs ?? 0,
            InputLatencyMaxMs = primarySnap?.InputLatencyMaxMs ?? 0,
            InputJitterMs = primarySnap?.InputJitterMs ?? 0,
            IsHapticsStreaming = primarySnap?.IsHapticsStreaming ?? false,
            IsSpeakerStreaming = primarySnap?.IsSpeakerStreaming ?? false,
            IsMicUsbOpen = primarySnap?.IsMicUsbOpen ?? false,
            IsMicStreaming = primarySnap?.IsMicStreaming ?? false,
            MicPeak = primarySnap?.MicPeak ?? 0f,
            UsingCompact33Mode = primarySnap?.UsingCompact33Mode ?? false,
            IsTouchpadMouseEnabled = effectiveSettings.TouchpadMouseEnabled,
            IsGyroMouseActive = primary?.IsGyroActive ?? false,
            IsMicMuted = primarySnap?.IsMicMuted ?? false,
            IdleSeconds = primarySnap?.IdleSeconds ?? 0,
            HidHideStatus = _hidHide.StatusText,
            ActiveLightR = primarySnap?.ActiveLightR ?? 0,
            ActiveLightG = primarySnap?.ActiveLightG ?? 128,
            ActiveLightB = primarySnap?.ActiveLightB ?? 255,
            ActivePlayerLedMask = primarySnap?.ActivePlayerLedMask ?? 0,
            ActivePlayerLedBrightness = primarySnap?.ActivePlayerLedBrightness ?? 0,
            StateLabel = primarySnap == null
                ? "Press the PS button to connect your controller over Bluetooth."
                : primarySnap.IsUsbAttached
                    ? $"Player {selectedIdx + 1} • Wired USB DualSense Active ({connectedCount} connected)"
                    : $"Player {selectedIdx + 1} • Bluetooth Connected (USB/IP pending)",
            ConnectedCount = connectedCount,
            SelectedSlotIndex = selectedIdx,
            EstimatedBluetoothKbps = totalKbps,
            AudioBandwidthLabel = bwLabel,
            ActiveProfileName = _profiles.ActiveProfileName,
            ForegroundProcessName = _profiles.CurrentForegroundProcess,
            HapticsPeakLeft = primarySnap?.HapticsPeakLeft ?? 0f,
            HapticsPeakRight = primarySnap?.HapticsPeakRight ?? 0f,
            SpeakerPeakLeft = primarySnap?.SpeakerPeakLeft ?? 0f,
            SpeakerPeakRight = primarySnap?.SpeakerPeakRight ?? 0f,
            ActiveTriggerSource = primarySnap?.ActiveTriggerSource ?? "Standby (Off)",
            GyroOutputStickX = primarySnap?.GyroOutputStickX ?? 0.0,
            GyroOutputStickY = primarySnap?.GyroOutputStickY ?? 0.0,
            HasExternalWriterConflict = slotSnaps.Any(s => s.HasExternalWriterConflict),
            HasDuplicateUsbWriterConflict = _hasDuplicateUsbWriterConflict,
            IsGyroCalibrating = primarySnap?.IsGyroCalibrating ?? false,
            IsStickCalibrating = primarySnap?.IsStickCalibrating ?? false,
            HasGyroFactoryCalibration = primarySnap?.HasGyroFactoryCalibration ?? false,
            HasGyroDeskCalibration = primarySnap?.HasGyroDeskCalibration ?? false,
            IsLoopbackHapticsActive = primarySnap?.IsLoopbackHapticsActive ?? false,
            IsXInputActive = primarySnap?.IsXInputActive ?? false,
            LiveInput = primarySnap?.LiveInput,
            Slots = slotSnaps
        };

        CurrentStatus = combined;

        // When minimized/closed to tray, skip waking the UI dispatcher if nothing tray-visible changed!
        if (!_isUiVisible && !forceEmit)
        {
            int hzBucket = combined.PollingRateHz / 25;
            string trayKey = $"{combined.IsConnected}|{combined.ConnectedCount}|{combined.SelectedSlotIndex}|{combined.BatteryPercent}|{combined.IsCharging}|{combined.IsFull}|{combined.IsPluggedInHold}|{combined.IsTouchpadMouseEnabled}|{combined.ControllerName}|{hzBucket}";
            if (string.Equals(trayKey, _lastHiddenTrayKey, StringComparison.Ordinal))
                return;
            _lastHiddenTrayKey = trayKey;
        }

        try { StatusChanged?.Invoke(combined); } catch { }
    }

    public static (bool allowHdHaptics, bool allowSpeaker, bool preferCompact33) ResolveAudioMode(
        MultiPadAudioPolicy policy,
        int slotIndex,
        int connectedCount)
    {
        return policy switch
        {
            MultiPadAudioPolicy.ClassicRumbleOnly => (false, false, false),
            MultiPadAudioPolicy.FullHdAllPads => (true, true, false),
            MultiPadAudioPolicy.HdFirstTwoClassicRest => slotIndex < 2 ? (true, true, false) : (false, false, false),
            // AutoSmartBandwidth: full 0x39 for 1-2 pads; compact 206B 0x33 haptics for 3-5 pads (cuts BT load by 62%!)
            _ => connectedCount >= 3 ? (true, slotIndex == 0, true) : (true, true, false)
        };
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _discoveryLoop?.Wait(2000); } catch { }
        try { _uiLoop?.Wait(1000); } catch { }
        lock (_slotsLock)
        {
            for (int i = 0; i < MaxSupportedSlots; i++)
            {
                _slots[i]?.Dispose();
                _slots[i] = null;
            }
        }
        _loopbackHaptics.Dispose();
        _deviceMonitor?.Dispose();
        _hidHide.Dispose();
        UpdateHighResTimerState(0);
        _cts?.Dispose();
        _deviceChangeSignal.Dispose();
        _uiWakeSignal.Dispose();
    }

    private sealed class ActivePadSlot : IDisposable
    {
        private readonly NovaBridgeController _owner;
        private readonly DualSenseBtSession _bt;
        private readonly LightbarEngine _lightbar = new();
        private readonly DualSenseTriggers _triggers = new();
        private readonly TouchpadMouseEngine _touchpad = new();
        private readonly GyroMouseEngine _gyro = new();
        private readonly ImuCalibration _imuCal = new();
        private readonly ShortcutsAndPowerEngine _shortcuts = new();
        private readonly HapticsAudioPipeline _audio = new();
        private readonly ViGEmXInputBridge _vigem = new();
        private bool _vigemWarnedMissing;

        private readonly object _usbPayloadLock = new();
        private readonly byte[] _lastGameUsbPayload63 = new byte[63];
        private readonly byte[] _pendingGameUsbPayload63 = new byte[63];
        private readonly byte[] _lastGameR2Block = new byte[11];
        private readonly byte[] _lastGameL2Block = new byte[11];
        private string _lastLoggedUsb02Sig = "";
        private int _loggedUsb02Changes;
        private readonly HashSet<string> _loggedNon02Outputs = new();
        private volatile bool _stateDirty = true;
        private volatile bool _usingCompact33;
        private volatile bool _isUsbAttached;
        private volatile int _usbPort;
        private volatile int _pollingHz;
        private double _latencyAvgMs;
        private double _latencyMinMs;
        private double _latencyMaxMs;
        private double _jitterMs;
        private volatile bool _isStickCalibrating;
        private long _stickCalUntilTicks;
        private long _stickCalSumLx;
        private long _stickCalSumLy;
        private long _stickCalSumRx;
        private long _stickCalSumRy;
        private int _stickCalSamples;
        private volatile byte _activeR;
        private volatile byte _activeG = 128;
        private volatile byte _activeB = 255;
        private volatile byte _activePlayerLedMask;
        private volatile byte _activePlayerLedBrightness;
        private static readonly HashSet<string> DesktopNonGameProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "novasense", "explorer", "shellexperiencehost", "searchhost", "startmenuexperiencehost",
            "applicationframehost", "systemsettings", "lockapp",
            "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc",
            "discord", "slack", "teams", "ms-teams", "telegram", "whatsapp", "spotify",
            "code", "antigravity", "cursor", "devenv", "rider64", "notepad", "notepad++",
            "windowsterminal", "powershell", "pwsh", "cmd", "taskmgr", "mmc", "regedit"
        };

        private static bool IsDesktopAppForeground(string fgProcess) =>
            string.IsNullOrEmpty(fgProcess) || DesktopNonGameProcesses.Contains(fgProcess);

        private int _lastSentPlayerLedMask = -1;
        private long _btUnlockedAtTicks;
        private long _lastPlayerLedHeartbeatTicks;
        private long _cableResyncDeadlineTicks;
        private int _lastLoggedBatByte = -1;

        private DualSenseInputState _latestState = new() { BatteryPercent = 50 };
        private int _initialBatteryPercent = -1;
        private long _initialBatteryTicks;
        private bool _lowBatteryWarned;
        private bool _loggedFirstGameReport;
        private bool _loggedFirstIsoAudio;
        private bool _loggedFirstStrongHap;
        private bool _loggedFirstLegacyRumble;
        private bool _loggedFirstMicRx;
        private bool _loggedMicDecodeFail;
        private bool _wasNovaSenseForeground;
        private bool _wasHapticsStreaming;
        private bool _wasSpeakerActive;
        private bool _wasMicCaptureActive;
        private bool _wasHeadphonesPlugged;
        private int _lastTriggerIntensityPercent = 100;
        private bool? _lastEdgeProfileLockSent;
        private byte? _gameSpeakerVolume;
        private byte? _gameAudioControl2;
        private int _diagUrbCount;
        private int _diagTx39Count;
        private int _diagTx31Count;
        private float _diagMaxHapL;
        private float _diagMaxHapR;
        private float _diagMaxSpkL;
        private float _diagMaxSpkR;
        private int _diagMaxByte;
        private long _diagWindowStartTicks;
        private UsbIpServer? _usbServer;
        private volatile ushort _activeVirtualPid;
        private volatile bool _isSpoofingEdge;
        private CancellationTokenSource? _reconnectCts;

        public int SlotIndex { get; }
        public string DevicePath => _bt.DevicePath;
        public ulong BluetoothMac => _bt.BluetoothMac;
        public string SerialKey => _bt.SerialKey;
        public bool IsGyroActive => _gyro.IsCurrentlyActive;

        public bool NeedsVirtualPidReconnect(bool spoofEdge) =>
            _bt.IsEdge &&
            _activeVirtualPid != 0 &&
            _activeVirtualPid != (spoofEdge ? DualSenseDescriptors.PidDualSense : _bt.ProductId);

        public void RequestReconnect(string reason)
        {
            NovaLog.Info($"[P{SlotIndex + 1}] Re-attaching virtual USB controller ({reason})…");
            try { _reconnectCts?.Cancel(); } catch { }
        }

        public ActivePadSlot(NovaBridgeController owner, int slotIndex, DualSenseBtSession bt)
        {
            _owner = owner;
            SlotIndex = slotIndex;
            _bt = bt;

            if (_bt.CachedFeatures.TryGetValue(0x05, out var feat05) && _imuCal.LoadFromFeature05(feat05))
                NovaLog.Info($"[P{SlotIndex + 1}] Loaded Sony factory 0x05 IMU gyro calibration.");

            _imuCal.DeskCalibrationCompleted += () =>
            {
                _lightbar.TriggerFlash(52, 211, 153, 350);
                _stateDirty = true;
                NovaLog.Info($"[P{SlotIndex + 1}] Gyro desk zeroing complete.");
                _owner.NotificationRequested?.Invoke($"Player {SlotIndex + 1} gyro drift calibrated!");
            };

            _vigem.RumbleReceived += (large, small) => _audio.SetLegacyRumble(large, small);

            _touchpad.EnabledToggledByChord += enabled =>
            {
                _lightbar.TriggerFlash(enabled ? (byte)0 : (byte)255, enabled ? (byte)230 : (byte)65, enabled ? (byte)120 : (byte)65, 420);
                _stateDirty = true;
                _owner._settings.Save();
                _owner.TouchpadMouseToggled?.Invoke(enabled);
            };

            _shortcuts.PowerOffRequested += reason =>
            {
                RequestPowerOff(reason);
            };

            _shortcuts.MicMuteChanged += muted =>
            {
                _stateDirty = true;
                _owner.NotificationRequested?.Invoke(muted ? "Windows microphone muted." : "Windows microphone unmuted.");
            };

            _shortcuts.ShortcutTriggered += label =>
            {
                NovaLog.Info($"[P{SlotIndex + 1}] Shortcut: {label}");
                if (label.Contains("Alt+F4", StringComparison.OrdinalIgnoreCase))
                    _lightbar.TriggerFlash(255, 20, 20, 350);
                else if (label.Contains("Alt+Tab", StringComparison.OrdinalIgnoreCase) || label.Contains("Desktop", StringComparison.OrdinalIgnoreCase))
                    _lightbar.TriggerFlash(0, 200, 255, 250);
                _stateDirty = true;
            };

            _shortcuts.ToggleGyroMouseRequested += () =>
            {
                bool next = !_owner._settings.GyroMouseEnabled;
                _owner._settings.GyroMouseEnabled = next;
                _owner._settings.Save();
                _lightbar.TriggerFlash(next ? (byte)0 : (byte)255, next ? (byte)220 : (byte)110, next ? (byte)255 : (byte)0, 380);
                _stateDirty = true;
                _owner.GyroMouseToggled?.Invoke(next);
            };

            _shortcuts.ToggleTouchpadMouseRequested += () =>
            {
                bool next = !_owner._settings.TouchpadMouseEnabled;
                _owner._settings.TouchpadMouseEnabled = next;
                _owner._settings.Save();
                _lightbar.TriggerFlash(next ? (byte)0 : (byte)255, next ? (byte)230 : (byte)65, next ? (byte)120 : (byte)65, 380);
                _stateDirty = true;
                _owner.TouchpadMouseToggled?.Invoke(next);
            };
        }

        public void MarkDirty() => _stateDirty = true;

        public void FlashLightbar(byte r, byte g, byte b, int durationMs = 300)
        {
            _lightbar.TriggerFlash(r, g, b, durationMs);
            _stateDirty = true;
        }

        public void TriggerTestPulse()
        {
            _triggers.TriggerTestPulse(5000);
            _stateDirty = true;
        }

        public void TriggerHapticsTestPulse()
        {
            _audio.TriggerTestPulse(480);
            _stateDirty = true;
        }

        public void StartGyroDeskCalibration()
        {
            _imuCal.StartDeskZeroing(1000);
            _lightbar.TriggerFlash(0, 210, 255, 1000);
            _stateDirty = true;
            NovaLog.Info($"[P{SlotIndex + 1}] Calibrating gyro drift (keep controller still on desk for 1 second)…");
        }

        public void StartStickCenterCalibration()
        {
            _stickCalSumLx = 0;
            _stickCalSumLy = 0;
            _stickCalSumRx = 0;
            _stickCalSumRy = 0;
            _stickCalSamples = 0;
            _stickCalUntilTicks = Environment.TickCount64 + 500;
            _isStickCalibrating = true;
            _lightbar.TriggerFlash(0, 210, 255, 500);
            _stateDirty = true;
            NovaLog.Info($"[P{SlotIndex + 1}] Calibrating stick centers (leave both sticks untouched for 0.5 seconds)…");
        }

        public void PushLoopbackHaptics(short[] stereo48k, int frameCount, float gain)
        {
            _audio.PushLoopbackHapticsStereo(stereo48k, frameCount, gain);
        }

        public bool RequestPowerOff(string reason)
        {
            NovaLog.Info($"[P{SlotIndex + 1}] Powering off controller ({reason})…");
            if (_bt.BluetoothMac != 0)
            {
                bool ok = BluetoothPowerOff.DisconnectBluetoothDevice(_bt.BluetoothMac);
                if (ok)
                    _owner.NotificationRequested?.Invoke($"Player {SlotIndex + 1} powered off ({reason}).");
                return ok;
            }
            NovaLog.Warn($"[P{SlotIndex + 1}] Cannot power off: Bluetooth MAC unavailable.");
            return false;
        }

        public async Task RunAsync(CancellationToken ct)
        {
            NovaLog.Info($"[P{SlotIndex + 1}] Opened Bluetooth {(_bt.IsEdge ? "DualSense Edge" : "DualSense")} MAC={_bt.MacFormatted}{(_bt.FirmwareDisplayLabel.Length > 0 ? " " + _bt.FirmwareDisplayLabel : "")} (in={_bt.InputLength}B, out={_bt.OutputLength}B, exclusiveWrite={!_bt.HasExternalWriterConflict})");

            if (_owner._settings.EnableHidHide)
                _owner._hidHide.CloakDevice(_bt.InstanceId);

            if (_bt.HasExternalWriterConflict)
            {
                NovaLog.Warn($"[P{SlotIndex + 1}] Another running app already holds a direct write handle to the raw Bluetooth DualSense (opened before HidHide cloaked it). Power-cycle the pad once (Power Off Pad -> press PS) to cleanly drop the stale handle without restarting your game!");
                _owner.NotificationRequested?.Invoke($"Player {SlotIndex + 1}: Another app holds the raw Bluetooth controller handle. Power-cycle the pad (Power Off Pad → press PS) to prevent glitches.");
            }

            int tcpPort = _owner._settings.TcpPort + SlotIndex;
            bool spoofEdge = _bt.IsEdge && _owner._settings.SpoofEdgeAsStandardDualSense;
            ushort virtualPid = spoofEdge ? DualSenseDescriptors.PidDualSense : _bt.ProductId;
            _activeVirtualPid = virtualPid;
            _isSpoofingEdge = spoofEdge;

            var featuresForUsb = new Dictionary<byte, byte[]>(_bt.CachedFeatures);
            if (spoofEdge)
            {
                // Use authentic standard DualSense 0x20 hardware info when spoofing Edge as 0x0CE6
                // while keeping real 0x05 IMU factory calibration and 0x09 Bluetooth MAC!
                featuresForUsb.Remove(0x20);
                NovaLog.Info($"[P{SlotIndex + 1}] Presenting DualSense Edge as Standard DualSense (PID 0x0CE6 spoof active).");
            }

            _usbServer = new UsbIpServer(
                tcpPort,
                virtualPid,
                _owner._settings.Realtime1000Hz,
                featuresForUsb,
                SlotIndex,
                _bt.SerialKey,
                bluetoothMac: _bt.BluetoothMac,
                liveFeatureProvider: id => (spoofEdge && id == 0x20) ? null : _bt.TryGetFeatureReport(id),
                liveFeatureSetter: rawFeat => _bt.TrySetFeatureReport(rawFeat));
            _usbServer.GameOutputReportReceived += raw =>
            {
                if (raw.Length < 33 || raw[0] != 0x02)
                {
                    if (raw.Length > 0)
                    {
                        string sig = $"{raw[0]:X2}:{raw.Length}";
                        if (_loggedNon02Outputs.Add(sig))
                            NovaLog.Warn($"[P{SlotIndex + 1}] Received non-standard USB HID Output report id=0x{raw[0]:X2} len={raw.Length} head={Convert.ToHexString(raw.AsSpan(0, Math.Min(raw.Length, 16)))}");
                    }
                    return;
                }

                {
                    int copyBytes = Math.Min(raw.Length - 1, 63);
                    bool logFirst = false;
                    bool stateChanged = false;
                    string? traceLine = null;
                    byte f0, f1;
                    lock (_usbPayloadLock)
                    {
                        var incoming = raw.AsSpan(1, copyBytes);
                        // Diff ONLY valid-flagged USB 0x02 fields so 0x00 no-op packets NEVER mark triggers/audio dirty,
                        // and merge pending valid-flagged fields into _pendingGameUsbPayload63 so rapid back-to-back
                        // packets (e.g. A0:14:02 audio setup followed 0.1ms later by 00:14:02) are NEVER overwritten!
                        bool r2Valid = copyBytes >= 21 && (incoming[0] & 0x04) != 0 && incoming[10] != 0x00;
                        bool l2Valid = copyBytes >= 32 && (incoming[0] & 0x08) != 0 && incoming[21] != 0x00;
                        bool triggersChanged =
                            (r2Valid && !incoming.Slice(10, 11).SequenceEqual(_lastGameR2Block)) ||
                            (l2Valid && !incoming.Slice(21, 11).SequenceEqual(_lastGameL2Block));
                        if (r2Valid) incoming.Slice(10, 11).CopyTo(_lastGameR2Block);
                        if (l2Valid) incoming.Slice(21, 11).CopyTo(_lastGameL2Block);

                        bool lightsChanged = copyBytes >= 47 && (
                            ((incoming[1] & 0x04) != 0 && !incoming.Slice(44, 3).SequenceEqual(_lastGameUsbPayload63.AsSpan(44, 3))) ||
                            ((incoming[1] & 0x10) != 0 && incoming[43] != _lastGameUsbPayload63[43]) ||
                            ((incoming[38] & 0x01) != 0 && incoming[42] != _lastGameUsbPayload63[42]));
                        bool rumblePresent = (incoming[0] & 0x03) != 0 || (copyBytes >= 39 && (incoming[38] & 0x04) != 0);
                        bool rumbleChanged = rumblePresent && (
                            (incoming[0] & 0x03) != (_lastGameUsbPayload63[0] & 0x03)
                            || incoming[2] != _lastGameUsbPayload63[2]
                            || incoming[3] != _lastGameUsbPayload63[3]
                            || (copyBytes >= 39 && (incoming[38] & 0x04) != (_lastGameUsbPayload63[38] & 0x04)));
                        bool muteChanged = (incoming[1] & 0x01) != 0 && incoming[8] != _lastGameUsbPayload63[8];
                        bool audioCtlChanged =
                            ((incoming[0] & 0xB0) != 0 && !incoming.Slice(4, 4).SequenceEqual(_lastGameUsbPayload63.AsSpan(4, 4))) ||
                            (copyBytes >= 38 && (incoming[1] & 0xE2) != 0 && (
                                incoming[9] != _lastGameUsbPayload63[9] ||
                                incoming[36] != _lastGameUsbPayload63[36] ||
                                incoming[37] != _lastGameUsbPayload63[37] ||
                                (incoming[1] & 0x20) != (_lastGameUsbPayload63[1] & 0x20)));
                        bool edgeExtChanged = copyBytes > 47 && !incoming.Slice(47, copyBytes - 47).SequenceEqual(_lastGameUsbPayload63.AsSpan(47, copyBytes - 47));

                        stateChanged = triggersChanged || lightsChanged || muteChanged || audioCtlChanged || edgeExtChanged || (rumbleChanged && !_audio.IsAudioActive);

                        // Merge valid-flagged fields into _pendingGameUsbPayload63 so no sub-millisecond packet is lost!
                        if (rumblePresent)
                        {
                            _pendingGameUsbPayload63[0] = (byte)((_pendingGameUsbPayload63[0] & ~0x03) | (incoming[0] & 0x03));
                            _pendingGameUsbPayload63[2] = incoming[2];
                            _pendingGameUsbPayload63[3] = incoming[3];
                            if (copyBytes >= 39)
                                _pendingGameUsbPayload63[38] = (byte)((_pendingGameUsbPayload63[38] & ~0x04) | (incoming[38] & 0x04));
                        }
                        if ((incoming[0] & 0xB0) != 0)
                        {
                            _pendingGameUsbPayload63[0] |= (byte)(incoming[0] & 0xB0);
                            if ((incoming[0] & 0x10) != 0) _pendingGameUsbPayload63[4] = incoming[4];
                            if ((incoming[0] & 0x20) != 0)
                            {
                                _pendingGameUsbPayload63[5] = incoming[5];
                                _gameSpeakerVolume = incoming[5];
                            }
                            if ((incoming[0] & 0x80) != 0) _pendingGameUsbPayload63[7] = incoming[7];
                        }
                        if ((incoming[1] & 0x01) != 0)
                        {
                            _pendingGameUsbPayload63[1] |= 0x01;
                            _pendingGameUsbPayload63[8] = incoming[8];
                        }
                        if (copyBytes >= 38 && (incoming[1] & 0xE2) != 0)
                        {
                            _pendingGameUsbPayload63[1] |= (byte)(incoming[1] & 0xE2);
                            if ((incoming[1] & 0x02) != 0) _pendingGameUsbPayload63[9] = incoming[9];
                            if ((incoming[1] & 0x40) != 0) _pendingGameUsbPayload63[36] = incoming[36];
                            if ((incoming[1] & 0x80) != 0)
                            {
                                _pendingGameUsbPayload63[37] = incoming[37];
                                _gameAudioControl2 = (byte)(incoming[37] & ~0x08);
                            }
                        }
                        if (copyBytes > 47)
                            incoming.Slice(47, copyBytes - 47).CopyTo(_pendingGameUsbPayload63.AsSpan(47));

                        Array.Copy(raw, 1, _lastGameUsbPayload63, 0, copyBytes);
                        f0 = _lastGameUsbPayload63[0];
                        f1 = _lastGameUsbPayload63[1];
                        byte f2 = _lastGameUsbPayload63[38];
                        // Support BOTH legacy rumble (flags0 & 0x03) AND Sony DualSense Rumble Emulation v2 (flags2 & 0x04)!
                        if ((f0 & 0x03) != 0 || (f2 & 0x04) != 0)
                        {
                            byte heavy = _lastGameUsbPayload63[3];
                            byte light = _lastGameUsbPayload63[2];
                            _audio.SetLegacyRumble(heavy, light);
                            if (!_loggedFirstLegacyRumble && (heavy > 0 || light > 0))
                            {
                                _loggedFirstLegacyRumble = true;
                                NovaLog.Info($"[P{SlotIndex + 1}] Received first game USB rumble (heavy={heavy}, light={light}, flags0=0x{f0:X2}, flags2=0x{f2:X2}).");
                            }
                        }
                        if (_loggedUsb02Changes < 40)
                        {
                            string sig = $"{f0:X2}:{f1:X2}:{f2:X2}|r={_lastGameUsbPayload63[3]:X2},{_lastGameUsbPayload63[2]:X2}|a={_lastGameUsbPayload63[4]:X2},{_lastGameUsbPayload63[5]:X2},{_lastGameUsbPayload63[7]:X2},{_lastGameUsbPayload63[9]:X2},{_lastGameUsbPayload63[36]:X2},{_lastGameUsbPayload63[37]:X2}|tL={_lastGameUsbPayload63[21]:X2},{_lastGameUsbPayload63[22]:X2},{_lastGameUsbPayload63[23]:X2}|tR={_lastGameUsbPayload63[10]:X2},{_lastGameUsbPayload63[11]:X2},{_lastGameUsbPayload63[12]:X2}";
                            if (sig != _lastLoggedUsb02Sig)
                            {
                                _lastLoggedUsb02Sig = sig;
                                _loggedUsb02Changes++;
                                traceLine = $"[P{SlotIndex + 1}] USB 0x02 ({raw.Length}B) {sig}";
                            }
                        }
                        _lightbar.ObserveGameOutputReport(_lastGameUsbPayload63);
                        _triggers.ObserveGameOutputReport(_lastGameUsbPayload63, SlotIndex);
                        if (!_loggedFirstGameReport)
                        {
                            _loggedFirstGameReport = true;
                            logFirst = true;
                            stateChanged = true;
                        }
                    }
                    if (logFirst)
                        NovaLog.Info($"[P{SlotIndex + 1}] Received first game USB 0x02 output report ({raw.Length}B, flags0=0x{f0:X2}, flags1=0x{f1:X2}).");
                    if (traceLine != null)
                        NovaLog.Info(traceLine);
                    if (stateChanged)
                        _stateDirty = true;
                }
            };
            _usbServer.IsoAudioOutSegmentReceived += (buf, len) =>
            {
                if (_owner._settings.EnableAudioHaptics)
                {
                    float uacSpkGain = _usbServer?.UacSpeakerGainLinear ?? 1.0f;
                    var curSnap = Volatile.Read(ref _latestState);
                    float userSpkGain = curSnap.HeadphonesPlugged
                        ? 1.0f
                        : HapticsAudioPipeline.SpeakerVolumePercentToLinear(_owner._settings.SpeakerVolumePercent);
                    _audio.PushInterleaved4ChPcm(buf.AsSpan(0, len), speakerGainLinear: uacSpkGain * userSpkGain);
                    Interlocked.Increment(ref _diagUrbCount);
                    float hl = _audio.HapticsPeakLeft, hr = _audio.HapticsPeakRight;
                    float sl = _audio.SpeakerPeakLeft, sr = _audio.SpeakerPeakRight;
                    if (hl > _diagMaxHapL) _diagMaxHapL = hl;
                    if (hr > _diagMaxHapR) _diagMaxHapR = hr;
                    if (sl > _diagMaxSpkL) _diagMaxSpkL = sl;
                    if (sr > _diagMaxSpkR) _diagMaxSpkR = sr;

                    if (!_loggedFirstIsoAudio && _audio.IsAudioActive)
                    {
                        _loggedFirstIsoAudio = true;
                        _diagWindowStartTicks = Environment.TickCount64;
                        NovaLog.Info($"[P{SlotIndex + 1}] First USB 4ch HD haptics/speaker stream active ({len}B/URB, hapPeak={hl:0.00}/{hr:0.00}, spkPeak={sl:0.00}/{sr:0.00}).");
                    }
                    else if (!_loggedFirstStrongHap && (hl >= 0.05f || hr >= 0.05f || sl >= 0.05f || sr >= 0.05f))
                    {
                        _loggedFirstStrongHap = true;
                        NovaLog.Info($"[P{SlotIndex + 1}] Strong USB 4ch haptics/speaker detected (hapPeak={hl:0.00}/{hr:0.00}, spkPeak={sl:0.00}/{sr:0.00}).");
                    }
                }
            };

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _reconnectCts = sessionCts;

            // Start USB/IP TCP listener immediately and run usbip.exe attach asynchronously so a game
            // already running in the background can NEVER block LEDs, 5-LED bar, trackpad, gyro, or HID input!
            _usbServer.AttachedPortResolved += port =>
            {
                _usbPort = port;
                _isUsbAttached = true;
            };
            _usbServer.ConflictingExternalPortsDetected += ports =>
            {
                _owner.NotificationRequested?.Invoke($"Conflict detected: another virtual USB controller bridge is active on Port {string.Join(", ", ports)}. Close it to prevent double inputs or glitching.");
            };
            _usbServer.MicAudioInProvider = dstStereo16 =>
            {
                bool muted = (_usbServer?.IsUacMicMuted ?? false) || _shortcuts.IsMicMuted;
                _audio.ReadMicPcmStereo16(dstStereo16, muted);
            };
            _usbServer.AudioOutActiveChanged += active =>
            {
                if (!active)
                {
                    _audio.FlushPlaybackOnUsbClose();
                    _stateDirty = true;
                }
            };
            _usbServer.AudioInActiveChanged += active =>
            {
                if (!active)
                    _audio.ResetMicBuffer();
                _stateDirty = true;
                NovaLog.Info($"[P{SlotIndex + 1}] Wireless Bluetooth DualSense microphone {(active ? "activated (48 kHz Opus uplink, mask 0x7F)" : "standby (mask 0x7E)")}.");
            };
            _usbServer.UacMicControlChanged += () => _stateDirty = true;
            _usbServer.StartListening(sessionCts.Token);
            if (_owner._settings.PreventDefaultAudioSteal)
                _owner._audioGuard.SnapshotCurrentNonDualSenseDefaults();
            var attachTask = Task.Run(async () =>
            {
                try
                {
                    bool attached = await _usbServer.AttachAsync(sessionCts.Token);
                    _isUsbAttached = attached;
                    if (_usbServer.AttachedPort > 0)
                        _usbPort = _usbServer.AttachedPort;
                    if (attached && _owner._settings.PreventDefaultAudioSteal)
                        _ = _owner._audioGuard.GuardAfterAttachAsync(sessionCts.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    NovaLog.Warn($"[P{SlotIndex + 1}] Background USB/IP attach error: {ex.Message}");
                }
            }, sessionCts.Token);

            var readBuf = new byte[Math.Max(_bt.InputLength, 78)];
            var usbBuf = new byte[64];

            // Prefetch initial BT report so battery % and LEDs are accurate on the very first packet.
            for (int attempt = 0; attempt < 8 && !ct.IsCancellationRequested; attempt++)
            {
                int initRead = _bt.ReadReport(readBuf, 50);
                if (initRead < 78 || readBuf[0] != 0x31 || (readBuf[1] & 0x02) != 0 || !Crc32DualSense.VerifyInputCrc(readBuf.AsSpan(0, 78)))
                    continue;
                if (DualSenseInputState.TryParse(readBuf.AsSpan(0, initRead), out var firstState))
                {
                    Volatile.Write(ref _latestState, firstState);
                    _initialBatteryPercent = firstState.BatteryPercent;
                    _initialBatteryTicks = Environment.TickCount64;
                    break;
                }
            }

            byte btSeq = 0;
            byte blockCounter = 0;

            var startState = Volatile.Read(ref _latestState);
            var effStart = _owner._profiles.ResolveEffectiveSettings(_owner._settings, Environment.TickCount64);
            var initialLight = _lightbar.Compute(effStart, startState.BatteryPercent, startState.IsCharging, playerSlotIndex: SlotIndex);
            _activeR = initialLight.R;
            _activeG = initialLight.G;
            _activeB = initialLight.B;
            _activePlayerLedMask = initialLight.PlayerLedMask;
            _activePlayerLedBrightness = 0;
            // Re-assert player LEDs after BT 0x32 unlock settles AND after any USB-C plug/unplug enumeration!
            _lastSentPlayerLedMask = initialLight.PlayerLedMask;
            _btUnlockedAtTicks = Environment.TickCount64;
            _lastPlayerLedHeartbeatTicks = _btUnlockedAtTicks;
            _cableResyncDeadlineTicks = _btUnlockedAtTicks + 1200;
            var (initHwR, initHwG, initHwB) = LightbarEngine.CalibrateForHardwareLed(
                initialLight.R, initialLight.G, initialLight.B, initialLight.OverrideGame && effStart.LightbarColorCalibration);

            _bt.WriteReport(DualSenseBtPackets.BuildBt32LightbarUnlockReport(
                ref btSeq, initHwR, initHwG, initHwB, initialLight.PlayerLedMask));

            var initPayload = new byte[47];
            _triggers.ApplyToPayload(initPayload, effStart);
            _bt.WriteReport(DualSenseBtPackets.BuildBt31StateReport(
                initPayload, ref btSeq, false, false, false,
                initHwR, initHwG, initHwB, initialLight.PlayerLedMask,
                applyCustomLights: true, unlockLightbarSetup: true,
                muteLedMode: _shortcuts.GetDesiredMuteLedMode(effStart),
                playerLedBrightness: 0,
                updatePlayerLeds: true,
                updatePlayerLedBrightness: false,
                instantPlayerLeds: false));

            // Staggered phase offset per controller slot (0, 4, 8, 12, 16 ms) prevents multi-pad L2CAP collisions.
            int slotPhaseOffsetMs = SlotIndex * 4;
            long lastLightPushTicks = 0;

            var outputTask = Task.Factory.StartNew(() =>
            {
                HighResWaitableTimer.DisableWindowsPowerThrottling();
                Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
                using var btTimer = new HighResWaitableTimer();
                if (slotPhaseOffsetMs > 0)
                    btTimer.SleepMs(slotPhaseOffsetMs);

                Span<sbyte> haptics128 = stackalloc sbyte[128];
                Span<byte> opus1 = stackalloc byte[200];
                Span<byte> opus2 = stackalloc byte[200];
                var copy63 = new byte[63];
                var sw = Stopwatch.StartNew();
                const double twoBlockMs = 1024.0 * 1000.0 / 48000.0; // 21.333 ms
                double nextSendMs = sw.Elapsed.TotalMilliseconds;

                while (!sessionCts.Token.IsCancellationRequested)
                {
                    long now = Environment.TickCount64;
                    var eff = _owner._profiles.ResolveEffectiveSettings(_owner._settings, now);
                    int padCount = _owner.ConnectedSlotCount();
                    var (allowHd, allowSpk, preferCompact33) = ResolveAudioMode(eff.MultiPadAudioPolicy, SlotIndex, padCount);

                    var curSnapForRate = Volatile.Read(ref _latestState);
                    bool hdEnabled = eff.EnableAudioHaptics && allowHd;
                    bool vigemRumble = _vigem.IsActive && eff.EnableRumbleSynth && _audio.HasLegacyRumble;
                    bool hapticsStreaming = hdEnabled && (_audio.IsAudioActive || _audio.IsTestPulseActive || vigemRumble);
                    bool speakerAllowedByJack = curSnapForRate.HeadphonesPlugged
                        || (!eff.HeadphonesOnlyAudio && eff.SpeakerVolumePercent > 0);
                    bool speakerActive = hdEnabled && allowSpk && speakerAllowedByJack && _audio.IsSpeakerActive;
                    bool micCaptureActive = _usbServer?.IsAudioInActive ?? false;
                    bool useCompact33 = preferCompact33 && !speakerActive;
                    _usingCompact33 = useCompact33;

                    // Immediately push a 0x31 state report whenever haptics/speaker/mic/jack/trigger-intensity transitions
                    // so the DualSense voice-coil, 3.5mm headphone DAC, & mic DSP respond instantaneously!
                    bool micStopped = _wasMicCaptureActive && !micCaptureActive;
                    bool usbAudioOutClosed = !(_usbServer?.IsAudioOutActive ?? false);
                    bool speakerClosed = _wasSpeakerActive && !speakerActive && (eff.HeadphonesOnlyAudio || usbAudioOutClosed);
                    bool headphonesChanged = curSnapForRate.HeadphonesPlugged != _wasHeadphonesPlugged;
                    bool needHeadphonesPrimer = speakerActive && curSnapForRate.HeadphonesPlugged && (!_wasSpeakerActive || headphonesChanged);
                    bool triggerIntensityChanged = eff.AdaptiveTriggerIntensityPercent != _lastTriggerIntensityPercent;
                    bool edgeLockChanged = _bt.IsEdge && (_lastEdgeProfileLockSent != eff.BlockEdgeProfileSwitching);
                    bool audioStateTransition = hapticsStreaming != _wasHapticsStreaming
                        || speakerActive != _wasSpeakerActive
                        || micCaptureActive != _wasMicCaptureActive
                        || headphonesChanged;
                    if (audioStateTransition || triggerIntensityChanged || edgeLockChanged)
                    {
                        _wasHapticsStreaming = hapticsStreaming;
                        _wasSpeakerActive = speakerActive;
                        _wasMicCaptureActive = micCaptureActive;
                        _wasHeadphonesPlugged = curSnapForRate.HeadphonesPlugged;
                        _lastTriggerIntensityPercent = eff.AdaptiveTriggerIntensityPercent;
                        if (edgeLockChanged)
                            _lastEdgeProfileLockSent = eff.BlockEdgeProfileSwitching;
                        _stateDirty = true;
                    }

                    // Don't let a backgrounded game hijack your lightbar color or triggers while you're in NovaSense,
                    // Desktop, Browsers, Discord, or other desktop apps — yield automatically when focused in-game!
                    bool isDesktopForeground = IsDesktopAppForeground(_owner._profiles.CurrentForegroundProcess);
                    if (isDesktopForeground != _wasNovaSenseForeground)
                    {
                        _wasNovaSenseForeground = isDesktopForeground;
                        _stateDirty = true;
                    }

                    bool animatedLight = eff.LightbarMode is LightbarMode.Breathing or LightbarMode.Rainbow
                        or LightbarMode.AudioReactive;
                    bool chargingLedBreath = eff.PlayerLedMode == PlayerLedMode.BatteryBar && curSnapForRate.IsCharging;
                    // Keep Bluetooth airtime dedicated to 0x39 HD haptics while streaming: no 40 Hz or 450 ms no-op 0x31 spam!
                    int lightInterval = hapticsStreaming
                        ? (animatedLight ? 120 : chargingLedBreath ? 500 : 1500)
                        : (animatedLight ? 35 : chargingLedBreath ? 250 : 450);

                    if (_stateDirty || (now - lastLightPushTicks) >= lightInterval)
                    {
                        _stateDirty = false;
                        lastLightPushTicks = now;

                        byte? gameSpkVol;
                        byte? gameAudCtl2;
                        lock (_usbPayloadLock)
                        {
                            Array.Copy(_pendingGameUsbPayload63, 0, copy63, 0, 63);
                            gameSpkVol = _gameSpeakerVolume;
                            gameAudCtl2 = _gameAudioControl2;
                            // Consume one-shot valid flags once copied so idle LED heartbeats never replay stale
                            // rumble or audio-routing packets while preserving every genuine game transition!
                            _pendingGameUsbPayload63[0] = 0;
                            _pendingGameUsbPayload63[1] &= unchecked((byte)~0xE3);
                            _pendingGameUsbPayload63[38] &= unchecked((byte)~0x04);
                        }

                        // Always suppress redundant trigger writes when the 11-byte L2/R2 block is unchanged
                        // so lightbar updates / LED heartbeats NEVER re-trigger or click the adaptive trigger motors!
                        _triggers.ApplyToPayload(copy63, eff, forcePreview: isDesktopForeground, onlyIfChanged: true);
                        var snapState = Volatile.Read(ref _latestState);
                        var light = _lightbar.Compute(
                            eff, snapState.BatteryPercent, snapState.IsCharging,
                            playerSlotIndex: SlotIndex, audioEnergy: _audio.CombinedEnergy,
                            forcePreview: isDesktopForeground);

                        _activeR = light.R;
                        _activeG = light.G;
                        _activeB = light.B;
                        _activePlayerLedMask = light.PlayerLedMask;
                        _activePlayerLedBrightness = 0;

                        bool playerLedsChanged = light.PlayerLedMask != _lastSentPlayerLedMask;
                        bool cableResyncDue = _cableResyncDeadlineTicks > 0 && now >= _cableResyncDeadlineTicks;
                        bool steadyHeartbeat = (now - _lastPlayerLedHeartbeatTicks) >= 1500;
                        bool sendPlayerLeds = playerLedsChanged || cableResyncDue || steadyHeartbeat;
                        if (sendPlayerLeds)
                        {
                            _lastSentPlayerLedMask = light.PlayerLedMask;
                            _lastPlayerLedHeartbeatTicks = now;
                            if (cableResyncDue) _cableResyncDeadlineTicks = 0;
                        }

                        var (hwR, hwG, hwB) = LightbarEngine.CalibrateForHardwareLed(
                            light.R, light.G, light.B, light.OverrideGame && eff.LightbarColorCalibration);

                        if (needHeadphonesPrimer)
                        {
                            // Hardware re-arm primer before opening 3.5mm headphone DAC over Bluetooth
                            _bt.WriteReport(DualSenseBtPackets.BuildBt31HeadphonesPrimerReport(ref btSeq));
                        }

                        // Use smooth hardware fade (instant=false) when the LED count actually changes,
                        // and instant=true (bit 0x20) on unchanged steady/post-plug resyncs so already-lit LEDs never flicker!
                        // Only assert POWER_SAVE_CONTROL unlock on actual audio stream transitions (never on idle LED heartbeats!).
                        var pkt31 = DualSenseBtPackets.BuildBt31StateReport(
                            copy63, ref btSeq, hapticsStreaming, speakerActive, snapState.HeadphonesPlugged,
                            hwR, hwG, hwB, light.PlayerLedMask,
                            applyCustomLights: true,
                            muteLedMode: _shortcuts.GetDesiredMuteLedMode(eff),
                            playerLedBrightness: 0,
                            updatePlayerLeds: sendPlayerLeds,
                            updatePlayerLedBrightness: false,
                            instantPlayerLeds: !playerLedsChanged,
                            unlockAudioPower: audioStateTransition,
                            micCaptureActive: micCaptureActive,
                            micVolumePercent: _usbServer?.UacMicVolumePercent ?? 100,
                            headsetMicPlugged: snapState.HeadsetMicPlugged,
                            headphonesOnlyAudio: eff.HeadphonesOnlyAudio,
                            speakerGainAuto: eff.SpeakerGainAuto,
                            gameSpeakerVolume: gameSpkVol,
                            gameAudioControl2: gameAudCtl2,
                            speakerManualGain: eff.SpeakerManualGain,
                            speakerVolumePercent: eff.SpeakerVolumePercent,
                            closeSpeakerRoute: speakerClosed,
                            adaptiveTriggerIntensityPercent: eff.AdaptiveTriggerIntensityPercent,
                            updateTriggerMotorPower: triggerIntensityChanged,
                            updateEdgeProfileLock: edgeLockChanged,
                            blockEdgeProfileSwitching: eff.BlockEdgeProfileSwitching);
                        _bt.WriteReport(pkt31);
                        Interlocked.Increment(ref _diagTx31Count);
                    }

                    var snapForAudio = Volatile.Read(ref _latestState);
                    if (hapticsStreaming &&
                        _audio.TryDequeueTwoBlockPacket(eff.EnableRumbleSynth, haptics128, opus1, opus2, out bool hasOpus, (float)eff.HapticsGain, snapForAudio.HeadphonesPlugged))
                    {
                        for (int b = 0; b < 128; b++)
                        {
                            int av = Math.Abs((int)haptics128[b]);
                            if (av > _diagMaxByte) _diagMaxByte = av;
                        }

                        bool sendSpeaker = allowSpk && (snapForAudio.HeadphonesPlugged || (!eff.HeadphonesOnlyAudio && eff.SpeakerVolumePercent > 0)) && hasOpus;
                        // Send 142-byte 0x32 haptics-only packet whenever speaker is silent (74% LESS Bluetooth
                        // airtime than 547-byte 0x39 -> keeps Bluetooth/2.4GHz wireless mice lag-free!), and switch
                        // seamlessly to 547-byte 0x39 only when speaker/headphone audio is actually active!
                        byte[] audioPkt = sendSpeaker
                            ? DualSenseBtPackets.BuildBt39AudioReport(
                                ref btSeq, ref blockCounter, haptics128, opus1, opus2,
                                speakerActive: true, snapForAudio.HeadphonesPlugged, micCaptureActive: micCaptureActive)
                            : DualSenseBtPackets.BuildBt32HapticsOnlyReport(
                                ref btSeq, ref blockCounter, haptics128, micCaptureActive: micCaptureActive);
                        _bt.WriteReport(audioPkt);
                        Interlocked.Increment(ref _diagTx39Count);

                        if (_diagWindowStartTicks > 0 && (now - _diagWindowStartTicks) >= 10000)
                        {
                            int urbs = Interlocked.Exchange(ref _diagUrbCount, 0);
                            int tx39 = Interlocked.Exchange(ref _diagTx39Count, 0);
                            int tx31 = Interlocked.Exchange(ref _diagTx31Count, 0);
                            float mhl = _diagMaxHapL, mhr = _diagMaxHapR, msl = _diagMaxSpkL, msr = _diagMaxSpkR;
                            int maxB = _diagMaxByte;
                            _diagMaxHapL = _diagMaxHapR = _diagMaxSpkL = _diagMaxSpkR = 0;
                            _diagMaxByte = 0;
                            _diagWindowStartTicks = now;
                            if (tx39 > 0)
                                NovaLog.Info($"[P{SlotIndex + 1}] Haptics 10s stats: urbs={urbs}, tx39={tx39}, tx31={tx31}, maxHap={mhl:0.00}/{mhr:0.00}, maxByte={maxB}/127, maxSpk={msl:0.00}/{msr:0.00}");
                        }

                        nextSendMs += twoBlockMs;
                        btTimer.WaitUntil(sw, nextSendMs);
                        if (sw.Elapsed.TotalMilliseconds - nextSendMs > twoBlockMs * 2)
                            nextSendMs = sw.Elapsed.TotalMilliseconds;
                    }
                    else if (micCaptureActive)
                    {
                        // Assert bit 0 (0x67) in compact 142-byte 0x32 at 47 Hz with silent haptics
                        // so the DualSense actively streams 100 Hz 48 kHz Opus mic frames back over BT 0x31
                        // with 74% less Bluetooth TX airtime than 547-byte 0x39!
                        haptics128.Clear();
                        var keepAlivePkt = DualSenseBtPackets.BuildBt32HapticsOnlyReport(
                            ref btSeq, ref blockCounter, haptics128, micCaptureActive: true);
                        _bt.WriteReport(keepAlivePkt);

                        nextSendMs += twoBlockMs;
                        btTimer.WaitUntil(sw, nextSendMs);
                        if (sw.Elapsed.TotalMilliseconds - nextSendMs > twoBlockMs * 2)
                            nextSendMs = sw.Elapsed.TotalMilliseconds;
                    }
                    else
                    {
                        if (micStopped)
                        {
                            // Explicitly transmit one compact 0x32 teardown packet with bit 0 cleared (0x66)
                            // so the DualSense immediately stops its 100 Hz BT Opus mic uplink when Windows closes the mic.
                            haptics128.Clear();
                            var stopMicPkt = DualSenseBtPackets.BuildBt32HapticsOnlyReport(
                                ref btSeq, ref blockCounter, haptics128, micCaptureActive: false);
                            _bt.WriteReport(stopMicPkt);
                        }
                        if (!_audio.IsAudioActive || (sw.Elapsed.TotalMilliseconds - nextSendMs) > twoBlockMs * 2)
                            nextSendMs = sw.Elapsed.TotalMilliseconds;
                        btTimer.SleepMs(_audio.IsAudioActive ? 1.0 : 5.0);
                    }
                }
            }, sessionCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            // Foreground input loop
            int reportCounter = 0;
            int crcDropCounter = 0;
            long lastHzTicks = Environment.TickCount64;
            long lastCrcLogTicks = 0;
            long lastInputTimestamp = 0;
            double prevIntervalMs = 0;
            double winIntervalSumMs = 0;
            double winIntervalMinMs = double.MaxValue;
            double winIntervalMaxMs = 0;
            double winJitterSumMs = 0;
            int winIntervalCount = 0;
            double ticksToMs = 1000.0 / Stopwatch.Frequency;

            try
            {
                while (!sessionCts.Token.IsCancellationRequested)
                {
                    int n = _bt.ReadReport(readBuf, 100);
                    if (n < 0)
                    {
                        NovaLog.Info($"[P{SlotIndex + 1}] Bluetooth DualSense disconnected.");
                        break;
                    }
                    if (n == 0)
                        continue;

                    // CRITICAL SAFETY GUARD:
                    // 1) Report ID MUST be 0x31 and length >= 78 bytes.
                    // 2) Bit 1 (0x02) of byte 1 indicates a 100 Hz Bluetooth Opus microphone audio return packet that
                    //    DualSense firmware automatically multiplexes onto Report ID 0x31 whenever 0x39 audio/haptics
                    //    or microphone capture is active! Decode its 71-byte Opus payload into the USB Mic pipeline
                    //    when Windows has the microphone open, and NEVER let it reach HID controller input parsing!
                    // 3) IEEE CRC-32 (seed 0xA1) MUST match.
                    if (readBuf[0] == 0x31 && n >= 78 && (readBuf[1] & 0x02) != 0)
                    {
                        if (_usbServer?.IsAudioInActive ?? false)
                        {
                            bool crcOk = Crc32DualSense.VerifyInputCrc(readBuf.AsSpan(0, 78));
                            bool decoded = (crcOk || readBuf[3] == 0xD4) && _audio.PushBluetoothMicOpus(readBuf.AsSpan(3, 71));
                            if (!_loggedFirstMicRx)
                            {
                                _loggedFirstMicRx = true;
                                NovaLog.Info($"[P{SlotIndex + 1}] First BT Opus mic frame received (len={n}, b1=0x{readBuf[1]:X2}, b2=0x{readBuf[2]:X2}, toc=0x{readBuf[3]:X2}, crcOk={crcOk}, decoded={decoded}, peak={_audio.MicPeak:0.00}, err={_audio.LastMicDecodeError ?? "none"}).");
                            }
                            else if (!decoded && !_loggedMicDecodeFail)
                            {
                                _loggedMicDecodeFail = true;
                                NovaLog.Warn($"[P{SlotIndex + 1}] BT Opus mic decode failed (len={n}, head={Convert.ToHexString(readBuf.AsSpan(0, 12))}, crcOk={crcOk}, err={_audio.LastMicDecodeError ?? "none"}).");
                            }
                        }
                        continue;
                    }

                    if (readBuf[0] != 0x31 || n < 78 || !Crc32DualSense.VerifyInputCrc(readBuf.AsSpan(0, 78)))
                    {
                        crcDropCounter++;
                        long nowDrop = Environment.TickCount64;
                        if (nowDrop - lastCrcLogTicks >= 5000)
                        {
                            lastCrcLogTicks = nowDrop;
                            NovaLog.Warn($"[P{SlotIndex + 1}] Ignored {crcDropCounter} non-HID/bad-CRC BT packet(s) (id=0x{readBuf[0]:X2}, len={n}, b1=0x{readBuf[1]:X2}).");
                            crcDropCounter = 0;
                        }
                        continue;
                    }

                    long packetTs = Stopwatch.GetTimestamp();
                    if (lastInputTimestamp != 0)
                    {
                        double dtMs = (packetTs - lastInputTimestamp) * ticksToMs;
                        if (dtMs > 0.05 && dtMs < 250.0)
                        {
                            winIntervalSumMs += dtMs;
                            if (dtMs < winIntervalMinMs) winIntervalMinMs = dtMs;
                            if (dtMs > winIntervalMaxMs) winIntervalMaxMs = dtMs;
                            if (prevIntervalMs > 0) winJitterSumMs += Math.Abs(dtMs - prevIntervalMs);
                            prevIntervalMs = dtMs;
                            winIntervalCount++;
                        }
                    }
                    lastInputTimestamp = packetTs;

                    if (!DualSenseInputState.TryParse(readBuf.AsSpan(0, n), out var parsed))
                        continue;

                    Volatile.Write(ref _latestState, parsed);
                    var rawSub = _owner.RawInputSampled;
                    if (rawSub != null && (SlotIndex == _owner._selectedSlotIndex || _owner.ConnectedSlotCount() == 1))
                    {
                        try { rawSub(SlotIndex, parsed); } catch { }
                    }
                    if (parsed.BatteryRawStatusByte != _lastLoggedBatByte)
                    {
                        int prevStatus = _lastLoggedBatByte >= 0 ? (_lastLoggedBatByte >> 4) & 0x0F : -1;
                        _lastLoggedBatByte = parsed.BatteryRawStatusByte;
                        int chargeStatus = (parsed.BatteryRawStatusByte >> 4) & 0x0F;
                        NovaLog.Info($"[P{SlotIndex + 1}] Battery telemetry: {parsed.BatteryPercent}% (raw=0x{parsed.BatteryRawStatusByte:X2}, status=0x{chargeStatus:X}, level={parsed.BatteryRawLevel})");
                        // When USB-C cable is plugged/unplugged, DualSense USB enumeration resets player LEDs ~500-900ms later;
                        // schedule a post-enumeration resync so NovaSense's BatteryBar restores automatically!
                        if (prevStatus >= 0 && chargeStatus != prevStatus)
                        {
                            _cableResyncDeadlineTicks = Environment.TickCount64 + 1000;
                            _stateDirty = true;
                        }
                    }
                    if (_initialBatteryPercent < 0 || parsed.IsCharging)
                    {
                        _initialBatteryPercent = parsed.BatteryPercent;
                        _initialBatteryTicks = Environment.TickCount64;
                    }

                    reportCounter++;
                    long now = Environment.TickCount64;

                    if (_isStickCalibrating)
                    {
                        _stickCalSumLx += parsed.LeftStickX;
                        _stickCalSumLy += parsed.LeftStickY;
                        _stickCalSumRx += parsed.RightStickX;
                        _stickCalSumRy += parsed.RightStickY;
                        _stickCalSamples++;
                        if (now >= _stickCalUntilTicks && _stickCalSamples >= 10)
                        {
                            double avgLx = Math.Clamp(_stickCalSumLx / (double)_stickCalSamples, 96.0, 160.0);
                            double avgLy = Math.Clamp(_stickCalSumLy / (double)_stickCalSamples, 96.0, 160.0);
                            double avgRx = Math.Clamp(_stickCalSumRx / (double)_stickCalSamples, 96.0, 160.0);
                            double avgRy = Math.Clamp(_stickCalSumRy / (double)_stickCalSamples, 96.0, 160.0);
                            _isStickCalibrating = false;
                            _owner._settings.LeftStickCenterOffsetX = 0;
                            _owner._settings.LeftStickCenterOffsetY = 0;
                            _owner._settings.RightStickCenterOffsetX = 0;
                            _owner._settings.RightStickCenterOffsetY = 0;
                            _owner._settings.LeftStickCalibration.CenterX = Math.Round(avgLx, 2);
                            _owner._settings.LeftStickCalibration.CenterY = Math.Round(avgLy, 2);
                            _owner._settings.RightStickCalibration.CenterX = Math.Round(avgRx, 2);
                            _owner._settings.RightStickCalibration.CenterY = Math.Round(avgRy, 2);
                            _owner._settings.Save();
                            _owner.NotifySettingsChanged();
                            _lightbar.TriggerFlash(52, 211, 153, 350);
                            _stateDirty = true;
                            NovaLog.Info($"[P{SlotIndex + 1}] Quick stick center calibration complete (L: {avgLx:0.0},{avgLy:0.0} | R: {avgRx:0.0},{avgRy:0.0}).");
                            _owner.NotificationRequested?.Invoke($"Player {SlotIndex + 1} stick centers calibrated!");
                        }
                    }

                    var eff = _owner._profiles.ResolveEffectiveSettings(_owner._settings, now);

                    // Desktop mouse/shortcuts run for the active desktop slot; RightStick gyro runs directly into this pad's USB HID stream!
                    bool controlsDesktop = SlotIndex == _owner._selectedSlotIndex || _owner.ConnectedSlotCount() == 1;
                    bool maskTouch = false;
                    if (controlsDesktop)
                    {
                        bool mouseActive = _touchpad.Process(parsed, eff, now);
                        maskTouch = mouseActive && eff.SuppressTouchpadInGames;
                    }

                    if (controlsDesktop || eff.GyroOutputMode == GyroOutputMode.RightStick || _imuCal.IsDeskCalibrating)
                    {
                        _gyro.Process(parsed, eff, now, _imuCal);
                    }

                    // Idle auto-sleep & power-off chord run independently per pad; media/mic shortcuts only on active desktop controller
                    _shortcuts.Process(parsed, controlsDesktop ? eff : new NovaSettings
                    {
                        IdleAutoOffMinutes = eff.IdleAutoOffMinutes,
                        EnablePowerOffChord = eff.EnablePowerOffChord,
                        EnableMediaShortcuts = false,
                        SyncWindowsMicMute = false
                    }, now);

                    // Dynamically plug/unplug optional Xbox 360 (XInput) ViGEmBus fallback per effective profile
                    if (eff.EnableXInputFallback)
                    {
                        if (!_vigem.IsActive && !_vigemWarnedMissing)
                        {
                            if (!_vigem.TryStart((uint)(SlotIndex + 1)))
                            {
                                _vigemWarnedMissing = true;
                                NovaLog.Warn($"[P{SlotIndex + 1}] XInput Fallback enabled, but ViGEmBus driver is not installed.");
                            }
                        }
                    }
                    else
                    {
                        _vigemWarnedMissing = false;
                        if (_vigem.IsActive)
                            _vigem.Stop();
                    }

                    if (DualSenseInputState.TranslateBtToUsb01(
                        readBuf.AsSpan(0, n), usbBuf, maskTouch, eff,
                        _gyro.OutputStickX, _gyro.OutputStickY,
                        maskPsChordButtons: _shortcuts.ShouldSuppressPsChordInput) == 64)
                    {
                        _usbServer?.PushInputReport(usbBuf);
                        if (_vigem.IsActive)
                            _vigem.SubmitFromDualSenseUsb01(usbBuf);
                    }

                    if (eff.LowBatteryAlert && !parsed.IsCharging && parsed.BatteryPercent <= eff.LowBatteryThresholdPercent)
                    {
                        if (!_lowBatteryWarned)
                        {
                            _lowBatteryWarned = true;
                            _owner.LowBatteryAlert?.Invoke(parsed.BatteryPercent);
                        }
                    }
                    else if (parsed.IsCharging || parsed.BatteryPercent > eff.LowBatteryThresholdPercent + 5)
                    {
                        _lowBatteryWarned = false;
                    }

                    if (now - lastHzTicks >= 1000)
                    {
                        _pollingHz = reportCounter;
                        reportCounter = 0;
                        lastHzTicks = now;

                        if (winIntervalCount > 0)
                        {
                            Volatile.Write(ref _latencyAvgMs, winIntervalSumMs / winIntervalCount);
                            Volatile.Write(ref _latencyMinMs, winIntervalMinMs);
                            Volatile.Write(ref _latencyMaxMs, winIntervalMaxMs);
                            Volatile.Write(ref _jitterMs, winIntervalCount > 1 ? winJitterSumMs / (winIntervalCount - 1) : 0.0);
                        }
                        winIntervalSumMs = 0;
                        winIntervalMinMs = double.MaxValue;
                        winIntervalMaxMs = 0;
                        winJitterSumMs = 0;
                        winIntervalCount = 0;
                    }
                }
            }
            finally
            {
                _reconnectCts = null;
                sessionCts.Cancel();
                try { await outputTask; } catch { }
                try { await attachTask; } catch { }
                _isUsbAttached = false;
                // Intentionally keep _bt.InstanceId cloaked in HidHide while NovaSense is running!
                // Uncloaking on disconnect creates a reconnect race where running games grab a direct handle
                // to the raw Bluetooth DualSense before NovaSense can re-cloak it. Normal NovaSense exit
                // uncloaks all devices cleanly via _hidHide.Dispose().
            }
        }

        public ControllerSlotSnapshot CreateSnapshot()
        {
            var st = Volatile.Read(ref _latestState);
            string eta = ComputeBatteryEta(st);
            return new ControllerSlotSnapshot
            {
                SlotIndex = SlotIndex,
                IsConnected = true,
                IsUsbAttached = (_isUsbAttached || (_usbServer?.IsClientConnected ?? false)) && (_usbServer?.IsClientConnected ?? false),
                UsbPort = _usbPort > 0 ? _usbPort : (_usbServer?.AttachedPort ?? 0),
                ControllerName = _bt.IsEdge
                    ? (_isSpoofingEdge ? "DualSense Edge (0x0CE6 Spoof)" : "DualSense Edge")
                    : "DualSense Wireless",
                MacAddress = _bt.MacFormatted,
                FirmwareInfo = _bt.FirmwareDisplayLabel,
                FirmwareDetailedInfo = _bt.FirmwareDetailedLabel,
                IsEdgeController = _bt.IsEdge,
                BatteryPercent = st.BatteryPercent,
                IsCharging = st.IsCharging,
                IsFull = st.IsBatteryFull,
                IsPluggedInHold = st.IsPluggedInHold,
                IsChargeFault = st.IsChargeFault,
                EstimatedTimeRemaining = eta,
                HeadphonesPlugged = st.HeadphonesPlugged,
                HeadsetMicPlugged = st.HeadsetMicPlugged,
                PollingRateHz = _pollingHz,
                InputLatencyAvgMs = Volatile.Read(ref _latencyAvgMs),
                InputLatencyMinMs = Volatile.Read(ref _latencyMinMs),
                InputLatencyMaxMs = Volatile.Read(ref _latencyMaxMs),
                InputJitterMs = Volatile.Read(ref _jitterMs),
                IsHapticsStreaming = _owner._settings.EnableAudioHaptics && (_audio.IsAudioActive || _audio.IsTestPulseActive),
                IsSpeakerStreaming = _owner._settings.EnableAudioHaptics && _audio.IsSpeakerActive,
                IsMicUsbOpen = _usbServer?.IsAudioInActive ?? false,
                IsMicStreaming = (_usbServer?.IsAudioInActive ?? false) && _audio.IsMicReceiving,
                MicPeak = _audio.MicPeak,
                UsingCompact33Mode = _usingCompact33,
                IsMicMuted = _shortcuts.IsMicMuted || (_usbServer?.IsUacMicMuted ?? false),
                IdleSeconds = _shortcuts.IdleSeconds,
                ActiveLightR = _activeR,
                ActiveLightG = _activeG,
                ActiveLightB = _activeB,
                ActivePlayerLedMask = _activePlayerLedMask,
                ActivePlayerLedBrightness = _activePlayerLedBrightness,
                HapticsPeakLeft = _audio.HapticsPeakLeft,
                HapticsPeakRight = _audio.HapticsPeakRight,
                SpeakerPeakLeft = _audio.SpeakerPeakLeft,
                SpeakerPeakRight = _audio.SpeakerPeakRight,
                ActiveTriggerSource = _triggers.ActiveSourceLabel,
                GyroOutputStickX = _gyro.OutputStickX,
                GyroOutputStickY = _gyro.OutputStickY,
                HasExternalWriterConflict = _bt.HasExternalWriterConflict,
                IsGyroCalibrating = _imuCal.IsDeskCalibrating,
                IsStickCalibrating = _isStickCalibrating,
                HasGyroFactoryCalibration = _imuCal.HasFactoryCalibration,
                HasGyroDeskCalibration = _imuCal.HasDeskZeroing,
                IsLoopbackHapticsActive = _owner._loopbackHaptics.IsRunning && !_audio.IsNativeAudioActive && _audio.IsAudioActive,
                IsXInputActive = _vigem.IsActive,
                LiveInput = st
            };
        }

        private string ComputeBatteryEta(DualSenseInputState st)
        {
            if (st.IsChargeFault) return "Check USB-C cable";
            if (st.IsBatteryFull) return "Fully Charged (USB-C)";
            if (st.IsPluggedInHold) return "Battery care hold";
            if (st.IsCharging) return "Charging via USB-C";
            if (_initialBatteryPercent > st.BatteryPercent && _initialBatteryTicks > 0)
            {
                double elapsedHours = (Environment.TickCount64 - _initialBatteryTicks) / 3600000.0;
                double drop = _initialBatteryPercent - st.BatteryPercent;
                if (elapsedHours > 0.05 && drop >= 5)
                {
                    double hrsLeft = Math.Clamp(st.BatteryPercent / (drop / elapsedHours), 0.2, 18.0);
                    return $"~{hrsLeft:0.0}h left";
                }
            }
            // Typical DualSense wireless battery curve (~8.5h full charge)
            double est = Math.Clamp(st.BatteryPercent / 100.0 * 8.5, 0.2, 9.0);
            return $"~{est:0.0}h est.";
        }

        public void Dispose()
        {
            try { _vigem.Dispose(); } catch { }
            try { _usbServer?.Dispose(); } catch { }
            try { _bt.Dispose(); } catch { }
        }
    }
}
