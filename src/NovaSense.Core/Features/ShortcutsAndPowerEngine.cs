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
    public bool TryToggleMicMute(out bool newMutedState) => CoreAudioMicSync.TryToggleDefaultMicMute(out newMutedState);
    public bool TryGetMicMuted(out bool muted) => CoreAudioMicSync.TryGetDefaultMicMuted(out muted);
}

/// <summary>
/// Handles Couch Mode chords (PS + D-Pad / Cross / Create), Idle Auto-Sleep timer,
/// quick PS+Options (1.5s) Bluetooth power-off chord, and DualSense Mute button Windows Mic sync.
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
            return 0x00; // Off

        return settings.MicMuteLedStyle == MicMuteLedStyle.PulseWhenMuted
            ? (byte)0x02 // Pulsing orange
            : (byte)0x01; // Solid orange
    }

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

        // 3. Couch Media & Volume Chords (PS + D-Pad / Cross / Create)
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
            if (psCross && !_prevPsCross)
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

        // 4. Windows Mic Mute Sync (standalone Mute press on release, ignoring Mute + Touchpad chord)
        if (settings.SyncWindowsMicMute)
        {
            if (input.MuteButton && input.TouchpadButton)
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
