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
    bool TryToggleMicMute(out bool newMutedState);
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
    public bool TryGetMicMuted(out bool muted) => CoreAudioMicSync.TryGetDefaultMicMuted(out muted);
}

/// <summary>
/// Handles Couch Mode chords (PS + D-Pad / Cross / Create), customizable Windows window/exit keybinds
/// (Alt+Tab, Win+D, Alt+F4 hold, Esc, Win+Tab, etc.), Idle Auto-Sleep timer, quick PS+Options (1.5s)
/// Bluetooth power-off chord, and DualSense Mute button Windows Mic sync.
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

    private bool _prevMute;
    private bool _muteUsedInChord;
    private long _lastMicPollTicks;
    private bool _isMicMuted;

    public bool IsMicMuted => _isMicMuted;
    public int IdleSeconds { get; private set; }

    public event Action<string>? PowerOffRequested;
    public event Action<bool>? MicMuteChanged;
    public event Action<string>? ShortcutTriggered;

    public ShortcutsAndPowerEngine(ISystemShortcutActions? actions = null)
    {
        _actions = actions ?? new Win32SystemShortcutActions();
        _lastActivityTicks = Environment.TickCount64;
        if (_actions.TryGetMicMuted(out bool m))
            _isMicMuted = m;
    }

    public byte? GetDesiredMuteLedMode(NovaSettings settings)
    {
        if (!settings.SyncWindowsMicMute)
            return null;

        if (!_isMicMuted || settings.MicMuteLedStyle == MicMuteLedStyle.Off)
            return 0x00;

        return settings.MicMuteLedStyle == MicMuteLedStyle.PulseWhenMuted
            ? (byte)0x02
            : (byte)0x01;
    }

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
                PowerOffRequested?.Invoke($"Idle auto-sleep ({settings.IdleAutoOffMinutes} min)");
                return;
            }
        }

        // 2. Quick Power-Off Chord: Hold PS + Options for 1.5 seconds
        if (settings.EnablePowerOffChord && input.PsButton && input.Options)
        {
            if (_powerOffChordStartTicks == 0)
                _powerOffChordStartTicks = nowTicks;
            else if (!_powerOffTriggered && (nowTicks - _powerOffChordStartTicks) >= 1500)
            {
                _powerOffTriggered = true;
                PowerOffRequested?.Invoke("Quick power-off chord (PS + Options)");
                return;
            }
        }
        else
        {
            _powerOffChordStartTicks = 0;
        }

        // 3. Customizable Controller Keybinds (Alt+Tab, Win+D, Alt+F4 hold, Esc, Win+Tab, etc.)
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

                    if (!_chordDownSince.TryGetValue(bind.Chord, out long since))
                    {
                        _chordDownSince[bind.Chord] = nowTicks;
                        since = nowTicks;
                    }

                    long requiredHoldMs = bind.HoldToTrigger ? 1000 : 0;
                    if (!_chordFired.Contains(bind.Chord) && (nowTicks - since) >= requiredHoldMs)
                    {
                        _chordFired.Add(bind.Chord);
                        _actions.ExecuteKeybind(bind.Action);
                        ShortcutTriggered?.Invoke($"{FormatChordLabel(bind.Chord)} → {FormatActionLabel(bind.Action)}");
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

            if (psUp && (!_prevPsUp || nowTicks - _lastVolumeRepeatTicks >= 160))
            {
                _lastVolumeRepeatTicks = nowTicks;
                _actions.VolumeUp();
                if (!_prevPsUp) ShortcutTriggered?.Invoke("Volume Up");
            }
            if (psDown && (!_prevPsDown || nowTicks - _lastVolumeRepeatTicks >= 160))
            {
                _lastVolumeRepeatTicks = nowTicks;
                _actions.VolumeDown();
                if (!_prevPsDown) ShortcutTriggered?.Invoke("Volume Down");
            }
            if (psLeft && !_prevPsLeft)
            {
                _actions.MediaPrev();
                ShortcutTriggered?.Invoke("Previous Track");
            }
            if (psRight && !_prevPsRight)
            {
                _actions.MediaNext();
                ShortcutTriggered?.Invoke("Next Track");
            }
            // Don't double-fire Play/Pause if user mapped PS + Cross to a custom keybind
            bool customUsesPsCross = settings.EnableCustomKeybinds &&
                settings.Keybinds.Any(b => b.Enabled && b.Action != KeybindAction.Disabled && b.Chord == ControllerChord.PsCross);
            if (!customUsesPsCross && psCross && !_prevPsCross)
            {
                _actions.MediaPlayPause();
                ShortcutTriggered?.Invoke("Play / Pause");
            }
            if (psCreate && !_prevPsCreate)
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

        // 5. Windows Mic Mute Sync (standalone Mute press on release, ignoring Mute chords)
        if (settings.SyncWindowsMicMute)
        {
            if (input.MuteButton && (input.TouchpadButton || input.L1 || input.R1))
                _muteUsedInChord = true;

            if (_prevMute && !input.MuteButton)
            {
                if (!_muteUsedInChord && _actions.TryToggleMicMute(out bool newMuted))
                {
                    _isMicMuted = newMuted;
                    MicMuteChanged?.Invoke(newMuted);
                }
                _muteUsedInChord = false;
            }
            _prevMute = input.MuteButton;

            if (nowTicks - _lastMicPollTicks >= 1500)
            {
                _lastMicPollTicks = nowTicks;
                if (_actions.TryGetMicMuted(out bool polled) && polled != _isMicMuted)
                {
                    _isMicMuted = polled;
                    MicMuteChanged?.Invoke(polled);
                }
            }
        }
        else
        {
            _prevMute = input.MuteButton;
            _muteUsedInChord = false;
        }
    }
}
