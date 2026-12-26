using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using NovaSense.App.Helpers;
using NovaSense.Core.Bridge;
using NovaSense.Core.Config;
using NovaSense.Core.Diagnostics;
using NovaSense.Core.Features;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;

namespace NovaSense.App;

public partial class MainWindow : Window
{
    private readonly NovaBridgeController _bridge;
    private bool _loading;
    private bool _allowClose;
    private bool _driverPromptChecked;
    private bool _updateInProgress;
    private bool _logDirty;
    private string _lastSlotListKey = string.Empty;
    private AppUpdateInfo? _availableUpdate;
    private StagedAppUpdate? _stagedUpdate;
    private readonly StringBuilder _logBuilder = new();
    private readonly Ellipse[] _ledDots;
    private readonly Action<LogEntry> _logHandler;

    // Pre-frozen reusable brushes (zero WPF brush allocations per UI tick!).
    private static readonly SolidColorBrush BrushGreen = Freeze(Color.FromRgb(52, 211, 153));
    private static readonly SolidColorBrush BrushAmber = Freeze(Color.FromRgb(251, 191, 36));
    private static readonly SolidColorBrush BrushRose = Freeze(Color.FromRgb(251, 113, 133));
    private static readonly SolidColorBrush BrushCyan = Freeze(Color.FromRgb(34, 211, 238));
    private static readonly SolidColorBrush BrushMuted = Freeze(Color.FromRgb(100, 114, 143));
    private static readonly SolidColorBrush BrushMutedText = Freeze(Color.FromRgb(146, 160, 188));
    private static readonly SolidColorBrush BrushOrange = Freeze(Color.FromRgb(251, 146, 60));
    private static readonly SolidColorBrush BrushLedLit = Freeze(Color.FromRgb(245, 250, 255));
    private static readonly SolidColorBrush BrushLedOff = Freeze(Color.FromRgb(42, 50, 72));
    private static readonly SolidColorBrush BrushSlotBgSelected = Freeze(Color.FromRgb(28, 39, 64));
    private static readonly SolidColorBrush BrushSlotBgNormal = Freeze(Color.FromRgb(20, 25, 38));
    private static readonly SolidColorBrush BrushSlotBorderSelected = Freeze(Color.FromRgb(62, 139, 255));
    private static readonly SolidColorBrush BrushSlotBorderNormal = Freeze(Color.FromRgb(35, 43, 64));
    private readonly SolidColorBrush _lightPreviewBrush = new(Color.FromRgb(0, 128, 255));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public MainWindow(NovaBridgeController bridge)
    {
        _bridge = bridge;
        _loading = true;
        InitializeComponent();

        AppVersionBadgeText.Text = AppUpdater.CurrentVersionString;
        _ledDots = [LedDot0, LedDot1, LedDot2, LedDot3, LedDot4];
        LightPreviewBorder.Background = _lightPreviewBrush;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Hid.EnableDarkTitleBar(hwnd);
            if (HwndSource.FromHwnd(hwnd) is HwndSource src)
            {
                src.AddHook(WndProcHook);
            }
        };
        ContentRendered += (_, _) => CheckAndPromptMissingDriversOnFirstShow();
        IsVisibleChanged += (_, _) => UpdateBridgeUiVisibility();
        StateChanged += (_, _) => UpdateBridgeUiVisibility();

        LightModeCombo.ItemsSource = Enum.GetValues<LightbarMode>();
        PlayerLedCombo.ItemsSource = Enum.GetValues<PlayerLedMode>();
        LeftTriggerCombo.ItemsSource = Enum.GetValues<TriggerEffectPreset>();
        RightTriggerCombo.ItemsSource = Enum.GetValues<TriggerEffectPreset>();
        DiagTriggerPresetCombo.ItemsSource = Enum.GetValues<TriggerEffectPreset>();
        LeftCurveCombo.ItemsSource = Enum.GetValues<StickResponseCurve>();
        RightCurveCombo.ItemsSource = Enum.GetValues<StickResponseCurve>();
        DiagLeftCurveCombo.ItemsSource = Enum.GetValues<StickResponseCurve>();
        DiagRightCurveCombo.ItemsSource = Enum.GetValues<StickResponseCurve>();
        GyroOutputCombo.ItemsSource = Enum.GetValues<GyroOutputMode>();
        GyroActivationCombo.ItemsSource = Enum.GetValues<GyroActivationMode>();
        MicModeCombo.ItemsSource = Enum.GetValues<MicButtonMode>();
        MicTriggerCombo.ItemsSource = Enum.GetValues<MicTriggerSource>();
        PttKeyCombo.ItemsSource = Enum.GetValues<PushToTalkKeyChoice>();
        MicLedStyleCombo.ItemsSource = Enum.GetValues<MicMuteLedStyle>();
        MultiPadPolicyCombo.ItemsSource = Enum.GetValues<MultiPadAudioPolicy>();

        SyncFromSettings();
        RefreshRunningAppsList();
        RefreshDriverHealth();
        ApplyStatus(_bridge.CurrentStatus);

        foreach (var entry in NovaLog.Snapshot())
            AppendLogLine(entry);
        _logHandler = entry => Dispatcher.BeginInvoke(() => AppendLogLine(entry));
        NovaLog.EntryAdded += _logHandler;
    }

    private void UpdateBridgeUiVisibility()
    {
        bool active = IsVisible && WindowState != WindowState.Minimized;
        _bridge.SetUiVisible(active);
        if (active)
        {
            ApplyStatus(_bridge.CurrentStatus);
            FlushLogTextBoxIfVisible();
        }
        else
        {
            _ = App.TrimMemoryAfterDelayAsync(400);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        NovaLog.EntryAdded -= _logHandler;
        base.OnClosed(e);
    }

    public void AllowClose() => _allowClose = true;

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // WM_DEVICECHANGE (0x0219): immediately wake NovaSense's cloaking loop on USB/BT plug-in (<5ms reaction)!
        if (msg == 0x0219)
            _bridge.NotifyDeviceTopologyChanged();
        return IntPtr.Zero;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (PageOverview == null) return;

        PageOverview.Visibility = NavOverview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageLightbar.Visibility = NavLightbar.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageTriggers.Visibility = NavTriggers.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAudio.Visibility = NavAudio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageTouchpad.Visibility = NavTouchpad.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageShortcuts.Visibility = NavShortcuts.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageProfiles.Visibility = NavProfiles.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageDiagnostics.Visibility = NavDiagnostics.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        (string title, string sub) = NavOverview.IsChecked == true ? ("Overview", "Live wireless USB bridge status, battery telemetry, and instant controls.")
            : NavLightbar.IsChecked == true ? ("Lightbar & LEDs", "Customize RGB lighting effects, audio reactivity, and symmetrical 5-LED indicators.")
            : NavTriggers.IsChecked == true ? ("Triggers & Sticks", "Configure hardware L2/R2 adaptive force feedback and analog stick response curves.")
            : NavAudio.IsChecked == true ? ("Speaker & Mic", "Controller speaker volume, 3.5mm headset routing, wireless microphone, Push-to-Talk, and HD haptics.")
            : NavTouchpad.IsChecked == true ? ("Touchpad & Gyro", "Laptop-style touchpad gestures and 6-axis IMU gyro-to-mouse aiming.")
            : NavShortcuts.IsChecked == true ? ("Shortcuts & Power", "Idle Bluetooth auto-sleep, quick power-off, couch media chords, and custom keybinds.")
            : NavProfiles.IsChecked == true ? ("Profiles & Multi-Pad", "Per-app automatic profile switching and up-to-5 Bluetooth controller bandwidth tuning.")
            : ("Diagnostics & Drivers", "Live stick, trigger, touchpad, IMU visualizer, driver health, and bridge log.");

        PageTitleText.Text = title;
        PageSubtitleText.Text = sub;
        ApplyStatus(_bridge.CurrentStatus);
        FlushLogTextBoxIfVisible();
    }

    public void SyncFromSettings()
    {
        _loading = true;
        try
        {
            var s = _bridge.Settings;

            // Overview Quick Controls
            QuickTouchpadCheck.IsChecked = s.TouchpadMouseEnabled;
            QuickGyroCheck.IsChecked = s.GyroMouseEnabled;
            QuickMicSyncCheck.IsChecked = s.SyncWindowsMicMute;
            QuickAudioHapticsCheck.IsChecked = s.EnableAudioHaptics;
            QuickAudioToHapticsCheck.IsChecked = s.AudioToHapticsEnabled;
            QuickXInputCheck.IsChecked = s.EnableXInputFallback;
            HapticsGainSlider.Value = s.HapticsGain;
            HapticsGainVal.Text = $"{(int)Math.Round(s.HapticsGain * 100)}%";
            AudioHapticsGainSlider.Value = s.HapticsGain;
            AudioHapticsGainVal.Text = $"{(int)Math.Round(s.HapticsGain * 100)}%";
            SpeakerVolumeSlider.Value = s.SpeakerVolumePercent;
            SpeakerVolumeVal.Text = s.SpeakerVolumePercent <= 0 ? "Muted" : $"{s.SpeakerVolumePercent}%";
            SpeakerGainAutoCheck.IsChecked = s.SpeakerGainAuto;
            SpeakerGainSlider.Value = s.SpeakerManualGain;
            SpeakerGainSlider.IsEnabled = !s.SpeakerGainAuto;
            SpeakerGainSlider.Opacity = s.SpeakerGainAuto ? 0.45 : 1.0;
            SpeakerGainVal.Text = s.SpeakerGainAuto ? "Auto" : $"Lv {s.SpeakerManualGain}";
            HeadphonesOnlyCheck.IsChecked = s.HeadphonesOnlyAudio;
            bool autoStart = StartupRegistry.IsEnabled();
            QuickAutoStartCheck.IsChecked = autoStart;

            // Lightbar Studio
            LightModeCombo.SelectedItem = s.LightbarMode;
            PlayerLedCombo.SelectedItem = s.PlayerLedMode;
            YieldToGameCheck.IsChecked = s.YieldToGameLightbar;
            YieldPlayerLedsCheck.IsChecked = s.YieldToGamePlayerLeds;
            LightCalibCheck.IsChecked = s.LightbarColorCalibration;
            RedSlider.Value = s.LightbarR;
            GreenSlider.Value = s.LightbarG;
            BlueSlider.Value = s.LightbarB;
            BrightnessSlider.Value = s.LightbarBrightness;
            SpeedSlider.Value = s.BreathingSpeedHz;
            UpdateLightLabels();

            // Triggers & Sticks
            YieldTriggersCheck.IsChecked = s.YieldToGameTriggers;
            LinkTriggersCheck.IsChecked = s.LinkTriggers;
            LeftTriggerCombo.SelectedItem = s.LeftTriggerPreset;
            RightTriggerCombo.SelectedItem = s.LinkTriggers ? s.LeftTriggerPreset : s.RightTriggerPreset;
            LeftTrigStartSlider.Value = s.LeftTriggerStart;
            LeftTrigStrSlider.Value = s.LeftTriggerStrength;
            RightTrigStartSlider.Value = s.LinkTriggers ? s.LeftTriggerStart : s.RightTriggerStart;
            RightTrigStrSlider.Value = s.LinkTriggers ? s.LeftTriggerStrength : s.RightTriggerStrength;
            TriggerHzSlider.Value = s.TriggerVibrationHz;
            TriggerIntensitySlider.Value = s.AdaptiveTriggerIntensityPercent;
            RightTriggerCard.Opacity = s.LinkTriggers ? 0.55 : 1.0;
            RightTriggerCard.IsEnabled = !s.LinkTriggers;
            UpdateTriggerLabels();

            LeftCurveCombo.SelectedItem = s.LeftStickCurve;
            RightCurveCombo.SelectedItem = s.RightStickCurve;
            DiagLeftCurveCombo.SelectedItem = s.LeftStickCurve;
            DiagRightCurveCombo.SelectedItem = s.RightStickCurve;
            LeftDzSlider.Value = s.LeftStickDeadzone;
            LeftAntiDzSlider.Value = s.LeftStickAntiDeadzone;
            RightDzSlider.Value = s.RightStickDeadzone;
            RightAntiDzSlider.Value = s.RightStickAntiDeadzone;
            DiagLeftDzSlider.Value = s.LeftStickDeadzone;
            DiagLeftAntiDzSlider.Value = s.LeftStickAntiDeadzone;
            DiagRightDzSlider.Value = s.RightStickDeadzone;
            DiagRightAntiDzSlider.Value = s.RightStickAntiDeadzone;
            DiagTriggerPresetCombo.SelectedItem = s.LeftTriggerPreset;
            DiagTrigStrSlider.Value = s.LeftTriggerStrength;
            DiagTrigHzSlider.Value = s.TriggerVibrationHz;
            UpdateStickLabels();
            UpdateDiagTriggerLabels();

            // Touchpad & Gyro
            TouchpadEnabledCheck.IsChecked = s.TouchpadMouseEnabled;
            TapToClickCheck.IsChecked = s.TapToClick;
            TapAndDragCheck.IsChecked = s.TapAndDrag;
            TwoFingerRightClickCheck.IsChecked = s.TwoFingerRightClick;
            TwoFingerScrollCheck.IsChecked = s.TwoFingerScroll;
            NaturalScrollCheck.IsChecked = s.NaturalScroll;
            RightZoneClickCheck.IsChecked = s.RightZonePhysicalClick;
            SuppressInGamesCheck.IsChecked = s.SuppressTouchpadInGames;
            ToggleChordCheck.IsChecked = s.EnableToggleChord;
            CursorSensSlider.Value = s.CursorSensitivity;
            ScrollSensSlider.Value = s.ScrollSensitivity;
            CursorSensVal.Text = $"{s.CursorSensitivity:0.00}x";
            ScrollSensVal.Text = $"{s.ScrollSensitivity:0.00}x";

            GyroEnabledCheck.IsChecked = s.GyroMouseEnabled;
            GyroOutputCombo.SelectedItem = s.GyroOutputMode;
            GyroActivationCombo.SelectedItem = s.GyroActivation;
            GyroWorldSpaceCheck.IsChecked = s.GyroWorldSpaceYaw;
            GyroSensXSlider.Value = s.GyroSensitivityX;
            GyroSensYSlider.Value = s.GyroSensitivityY;
            GyroSmoothSlider.Value = s.GyroSmoothing;
            GyroDzSlider.Value = s.GyroDeadzone;
            GyroAntiDzSlider.Value = s.GyroStickAntiDeadzone;
            bool isStickMode = s.GyroOutputMode == GyroOutputMode.RightStick;
            GyroAntiDzSlider.IsEnabled = isStickMode;
            GyroAntiDzLabel.Opacity = isStickMode ? 1.0 : 0.45;
            GyroAntiDzVal.Opacity = isStickMode ? 1.0 : 0.45;
            UpdateGyroLabels();

            // Shortcuts & Power
            IdleOffSlider.Value = s.IdleAutoOffMinutes;
            IdleOffVal.Text = s.IdleAutoOffMinutes == 0 ? "Off" : $"{s.IdleAutoOffMinutes} min";
            PowerOffChordCheck.IsChecked = s.EnablePowerOffChord;
            LowBatteryAlertCheck.IsChecked = s.LowBatteryAlert;
            SyncMicCheck.IsChecked = s.SyncWindowsMicMute;
            MicModeCombo.SelectedItem = s.MicButtonMode;
            MicTriggerCombo.SelectedItem = s.MicTriggerButton;
            PttKeyCombo.SelectedItem = s.PushToTalkKey;
            PttKeyPanel.IsEnabled = s.MicButtonMode == MicButtonMode.PushToTalkKey;
            PttKeyPanel.Opacity = s.MicButtonMode == MicButtonMode.PushToTalkKey ? 1.0 : 0.45;
            MicLedStyleCombo.SelectedItem = s.MicMuteLedStyle;
            MediaShortcutsCheck.IsChecked = s.EnableMediaShortcuts;
            EdgeProfileLockShortcutsCheck.IsChecked = s.BlockEdgeProfileSwitching;
            CustomKeybindsCheck.IsChecked = s.EnableCustomKeybinds;
            RebuildKeybindList();

            // Profiles & Multi-Pad
            MultiPadPolicyCombo.SelectedItem = s.MultiPadAudioPolicy;
            MaxPadsSlider.Value = s.MaxControllers;
            MaxPadsVal.Text = s.MaxControllers.ToString();
            AutoProfilesCheck.IsChecked = s.EnableAutoProfiles;
            RebuildProfileList();

            // Diagnostics & System
            AudioHapticsCheck.IsChecked = s.EnableAudioHaptics;
            AudioToHapticsCheck.IsChecked = s.AudioToHapticsEnabled;
            LoopbackGainSlider.Value = s.AudioToHapticsGain;
            LoopbackGainVal.Text = $"{(int)Math.Round(s.AudioToHapticsGain * 100)}%";
            RumbleSynthCheck.IsChecked = s.EnableRumbleSynth;
            PreventAudioStealCheck.IsChecked = s.PreventDefaultAudioSteal;
            XInputFallbackCheck.IsChecked = s.EnableXInputFallback;
            SpoofEdgeCheck.IsChecked = s.SpoofEdgeAsStandardDualSense;
            BlockEdgeProfileSwitchCheck.IsChecked = s.BlockEdgeProfileSwitching;
            HidHideCheck.IsChecked = s.EnableHidHide;
            RealtimeHzCheck.IsChecked = s.Realtime1000Hz;
            AutoStartCheck.IsChecked = autoStart;
            StartMinCheck.IsChecked = s.StartMinimizedToTray;
            AutoUpdateCheck.IsChecked = s.AutoUpdateEnabled;
        }
        finally
        {
            _loading = false;
        }
    }

    public void ApplyStatus(BridgeStatusSnapshot snap)
    {
        // Header Badges
        HeaderStatusDot.Fill = snap.IsConnected
            ? (snap.IsUsbAttached ? BrushGreen : BrushAmber)
            : BrushMuted;
        HeaderProfileText.Text = $"Profile: {snap.ActiveProfileName}";
        HzBadgeText.Text = snap.IsConnected
            ? (snap.InputLatencyAvgMs > 0.01 ? $"{snap.PollingRateHz} Hz • {snap.InputLatencyAvgMs:0.0} ms" : $"{snap.PollingRateHz} Hz")
            : "-- Hz";
        HeaderPowerOffBtn.IsEnabled = snap.IsConnected;

        // Overview Card
        if (snap.IsConnected && (snap.HasExternalWriterConflict || snap.HasDuplicateUsbWriterConflict))
        {
            HandleConflictBanner.Visibility = Visibility.Visible;
            if (snap.HasExternalWriterConflict)
            {
                HandleConflictTitleText.Text = "Another App Holds a Direct Handle to the Raw Bluetooth Pad";
                HandleConflictDescText.Text = "A running game opened the raw Bluetooth DualSense before HidHide cloaked it, which can cause 5-LEDs/lightbar to flicker. Click Power Off Pad once and press PS to reconnect cleanly (no need to close your game).";
                HandleConflictActionBtn.Visibility = Visibility.Visible;
            }
            else
            {
                HandleConflictTitleText.Text = "A Running Game Grabbed Your Newly Plugged USB-C Charging Cable";
                HandleConflictDescText.Text = "This USB port is now cloaked in HidHide, but the game still holds its handle from plug-in. Unplug and replug the USB-C charging cable once to stop 5-LED flickering cleanly.";
                HandleConflictActionBtn.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            HandleConflictBanner.Visibility = Visibility.Collapsed;
        }
        ControllerNameText.Text = snap.ControllerName;
        StateLabelText.Text = snap.StateLabel;
        BatteryPercentText.Text = snap.IsConnected ? $"{snap.BatteryPercent}%" : "--%";
        BatteryStateText.Text = !snap.IsConnected ? ""
            : snap.IsChargeFault ? "CHARGER FAULT"
            : snap.IsFull ? "FULL"
            : snap.IsPluggedInHold ? "PLUGGED IN"
            : snap.IsCharging ? "CHARGING"
            : "";
        BatteryStateText.Foreground =
            snap.IsChargeFault ? BrushAmber
            : snap.IsPluggedInHold ? BrushCyan
            : BrushGreen;
        BatteryEtaText.Text = snap.IsConnected ? snap.EstimatedTimeRemaining : "";
        BatteryBar.Value = snap.IsConnected ? snap.BatteryPercent : 0;
        BatteryBar.Foreground =
            snap.IsCharging ? BrushCyan
            : snap.BatteryPercent <= 20 ? BrushRose
            : snap.BatteryPercent <= 50 ? BrushAmber
            : BrushGreen;

        UsbStatusText.Text = snap.IsUsbAttached
            ? (snap.IsXInputActive ? $"USB/IP: Port {snap.UsbPort} + XInput" : $"USB/IP: Port {snap.UsbPort} (480 Mbps)")
            : (snap.IsXInputActive ? "XInput: Active" : "USB/IP: Waiting");
        HidHideStatusText.Text = $"HidHide: {snap.HidHideStatus}";
        AudioStatusText.Text = snap.IsSpeakerStreaming
            ? (snap.HeadphonesPlugged ? "HD Haptics + 3.5mm Jack LIVE" : "HD Haptics + Speaker LIVE")
            : snap.IsLoopbackHapticsActive
                ? "Audio→Haptics LIVE"
                : snap.IsHapticsStreaming
                    ? (snap.UsingCompact33Mode ? "Compact 0x33 Haptics LIVE" : "HD Haptics LIVE")
                    : (snap.HeadphonesPlugged ? "3.5mm Headset Plugged" : "Haptics: Standby");
        BtBandwidthBadge.Text = $"BT: {snap.AudioBandwidthLabel}";
        MacSubtitleText.Text = !snap.IsConnected ? ""
            : string.IsNullOrEmpty(snap.FirmwareInfo) ? snap.MacAddress
            : $"{snap.MacAddress}\n{snap.FirmwareInfo}";

        // Gyro & Stick Calibration status readouts
        if (GyroCalStatusText != null)
        {
            CalibrateGyroBtn.IsEnabled = snap.IsConnected && !snap.IsGyroCalibrating;
            if (DiagCalibrateGyroBtn != null)
                DiagCalibrateGyroBtn.IsEnabled = snap.IsConnected && !snap.IsGyroCalibrating;
            GyroCalStatusText.Text = !snap.IsConnected ? "Connect controller to calibrate"
                : snap.IsGyroCalibrating ? "Calibrating… hold controller still on desk (1s)"
                : snap.HasGyroDeskCalibration ? "Calibrated: Factory 0x05 + Desk Zeroed"
                : snap.HasGyroFactoryCalibration ? "Factory 0x05 calibration active"
                : "Uncalibrated (click to zero drift)";
        }
        if (CalibrateSticksBtn != null)
        {
            var s = _bridge.Settings;
            var lc = s.LeftStickCalibration;
            var rc = s.RightStickCalibration;
            if (snap.IsStickCalibrating)
            {
                StickOffsetSummaryText.Text = "Calibrating stick centers… leave both sticks untouched (0.5s)";
            }
            else if (lc.IsDefault && rc.IsDefault)
            {
                StickOffsetSummaryText.Text = "Calibration: Factory defaults • Open Calibration Studio for 5-point center, 360° range & circularity test.";
            }
            else
            {
                StickOffsetSummaryText.Text = $"L: Center ({lc.CenterX + lc.FineCenterX:0.0},{lc.CenterY + lc.FineCenterY:0.0}) [{lc.MinX:0}..{lc.MaxX:0}]  •  R: Center ({rc.CenterX + rc.FineCenterX:0.0},{rc.CenterY + rc.FineCenterY:0.0}) [{rc.MinX:0}..{rc.MaxX:0}]";
            }
        }

        // Lightbar & 5 Physical Player LED Preview (mirrors hardware breathing dimmer when charging!)
        var desiredLightColor = Color.FromRgb(snap.ActiveLightR, snap.ActiveLightG, snap.ActiveLightB);
        if (_lightPreviewBrush.Color != desiredLightColor)
            _lightPreviewBrush.Color = desiredLightColor;
        byte ledMask = snap.IsConnected ? snap.ActivePlayerLedMask : (byte)0;
        double ledOpacity = snap.ActivePlayerLedBrightness switch { 1 => 0.62, 2 => 0.30, _ => 1.0 };
        for (int i = 0; i < 5; i++)
        {
            bool lit = (ledMask & (1 << i)) != 0;
            _ledDots[i].Fill = lit ? BrushLedLit : BrushLedOff;
            _ledDots[i].Opacity = lit ? ledOpacity : 1.0;
        }

        // Overview Live VU & Telemetry
        OverviewHapL.Value = snap.HapticsPeakLeft * 100.0;
        OverviewHapR.Value = snap.HapticsPeakRight * 100.0;
        OverviewSpkL.Value = snap.SpeakerPeakLeft * 100.0;
        OverviewSpkR.Value = snap.SpeakerPeakRight * 100.0;
        OverviewMicBadge.Text = snap.IsMicMuted
            ? "Mic: MUTED (Orange LED)"
            : snap.IsMicStreaming
                ? "Mic: LIVE (48 kHz BT Opus)"
                : snap.IsMicUsbOpen
                    ? "Mic: Ready (BT Opus)"
                    : "Mic: Standby";
        OverviewMicBadge.Foreground = snap.IsMicMuted ? BrushOrange : (snap.IsMicStreaming ? BrushGreen : BrushMutedText);
        OverviewIdleBadge.Text = snap.IsConnected ? $"Idle: {snap.IdleSeconds}s" : "Idle: --";

        // Speaker & Mic Page Live Telemetry (only update when visible for low CPU)
        if (PageAudio.Visibility == Visibility.Visible)
        {
            AudioSpkL.Value = snap.SpeakerPeakLeft * 100.0;
            AudioSpkR.Value = snap.SpeakerPeakRight * 100.0;
            AudioJackStatusText.Text = !snap.IsConnected ? "Disconnected"
                : snap.HeadphonesPlugged ? "3.5mm Headphones Plugged"
                : _bridge.Settings.HeadphonesOnlyAudio ? "Speaker Muted (Headphones-Only)"
                : _bridge.Settings.SpeakerVolumePercent <= 0 ? "Speaker Muted (0%)"
                : "Internal Speaker";
            AudioJackStatusText.Foreground = snap.HeadphonesPlugged ? BrushGreen
                : (_bridge.Settings.HeadphonesOnlyAudio || _bridge.Settings.SpeakerVolumePercent <= 0) ? BrushAmber
                : BrushCyan;
            AudioSpeakerStreamText.Text = snap.IsSpeakerStreaming ? "LIVE (48 kHz Opus)" : "Standby";
            AudioSpeakerStreamText.Foreground = snap.IsSpeakerStreaming ? BrushGreen : BrushMutedText;

            AudioMicSourceText.Text = !snap.IsConnected ? "Disconnected"
                : snap.HeadsetMicPlugged ? "3.5mm TRRS Headset Mic"
                : "Built-in Mic Array";
            AudioMicStateText.Text = snap.IsMicMuted ? "MUTED"
                : snap.IsMicStreaming ? "LIVE (48 kHz Opus)"
                : snap.IsMicUsbOpen ? "Open"
                : "Standby";
            AudioMicStateText.Foreground = snap.IsMicMuted ? BrushOrange
                : snap.IsMicStreaming ? BrushGreen
                : BrushMutedText;
            AudioMicVuBar.Value = snap.IsMicMuted ? 0 : Math.Min(100.0, snap.MicPeak * 140.0);
        }

        // Multi-Pad Bandwidth Meter & Foreground App
        ConnectedCountBadge.Text = $"{snap.ConnectedCount} / {_bridge.Settings.MaxControllers}";
        BtBandwidthBar.Value = Math.Min(1800, snap.EstimatedBluetoothKbps);
        BtBandwidthText.Text = $"{snap.EstimatedBluetoothKbps} / 1800 kbps";
        BtBandwidthBar.Foreground =
            snap.EstimatedBluetoothKbps < 900 ? BrushGreen
            : snap.EstimatedBluetoothKbps < 1450 ? BrushAmber
            : BrushRose;
        ForegroundAppText.Text = string.IsNullOrEmpty(snap.ForegroundProcessName)
            ? "Foreground process: --"
            : $"Foreground process: {snap.ForegroundProcessName}.exe  •  Active profile: {snap.ActiveProfileName}";

        // Sidebar Multi-Controller Slot List
        RenderSlotList(snap);

        // Diagnostics Canvas Visualizer (only update when visible for low CPU)
        if (PageDiagnostics.Visibility == Visibility.Visible)
        {
            DiagTriggerSourceText.Text = snap.ActiveTriggerSource;
            DiagPollHzText.Text = snap.IsConnected ? $"{snap.PollingRateHz} Hz" : "-- Hz";
            if (snap.IsConnected && snap.InputLatencyAvgMs > 0.01)
            {
                DiagLatencyAvgText.Text = $"{snap.InputLatencyAvgMs:0.00} ms";
                DiagLatencyAvgText.Foreground = snap.InputLatencyAvgMs < 6.0 ? BrushGreen
                    : snap.InputLatencyAvgMs < 10.0 ? BrushCyan
                    : snap.InputLatencyAvgMs < 16.0 ? BrushAmber
                    : BrushRose;
                DiagLatencyDetailText.Text = $"{snap.InputLatencyMinMs:0.0} / {snap.InputLatencyMaxMs:0.0} ms  •  ±{snap.InputJitterMs:0.00} ms";
            }
            else
            {
                DiagLatencyAvgText.Text = "-- ms";
                DiagLatencyAvgText.Foreground = BrushMutedText;
                DiagLatencyDetailText.Text = "-- / -- ms  •  ±-- ms";
            }

            DiagMicStateText.Text = snap.IsMicMuted ? "MUTED"
                : snap.IsMicStreaming ? "LIVE (Opus)"
                : snap.IsMicUsbOpen ? "Open"
                : "Standby";
            DiagMicStateText.Foreground = snap.IsMicMuted ? BrushOrange
                : snap.IsMicStreaming ? BrushGreen
                : BrushMutedText;
            DiagMicVuBar.Value = snap.IsMicMuted ? 0 : Math.Min(100.0, snap.MicPeak * 140.0);
            DiagFirmwareInfoText.Text = !snap.IsConnected
                ? "Connect controller to read board revision & firmware"
                : !string.IsNullOrEmpty(snap.FirmwareDetailedInfo)
                    ? snap.FirmwareDetailedInfo
                    : $"{snap.ControllerName} • MAC {snap.MacAddress}";

            if (snap.LiveInput != null)
                UpdateDiagnosticsVisuals(snap.LiveInput, snap.GyroOutputStickX, snap.GyroOutputStickY);
        }
    }

    private void RenderSlotList(BridgeStatusSnapshot snap)
    {
        var keySb = new StringBuilder(64);
        keySb.Append(snap.SelectedSlotIndex).Append(':');
        foreach (var s in snap.Slots)
            keySb.Append(s.SlotIndex).Append(',').Append(s.ControllerName).Append(',').Append(s.BatteryPercent).Append(',').Append(s.IsCharging ? '1' : '0').Append(';');
        string slotKey = keySb.ToString();
        if (string.Equals(slotKey, _lastSlotListKey, StringComparison.Ordinal))
            return;
        _lastSlotListKey = slotKey;

        NoPadsHintText.Visibility = snap.Slots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SlotListPanel.Children.Clear();

        foreach (var slot in snap.Slots)
        {
            bool selected = slot.SlotIndex == snap.SelectedSlotIndex;
            var (cr, cg, cb) = LightbarEngine.GetSlotColor(slot.SlotIndex);
            var btn = new Button
            {
                Background = selected ? BrushSlotBgSelected : BrushSlotBgNormal,
                BorderBrush = selected ? BrushSlotBorderSelected : BrushSlotBorderNormal,
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 0, 0, 5),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = Freeze(Color.FromRgb(cr, cg, cb)),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(dot, 0);

            var name = new TextBlock
            {
                Text = $"P{slot.SlotIndex + 1} • {(slot.ControllerName.Contains("Edge") ? "Edge" : "DualSense")}",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("TextPrimary"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(name, 1);

            var bat = new TextBlock
            {
                Text = slot.IsCharging ? $"⚡{slot.BatteryPercent}%" : $"{slot.BatteryPercent}%",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = slot.BatteryPercent <= 20 ? BrushRose : BrushGreen,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(bat, 2);

            row.Children.Add(dot);
            row.Children.Add(name);
            row.Children.Add(bat);
            btn.Content = row;
            int idx = slot.SlotIndex;
            btn.Click += (_, _) => _bridge.SelectSlot(idx);
            SlotListPanel.Children.Add(btn);
        }
    }

    private void UpdateDiagnosticsVisuals(NovaSense.Core.Protocol.DualSenseInputState input, double gyroStickX, double gyroStickY)
    {
        var s = _bridge.Settings;

        // Left stick: hollow raw dot + solid shaped dot (after Center/Range Calibration, Deadzone, Anti-Deadzone & Curve!)
        var (shapedLx, shapedLy) = NovaSense.Core.Protocol.DualSenseInputState.CalibrateAndShapeStick(
            input.LeftStickX, input.LeftStickY,
            s.LeftStickCalibration, s.LeftStickCenterOffsetX, s.LeftStickCenterOffsetY,
            s.LeftStickDeadzone, s.LeftStickAntiDeadzone, s.LeftStickCurve);
        Canvas.SetLeft(LeftRawDot, (input.LeftStickX / 255.0) * 104.0);
        Canvas.SetTop(LeftRawDot, (input.LeftStickY / 255.0) * 104.0);
        Canvas.SetLeft(LeftStickDot, (shapedLx / 255.0) * 102.0);
        Canvas.SetTop(LeftStickDot, (shapedLy / 255.0) * 102.0);
        LeftStickText.Text = $"Raw {input.LeftStickX},{input.LeftStickY} → {shapedLx},{shapedLy}";

        double lDzPx = Math.Max(4, s.LeftStickDeadzone * 110.0);
        LeftDzRing.Width = lDzPx;
        LeftDzRing.Height = lDzPx;
        Canvas.SetLeft(LeftDzRing, (116 - lDzPx) / 2.0);
        Canvas.SetTop(LeftDzRing, (116 - lDzPx) / 2.0);

        // Right stick: hollow raw dot + solid shaped dot (includes Center/Range Calibration + live RightStick gyro offset!)
        var (shapedRx, shapedRy) = NovaSense.Core.Protocol.DualSenseInputState.CalibrateAndShapeStick(
            input.RightStickX, input.RightStickY,
            s.RightStickCalibration, s.RightStickCenterOffsetX, s.RightStickCenterOffsetY,
            s.RightStickDeadzone, s.RightStickAntiDeadzone, s.RightStickCurve);
        if (gyroStickX != 0.0 || gyroStickY != 0.0)
        {
            double rx = (shapedRx - 128.0) / 127.5 + gyroStickX;
            double ry = (shapedRy - 128.0) / 127.5 + gyroStickY;
            shapedRx = (byte)Math.Clamp((int)Math.Round(128.0 + Math.Clamp(rx, -1.0, 1.0) * 127.5), 0, 255);
            shapedRy = (byte)Math.Clamp((int)Math.Round(128.0 + Math.Clamp(ry, -1.0, 1.0) * 127.5), 0, 255);
        }
        Canvas.SetLeft(RightRawDot, (input.RightStickX / 255.0) * 104.0);
        Canvas.SetTop(RightRawDot, (input.RightStickY / 255.0) * 104.0);
        Canvas.SetLeft(RightStickDot, (shapedRx / 255.0) * 102.0);
        Canvas.SetTop(RightStickDot, (shapedRy / 255.0) * 102.0);
        RightStickText.Text = $"Raw {input.RightStickX},{input.RightStickY} → {shapedRx},{shapedRy}";

        double rDzPx = Math.Max(4, s.RightStickDeadzone * 110.0);
        RightDzRing.Width = rDzPx;
        RightDzRing.Height = rDzPx;
        Canvas.SetLeft(RightDzRing, (116 - rDzPx) / 2.0);
        Canvas.SetTop(RightDzRing, (116 - rDzPx) / 2.0);

        // Triggers
        L2Bar.Value = input.LeftTrigger;
        R2Bar.Value = input.RightTrigger;
        L2ValText.Text = $"L2: {(int)Math.Round(input.LeftTrigger / 255.0 * 100)}%";
        R2ValText.Text = $"R2: {(int)Math.Round(input.RightTrigger / 255.0 * 100)}%";

        // Touchpad 2-Finger XY
        double tpW = Math.Max(140, TouchpadCanvas.ActualWidth);
        double tpH = Math.Max(56, TouchpadCanvas.ActualHeight);
        UpdateTouchDot(TouchDot0, input.Touch0, tpW, tpH);
        UpdateTouchDot(TouchDot1, input.Touch1, tpW, tpH);

        GyroReadoutText.Text = $"Gyro X:{input.GyroX,6}  Y:{input.GyroY,6}  Z:{input.GyroZ,6}";
    }

    private static void UpdateTouchDot(Ellipse dot, NovaSense.Core.Protocol.TouchPoint tp, double w, double h)
    {
        if (!tp.Active)
        {
            dot.Visibility = Visibility.Collapsed;
            return;
        }
        dot.Visibility = Visibility.Visible;
        double x = (tp.X / (double)NovaSense.Core.Protocol.DualSenseInputState.TouchpadMaxX) * (w - 14);
        double y = (tp.Y / (double)NovaSense.Core.Protocol.DualSenseInputState.TouchpadMaxY) * (h - 14);
        Canvas.SetLeft(dot, Math.Clamp(x, 0, w - 14));
        Canvas.SetTop(dot, Math.Clamp(y, 0, h - 14));
    }

    private void RebuildProfileList()
    {
        if (ProfileListPanel == null) return;
        ProfileListPanel.Children.Clear();

        if (_bridge.Settings.Profiles.Count == 0)
        {
            ProfileListPanel.Children.Add(new TextBlock
            {
                Text = "No per-app profiles yet. Add one above to auto-switch lightbar, triggers, or trackpad mode when an app is focused.",
                FontSize = 12,
                Foreground = (Brush)FindResource("TextMuted"),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var profile in _bridge.Settings.Profiles.ToList())
        {
            var card = new Border
            {
                Background = (Brush)FindResource("CardAltBrush"),
                BorderBrush = (Brush)FindResource("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var toggle = new CheckBox
            {
                IsChecked = profile.Enabled,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            toggle.Checked += (_, _) => { profile.Enabled = true; _bridge.Settings.Save(); _bridge.NotifySettingsChanged(); };
            toggle.Unchecked += (_, _) => { profile.Enabled = false; _bridge.Settings.Save(); _bridge.NotifySettingsChanged(); };
            Grid.SetColumn(toggle, 0);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = $"{profile.Name}  ({profile.NormalizedProcessName}.exe)", FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            var tags = new List<string>
            {
                $"Trackpad: {(profile.TouchpadMouseEnabled == true ? "ON" : "OFF")}",
                $"Gyro: {(profile.GyroMouseEnabled == true ? (profile.GyroOutputMode?.ToString() ?? "ON") : "OFF")}"
            };
            if (profile.HapticsGain.HasValue)
                tags.Add($"Haptics: {(int)Math.Round(profile.HapticsGain.Value * 100)}%");
            if (profile.AudioToHapticsEnabled == true)
                tags.Add("Audio→Haptics: ON");
            if (profile.EnableXInputFallback == true)
                tags.Add("XInput: ON");
            tags.Add($"L2/R2: {profile.LeftTriggerPreset?.ToString() ?? "Default"}/{profile.RightTriggerPreset?.ToString() ?? "Default"}");
            info.Children.Add(new TextBlock { Text = string.Join(" • ", tags), FontSize = 11, Foreground = (Brush)FindResource("TextSecondary"), TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(info, 1);

            var delBtn = new Button
            {
                Content = "Remove",
                Style = (Style)FindResource("DangerButton"),
                Padding = new Thickness(10, 4, 10, 4)
            };
            delBtn.Click += (_, _) =>
            {
                _bridge.Settings.Profiles.Remove(profile);
                _bridge.Settings.Save();
                _bridge.NotifySettingsChanged();
                RebuildProfileList();
            };
            Grid.SetColumn(delBtn, 2);

            grid.Children.Add(toggle);
            grid.Children.Add(info);
            grid.Children.Add(delBtn);
            card.Child = grid;
            ProfileListPanel.Children.Add(card);
        }
    }

    private void RefreshDriverHealth()
    {
        var report = DriverHealthChecker.Check();
        UsbIpHealthDot.Fill = new SolidColorBrush(report.UsbIpInstalled ? Color.FromRgb(52, 211, 153) : Color.FromRgb(251, 113, 133));
        UsbIpHealthText.Text = $"usbip-win2: {report.UsbIpDetails}";
        HidHideHealthDot.Fill = new SolidColorBrush(
            report.HidHideInstalled && !report.NeedsReboot ? Color.FromRgb(52, 211, 153)
            : report.HidHideInstalled ? Color.FromRgb(251, 191, 36)
            : Color.FromRgb(251, 113, 133));
        HidHideHealthText.Text = $"HidHide: {report.HidHideDetails}";
        ViGEmHealthDot.Fill = new SolidColorBrush(report.ViGEmInstalled ? Color.FromRgb(52, 211, 153) : Color.FromRgb(100, 114, 143));
        ViGEmHealthText.Text = $"ViGEmBus (Optional): {report.ViGEmDetails}";
        DotNetHealthText.Text = $".NET Runtime: {report.DotNetVersion}";

        if (MissingDriversBanner != null)
        {
            if (!report.AllInstalled)
            {
                MissingDriversBanner.Visibility = Visibility.Visible;
                MissingDriversTitleText.Text = $"Required Drivers Missing ({report.MissingSummary})";
                MissingDriversDescText.Text = "Wireless USB HD haptics & adaptive triggers require usbip-win2 and Nefarius HidHide. Click Auto-Install to fetch the official signed installers automatically.";
                BannerInstallDriversBtn.Content = "Auto-Install Drivers";
            }
            else if (report.NeedsReboot)
            {
                MissingDriversBanner.Visibility = Visibility.Visible;
                MissingDriversTitleText.Text = "Restart Windows Once to Finish Driver Setup";
                MissingDriversDescText.Text = "Drivers are installed on disk, but Windows needs a single reboot to activate the HidHide kernel driver.";
                BannerInstallDriversBtn.Content = "Driver Setup…";
            }
            else
            {
                MissingDriversBanner.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void CheckAndPromptMissingDriversOnFirstShow()
    {
        if (_driverPromptChecked) return;
        _driverPromptChecked = true;

        var report = DriverHealthChecker.Check();
        RefreshDriverHealth();

        if (!report.AllInstalled && !_bridge.Settings.SkipDriverSetupPrompt)
        {
            OpenDriverSetupDialog(forceReinstall: false);
        }
    }

    private void OpenDriverSetupDialog(bool forceReinstall)
    {
        var dlg = new DriverSetupWindow(autoStartInstall: false, forceReinstall: forceReinstall, settings: _bridge.Settings)
        {
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dlg.ShowDialog();
        RefreshDriverHealth();

        var elevatedProc = dlg.LaunchedElevatedProcess;
        if (elevatedProc != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await elevatedProc.WaitForExitAsync().ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    elevatedProc.Dispose();
                    _ = Dispatcher.BeginInvoke(RefreshDriverHealth);
                }
            });
        }
    }

    // ==================== EVENT HANDLERS ====================

    private void OnHapticsGainChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double val = sender == AudioHapticsGainSlider ? AudioHapticsGainSlider.Value : HapticsGainSlider.Value;
        string pct = $"{(int)Math.Round(val * 100)}%";
        if (HapticsGainVal != null) HapticsGainVal.Text = pct;
        if (AudioHapticsGainVal != null) AudioHapticsGainVal.Text = pct;
        if (_loading) return;
        _loading = true;
        if (HapticsGainSlider != null && sender != HapticsGainSlider) HapticsGainSlider.Value = val;
        if (AudioHapticsGainSlider != null && sender != AudioHapticsGainSlider) AudioHapticsGainSlider.Value = val;
        _loading = false;
        _bridge.Settings.HapticsGain = Math.Round(val, 2);
        _bridge.Settings.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnTestHapticsClick(object sender, RoutedEventArgs e)
    {
        _bridge.TriggerHapticsTestPulse();
    }

    private void OnSpeakerVolumeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int pct = Math.Clamp((int)Math.Round(SpeakerVolumeSlider.Value), 0, 100);
        if (SpeakerVolumeVal != null)
            SpeakerVolumeVal.Text = pct <= 0 ? "Muted" : $"{pct}%";
        if (_loading) return;
        _bridge.Settings.SpeakerVolumePercent = pct;
        _bridge.Settings.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnSpeakerAudioOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.SpeakerGainAuto = SpeakerGainAutoCheck.IsChecked == true;
        s.HeadphonesOnlyAudio = HeadphonesOnlyCheck.IsChecked == true;
        SpeakerGainSlider.IsEnabled = !s.SpeakerGainAuto;
        SpeakerGainSlider.Opacity = s.SpeakerGainAuto ? 0.45 : 1.0;
        SpeakerGainVal.Text = s.SpeakerGainAuto ? "Auto" : $"Lv {s.SpeakerManualGain}";
        s.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnSpeakerGainSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int lv = (int)Math.Round(SpeakerGainSlider.Value);
        if (SpeakerGainVal != null && SpeakerGainAutoCheck != null)
            SpeakerGainVal.Text = SpeakerGainAutoCheck.IsChecked == true ? "Auto" : $"Lv {lv}";
        if (_loading) return;
        _bridge.Settings.SpeakerManualGain = lv;
        _bridge.Settings.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnQuickToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.TouchpadMouseEnabled = QuickTouchpadCheck.IsChecked == true;
        s.GyroMouseEnabled = QuickGyroCheck.IsChecked == true;
        s.SyncWindowsMicMute = QuickMicSyncCheck.IsChecked == true;
        s.EnableAudioHaptics = QuickAudioHapticsCheck.IsChecked == true;
        s.AudioToHapticsEnabled = QuickAudioToHapticsCheck.IsChecked == true;
        bool wantXInput = QuickXInputCheck.IsChecked == true;
        if (wantXInput && !s.EnableXInputFallback && !NovaSense.Core.VirtualPad.ViGEmXInputBridge.IsDriverInstalled())
        {
            ((App)System.Windows.Application.Current).ShowTrayNotification(
                "ViGEmBus Required for XInput Fallback",
                "Install Nefarius ViGEmBus (free open-source driver) to use Xbox 360 fallback in older games.");
        }
        s.EnableXInputFallback = wantXInput;
        s.Save();
        SyncFromSettings();
        _bridge.NotifySettingsChanged();
    }

    private void OnLightSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        if (LightModeCombo.SelectedItem is LightbarMode lm) s.LightbarMode = lm;
        if (PlayerLedCombo.SelectedItem is PlayerLedMode pm) s.PlayerLedMode = pm;
        s.YieldToGameLightbar = YieldToGameCheck.IsChecked == true;
        s.YieldToGamePlayerLeds = YieldPlayerLedsCheck.IsChecked == true;
        s.LightbarColorCalibration = LightCalibCheck.IsChecked == true;
        s.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnLightSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.LightbarR = (byte)Math.Round(RedSlider.Value);
        s.LightbarG = (byte)Math.Round(GreenSlider.Value);
        s.LightbarB = (byte)Math.Round(BlueSlider.Value);
        s.LightbarBrightness = (int)Math.Round(BrightnessSlider.Value);
        s.BreathingSpeedHz = SpeedSlider.Value;
        s.RainbowSpeedHz = Math.Clamp(SpeedSlider.Value * 0.28, 0.05, 1.0);
        UpdateLightLabels();
        s.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnColorPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        var parts = tag.Split(',');
        if (parts.Length != 3) return;
        byte r = byte.Parse(parts[0]), g = byte.Parse(parts[1]), b = byte.Parse(parts[2]);

        _loading = true;
        RedSlider.Value = r;
        GreenSlider.Value = g;
        BlueSlider.Value = b;
        if (_bridge.Settings.LightbarMode is not (LightbarMode.Breathing or LightbarMode.AudioReactive))
            LightModeCombo.SelectedItem = LightbarMode.Solid;
        _loading = false;

        var s = _bridge.Settings;
        if (LightModeCombo.SelectedItem is LightbarMode lm) s.LightbarMode = lm;
        s.LightbarR = r;
        s.LightbarG = g;
        s.LightbarB = b;
        UpdateLightLabels();
        s.Save();
        _bridge.NotifySettingsChanged();
    }

    private void UpdateLightLabels()
    {
        if (RedVal == null || GreenVal == null || BlueVal == null || BrightnessVal == null || SpeedVal == null) return;
        RedVal.Text = ((int)RedSlider.Value).ToString();
        GreenVal.Text = ((int)GreenSlider.Value).ToString();
        BlueVal.Text = ((int)BlueSlider.Value).ToString();
        BrightnessVal.Text = $"{(int)BrightnessSlider.Value}%";
        SpeedVal.Text = $"{SpeedSlider.Value:0.00}Hz";
    }

    private void OnTriggerSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.YieldToGameTriggers = YieldTriggersCheck.IsChecked == true;
        s.LinkTriggers = LinkTriggersCheck.IsChecked == true;
        if (LeftTriggerCombo.SelectedItem is TriggerEffectPreset lp) s.LeftTriggerPreset = lp;
        if (RightTriggerCombo.SelectedItem is TriggerEffectPreset rp) s.RightTriggerPreset = s.LinkTriggers ? s.LeftTriggerPreset : rp;
        RightTriggerCard.Opacity = s.LinkTriggers ? 0.55 : 1.0;
        RightTriggerCard.IsEnabled = !s.LinkTriggers;
        s.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnTriggerSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.LeftTriggerStart = (int)Math.Round(LeftTrigStartSlider.Value);
        s.LeftTriggerStrength = (int)Math.Round(LeftTrigStrSlider.Value);
        s.RightTriggerStart = s.LinkTriggers ? s.LeftTriggerStart : (int)Math.Round(RightTrigStartSlider.Value);
        s.RightTriggerStrength = s.LinkTriggers ? s.LeftTriggerStrength : (int)Math.Round(RightTrigStrSlider.Value);
        s.TriggerVibrationHz = (int)Math.Round(TriggerHzSlider.Value);
        s.AdaptiveTriggerIntensityPercent = (int)Math.Round(TriggerIntensitySlider.Value);
        UpdateTriggerLabels();
        s.Save();
        _bridge.NotifySettingsChanged();
    }

    private void UpdateTriggerLabels()
    {
        if (LeftTrigStartVal == null || TriggerHzVal == null || TriggerIntensityVal == null) return;
        LeftTrigStartVal.Text = ((int)LeftTrigStartSlider.Value).ToString();
        LeftTrigStrVal.Text = ((int)LeftTrigStrSlider.Value).ToString();
        RightTrigStartVal.Text = ((int)RightTrigStartSlider.Value).ToString();
        RightTrigStrVal.Text = ((int)RightTrigStrSlider.Value).ToString();
        TriggerHzVal.Text = $"{(int)TriggerHzSlider.Value} Hz";
        TriggerIntensityVal.Text = $"{(int)TriggerIntensitySlider.Value}%";
    }

    private void OnTestTriggersClick(object sender, RoutedEventArgs e) => _bridge.TriggerTestPulse();

    private void OnStickSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        if (LeftCurveCombo.SelectedItem is StickResponseCurve lc) s.LeftStickCurve = lc;
        if (RightCurveCombo.SelectedItem is StickResponseCurve rc) s.RightStickCurve = rc;
        s.Save();
    }

    private void OnStickSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.LeftStickDeadzone = LeftDzSlider.Value;
        s.LeftStickAntiDeadzone = LeftAntiDzSlider.Value;
        s.RightStickDeadzone = RightDzSlider.Value;
        s.RightStickAntiDeadzone = RightAntiDzSlider.Value;
        UpdateStickLabels();
        s.Save();
    }

    private void UpdateStickLabels()
    {
        if (LeftDzVal == null || RightAntiDzVal == null) return;
        string lDz = $"{(int)Math.Round(LeftDzSlider.Value * 100)}%";
        string lAdz = $"{(int)Math.Round(LeftAntiDzSlider.Value * 100)}%";
        string rDz = $"{(int)Math.Round(RightDzSlider.Value * 100)}%";
        string rAdz = $"{(int)Math.Round(RightAntiDzSlider.Value * 100)}%";
        LeftDzVal.Text = lDz;
        LeftAntiDzVal.Text = lAdz;
        RightDzVal.Text = rDz;
        RightAntiDzVal.Text = rAdz;
        if (DiagLeftDzVal != null)
        {
            DiagLeftDzVal.Text = lDz;
            DiagLeftAntiDzVal.Text = lAdz;
            DiagRightDzVal.Text = rDz;
            DiagRightAntiDzVal.Text = rAdz;
        }
    }

    private void UpdateDiagTriggerLabels()
    {
        if (DiagTrigStrVal == null || DiagTrigHzVal == null) return;
        DiagTrigStrVal.Text = ((int)DiagTrigStrSlider.Value).ToString();
        DiagTrigHzVal.Text = $"{(int)DiagTrigHzSlider.Value}Hz";
    }

    private void OnDiagStickSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.LeftStickDeadzone = DiagLeftDzSlider.Value;
        s.LeftStickAntiDeadzone = DiagLeftAntiDzSlider.Value;
        s.RightStickDeadzone = DiagRightDzSlider.Value;
        s.RightStickAntiDeadzone = DiagRightAntiDzSlider.Value;
        _loading = true;
        LeftDzSlider.Value = s.LeftStickDeadzone;
        LeftAntiDzSlider.Value = s.LeftStickAntiDeadzone;
        RightDzSlider.Value = s.RightStickDeadzone;
        RightAntiDzSlider.Value = s.RightStickAntiDeadzone;
        _loading = false;
        UpdateStickLabels();
        s.Save();
    }

    private void OnDiagStickCurveChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        if (DiagLeftCurveCombo.SelectedItem is StickResponseCurve lc) s.LeftStickCurve = lc;
        if (DiagRightCurveCombo.SelectedItem is StickResponseCurve rc) s.RightStickCurve = rc;
        _loading = true;
        LeftCurveCombo.SelectedItem = s.LeftStickCurve;
        RightCurveCombo.SelectedItem = s.RightStickCurve;
        _loading = false;
        s.Save();
    }

    private void OnDiagTriggerChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        if (DiagTriggerPresetCombo.SelectedItem is TriggerEffectPreset p)
        {
            s.LeftTriggerPreset = p;
            s.RightTriggerPreset = p;
            s.LinkTriggers = true;
        }
        s.Save();
        SyncFromSettings();
        _bridge.NotifySettingsChanged();
    }

    private void OnDiagTriggerSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        int str = (int)Math.Round(DiagTrigStrSlider.Value);
        int hz = (int)Math.Round(DiagTrigHzSlider.Value);
        s.LeftTriggerStrength = str;
        s.RightTriggerStrength = str;
        s.TriggerVibrationHz = hz;
        _loading = true;
        LeftTrigStrSlider.Value = str;
        RightTrigStrSlider.Value = str;
        TriggerHzSlider.Value = hz;
        _loading = false;
        UpdateTriggerLabels();
        UpdateDiagTriggerLabels();
        s.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnReleaseTriggersClick(object sender, RoutedEventArgs e)
    {
        var s = _bridge.Settings;
        s.LeftTriggerPreset = TriggerEffectPreset.Off;
        s.RightTriggerPreset = TriggerEffectPreset.Off;
        s.Save();
        SyncFromSettings();
        _bridge.NotifySettingsChanged();
    }

    private void OnTouchpadSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.TouchpadMouseEnabled = TouchpadEnabledCheck.IsChecked == true;
        s.TapToClick = TapToClickCheck.IsChecked == true;
        s.TapAndDrag = TapAndDragCheck.IsChecked == true;
        s.TwoFingerRightClick = TwoFingerRightClickCheck.IsChecked == true;
        s.TwoFingerScroll = TwoFingerScrollCheck.IsChecked == true;
        s.NaturalScroll = NaturalScrollCheck.IsChecked == true;
        s.RightZonePhysicalClick = RightZoneClickCheck.IsChecked == true;
        s.SuppressTouchpadInGames = SuppressInGamesCheck.IsChecked == true;
        s.EnableToggleChord = ToggleChordCheck.IsChecked == true;
        s.Save();
        QuickTouchpadCheck.IsChecked = s.TouchpadMouseEnabled;
        _bridge.NotifySettingsChanged();
    }

    private void OnTouchpadSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.CursorSensitivity = CursorSensSlider.Value;
        s.ScrollSensitivity = ScrollSensSlider.Value;
        CursorSensVal.Text = $"{s.CursorSensitivity:0.00}x";
        ScrollSensVal.Text = $"{s.ScrollSensitivity:0.00}x";
        s.Save();
    }

    private void OnGyroSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.GyroMouseEnabled = GyroEnabledCheck.IsChecked == true;
        if (GyroOutputCombo.SelectedItem is GyroOutputMode om) s.GyroOutputMode = om;
        if (GyroActivationCombo.SelectedItem is GyroActivationMode gm) s.GyroActivation = gm;
        s.GyroWorldSpaceYaw = GyroWorldSpaceCheck.IsChecked == true;
        bool isStickMode = s.GyroOutputMode == GyroOutputMode.RightStick;
        GyroAntiDzSlider.IsEnabled = isStickMode;
        GyroAntiDzLabel.Opacity = isStickMode ? 1.0 : 0.45;
        GyroAntiDzVal.Opacity = isStickMode ? 1.0 : 0.45;
        s.Save();
        QuickGyroCheck.IsChecked = s.GyroMouseEnabled;
        _bridge.NotifySettingsChanged();
    }

    private void OnGyroSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.GyroSensitivityX = GyroSensXSlider.Value;
        s.GyroSensitivityY = GyroSensYSlider.Value;
        s.GyroSmoothing = GyroSmoothSlider.Value;
        s.GyroDeadzone = GyroDzSlider.Value;
        s.GyroStickAntiDeadzone = GyroAntiDzSlider.Value;
        UpdateGyroLabels();
        s.Save();
    }

    private void UpdateGyroLabels()
    {
        if (GyroSensXVal == null || GyroDzVal == null || GyroAntiDzVal == null) return;
        GyroSensXVal.Text = $"{GyroSensXSlider.Value:0.0}x";
        GyroSensYVal.Text = $"{GyroSensYSlider.Value:0.0}x";
        GyroSmoothVal.Text = $"{(int)Math.Round(GyroSmoothSlider.Value * 100)}%";
        GyroDzVal.Text = $"{(int)Math.Round(GyroDzSlider.Value)}";
        GyroAntiDzVal.Text = $"{(int)Math.Round(GyroAntiDzSlider.Value * 100)}%";
    }

    private void OnCalibrateGyroClick(object sender, RoutedEventArgs e)
    {
        if (!_bridge.CalibrateGyroOnDesk())
        {
            GyroCalStatusText.Text = "Connect a DualSense controller first.";
        }
    }

    private void OnOpenStickCalibrationStudioClick(object sender, RoutedEventArgs e)
    {
        var studio = new StickCalibrationWindow(_bridge)
        {
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        studio.ShowDialog();
        ApplyStatus(_bridge.CurrentStatus);
    }

    private void OnResetSticksClick(object sender, RoutedEventArgs e)
    {
        _bridge.ResetStickCenterCalibration();
        ApplyStatus(_bridge.CurrentStatus);
    }

    private void OnPowerSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || IdleOffVal == null) return;
        int mins = (int)Math.Round(IdleOffSlider.Value);
        _bridge.Settings.IdleAutoOffMinutes = mins;
        IdleOffVal.Text = mins == 0 ? "Off" : $"{mins} min";
        _bridge.Settings.Save();
    }

    private void OnShortcutSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.EnablePowerOffChord = PowerOffChordCheck.IsChecked == true;
        s.SyncWindowsMicMute = SyncMicCheck.IsChecked == true;
        if (MicModeCombo.SelectedItem is MicButtonMode mm) s.MicButtonMode = mm;
        if (MicTriggerCombo.SelectedItem is MicTriggerSource mt) s.MicTriggerButton = mt;
        if (PttKeyCombo.SelectedItem is PushToTalkKeyChoice pk) s.PushToTalkKey = pk;
        PttKeyPanel.IsEnabled = s.MicButtonMode == MicButtonMode.PushToTalkKey;
        PttKeyPanel.Opacity = s.MicButtonMode == MicButtonMode.PushToTalkKey ? 1.0 : 0.45;
        if (MicLedStyleCombo.SelectedItem is MicMuteLedStyle st) s.MicMuteLedStyle = st;
        s.EnableMediaShortcuts = MediaShortcutsCheck.IsChecked == true;
        s.BlockEdgeProfileSwitching = EdgeProfileLockShortcutsCheck.IsChecked == true;
        s.EnableCustomKeybinds = CustomKeybindsCheck.IsChecked == true;
        s.Save();
        _loading = true;
        QuickMicSyncCheck.IsChecked = s.SyncWindowsMicMute;
        BlockEdgeProfileSwitchCheck.IsChecked = s.BlockEdgeProfileSwitching;
        _loading = false;
        _bridge.NotifySettingsChanged();
    }

    private void RebuildKeybindList()
    {
        if (KeybindListPanel == null) return;
        KeybindListPanel.Children.Clear();

        var chords = Enum.GetValues<ControllerChord>();
        var actions = Enum.GetValues<KeybindAction>();

        foreach (var bind in _bridge.Settings.Keybinds.ToList())
        {
            var card = new Border
            {
                Background = (Brush)FindResource("CardAltBrush"),
                BorderBrush = (Brush)FindResource("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(165) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var enabledChk = new CheckBox
            {
                IsChecked = bind.Enabled,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            enabledChk.Checked += (_, _) => { bind.Enabled = true; _bridge.Settings.Save(); };
            enabledChk.Unchecked += (_, _) => { bind.Enabled = false; _bridge.Settings.Save(); };
            Grid.SetColumn(enabledChk, 0);

            var chordBox = new System.Windows.Controls.ComboBox
            {
                ItemsSource = chords,
                SelectedItem = bind.Chord,
                VerticalAlignment = VerticalAlignment.Center
            };
            chordBox.SelectionChanged += (_, _) =>
            {
                if (chordBox.SelectedItem is ControllerChord c) { bind.Chord = c; _bridge.Settings.Save(); }
            };
            Grid.SetColumn(chordBox, 1);

            var arrow = new TextBlock
            {
                Text = "→",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("TextMuted")
            };
            Grid.SetColumn(arrow, 2);

            var actionBox = new System.Windows.Controls.ComboBox
            {
                ItemsSource = actions,
                SelectedItem = bind.Action,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            actionBox.SelectionChanged += (_, _) =>
            {
                if (actionBox.SelectedItem is KeybindAction a) { bind.Action = a; _bridge.Settings.Save(); }
            };
            Grid.SetColumn(actionBox, 3);

            var holdChk = new CheckBox
            {
                Content = "Hold 1s",
                IsChecked = bind.HoldToTrigger,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Require holding the chord for 1 second to prevent accidental presses (recommended for Alt+F4)"
            };
            holdChk.Checked += (_, _) => { bind.HoldToTrigger = true; _bridge.Settings.Save(); };
            holdChk.Unchecked += (_, _) => { bind.HoldToTrigger = false; _bridge.Settings.Save(); };
            Grid.SetColumn(holdChk, 4);

            var delBtn = new Button
            {
                Content = "✕",
                Style = (Style)FindResource("DangerButton"),
                Padding = new Thickness(9, 4, 9, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            delBtn.Click += (_, _) =>
            {
                _bridge.Settings.Keybinds.Remove(bind);
                _bridge.Settings.Save();
                RebuildKeybindList();
            };
            Grid.SetColumn(delBtn, 5);

            row.Children.Add(enabledChk);
            row.Children.Add(chordBox);
            row.Children.Add(arrow);
            row.Children.Add(actionBox);
            row.Children.Add(holdChk);
            row.Children.Add(delBtn);
            card.Child = row;
            KeybindListPanel.Children.Add(card);
        }
    }

    private void OnAddKeybindClick(object sender, RoutedEventArgs e)
    {
        var used = _bridge.Settings.Keybinds.Select(k => k.Chord).ToHashSet();
        var nextChord = Enum.GetValues<ControllerChord>().FirstOrDefault(c => !used.Contains(c));
        _bridge.Settings.Keybinds.Add(new ControllerKeybind
        {
            Chord = nextChord,
            Action = KeybindAction.AltEnterFullscreen,
            HoldToTrigger = false,
            Enabled = true
        });
        _bridge.Settings.Save();
        RebuildKeybindList();
    }

    private void OnResetKeybindsClick(object sender, RoutedEventArgs e)
    {
        _bridge.Settings.Keybinds = NovaSettings.CreateDefaultKeybinds();
        _bridge.Settings.Save();
        RebuildKeybindList();
    }

    private void OnMultiPadSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (MultiPadPolicyCombo.SelectedItem is MultiPadAudioPolicy pol)
            _bridge.Settings.MultiPadAudioPolicy = pol;
        _bridge.Settings.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnMultiPadSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || MaxPadsVal == null) return;
        int max = (int)Math.Round(MaxPadsSlider.Value);
        _bridge.Settings.MaxControllers = max;
        MaxPadsVal.Text = max.ToString();
        _bridge.Settings.Save();
    }

    private void OnProfileToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _bridge.Settings.EnableAutoProfiles = AutoProfilesCheck.IsChecked == true;
        _bridge.Settings.Save();
        _bridge.NotifySettingsChanged();
    }

    private void RefreshRunningAppsList()
    {
        if (RunningAppsCombo == null) return;
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "novasense", "explorer", "textinputhost", "applicationframehost", "shellexperiencehost", "searchhost"
        };
        var items = new List<string>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero && !string.IsNullOrWhiteSpace(p.ProcessName) && !skip.Contains(p.ProcessName))
                    {
                        string title = p.MainWindowTitle;
                        string entry = string.IsNullOrWhiteSpace(title)
                            ? p.ProcessName
                            : $"{p.ProcessName} — {(title.Length > 34 ? title[..34] + "…" : title)}";
                        items.Add(entry);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        items = items.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        _loading = true;
        RunningAppsCombo.ItemsSource = items;
        RunningAppsCombo.SelectedIndex = -1;
        _loading = false;
    }

    private void OnRefreshRunningAppsClick(object sender, RoutedEventArgs e) => RefreshRunningAppsList();

    private void OnRunningAppSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || RunningAppsCombo.SelectedItem is not string chosen || string.IsNullOrWhiteSpace(chosen))
            return;
        int sep = chosen.IndexOf(" — ", StringComparison.Ordinal);
        string proc = sep > 0 ? chosen[..sep].Trim() : chosen.Trim();
        string title = sep > 0 ? chosen[(sep + 3)..].Trim().TrimEnd('…') : proc;
        NewProfileProcBox.Text = proc;
        NewProfileNameBox.Text = string.IsNullOrWhiteSpace(title) ? proc : title;
    }

    private void OnAddProfileClick(object sender, RoutedEventArgs e)
    {
        string proc = NewProfileProcBox.Text.Trim();
        string name = string.IsNullOrWhiteSpace(NewProfileNameBox.Text) ? proc : NewProfileNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(proc)) return;

        var s = _bridge.Settings;
        s.Profiles.Add(new AppProfile
        {
            Name = name,
            ProcessName = proc,
            Enabled = true,
            TouchpadMouseEnabled = s.TouchpadMouseEnabled,
            GyroMouseEnabled = s.GyroMouseEnabled,
            GyroOutputMode = s.GyroOutputMode,
            GyroActivation = s.GyroActivation,
            GyroSensitivityX = s.GyroSensitivityX,
            GyroSensitivityY = s.GyroSensitivityY,
            LightbarMode = s.LightbarMode,
            LightbarR = s.LightbarR,
            LightbarG = s.LightbarG,
            LightbarB = s.LightbarB,
            YieldToGameLightbar = s.YieldToGameLightbar,
            YieldToGamePlayerLeds = s.YieldToGamePlayerLeds,
            LeftTriggerPreset = s.LeftTriggerPreset,
            RightTriggerPreset = s.RightTriggerPreset,
            YieldToGameTriggers = s.YieldToGameTriggers,
            AdaptiveTriggerIntensityPercent = s.AdaptiveTriggerIntensityPercent,
            LeftStickCurve = s.LeftStickCurve,
            RightStickCurve = s.RightStickCurve,
            HapticsGain = s.HapticsGain,
            AudioToHapticsEnabled = s.AudioToHapticsEnabled,
            EnableXInputFallback = s.EnableXInputFallback
        });
        s.Save();
        RebuildProfileList();
        _bridge.NotifySettingsChanged();
    }

    private void OnLoopbackGainChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LoopbackGainVal != null)
            LoopbackGainVal.Text = $"{(int)Math.Round(LoopbackGainSlider.Value * 100)}%";
        if (_loading) return;
        _bridge.Settings.AudioToHapticsGain = Math.Round(LoopbackGainSlider.Value, 2);
        _bridge.Settings.Save();
        _bridge.NotifySettingsChanged();
    }

    private void OnSystemSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = _bridge.Settings;
        s.EnableAudioHaptics = AudioHapticsCheck.IsChecked == true;
        s.AudioToHapticsEnabled = AudioToHapticsCheck.IsChecked == true;
        s.EnableRumbleSynth = RumbleSynthCheck.IsChecked == true;
        s.PreventDefaultAudioSteal = PreventAudioStealCheck.IsChecked == true;
        bool wantXInput = XInputFallbackCheck.IsChecked == true;
        if (wantXInput && !s.EnableXInputFallback && !NovaSense.Core.VirtualPad.ViGEmXInputBridge.IsDriverInstalled())
        {
            ((App)System.Windows.Application.Current).ShowTrayNotification(
                "ViGEmBus Required for XInput Fallback",
                "Install Nefarius ViGEmBus (free open-source driver) to use Xbox 360 fallback in older games.");
        }
        s.EnableXInputFallback = wantXInput;
        s.SpoofEdgeAsStandardDualSense = SpoofEdgeCheck.IsChecked == true;
        s.BlockEdgeProfileSwitching = BlockEdgeProfileSwitchCheck.IsChecked == true;
        s.EnableHidHide = HidHideCheck.IsChecked == true;
        s.Realtime1000Hz = RealtimeHzCheck.IsChecked == true;
        s.LowBatteryAlert = LowBatteryAlertCheck.IsChecked == true;
        s.StartMinimizedToTray = StartMinCheck.IsChecked == true;
        s.AutoUpdateEnabled = AutoUpdateCheck.IsChecked == true;
        s.Save();
        _loading = true;
        QuickAudioHapticsCheck.IsChecked = s.EnableAudioHaptics;
        QuickAudioToHapticsCheck.IsChecked = s.AudioToHapticsEnabled;
        QuickXInputCheck.IsChecked = s.EnableXInputFallback;
        EdgeProfileLockShortcutsCheck.IsChecked = s.BlockEdgeProfileSwitching;
        _loading = false;
        _bridge.NotifySettingsChanged();
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool enabled = sender == QuickAutoStartCheck
            ? QuickAutoStartCheck.IsChecked == true
            : AutoStartCheck.IsChecked == true;
        StartupRegistry.SetEnabled(enabled);
        _bridge.Settings.AutoStartWithWindows = enabled;
        _bridge.Settings.Save();
        _loading = true;
        QuickAutoStartCheck.IsChecked = enabled;
        AutoStartCheck.IsChecked = enabled;
        _loading = false;
    }

    private void OnPowerOffPadClick(object sender, RoutedEventArgs e) => _bridge.PowerOffSlot();
    private void OnPowerOffAllClick(object sender, RoutedEventArgs e) => _bridge.PowerOffAll();
    private void OnRecheckDriversClick(object sender, RoutedEventArgs e) => RefreshDriverHealth();
    private void OnHideToTrayClick(object sender, RoutedEventArgs e) => Hide();

    private void OnOpenKofiClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://ko-fi.com/C0S12CWDPD") { UseShellExecute = true });
        }
        catch { }
    }

    private void OnRunDriverSetupClick(object sender, RoutedEventArgs e)
    {
        OpenDriverSetupDialog(forceReinstall: false);
    }

    public void StartStartupUpdateCheck()
    {
        // Always perform a lightweight startup check (4s after launch):
        // - If AutoUpdateEnabled is OFF (default): pop up a notification + show the 1-click Update banner/button.
        // - If AutoUpdateEnabled is ON: seamlessly download, verify SHA-256, and apply automatically.
        _ = Task.Run(async () =>
        {
            await Task.Delay(4000).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() => _ = CheckAndHandleUpdateAsync(userInitiated: false));
        });
    }

    public void TriggerManualUpdateCheck() => _ = CheckAndHandleUpdateAsync(userInitiated: true);

    private void OnCheckUpdatesClick(object sender, RoutedEventArgs e) => _ = CheckAndHandleUpdateAsync(userInitiated: true);

    private async Task CheckAndHandleUpdateAsync(bool userInitiated)
    {
        if (_updateInProgress)
            return;

        if (_stagedUpdate != null)
        {
            ApplyStagedUpdateNow(_stagedUpdate);
            return;
        }

        _updateInProgress = true;
        try
        {
            AppUpdateInfo? latest = _availableUpdate;

            if (latest == null || !userInitiated)
            {
                if (userInitiated)
                {
                    SidebarUpdateBtn.IsEnabled = false;
                    SidebarUpdateBtn.Content = "Checking for updates…";
                }

                var check = await AppUpdater.CheckForUpdateAsync();
                if (!check.UpdateAvailable || check.Latest == null)
                {
                    _availableUpdate = null;
                    if (userInitiated)
                    {
                        string label = !string.IsNullOrWhiteSpace(check.ErrorMessage)
                            ? "Update Check Failed"
                            : $"✓  Up to Date ({AppUpdater.CurrentVersionString})";
                        SidebarUpdateBtn.Content = label;
                        SidebarUpdateBtn.IsEnabled = true;
                        _ = ResetUpdateButtonLabelAfterDelayAsync(4000);
                    }
                    else if (string.IsNullOrWhiteSpace(check.ErrorMessage))
                    {
                        NovaLog.Info($"Startup update check: NovaSense {AppUpdater.CurrentVersionString} is up to date.");
                    }
                    return;
                }

                latest = check.Latest;
                _availableUpdate = latest;
            }

            // Default behavior on startup when AutoUpdateEnabled is OFF:
            // Show notification popup + highlight 1-click Update button & Overview banner without auto-downloading!
            if (!userInitiated && !_bridge.Settings.AutoUpdateEnabled)
            {
                NovaLog.Info($"Update available: {latest.TagName} (current {AppUpdater.CurrentVersionString}).");
                UpdateBanner.Visibility = Visibility.Visible;
                UpdateBannerTitleText.Text = $"NovaSense {latest.TagName} is Available!";
                UpdateBannerDescText.Text = $"You are running {AppUpdater.CurrentVersionString}. Click Update & Restart to download, SHA-256 verify, and apply seamlessly.";
                UpdateBannerProgress.Visibility = Visibility.Collapsed;
                UpdateBannerActionBtn.IsEnabled = true;
                UpdateBannerActionBtn.Content = $"Update to {latest.TagName}";
                SidebarUpdateBtn.IsEnabled = true;
                SidebarUpdateBtn.Style = (Style)FindResource("PrimaryButton");
                SidebarUpdateBtn.Content = $"✦  Update to {latest.TagName}";

                if (System.Windows.Application.Current is App app)
                {
                    app.ShowTrayNotification(
                        $"NovaSense {latest.TagName} Available",
                        $"A new version of NovaSense ({latest.TagName}) is ready. Click 'Update to {latest.TagName}' in the app to install.");
                }
                return;
            }

            NovaLog.Info($"Downloading NovaSense update {latest.TagName} (current {AppUpdater.CurrentVersionString})…");

            UpdateBanner.Visibility = Visibility.Visible;
            UpdateBannerTitleText.Text = $"Downloading NovaSense {latest.TagName}…";
            UpdateBannerDescText.Text = "Fetching official GitHub release and verifying SHA-256 integrity.";
            UpdateBannerProgress.Visibility = Visibility.Visible;
            UpdateBannerProgress.IsIndeterminate = false;
            UpdateBannerProgress.Value = 5;
            UpdateBannerActionBtn.IsEnabled = false;
            UpdateBannerActionBtn.Content = "Downloading…";
            SidebarUpdateBtn.IsEnabled = false;
            SidebarUpdateBtn.Content = $"⬇  Updating to {latest.TagName}…";

            var progress = new Progress<AppUpdateProgress>(p =>
            {
                UpdateBannerTitleText.Text = $"Updating to NovaSense {latest.TagName}";
                UpdateBannerDescText.Text = p.Stage;
                UpdateBannerProgress.IsIndeterminate = p.IsIndeterminate;
                UpdateBannerProgress.Value = Math.Clamp(p.Percent, 0, 100);
                SidebarUpdateBtn.Content = p.IsIndeterminate
                    ? $"⬇  Verifying {latest.TagName}…"
                    : $"⬇  {latest.TagName} ({(int)Math.Round(p.Percent)}%)";
            });

            var staged = await AppUpdater.DownloadAndStageAsync(latest, progress);
            _stagedUpdate = staged;

            var snap = _bridge.CurrentStatus;
            bool inActiveGame = snap.IsHapticsStreaming || snap.IsSpeakerStreaming;

            // Seamless auto-apply if user clicked Update, OR if AutoUpdateEnabled is ON while not actively mid-game!
            if (userInitiated || (_bridge.Settings.AutoUpdateEnabled && !inActiveGame))
            {
                UpdateBannerTitleText.Text = $"Applying NovaSense {latest.TagName}…";
                UpdateBannerDescText.Text = staged.Sha256Verified
                    ? "SHA-256 verified! Restarting seamlessly into the new version…"
                    : "Verified package ready! Restarting seamlessly into the new version…";
                UpdateBannerProgress.IsIndeterminate = true;
                SidebarUpdateBtn.Content = $"↻  Restarting ({latest.TagName})…";
                await Task.Delay(350);
                ApplyStagedUpdateNow(staged);
                return;
            }

            // Auto-update opted in while mid-game: keep staged silently & notify so gameplay is never interrupted!
            UpdateBannerTitleText.Text = $"NovaSense {latest.TagName} Ready to Install";
            UpdateBannerDescText.Text = staged.Sha256Verified
                ? "Downloaded and SHA-256 verified in the background. Click Update & Restart whenever you finish your session."
                : "Downloaded and ready in the background. Click Update & Restart whenever you finish your session.";
            UpdateBannerProgress.Visibility = Visibility.Collapsed;
            UpdateBannerActionBtn.IsEnabled = true;
            UpdateBannerActionBtn.Content = $"Install {latest.TagName}";
            SidebarUpdateBtn.IsEnabled = true;
            SidebarUpdateBtn.Style = (Style)FindResource("PrimaryButton");
            SidebarUpdateBtn.Content = $"✦  Install {latest.TagName}";
            if (System.Windows.Application.Current is App app2)
            {
                app2.ShowTrayNotification(
                    $"NovaSense {latest.TagName} Ready",
                    $"Update downloaded & verified. Click 'Install {latest.TagName}' whenever you're done playing.");
            }
        }
        catch (Exception ex)
        {
            NovaLog.Error($"Update failed: {ex.Message}");
            UpdateBanner.Visibility = Visibility.Collapsed;
            SidebarUpdateBtn.IsEnabled = true;
            SidebarUpdateBtn.Content = userInitiated ? "Update Failed — Retry" : "↻  Check for Updates";
            if (userInitiated)
                _ = ResetUpdateButtonLabelAfterDelayAsync(5000);
        }
        finally
        {
            _updateInProgress = false;
        }
    }

    private void ApplyStagedUpdateNow(StagedAppUpdate staged)
    {
        try
        {
            if (System.Windows.Application.Current is App app)
                app.ApplyStagedUpdateAndRestart(staged);
        }
        catch (Exception ex)
        {
            NovaLog.Error($"Could not launch updater helper: {ex.Message}");
            SidebarUpdateBtn.IsEnabled = true;
            SidebarUpdateBtn.Content = $"✦  Retry {staged.Info.TagName}";
        }
    }

    private async Task ResetUpdateButtonLabelAfterDelayAsync(int delayMs)
    {
        await Task.Delay(delayMs);
        if (!_updateInProgress && _stagedUpdate == null)
        {
            SidebarUpdateBtn.Content = "↻  Check for Updates";
        }
    }

    private void OnOpenLogsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(NovaLog.DefaultLogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", NovaLog.DefaultLogDirectory) { UseShellExecute = true });
        }
        catch { }
    }

    private void OnQuitClick(object sender, RoutedEventArgs e)
    {
        if (EventWaitHandle.TryOpenExisting(@"Local\NovaSense_QuitEvent", out var ev))
            ev.Set();
    }

    private void AppendLogLine(LogEntry entry)
    {
        _logBuilder.AppendLine(entry.ToString());
        if (_logBuilder.Length > 24000)
            _logBuilder.Remove(0, _logBuilder.Length - 20000);
        _logDirty = true;
        FlushLogTextBoxIfVisible();
    }

    private void FlushLogTextBoxIfVisible()
    {
        if (!_logDirty || !IsVisible || WindowState == WindowState.Minimized || PageDiagnostics.Visibility != Visibility.Visible)
            return;
        _logDirty = false;
        LogTextBox.Text = _logBuilder.ToString();
        LogTextBox.ScrollToEnd();
    }
}
