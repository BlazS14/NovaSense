using NovaSense.Core.Bridge;
using NovaSense.Core.Config;
using NovaSense.Core.Features;
using NovaSense.Core.Native;
using NovaSense.Core.Protocol;
using Xunit;

namespace NovaSense.Tests;

public sealed class FeatureEnginesTests
{
    private sealed class FakeMouse : IMouseInjector
    {
        public int MovedX;
        public int MovedY;
        public void Move(int dx, int dy) { MovedX += dx; MovedY += dy; }
        public void LeftDown() { }
        public void LeftUp() { }
        public void RightDown() { }
        public void RightUp() { }
        public void ScrollVertical(int d) { }
        public void ScrollHorizontal(int d) { }
    }

    private sealed class FakeActions : ISystemShortcutActions
    {
        public int VolUp, VolDown, Next, Prev, PlayPause, Screenshot;
        public List<KeybindAction> ExecutedKeybinds { get; } = [];
        public List<(PushToTalkKeyChoice Key, bool Pressed)> PttKeyEvents { get; } = [];
        public bool MicMuted;
        public void VolumeUp() => VolUp++;
        public void VolumeDown() => VolDown++;
        public void MediaNext() => Next++;
        public void MediaPrev() => Prev++;
        public void MediaPlayPause() => PlayPause++;
        public void TakeScreenshot() => Screenshot++;
        public void ExecuteKeybind(KeybindAction action) => ExecutedKeybinds.Add(action);
        public void SetPushToTalkKey(PushToTalkKeyChoice key, bool pressed) => PttKeyEvents.Add((key, pressed));
        public bool TryToggleMicMute(out bool newMutedState) { MicMuted = !MicMuted; newMutedState = MicMuted; return true; }
        public bool TrySetMicMute(bool muted) { MicMuted = muted; return true; }
        public bool TryGetMicMuted(out bool muted) { muted = MicMuted; return true; }
    }

    [Fact]
    public void Bt33CompactHaptics_Produces206BytePacketWithValidCrc()
    {
        var hap = new sbyte[128];
        hap[0] = 64;
        hap[1] = -64;
        byte seq = 4;
        byte blk = 10;

        var pkt = DualSenseBtPackets.BuildBt33CompactHapticsReport(ref seq, ref blk, hap);
        Assert.Equal(206, pkt.Length);
        Assert.Equal(0x33, pkt[0]);
        Assert.Equal((byte)(4 << 4), pkt[1]);
        Assert.Equal(0x7E, pkt[4]);
        Assert.Equal(12, pkt[9]);
        Assert.Equal(0xD2, pkt[10]);
        Assert.Equal(0x40, pkt[11]);
        Assert.Equal(64, unchecked((sbyte)pkt[12]));
        Assert.Equal(-64, unchecked((sbyte)pkt[13]));
        Assert.Equal(Crc32DualSense.Compute(Crc32DualSense.OutputSeed, pkt.AsSpan(0, 202)), BitConverter.ToUInt32(pkt, 202));
    }

    [Fact]
    public void AdaptiveTriggers_EncodesEffectsAndYieldsToGame()
    {
        var triggers = new DualSenseTriggers();
        var s = new NovaSettings
        {
            YieldToGameTriggers = true,
            LinkTriggers = false,
            LeftTriggerPreset = TriggerEffectPreset.Bow,
            RightTriggerPreset = TriggerEffectPreset.Weapon,
            LeftTriggerStart = 2,
            LeftTriggerStrength = 7,
            RightTriggerStart = 3,
            RightTriggerStrength = 6
        };

        var payload = new byte[47];
        triggers.ApplyToPayload(payload, s);
        Assert.Equal(0x0C, payload[0] & 0x0C);
        Assert.Equal(0x25, payload[10]); // R2 Weapon (PS5 SDK 0x25)
        Assert.Equal(0x22, payload[21]); // L2 Bow (0x22)

        // Switching to Off MUST still set valid flags 0x0C and write 0x05 release!
        s.LeftTriggerPreset = TriggerEffectPreset.Off;
        s.RightTriggerPreset = TriggerEffectPreset.Off;
        var offPayload = new byte[47];
        triggers.ApplyToPayload(offPayload, s);
        Assert.Equal(0x0C, offPayload[0] & 0x0C);
        Assert.Equal(0x05, offPayload[10]);
        Assert.Equal(0x05, offPayload[21]);

        // MachineGun uses 0x27 Machine with non-zero frequency & period
        Span<byte> mg = stackalloc byte[11];
        DualSenseTriggers.EncodeEffect(mg, TriggerEffectPreset.MachineGun, 2, 7, 18);
        Assert.Equal(0x27, mg[0]);
        Assert.True(mg[4] >= 6);
        Assert.True(mg[5] >= 1);

        // Vibration uses 0x26 with frequency at byte 9
        Span<byte> vib = stackalloc byte[11];
        DualSenseTriggers.EncodeEffect(vib, TriggerEffectPreset.Vibration, 2, 7, 24);
        Assert.Equal(0x26, vib[0]);
        Assert.Equal(24, vib[9]);

        // Restore Bow/Weapon & verify Yield to Game
        s.LeftTriggerPreset = TriggerEffectPreset.Bow;
        s.RightTriggerPreset = TriggerEffectPreset.Weapon;

        // Now simulate a native game sending Rigid resistance (0x01) to R2
        var game = new byte[47];
        game[0] = 0x04;
        game[10] = 0x01;
        game[11] = 0x55;
        game[12] = 0xCC;
        triggers.ObserveGameOutputReport(game);

        var payload2 = new byte[47];
        triggers.ApplyToPayload(payload2, s);
        Assert.Equal(0x01, payload2[10]); // Yielded R2 to game
        Assert.Equal(0x55, payload2[11]);
        Assert.Equal(0x22, payload2[21]); // L2 still uses NovaSense Bow
    }

    [Fact]
    public void StickShaping_AppliesDeadzoneAndCurve()
    {
        // Within 15% deadzone -> centered at 128
        var (cx, cy) = DualSenseInputState.ShapeStick(140, 128, 0.15, 0.0, StickResponseCurve.Linear);
        Assert.Equal(128, cx);
        Assert.Equal(128, cy);

        // Precision curve softens mid-range deflection compared to Linear
        var (linX, _) = DualSenseInputState.ShapeStick(195, 128, 0.05, 0.0, StickResponseCurve.Linear);
        var (precX, _) = DualSenseInputState.ShapeStick(195, 128, 0.05, 0.0, StickResponseCurve.Precision);
        Assert.True(precX < linX);
    }

    [Fact]
    public void GyroMouseEngine_MovesCursorOnlyWhenActivated()
    {
        var mouse = new FakeMouse();
        var engine = new GyroMouseEngine(mouse);
        var s = new NovaSettings
        {
            GyroMouseEnabled = true,
            GyroOutputMode = GyroOutputMode.Mouse,
            GyroActivation = GyroActivationMode.HoldL2,
            GyroSensitivityX = 2.0,
            GyroSensitivityY = 2.0,
            GyroDeadzone = 5,
            GyroSmoothing = 0.0
        };

        // Not holding L2 -> no cursor movement
        engine.Process(new DualSenseInputState { GyroY = -400, GyroX = -300, LeftTrigger = 0 }, s);
        Assert.Equal(0, mouse.MovedX);

        // Holding L2 -> cursor moves right & down
        engine.Process(new DualSenseInputState { GyroY = -400, GyroX = -300, LeftTrigger = 200 }, s);
        Assert.True(mouse.MovedX > 0);
        Assert.True(mouse.MovedY > 0);
    }

    [Fact]
    public void GyroMouseEngine_RightStickMode_InjectsWithAntiDeadzoneAndWorldSpaceYaw()
    {
        var mouse = new FakeMouse();
        var engine = new GyroMouseEngine(mouse);
        var s = new NovaSettings
        {
            GyroMouseEnabled = true,
            GyroOutputMode = GyroOutputMode.RightStick,
            GyroActivation = GyroActivationMode.HoldL2,
            GyroSensitivityX = 1.4,
            GyroSensitivityY = 1.1,
            GyroDeadzone = 10,
            GyroSmoothing = 0.0,
            GyroStickAntiDeadzone = 0.20,
            GyroWorldSpaceYaw = true
        };

        // Holding controller upright (AccelZ = -8192) and rotating right (+GyroZ) -> positive right-stick X!
        engine.Process(new DualSenseInputState
        {
            LeftTrigger = 200,
            GyroZ = 300,
            GyroX = 0,
            AccelX = 0,
            AccelY = 0,
            AccelZ = -8192
        }, s, nowMs: 1000);

        Assert.Equal(0, mouse.MovedX); // Must not inject Windows mouse in RightStick mode
        Assert.True(engine.OutputStickX >= 0.20); // Anti-deadzone lifts small tilts past game deadzone

        // Blend additively into USB 0x01 right stick byte
        var bt = new byte[78];
        bt[0] = 0x31;
        bt[2 + 2] = 128; // neutral physical right stick X
        bt[2 + 3] = 128; // neutral physical right stick Y
        var usb = new byte[64];
        DualSenseInputState.TranslateBtToUsb01(bt, usb, maskTouchpad: false, shapingSettings: s, engine.OutputStickX, engine.OutputStickY);
        Assert.True(usb[3] > 153); // Clearly deflected right past 20% deadzone
    }

    [Fact]
    public void AdaptiveTriggers_PreservesLatchedGameTriggerAcrossZeroNoOpAndForegroundPreview()
    {
        var triggers = new DualSenseTriggers();
        var s = new NovaSettings
        {
            YieldToGameTriggers = true,
            LinkTriggers = true,
            LeftTriggerPreset = TriggerEffectPreset.HairTrigger,
            RightTriggerPreset = TriggerEffectPreset.HairTrigger,
            LeftTriggerStrength = 6
        };

        // 1. Game sets R2 to Feedback (0x21)
        var gameSet = new byte[47];
        gameSet[0] = 0x04;
        gameSet[10] = 0x21;
        gameSet[11] = 0xFC;
        triggers.ObserveGameOutputReport(gameSet);

        // 2. Game then sends a rumble/LED packet with flags0=0xFF and 0x00 trigger bytes (hardware NO-OP!)
        var gameNoOp = new byte[47];
        gameNoOp[0] = 0xFF;
        gameNoOp[10] = 0x00;
        gameNoOp[21] = 0x00;
        triggers.ObserveGameOutputReport(gameNoOp);

        // Latched game trigger MUST survive 0x00 no-op!
        var outInGame = new byte[47];
        triggers.ApplyToPayload(outInGame, s, forcePreview: false);
        Assert.Equal(0x21, outInGame[10]);
        Assert.Equal(0xFC, outInGame[11]);

        // 3. User switches to NovaSense window (forcePreview=true) -> HairTrigger preview activates immediately
        // with firmware-valid opcode 0x25 zones 2..3 (mask = 0x000C)!
        var outPreview = new byte[47];
        triggers.ApplyToPayload(outPreview, s, forcePreview: true);
        Assert.Equal(0x25, outPreview[10]);
        Assert.Equal(0x0C, outPreview[11]); // (1 << 2) | (1 << 3)
        Assert.Equal(0x25, outPreview[21]);
        Assert.Equal(0x0C, outPreview[22]);

        // 4. User switches back to game (forcePreview=false) -> game's 0x21 resumes immediately!
        var outBackToGame = new byte[47];
        triggers.ApplyToPayload(outBackToGame, s, forcePreview: false);
        Assert.Equal(0x21, outBackToGame[10]);

        // 5. Game explicitly sends 0x05 (Off) -> clears game latch
        var gameOff = new byte[47];
        gameOff[0] = 0x04;
        gameOff[10] = 0x05;
        triggers.ObserveGameOutputReport(gameOff);

        s.LeftTriggerPreset = TriggerEffectPreset.Off;
        s.RightTriggerPreset = TriggerEffectPreset.Off;
        var outReleased = new byte[47];
        triggers.ApplyToPayload(outReleased, s, forcePreview: false);
        Assert.Equal(0x04, outReleased[0] & 0x04);
        Assert.Equal(0x05, outReleased[10]);
    }

    [Fact]
    public void ShortcutsAndPowerEngine_HandlesMediaMicAndIdleSleep()
    {
        var actions = new FakeActions();
        var engine = new ShortcutsAndPowerEngine(actions);
        var s = new NovaSettings
        {
            EnableMediaShortcuts = true,
            SyncWindowsMicMute = true,
            MicMuteLedStyle = MicMuteLedStyle.SolidWhenMuted,
            EnablePowerOffChord = true,
            IdleAutoOffMinutes = 5
        };

        string? powerOffReason = null;
        engine.PowerOffRequested += r => powerOffReason = r;

        // PS + D-Pad Up -> Volume Up
        engine.Process(new DualSenseInputState { PsButton = true, DpadHat = 0 }, s, 1000);
        Assert.Equal(1, actions.VolUp);

        // PS + Cross -> Play/Pause
        engine.Process(new DualSenseInputState { PsButton = true, Cross = true }, s, 1100);
        Assert.Equal(1, actions.PlayPause);

        // Mute button press & release -> toggles mic & lights orange Mute LED (1)
        engine.Process(new DualSenseInputState { MuteButton = true }, s, 1200);
        engine.Process(new DualSenseInputState { MuteButton = false }, s, 1300);
        Assert.True(actions.MicMuted);
        Assert.Equal((byte)1, engine.GetDesiredMuteLedMode(s));

        // Hold PS + Options for 1.5s -> triggers quick power-off
        engine.Process(new DualSenseInputState { PsButton = true, Options = true }, s, 2000);
        Assert.Null(powerOffReason);
        engine.Process(new DualSenseInputState { PsButton = true, Options = true }, s, 3600);
        Assert.NotNull(powerOffReason);
    }

    [Fact]
    public void CustomKeybinds_FiresAltTabWinDAndHoldSafeAltF4()
    {
        var actions = new FakeActions();
        var engine = new ShortcutsAndPowerEngine(actions);
        var s = new NovaSettings { EnableCustomKeybinds = true };

        // PS + L1 -> Alt+Tab immediately
        engine.Process(new DualSenseInputState { PsButton = true, L1 = true }, s, 1000);
        Assert.Contains(KeybindAction.AltTab, actions.ExecutedKeybinds);

        // PS + R1 -> Win+D Show Desktop immediately
        engine.Process(new DualSenseInputState { PsButton = true, R1 = true }, s, 1100);
        Assert.Contains(KeybindAction.ShowDesktopWinD, actions.ExecutedKeybinds);

        // PS + Square -> requires 1.0s hold before firing Alt+F4
        engine.Process(new DualSenseInputState { PsButton = true, Square = true }, s, 2000);
        engine.Process(new DualSenseInputState { PsButton = true, Square = true }, s, 2500);
        Assert.DoesNotContain(KeybindAction.ExitAppAltF4, actions.ExecutedKeybinds);
        engine.Process(new DualSenseInputState { PsButton = true, Square = true }, s, 3100);
        Assert.Contains(KeybindAction.ExitAppAltF4, actions.ExecutedKeybinds);

        // LED Color Calibration keeps Pure Red pure and attenuates secondary blue/green bleed
        var (r, g, b) = LightbarEngine.CalibrateForHardwareLed(255, 0, 0, true);
        Assert.Equal((byte)255, r);
        Assert.Equal((byte)0, g);
        Assert.Equal((byte)0, b);
        var (_, g2, b2) = LightbarEngine.CalibrateForHardwareLed(255, 80, 80, true);
        Assert.True(g2 < 30 && b2 < 30);
    }

    [Fact]
    public void MicPushToTalk_AndGyroKeybindToggle_WorkAsExpected()
    {
        var actions = new FakeActions();
        var engine = new ShortcutsAndPowerEngine(actions);
        int gyroToggles = 0;
        engine.ToggleGyroMouseRequested += () => gyroToggles++;

        var s = new NovaSettings
        {
            SyncWindowsMicMute = true,
            MicButtonMode = MicButtonMode.PushToTalkWindowsMic,
            EnableCustomKeybinds = true,
            Keybinds = [new ControllerKeybind { Chord = ControllerChord.CreateOptions, Action = KeybindAction.ToggleGyroMouse, Enabled = true }]
        };

        // Idle in Push-to-Talk Windows Mic mode -> muted
        engine.Process(new DualSenseInputState { MuteButton = false }, s, 1000);
        Assert.True(actions.MicMuted);

        // Hold Mute button -> unmuted (talking!)
        engine.Process(new DualSenseInputState { MuteButton = true }, s, 1100);
        Assert.False(actions.MicMuted);

        // Release Mute button -> re-muted
        engine.Process(new DualSenseInputState { MuteButton = false }, s, 1200);
        Assert.True(actions.MicMuted);

        // Switch to PushToTalkKey (F13) -> hold sends keydown, release sends keyup
        s.MicButtonMode = MicButtonMode.PushToTalkKey;
        s.PushToTalkKey = PushToTalkKeyChoice.F13;
        engine.Process(new DualSenseInputState { MuteButton = true }, s, 1300);
        engine.Process(new DualSenseInputState { MuteButton = false }, s, 1400);
        Assert.Contains((PushToTalkKeyChoice.F13, true), actions.PttKeyEvents);
        Assert.Contains((PushToTalkKeyChoice.F13, false), actions.PttKeyEvents);

        // Custom chord toggles Gyro Mouse
        engine.Process(new DualSenseInputState { Create = true, Options = true }, s, 1500);
        Assert.Equal(1, gyroToggles);
    }

    [Fact]
    public void ProfileManager_MatchesForegroundProcessAndOverlaysSettings()
    {
        string fg = "chrome";
        var mgr = new ProfileManager(() => fg);
        var baseSettings = new NovaSettings
        {
            EnableAutoProfiles = true,
            TouchpadMouseEnabled = false,
            Profiles =
            [
                new AppProfile { Name = "Browser", ProcessName = "chrome.exe", Enabled = true, TouchpadMouseEnabled = true, LightbarMode = LightbarMode.Solid, LightbarR = 12, LightbarG = 34, LightbarB = 56 }
            ]
        };

        var eff = mgr.ResolveEffectiveSettings(baseSettings, 1000);
        Assert.Equal("Browser", mgr.ActiveProfileName);
        Assert.True(eff.TouchpadMouseEnabled);
        Assert.Equal((byte)12, eff.LightbarR);
        Assert.False(baseSettings.TouchpadMouseEnabled); // Base untouched

        fg = "explorer";
        var eff2 = mgr.ResolveEffectiveSettings(baseSettings, 2000);
        Assert.Equal("Default", mgr.ActiveProfileName);
        Assert.False(eff2.TouchpadMouseEnabled);
    }

    [Fact]
    public void MultiPadBandwidthPolicy_SwitchesToCompact33AtThreePlusPads()
    {
        var (hd2, spk2, c2) = NovaBridgeController.ResolveAudioMode(MultiPadAudioPolicy.AutoSmartBandwidth, 1, 2);
        Assert.True(hd2);
        Assert.True(spk2);
        Assert.False(c2);

        var (hd4, spk4, c4) = NovaBridgeController.ResolveAudioMode(MultiPadAudioPolicy.AutoSmartBandwidth, 2, 4);
        Assert.True(hd4);
        Assert.False(spk4);
        Assert.True(c4);

        Assert.True(BluetoothPowerOff.TryParseMac("aa:bb:cc:dd:ee:ff", out ulong mac));
        Assert.Equal("AA:BB:CC:DD:EE:FF", BluetoothPowerOff.FormatMac(mac));
    }

    [Fact]
    public void LightbarEngine_AudioReactiveAndPlayerSlotColors()
    {
        var lb = new LightbarEngine();
        var s = new NovaSettings
        {
            LightbarMode = LightbarMode.AudioReactive,
            LightbarR = 0,
            LightbarG = 100,
            LightbarB = 200,
            LightbarBrightness = 100,
            PlayerLedMode = PlayerLedMode.AutoPlayerSlot
        };

        var quiet = lb.Compute(s, 80, false, 0.0, playerSlotIndex: 2, audioEnergy: 0.0f);
        var loud = lb.Compute(s, 80, false, 0.0, playerSlotIndex: 2, audioEnergy: 1.0f);
        Assert.True(loud.B > quiet.B);
        Assert.Equal((byte)0x15, loud.PlayerLedMask); // Player 3 pattern
    }

    [Fact]
    public void DriverAutoInstaller_SelectsOfficialX64ExeAndMsiAssetsCorrectly()
    {
        // Real vadimgrn/usbip-win2 v.0.9.8.1 assets (arm64 + x64 .exe)
        var usbipAsset = NovaSense.Core.Diagnostics.DriverAutoInstaller.SelectX64InstallerAsset(
            "v.0.9.8.1",
            [
                ("USBip-0.9.8.1-arm64.exe", "https://example.invalid/USBip-0.9.8.1-arm64.exe"),
                ("USBip-0.9.8.1-x64.exe", "https://example.invalid/USBip-0.9.8.1-x64.exe")
            ]);
        Assert.NotNull(usbipAsset);
        Assert.Equal("USBip-0.9.8.1-x64.exe", usbipAsset!.Name);

        // Real nefarius/HidHide v1.5.230.0 asset
        var hidHideAsset = NovaSense.Core.Diagnostics.DriverAutoInstaller.SelectX64InstallerAsset(
            "v1.5.230.0",
            [
                ("HidHide_1.5.230_x64.exe.sha256", "https://example.invalid/sha"),
                ("HidHide_1.5.230_x64.exe", "https://example.invalid/HidHide_1.5.230_x64.exe")
            ]);
        Assert.NotNull(hidHideAsset);
        Assert.Equal("HidHide_1.5.230_x64.exe", hidHideAsset!.Name);

        // Fallback to .msi if a release only ships MSI
        var msiAsset = NovaSense.Core.Diagnostics.DriverAutoInstaller.SelectX64InstallerAsset(
            "v0.9.7",
            [
                ("usbip-win2-0.9.7-arm64.msi", "https://example.invalid/arm64.msi"),
                ("usbip-win2-0.9.7-x64.msi", "https://example.invalid/x64.msi")
            ]);
        Assert.NotNull(msiAsset);
        Assert.Equal("usbip-win2-0.9.7-x64.msi", msiAsset!.Name);

        // DriverHealthReport summary helpers
        var missingUsbip = new NovaSense.Core.Diagnostics.DriverHealthReport(false, "Not installed", true, "Active", "8.0");
        Assert.False(missingUsbip.AllInstalled);
        Assert.Equal("usbip-win2", missingUsbip.MissingSummary);

        var missingBoth = new NovaSense.Core.Diagnostics.DriverHealthReport(false, "Not installed", false, "Not installed", "8.0");
        Assert.Equal("usbip-win2 and Nefarius HidHide", missingBoth.MissingSummary);
    }

    [Fact]
    public void AppUpdater_ParsesVersionsSelectsPortableZipAndVerifiesChecksums()
    {
        // Version parsing & comparison (never loops on equal versions)
        Assert.True(NovaSense.Core.Diagnostics.AppUpdater.TryParseVersion("v2.0.1", out var v201));
        Assert.True(NovaSense.Core.Diagnostics.AppUpdater.TryParseVersion("2.0.0+abc123", out var v200));
        Assert.True(NovaSense.Core.Diagnostics.AppUpdater.TryParseVersion("v2.1", out var v210));
        Assert.True(NovaSense.Core.Diagnostics.AppUpdater.IsNewerVersion(v201, v200));
        Assert.True(NovaSense.Core.Diagnostics.AppUpdater.IsNewerVersion(v210, v201));
        Assert.False(NovaSense.Core.Diagnostics.AppUpdater.IsNewerVersion(v200, v200));
        Assert.False(NovaSense.Core.Diagnostics.AppUpdater.IsNewerVersion(v200, v201));

        // Selects normal portable zip and skips any legacy standalone zip
        var selected = NovaSense.Core.Diagnostics.AppUpdater.SelectPortableZipAsset(
        [
            ("NovaSense-v2.0.1-win-x64-standalone.zip", "https://example.invalid/standalone.zip"),
            ("SHA256SUMS.txt", "https://example.invalid/SHA256SUMS.txt"),
            ("NovaSense-v2.0.1-win-x64.zip", "https://example.invalid/portable.zip")
        ]);
        Assert.NotNull(selected);
        Assert.Equal("NovaSense-v2.0.1-win-x64.zip", selected!.Value.Name);

        // SHA-256 manifest parsing
        string sums = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  NovaSense-v2.0.1-win-x64.zip\n";
        Assert.Equal(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            NovaSense.Core.Diagnostics.AppUpdater.ParseExpectedSha256(sums, "NovaSense-v2.0.1-win-x64.zip"));
        Assert.Null(NovaSense.Core.Diagnostics.AppUpdater.ParseExpectedSha256(sums, "other.zip"));

        // AutoUpdateEnabled is OFF by default (auto-check notifies; auto-install is opt-in)
        Assert.False(new NovaSettings().AutoUpdateEnabled);
    }
}
