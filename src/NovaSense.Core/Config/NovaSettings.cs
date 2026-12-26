using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NovaSense.Core.Config;

public enum LightbarMode
{
    Solid,
    BatteryGradient,
    Breathing,
    Rainbow,
    AudioReactive,
    PlayerSlotColor,
    Off
}

public enum PlayerLedMode
{
    BatteryBar,
    AutoPlayerSlot,
    Player1,
    Player2,
    Player3,
    Player4,
    All5,
    Off
}

public enum TriggerEffectPreset
{
    Off,
    HairTrigger,
    Rigid,
    Weapon,
    MachineGun,
    Bow,
    Vibration
}

public enum StickResponseCurve
{
    Linear,
    Precision,
    Dynamic
}

public enum GyroActivationMode
{
    HoldL2,
    TouchTouchpad,
    HoldMute,
    AlwaysOn
}

public enum GyroOutputMode
{
    RightStick,
    Mouse
}

public enum MicMuteLedStyle
{
    SolidWhenMuted,
    PulseWhenMuted,
    Off
}

public enum MicButtonMode
{
    ToggleWindowsMic,
    PushToTalkWindowsMic,
    PushToMuteWindowsMic,
    PushToTalkKey,
    Disabled
}

public enum MicTriggerSource
{
    MuteButton,
    EdgeLeftPaddle,
    EdgeRightPaddle,
    EdgeFnLeft,
    EdgeFnRight
}

public enum PushToTalkKeyChoice
{
    F13,
    F14,
    V,
    T,
    RightCtrl
}

public enum ControllerChord
{
    PsL1,
    PsR1,
    PsSquare,
    PsCircle,
    PsTriangle,
    PsCross,
    MuteL1,
    MuteR1,
    CreateOptions,
    EdgeFnLeft,
    EdgeFnRight,
    EdgeLeftPaddle,
    EdgeRightPaddle
}

public enum KeybindAction
{
    Disabled,
    AltTab,
    ShowDesktopWinD,
    TaskViewWinTab,
    ExitAppAltF4,
    Escape,
    Enter,
    AltEnterFullscreen,
    F11Fullscreen,
    GameBarWinG,
    TaskManager,
    VolumeMute,
    Screenshot,
    ToggleGyroMouse,
    ToggleTouchpadMouse
}

public sealed class ControllerKeybind
{
    public ControllerChord Chord { get; set; } = ControllerChord.PsL1;
    public KeybindAction Action { get; set; } = KeybindAction.AltTab;
    public bool HoldToTrigger { get; set; } = false; // 1.0s hold safety for ExitAppAltF4
    public bool Enabled { get; set; } = true;
}

public enum MultiPadAudioPolicy
{
    AutoSmartBandwidth,
    FullHdAllPads,
    HdFirstTwoClassicRest,
    ClassicRumbleOnly
}

public sealed class StickCalibration
{
    public double CenterX { get; set; } = 128.0;       // Measured true neutral center (96..160)
    public double CenterY { get; set; } = 128.0;
    public double MinX { get; set; } = 0.0;            // Measured full-left raw boundary (0..64)
    public double MaxX { get; set; } = 255.0;          // Measured full-right raw boundary (191..255)
    public double MinY { get; set; } = 0.0;            // Measured full-up raw boundary (0..64)
    public double MaxY { get; set; } = 255.0;          // Measured full-down raw boundary (191..255)
    public double FineCenterX { get; set; } = 0.0;     // Manual fine-tune center trim (-15..+15)
    public double FineCenterY { get; set; } = 0.0;
    public double OuterScaleX { get; set; } = 1.0;     // Manual horizontal range/circularity scale (0.80..1.30)
    public double OuterScaleY { get; set; } = 1.0;     // Manual vertical range/circularity scale (0.80..1.30)
    public bool CircularityClamp { get; set; } = false;// Smoothly clamp diagonal overshoot onto true unit circle

    public bool IsDefault =>
        Math.Abs(CenterX - 128.0) < 0.01 &&
        Math.Abs(CenterY - 128.0) < 0.01 &&
        Math.Abs(MinX) < 0.01 &&
        Math.Abs(MaxX - 255.0) < 0.01 &&
        Math.Abs(MinY) < 0.01 &&
        Math.Abs(MaxY - 255.0) < 0.01 &&
        Math.Abs(FineCenterX) < 0.01 &&
        Math.Abs(FineCenterY) < 0.01 &&
        Math.Abs(OuterScaleX - 1.0) < 0.001 &&
        Math.Abs(OuterScaleY - 1.0) < 0.001 &&
        !CircularityClamp;

    public void Reset()
    {
        CenterX = 128.0;
        CenterY = 128.0;
        MinX = 0.0;
        MaxX = 255.0;
        MinY = 0.0;
        MaxY = 255.0;
        FineCenterX = 0.0;
        FineCenterY = 0.0;
        OuterScaleX = 1.0;
        OuterScaleY = 1.0;
        CircularityClamp = false;
    }

    public void Clamp()
    {
        CenterX = Math.Clamp(CenterX, 96.0, 160.0);
        CenterY = Math.Clamp(CenterY, 96.0, 160.0);
        MinX = Math.Clamp(MinX, 0.0, 64.0);
        MaxX = Math.Clamp(MaxX, 191.0, 255.0);
        MinY = Math.Clamp(MinY, 0.0, 64.0);
        MaxY = Math.Clamp(MaxY, 191.0, 255.0);
        FineCenterX = Math.Clamp(FineCenterX, -15.0, 15.0);
        FineCenterY = Math.Clamp(FineCenterY, -15.0, 15.0);
        OuterScaleX = Math.Clamp(OuterScaleX, 0.80, 1.30);
        OuterScaleY = Math.Clamp(OuterScaleY, 0.80, 1.30);
    }
}

public sealed class AppProfile
{
    public string Name { get; set; } = "New Profile";
    public string ProcessName { get; set; } = ""; // e.g. "chrome" or "chrome.exe"
    public bool Enabled { get; set; } = true;
    public bool? TouchpadMouseEnabled { get; set; }
    public bool? GyroMouseEnabled { get; set; }
    public GyroOutputMode? GyroOutputMode { get; set; }
    public GyroActivationMode? GyroActivation { get; set; }
    public double? GyroSensitivityX { get; set; }
    public double? GyroSensitivityY { get; set; }
    public LightbarMode? LightbarMode { get; set; }
    public byte? LightbarR { get; set; }
    public byte? LightbarG { get; set; }
    public byte? LightbarB { get; set; }
    public bool? YieldToGameLightbar { get; set; }
    public bool? YieldToGamePlayerLeds { get; set; }
    public TriggerEffectPreset? LeftTriggerPreset { get; set; }
    public TriggerEffectPreset? RightTriggerPreset { get; set; }
    public bool? YieldToGameTriggers { get; set; }
    public int? AdaptiveTriggerIntensityPercent { get; set; }
    public StickResponseCurve? LeftStickCurve { get; set; }
    public StickResponseCurve? RightStickCurve { get; set; }
    public double? HapticsGain { get; set; }
    public bool? AudioToHapticsEnabled { get; set; }
    public bool? EnableXInputFallback { get; set; }

    public string NormalizedProcessName =>
        Path.GetFileNameWithoutExtension(ProcessName.Trim()).ToLowerInvariant();
}

public sealed class NovaSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // Bridge, Multi-Controller & Polling
    public int TcpPort { get; set; } = 3241;
    public int MaxControllers { get; set; } = 5;
    public MultiPadAudioPolicy MultiPadAudioPolicy { get; set; } = MultiPadAudioPolicy.AutoSmartBandwidth;
    public bool Realtime1000Hz { get; set; } = false;
    public bool EnableHidHide { get; set; } = true;
    public bool PreventDefaultAudioSteal { get; set; } = true;
    public bool EnableAudioHaptics { get; set; } = true;
    public double HapticsGain { get; set; } = 1.00; // 0.50..2.50 (50%..250% wireless HD haptics intensity)
    public int SpeakerVolumePercent { get; set; } = 100; // 0..100 controller speaker volume (0 = muted, never affects haptics or 3.5mm headphones)
    public bool SpeakerGainAuto { get; set; } = true; // Honor game speaker volume & preamp gain (as over USB)
    public int SpeakerManualGain { get; set; } = 2;   // 1..7 manual speaker preamp gain when SpeakerGainAuto is OFF (2 = clean +6 dB stock)
    public bool HeadphonesOnlyAudio { get; set; } = false; // Mute controller speaker; route audio only to 3.5mm headset jack
    public bool AudioToHapticsEnabled { get; set; } = false; // WASAPI loopback bass/impact -> HD haptics fallback
    public double AudioToHapticsGain { get; set; } = 1.00; // 0.30..2.50
    public bool EnableRumbleSynth { get; set; } = true;
    public bool EnableXInputFallback { get; set; } = false; // Virtual Xbox 360 (XInput) via ViGEmBus for older games
    public bool SpoofEdgeAsStandardDualSense { get; set; } = false; // Present DualSense Edge (0x0DF2) as Standard DualSense (0x0CE6) for games that only whitelist 0x0CE6
    public bool BlockEdgeProfileSwitching { get; set; } = false; // Lock DualSense Edge onboard Fn+Face profile switching so Fn buttons can act as pure PC hotkeys
    public bool LowBatteryAlert { get; set; } = true;
    public int LowBatteryThresholdPercent { get; set; } = 20;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool StartMinimizedToTray { get; set; } = false;
    public bool AutoUpdateEnabled { get; set; } = false;
    public bool SkipDriverSetupPrompt { get; set; } = false;

    // Lightbar Studio
    public LightbarMode LightbarMode { get; set; } = LightbarMode.BatteryGradient;
    public byte LightbarR { get; set; } = 0;
    public byte LightbarG { get; set; } = 128;
    public byte LightbarB { get; set; } = 255;
    public int LightbarBrightness { get; set; } = 85; // 0..100
    public double BreathingSpeedHz { get; set; } = 0.65; // 0.2..2.0
    public double RainbowSpeedHz { get; set; } = 0.18; // 0.05..1.0
    public PlayerLedMode PlayerLedMode { get; set; } = PlayerLedMode.BatteryBar;
    public bool YieldToGameLightbar { get; set; } = true;
    public bool YieldToGamePlayerLeds { get; set; } = false;

    // Adaptive Trigger Studio
    public bool YieldToGameTriggers { get; set; } = true;
    public bool LinkTriggers { get; set; } = true;
    public TriggerEffectPreset LeftTriggerPreset { get; set; } = TriggerEffectPreset.Off;
    public TriggerEffectPreset RightTriggerPreset { get; set; } = TriggerEffectPreset.Off;
    public int LeftTriggerStart { get; set; } = 2;    // 0..8
    public int LeftTriggerStrength { get; set; } = 6; // 1..8
    public int RightTriggerStart { get; set; } = 2;   // 0..8
    public int RightTriggerStrength { get; set; } = 6;// 1..8
    public int TriggerVibrationHz { get; set; } = 16; // 5..60
    public int AdaptiveTriggerIntensityPercent { get; set; } = 100; // 0..100% hardware byte 36 high-nibble scaling

    // Lightbar hardware LED gamma calibration (DualSense PWM LEDs are linear, not sRGB)
    public bool LightbarColorCalibration { get; set; } = true;

    // Stick Calibration & Shaping
    public int LeftStickCenterOffsetX { get; set; } = 0;      // Legacy v2.4.0 offset (auto-migrated into LeftStickCalibration)
    public int LeftStickCenterOffsetY { get; set; } = 0;
    public int RightStickCenterOffsetX { get; set; } = 0;
    public int RightStickCenterOffsetY { get; set; } = 0;
    public StickCalibration LeftStickCalibration { get; set; } = new();
    public StickCalibration RightStickCalibration { get; set; } = new();
    public double LeftStickDeadzone { get; set; } = 0.0;      // 0..0.35
    public double RightStickDeadzone { get; set; } = 0.0;     // 0..0.35
    public double LeftStickAntiDeadzone { get; set; } = 0.0;  // 0..0.25
    public double RightStickAntiDeadzone { get; set; } = 0.0; // 0..0.25
    public StickResponseCurve LeftStickCurve { get; set; } = StickResponseCurve.Linear;
    public StickResponseCurve RightStickCurve { get; set; } = StickResponseCurve.Linear;

    // Laptop Touchpad-to-Mouse
    public bool TouchpadMouseEnabled { get; set; } = false;
    public bool SuppressTouchpadInGames { get; set; } = true;
    public bool TapToClick { get; set; } = true;
    public bool TapAndDrag { get; set; } = true;
    public bool TwoFingerRightClick { get; set; } = true;
    public bool TwoFingerScroll { get; set; } = true;
    public bool NaturalScroll { get; set; } = true;
    public bool RightZonePhysicalClick { get; set; } = true;
    public bool EnableToggleChord { get; set; } = true; // Mute + Touchpad Click
    public double CursorSensitivity { get; set; } = 1.35; // 0.2..4.0
    public double ScrollSensitivity { get; set; } = 0.55; // 0.1..2.5

    // Gyro Aiming (Right Stick for all controller games, or Mouse for desktop / FPS)
    public bool GyroMouseEnabled { get; set; } = false;
    public GyroOutputMode GyroOutputMode { get; set; } = GyroOutputMode.RightStick;
    public GyroActivationMode GyroActivation { get; set; } = GyroActivationMode.HoldL2;
    public double GyroSensitivityX { get; set; } = 1.4;       // 0.2..5.0
    public double GyroSensitivityY { get; set; } = 1.1;       // 0.2..5.0
    public double GyroDeadzone { get; set; } = 12.0;          // raw IMU units
    public double GyroSmoothing { get; set; } = 0.35;         // 0..0.85
    public double GyroStickAntiDeadzone { get; set; } = 0.18; // 0..0.40 (overcomes games' internal stick deadzones)
    public bool GyroWorldSpaceYaw { get; set; } = true;       // gravity-aligned horizontal turning at any tilt angle

    // Shortcuts, Power & Windows Mic Sync
    public int IdleAutoOffMinutes { get; set; } = 15; // 0 = Disabled, 5..60
    public bool EnablePowerOffChord { get; set; } = true; // Hold PS + Options 1.5s
    public bool EnableMediaShortcuts { get; set; } = true; // PS + D-Pad / Cross / Create
    public bool SyncWindowsMicMute { get; set; } = true;
    public MicButtonMode MicButtonMode { get; set; } = MicButtonMode.ToggleWindowsMic;
    public MicTriggerSource MicTriggerButton { get; set; } = MicTriggerSource.MuteButton;
    public PushToTalkKeyChoice PushToTalkKey { get; set; } = PushToTalkKeyChoice.F13;
    public MicMuteLedStyle MicMuteLedStyle { get; set; } = MicMuteLedStyle.SolidWhenMuted;
    public bool EnableCustomKeybinds { get; set; } = true;
    public List<ControllerKeybind> Keybinds { get; set; } = CreateDefaultKeybinds();

    public static List<ControllerKeybind> CreateDefaultKeybinds() =>
    [
        new ControllerKeybind { Chord = ControllerChord.PsL1, Action = KeybindAction.AltTab, HoldToTrigger = false, Enabled = true },
        new ControllerKeybind { Chord = ControllerChord.PsR1, Action = KeybindAction.ShowDesktopWinD, HoldToTrigger = false, Enabled = true },
        new ControllerKeybind { Chord = ControllerChord.PsSquare, Action = KeybindAction.ExitAppAltF4, HoldToTrigger = true, Enabled = true },
        new ControllerKeybind { Chord = ControllerChord.PsCircle, Action = KeybindAction.Escape, HoldToTrigger = false, Enabled = true },
        new ControllerKeybind { Chord = ControllerChord.PsTriangle, Action = KeybindAction.TaskViewWinTab, HoldToTrigger = false, Enabled = true }
    ];

    // Per-App Auto-Profiles
    public bool EnableAutoProfiles { get; set; } = true;
    public List<AppProfile> Profiles { get; set; } =
    [
        new AppProfile
        {
            Name = "Web Browsers (Trackpad ON)",
            ProcessName = "chrome",
            Enabled = false,
            TouchpadMouseEnabled = true,
            LightbarMode = LightbarMode.Solid,
            LightbarR = 0,
            LightbarG = 185,
            LightbarB = 255
        }
    ];

    public static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NovaSense");

    public static string SettingsFilePath => Path.Combine(SettingsDirectory, "settings.json");

    public static NovaSettings Load(string? path = null)
    {
        path ??= SettingsFilePath;
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<NovaSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.Profiles ??= [];
                    if (loaded.Keybinds == null || loaded.Keybinds.Count == 0)
                        loaded.Keybinds = CreateDefaultKeybinds();
                    loaded.Clamp();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt settings file.
        }
        return new NovaSettings();
    }

    public void Save(string? path = null)
    {
        path ??= SettingsFilePath;
        Clamp();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, JsonOptions);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    public void Clamp()
    {
        TcpPort = Math.Clamp(TcpPort, 1024, 65000);
        MaxControllers = Math.Clamp(MaxControllers, 1, 5);
        HapticsGain = Math.Clamp(HapticsGain, 0.50, 2.50);
        SpeakerVolumePercent = Math.Clamp(SpeakerVolumePercent, 0, 100);
        SpeakerManualGain = Math.Clamp(SpeakerManualGain, 1, 7);
        AudioToHapticsGain = Math.Clamp(AudioToHapticsGain, 0.30, 2.50);
        LightbarBrightness = Math.Clamp(LightbarBrightness, 0, 100);
        BreathingSpeedHz = Math.Clamp(BreathingSpeedHz, 0.2, 2.0);
        RainbowSpeedHz = Math.Clamp(RainbowSpeedHz, 0.05, 1.0);
        LowBatteryThresholdPercent = Math.Clamp(LowBatteryThresholdPercent, 5, 50);
        LeftTriggerStart = Math.Clamp(LeftTriggerStart, 0, 8);
        LeftTriggerStrength = Math.Clamp(LeftTriggerStrength, 1, 8);
        RightTriggerStart = Math.Clamp(RightTriggerStart, 0, 8);
        RightTriggerStrength = Math.Clamp(RightTriggerStrength, 1, 8);
        TriggerVibrationHz = Math.Clamp(TriggerVibrationHz, 5, 60);
        AdaptiveTriggerIntensityPercent = Math.Clamp(AdaptiveTriggerIntensityPercent, 0, 100);
        LeftStickDeadzone = Math.Clamp(LeftStickDeadzone, 0.0, 0.35);
        RightStickDeadzone = Math.Clamp(RightStickDeadzone, 0.0, 0.35);
        LeftStickAntiDeadzone = Math.Clamp(LeftStickAntiDeadzone, 0.0, 0.25);
        RightStickAntiDeadzone = Math.Clamp(RightStickAntiDeadzone, 0.0, 0.25);
        LeftStickCalibration ??= new StickCalibration();
        RightStickCalibration ??= new StickCalibration();
        // Migrate legacy v2.4.0 integer center offsets into floating-point StickCalibration once
        if (LeftStickCalibration.IsDefault && (LeftStickCenterOffsetX != 0 || LeftStickCenterOffsetY != 0))
        {
            LeftStickCalibration.CenterX = 128.0 + LeftStickCenterOffsetX;
            LeftStickCalibration.CenterY = 128.0 + LeftStickCenterOffsetY;
            LeftStickCenterOffsetX = 0;
            LeftStickCenterOffsetY = 0;
        }
        if (RightStickCalibration.IsDefault && (RightStickCenterOffsetX != 0 || RightStickCenterOffsetY != 0))
        {
            RightStickCalibration.CenterX = 128.0 + RightStickCenterOffsetX;
            RightStickCalibration.CenterY = 128.0 + RightStickCenterOffsetY;
            RightStickCenterOffsetX = 0;
            RightStickCenterOffsetY = 0;
        }
        LeftStickCalibration.Clamp();
        RightStickCalibration.Clamp();
        CursorSensitivity = Math.Clamp(CursorSensitivity, 0.2, 4.0);
        ScrollSensitivity = Math.Clamp(ScrollSensitivity, 0.1, 2.5);
        GyroSensitivityX = Math.Clamp(GyroSensitivityX, 0.2, 5.0);
        GyroSensitivityY = Math.Clamp(GyroSensitivityY, 0.2, 5.0);
        GyroDeadzone = Math.Clamp(GyroDeadzone, 0.0, 80.0);
        GyroSmoothing = Math.Clamp(GyroSmoothing, 0.0, 0.85);
        GyroStickAntiDeadzone = Math.Clamp(GyroStickAntiDeadzone, 0.0, 0.40);
        IdleAutoOffMinutes = Math.Clamp(IdleAutoOffMinutes, 0, 120);
        Profiles ??= [];
        Keybinds ??= CreateDefaultKeybinds();
    }

    public NovaSettings Clone()
    {
        var json = JsonSerializer.Serialize(this, JsonOptions);
        return JsonSerializer.Deserialize<NovaSettings>(json, JsonOptions) ?? new NovaSettings();
    }
}
