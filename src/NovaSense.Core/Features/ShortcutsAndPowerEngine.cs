using NovaSense.Core.Config;
using NovaSense.Core.Native;
using NovaSense.Core.Protocol;

namespace NovaSense.Core.Features;

public interface ISystemShortcutActions
{
    void VolumeUp();
    void VolumeDown();
    void MediaNext();
    void MediaPrev();
    void MediaPlayPause();
    void TakeScreenshot();
    void ExecuteKeybind(KeybindAction action);
    void SetPushToTalkKey(PushToTalkKeyChoice key, bool pressed);
    bool TryToggleMicMute(out bool newMutedState);
    bool TrySetMicMute(bool muted);
    bool TryGetMicMuted(out bool muted);
}

public sealed class Win32SystemShortcutActions : ISystemShortcutActions
{
    public void VolumeUp() => Win32Hid.SendVirtualKeyPress(Win32Hid.VK_VOLUME_UP);
    public void VolumeDown() => Win32Hid.SendVirtualKeyPress(Win32Hid.VK_VOLUME_DOWN);
    public void MediaNext() => Win32Hid.SendVirtualKeyPress(Win32Hid.VK_MEDIA_NEXT_TRACK);
    public void MediaPrev() => Win32Hid.SendVirtualKeyPress(Win32Hid.VK_MEDIA_PREV_TRACK);
    public void MediaPlayPause() => Win32Hid.SendVirtualKeyPress(Win32Hid.VK_MEDIA_PLAY_PAUSE);
    public void TakeScreenshot() => Win32Hid.SendScreenshotShortcut();

    public void SetPushToTalkKey(PushToTalkKeyChoice key, bool pressed)
    {
        ushort vk = key switch
        {
            PushToTalkKeyChoice.F13 => Win32Hid.VK_F13,
            PushToTalkKeyChoice.F14 => Win32Hid.VK_F14,
            PushToTalkKeyChoice.V => Win32Hid.VK_V,
            PushToTalkKeyChoice.T => Win32Hid.VK_T,
            PushToTalkKeyChoice.RightCtrl => Win32Hid.VK_RCONTROL,
            _ => Win32Hid.VK_F13
        };
        if (pressed) Win32Hid.SendKeyDown(vk);
        else Win32Hid.SendKeyUp(vk);
    }

    public void ExecuteKeybind(KeybindAction action)
    {
        switch (action)
        {
            case KeybindAction.AltTab:
                Win32Hid.SendKeyCombo([Win32Hid.VK_LMENU], Win32Hid.VK_TAB);
                break;
            case KeybindAction.ShowDesktopWinD:
                Win32Hid.SendKeyCombo([Win32Hid.VK_LWIN], Win32Hid.VK_D);
                break;
            case KeybindAction.TaskViewWinTab:
                Win32Hid.SendKeyCombo([Win32Hid.VK_LWIN], Win32Hid.VK_TAB);
                break;
            case KeybindAction.ExitAppAltF4:
                Win32Hid.SendKeyCombo([Win32Hid.VK_LMENU], Win32Hid.VK_F4);
                break;
            case KeybindAction.Escape:
                Win32Hid.SendVirtualKeyPress(Win32Hid.VK_ESCAPE);
                break;
            case KeybindAction.Enter:
                Win32Hid.SendVirtualKeyPress(Win32Hid.VK_RETURN);
                break;
            case KeybindAction.AltEnterFullscreen:
                Win32Hid.SendKeyCombo([Win32Hid.VK_LMENU], Win32Hid.VK_RETURN);
                break;
            case KeybindAction.F11Fullscreen:
                Win32Hid.SendVirtualKeyPress(Win32Hid.VK_F11);
                break;
            case KeybindAction.GameBarWinG:
                Win32Hid.SendKeyCombo([Win32Hid.VK_LWIN], Win32Hid.VK_G);
                break;
            case KeybindAction.TaskManager:
                Win32Hid.SendKeyCombo([Win32Hid.VK_LCONTROL, Win32Hid.VK_LSHIFT], Win32Hid.VK_ESCAPE);
                break;
            case KeybindAction.VolumeMute:
                Win32Hid.SendVirtualKeyPress(Win32Hid.VK_VOLUME_MUTE);
                break;
            case KeybindAction.Screenshot:
                Win32Hid.SendScreenshotShortcut();
                break;
        }
    }

    public bool TryToggleMicMute(out bool newMutedState) => CoreAudioMicSync.TryToggleDefaultMicMute(out newMutedState);
    public bool TrySetMicMute(bool muted) => CoreAudioMicSync.TrySetDefaultMicMute(muted);
    public bool TryGetMicMuted(out bool muted) => CoreAudioMicSync.TryGetDefaultMicMuted(out muted);
}

/// <summary>
/// Handles Couch Mode chords, customizable Windows window/exit &amp; Gyro/Touchpad toggle keybinds,
/// Idle Auto-Sleep timer, quick PS+Options (1.5s) Bluetooth power-off chord, and DualSense Mute button
/// modes (Toggle Windows Mic, Push-to-Talk Windows Mic, Push-to-Mute Windows Mic, Push-to-Talk Key).
/// </summary>
public sealed class ShortcutsAndPowerEngine
{
    private readonly ISystemShortcutActions _actions;
    private long _lastActivityTicks;
    private long _powerOffChordStartTicks;
    private bool _powerOffTriggered;

    private bool _prevPsUp;
    private bool _prevPsDown;
    private bool _prevPsLeft;
    private bool _prevPsRight;
    private bool _prevPsCross;
    private bool _prevPsCreate;
    private long _lastVolumeRepeatTicks;

    private readonly Dictionary<ControllerChord, long> _chordDownSince = new();
    private readonly HashSet<ControllerChord> _chordFired = new();

    // Global OS SendInput circuit-breaker: prevents rapid-fire shortcut storms under any condition.
    private const long MinOsShortcutIntervalMs = 80;
    private const long OsShortcutBurstWindowMs = 1500;
    private const int MaxOsShortcutsPerWindow = 4;
    private long _lastOsShortcutTicks = -1000;
    private long _osShortcutWindowStartTicks;
    private int _osShortcutsInWindow;

    private bool _prevMute;
    private bool _muteUsedInChord;
    private bool _psUsedInChord;
    private bool _pttKeyHeld;
    private PushToTalkKeyChoice _heldPttKey;
    private MicButtonMode _lastMicMode = MicButtonMode.ToggleWindowsMic;
    private long _lastMicPollTicks;
    private bool _isMicMuted;

    public bool IsMicMuted => _isMicMuted;
    public bool IsPushToTalkTransmitting => _pttKeyHeld || (_lastMicMode == MicButtonMode.PushToTalkWindowsMic && !_isMicMuted);
    public int IdleSeconds { get; private set; }
    /// <summary>
    /// True while a PS-button shortcut chord (e.g. PS+L1, PS+D-Pad, PS+Options) is being held or fired,
    /// telling the virtual USB bridge to suppress PS + chord partner buttons so games/overlays never see them.
    /// </summary>
    public bool ShouldSuppressPsChordInput { get; private set; }

    public event Action<string>? PowerOffRequested;
    public event Action<bool>? MicMuteChanged;
    public event Action<string>? ShortcutTriggered;
    public event Action? ToggleGyroMouseRequested;
    public event Action? ToggleTouchpadMouseRequested;

    public ShortcutsAndPowerEngine(ISystemShortcutActions? actions = null)
    {
        _actions = actions ?? new Win32SystemShortcutActions();
        _lastActivityTicks = Environment.TickCount64;
        if (_actions.TryGetMicMuted(out bool m))
            _isMicMuted = m;
    }

    public byte? GetDesiredMuteLedMode(NovaSettings settings)
    {
        var mode = ResolveMicMode(settings);
        if (mode == MicButtonMode.Disabled)
            return null;

        if (settings.MicMuteLedStyle == MicMuteLedStyle.Off)
            return 0x00;

        bool ledLit = mode == MicButtonMode.PushToTalkKey ? !_pttKeyHeld : _isMicMuted;
        if (!ledLit)
            return 0x00;

        return settings.MicMuteLedStyle == MicMuteLedStyle.PulseWhenMuted
            ? (byte)0x02
            : (byte)0x01;
    }

    private static MicButtonMode ResolveMicMode(NovaSettings settings) =>
        !settings.SyncWindowsMicMute ? MicButtonMode.Disabled : settings.MicButtonMode;

    public static bool IsChordPressed(DualSenseInputState input, ControllerChord chord) => chord switch
    {
        ControllerChord.PsL1 => input.PsButton && input.L1,
        ControllerChord.PsR1 => input.PsButton && input.R1,
        ControllerChord.PsSquare => input.PsButton && input.Square,
        ControllerChord.PsCircle => input.PsButton && input.Circle,
        ControllerChord.PsTriangle => input.PsButton && input.Triangle,
        ControllerChord.PsCross => input.PsButton && input.Cross,
        ControllerChord.MuteL1 => input.MuteButton && input.L1,
        ControllerChord.MuteR1 => input.MuteButton && input.R1,
        ControllerChord.CreateOptions => input.Create && input.Options,
        ControllerChord.EdgeFnLeft => input.FnLeft,
        ControllerChord.EdgeFnRight => input.FnRight,
        ControllerChord.EdgeLeftPaddle => input.LeftPaddle,
        ControllerChord.EdgeRightPaddle => input.RightPaddle,
        _ => false
    };

    public static string FormatActionLabel(KeybindAction action) => action switch
    {
        KeybindAction.AltTab => "Alt+Tab (Switch Window)",
        KeybindAction.ShowDesktopWinD => "Win+D (Show Desktop)",
        KeybindAction.TaskViewWinTab => "Win+Tab (Task View)",
        KeybindAction.ExitAppAltF4 => "Alt+F4 (Exit Game / App)",
        KeybindAction.Escape => "Esc (Menu / Exit Fullscreen)",
        KeybindAction.Enter => "Enter",
        KeybindAction.AltEnterFullscreen => "Alt+Enter (Toggle Fullscreen)",
        KeybindAction.F11Fullscreen => "F11 (Fullscreen)",
        KeybindAction.GameBarWinG => "Win+G (Game Bar)",
        KeybindAction.TaskManager => "Ctrl+Shift+Esc (Task Manager)",
        KeybindAction.VolumeMute => "Mute System Audio",
        KeybindAction.Screenshot => "Screenshot",
        KeybindAction.ToggleGyroMouse => "Toggle Gyro-to-Mouse ON/OFF",
        KeybindAction.ToggleTouchpadMouse => "Toggle Touchpad Mouse ON/OFF",
        _ => "Disabled"
    };

    public static string FormatChordLabel(ControllerChord chord) => chord switch
    {
        ControllerChord.PsL1 => "PS + L1",
        ControllerChord.PsR1 => "PS + R1",
        ControllerChord.PsSquare => "PS + Square",
        ControllerChord.PsCircle => "PS + Circle",
        ControllerChord.PsTriangle => "PS + Triangle",
        ControllerChord.PsCross => "PS + Cross",
        ControllerChord.MuteL1 => "Mute + L1",
        ControllerChord.MuteR1 => "Mute + R1",
        ControllerChord.CreateOptions => "Create + Options",
        ControllerChord.EdgeFnLeft => "Edge Fn Left",
        ControllerChord.EdgeFnRight => "Edge Fn Right",
        ControllerChord.EdgeLeftPaddle => "Edge Left Paddle (L4)",
        ControllerChord.EdgeRightPaddle => "Edge Right Paddle (R4)",
        _ => chord.ToString()
    };

    public void Process(DualSenseInputState input, NovaSettings settings, long nowTicks)
    {
        // 1. Track user activity & idle auto-sleep
        if (input.HasAnyUserActivity())
        {
            _lastActivityTicks = nowTicks;
            IdleSeconds = 0;
        }
        else
        {
            IdleSeconds = (int)Math.Max(0, (nowTicks - _lastActivityTicks) / 1000);
            if (settings.IdleAutoOffMinutes > 0 && !_powerOffTriggered &&
                IdleSeconds >= settings.IdleAutoOffMinutes * 60)
            {
                _powerOffTriggered = true;
                ReleasePttIfHeld();
                PowerOffRequested?.Invoke($"Idle auto-sleep ({settings.IdleAutoOffMinutes} min)");
                return;
            }
        }

        // 2. Quick Power-Off Chord: Hold PS + Options for 1.5 seconds
        if (!input.PsButton)
            _psUsedInChord = false;

        bool psPartnerDown = false;
        if (settings.EnablePowerOffChord && input.PsButton && input.Options)
        {
            psPartnerDown = true;
            _psUsedInChord = true;
            if (_powerOffChordStartTicks == 0)
                _powerOffChordStartTicks = nowTicks;
            else if (!_powerOffTriggered && (nowTicks - _powerOffChordStartTicks) >= 1500)
            {
                _powerOffTriggered = true;
                ReleasePttIfHeld();
                PowerOffRequested?.Invoke("Quick power-off chord (PS + Options)");
                ShouldSuppressPsChordInput = true;
                return;
            }
        }
        else
        {
            _powerOffChordStartTicks = 0;
        }

        // 3. Customizable Controller Keybinds (Alt+Tab, Win+D, Alt+F4 hold, Toggle Gyro/Trackpad, etc.)
        if (settings.EnableCustomKeybinds && settings.Keybinds.Count > 0)
        {
            foreach (var bind in settings.Keybinds)
            {
                if (!bind.Enabled || bind.Action == KeybindAction.Disabled)
                    continue;

                bool down = IsChordPressed(input, bind.Chord);
                if (down)
                {
                    if (bind.Chord is ControllerChord.MuteL1 or ControllerChord.MuteR1)
                        _muteUsedInChord = true;
                    if (bind.Chord is ControllerChord.PsL1 or ControllerChord.PsR1 or ControllerChord.PsSquare
                        or ControllerChord.PsCircle or ControllerChord.PsTriangle or ControllerChord.PsCross)
                    {
                        psPartnerDown = true;
                        _psUsedInChord = true;
                    }

                    if (!_chordDownSince.TryGetValue(bind.Chord, out long since))
                    {
                        _chordDownSince[bind.Chord] = nowTicks;
                        since = nowTicks;
                    }

                    long requiredHoldMs = bind.HoldToTrigger ? 1000 : 0;
                    if (!_chordFired.Contains(bind.Chord) && (nowTicks - since) >= requiredHoldMs)
                    {
                        _chordFired.Add(bind.Chord);
                        if (bind.Action == KeybindAction.ToggleGyroMouse)
                        {
                            ToggleGyroMouseRequested?.Invoke();
                            ShortcutTriggered?.Invoke($"{FormatChordLabel(bind.Chord)} → {FormatActionLabel(bind.Action)}");
                        }
                        else if (bind.Action == KeybindAction.ToggleTouchpadMouse)
                        {
                            ToggleTouchpadMouseRequested?.Invoke();
                            ShortcutTriggered?.Invoke($"{FormatChordLabel(bind.Chord)} → {FormatActionLabel(bind.Action)}");
                        }
                        else if (TryAcquireOsShortcutSlot(nowTicks))
                        {
                            _actions.ExecuteKeybind(bind.Action);
                            ShortcutTriggered?.Invoke($"{FormatChordLabel(bind.Chord)} → {FormatActionLabel(bind.Action)}");
                        }
                    }
                }
                else
                {
                    _chordDownSince.Remove(bind.Chord);
                    _chordFired.Remove(bind.Chord);
                }
            }
        }

        // 4. Built-in Couch Media & Volume Chords (PS + D-Pad / Cross / Create)
        if (settings.EnableMediaShortcuts)
        {
            bool psUp = input.PsButton && input.DpadUp;
            bool psDown = input.PsButton && input.DpadDown;
            bool psLeft = input.PsButton && input.DpadLeft;
            bool psRight = input.PsButton && input.DpadRight;
            bool psCross = input.PsButton && input.Cross;
            bool psCreate = input.PsButton && input.Create;

            if (psUp || psDown || psLeft || psRight || psCross || psCreate)
            {
                psPartnerDown = true;
                _psUsedInChord = true;
            }

            if (psUp && ((!_prevPsUp && TryAcquireOsShortcutSlot(nowTicks)) || (_prevPsUp && nowTicks - _lastVolumeRepeatTicks >= 160)))
            {
                _lastVolumeRepeatTicks = nowTicks;
                _actions.VolumeUp();
                if (!_prevPsUp) ShortcutTriggered?.Invoke("Volume Up");
            }
            if (psDown && ((!_prevPsDown && TryAcquireOsShortcutSlot(nowTicks)) || (_prevPsDown && nowTicks - _lastVolumeRepeatTicks >= 160)))
            {
                _lastVolumeRepeatTicks = nowTicks;
                _actions.VolumeDown();
                if (!_prevPsDown) ShortcutTriggered?.Invoke("Volume Down");
            }
            if (psLeft && !_prevPsLeft && TryAcquireOsShortcutSlot(nowTicks))
            {
                _actions.MediaPrev();
                ShortcutTriggered?.Invoke("Previous Track");
            }
            if (psRight && !_prevPsRight && TryAcquireOsShortcutSlot(nowTicks))
            {
                _actions.MediaNext();
                ShortcutTriggered?.Invoke("Next Track");
            }
            bool customUsesPsCross = settings.EnableCustomKeybinds &&
                settings.Keybinds.Any(b => b.Enabled && b.Action != KeybindAction.Disabled && b.Chord == ControllerChord.PsCross);
            if (!customUsesPsCross && psCross && !_prevPsCross && TryAcquireOsShortcutSlot(nowTicks))
            {
                _actions.MediaPlayPause();
                ShortcutTriggered?.Invoke("Play / Pause");
            }
            if (psCreate && !_prevPsCreate && TryAcquireOsShortcutSlot(nowTicks))
            {
                _actions.TakeScreenshot();
                ShortcutTriggered?.Invoke("Screenshot");
            }

            _prevPsUp = psUp;
            _prevPsDown = psDown;
            _prevPsLeft = psLeft;
            _prevPsRight = psRight;
            _prevPsCross = psCross;
            _prevPsCreate = psCreate;
        }

        // 5. Mic / Push-to-Talk Button Modes (Mute Button OR Edge Back Paddles L4/R4 / FnL / FnR!)
        var micMode = ResolveMicMode(settings);
        if (micMode != _lastMicMode)
        {
            ReleasePttIfHeld();
            if (micMode == MicButtonMode.PushToTalkWindowsMic && _actions.TrySetMicMute(true))
            {
                _isMicMuted = true;
                MicMuteChanged?.Invoke(true);
            }
            else if (micMode == MicButtonMode.PushToMuteWindowsMic && _actions.TrySetMicMute(false))
            {
                _isMicMuted = false;
                MicMuteChanged?.Invoke(false);
            }
            _lastMicMode = micMode;
        }

        bool usingMuteBtn = settings.MicTriggerButton == MicTriggerSource.MuteButton;
        bool micTriggerDown = IsMicTriggerPressed(input, settings.MicTriggerButton);
        bool muteChordBusy = usingMuteBtn && (input.TouchpadButton || input.L1 || input.R1);
        if (usingMuteBtn && micTriggerDown && muteChordBusy)
            _muteUsedInChord = true;

        switch (micMode)
        {
            case MicButtonMode.ToggleWindowsMic:
                if (_prevMute && !micTriggerDown)
                {
                    if (!_muteUsedInChord && _actions.TryToggleMicMute(out bool newMuted))
                    {
                        _isMicMuted = newMuted;
                        MicMuteChanged?.Invoke(newMuted);
                    }
                    _muteUsedInChord = false;
                }
                if (nowTicks - _lastMicPollTicks >= 1500)
                {
                    _lastMicPollTicks = nowTicks;
                    if (_actions.TryGetMicMuted(out bool polled) && polled != _isMicMuted)
                    {
                        _isMicMuted = polled;
                        MicMuteChanged?.Invoke(polled);
                    }
                }
                break;

            case MicButtonMode.PushToTalkWindowsMic:
                // Hold configured button to talk (unmuted while held, muted on release!)
                bool wantMuted = !(micTriggerDown && !muteChordBusy);
                if (wantMuted != _isMicMuted && _actions.TrySetMicMute(wantMuted))
                {
                    _isMicMuted = wantMuted;
                    MicMuteChanged?.Invoke(wantMuted);
                }
                if (!micTriggerDown) _muteUsedInChord = false;
                break;

            case MicButtonMode.PushToMuteWindowsMic:
                // Hold configured button to temporarily mute (unmuted when released!)
                bool wantTempMute = micTriggerDown && !muteChordBusy;
                if (wantTempMute != _isMicMuted && _actions.TrySetMicMute(wantTempMute))
                {
                    _isMicMuted = wantTempMute;
                    MicMuteChanged?.Invoke(wantTempMute);
                }
                if (!micTriggerDown) _muteUsedInChord = false;
                break;

            case MicButtonMode.PushToTalkKey:
                // Hold virtual Push-to-Talk key (e.g. F13 / V / T / RightCtrl) while configured button is held!
                bool wantKeyDown = micTriggerDown && !muteChordBusy;
                if (wantKeyDown && !_pttKeyHeld)
                {
                    _heldPttKey = settings.PushToTalkKey;
                    _actions.SetPushToTalkKey(_heldPttKey, true);
                    _pttKeyHeld = true;
                    _isMicMuted = false;
                    MicMuteChanged?.Invoke(false);
                }
                else if (!wantKeyDown && _pttKeyHeld)
                {
                    ReleasePttIfHeld();
                    _isMicMuted = true;
                    MicMuteChanged?.Invoke(true);
                }
                if (!micTriggerDown) _muteUsedInChord = false;
                break;

            default:
                ReleasePttIfHeld();
                if (!micTriggerDown) _muteUsedInChord = false;
                break;
        }

        ShouldSuppressPsChordInput = input.PsButton && (psPartnerDown || _psUsedInChord);
        _prevMute = micTriggerDown;
    }

    public static bool IsMicTriggerPressed(DualSenseInputState input, MicTriggerSource src) => src switch
    {
        MicTriggerSource.EdgeLeftPaddle => input.LeftPaddle,
        MicTriggerSource.EdgeRightPaddle => input.RightPaddle,
        MicTriggerSource.EdgeFnLeft => input.FnLeft,
        MicTriggerSource.EdgeFnRight => input.FnRight,
        _ => input.MuteButton
    };

    private bool TryAcquireOsShortcutSlot(long nowTicks)
    {
        if (nowTicks - _lastOsShortcutTicks < MinOsShortcutIntervalMs)
            return false;

        if (_osShortcutWindowStartTicks == 0 || nowTicks - _osShortcutWindowStartTicks >= OsShortcutBurstWindowMs)
        {
            _osShortcutWindowStartTicks = nowTicks;
            _osShortcutsInWindow = 0;
        }

        if (_osShortcutsInWindow >= MaxOsShortcutsPerWindow)
            return false;

        _osShortcutsInWindow++;
        _lastOsShortcutTicks = nowTicks;
        return true;
    }

    private void ReleasePttIfHeld()
    {
        if (_pttKeyHeld)
        {
            _actions.SetPushToTalkKey(_heldPttKey, false);
            _pttKeyHeld = false;
        }
    }
}
