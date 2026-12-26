using NovaSense.Core.Config;
using NovaSense.Core.Native;

namespace NovaSense.Core.Features;

/// <summary>
/// Watches the active Windows foreground executable and produces effective settings
/// by overlaying matching per-app AppProfile rules without mutating the base profile.
/// Uses zero-allocation caching so calling at 250-800 Hz never triggers JSON cloning per packet.
/// </summary>
public sealed class ProfileManager
{
    private readonly Func<string> _getForegroundProcess;
    private readonly object _cacheLock = new();
    private long _lastPollTicks;
    private string _currentProcess = string.Empty;
    private string _activeProfileName = "Default";

    private long _settingsVersion;
    private long _cachedVersion = -1;
    private string _cachedProcess = string.Empty;
    private bool _cachedAutoEnabled;
    private NovaSettings? _cachedEffective;

    public string CurrentForegroundProcess => _currentProcess;
    public string ActiveProfileName => _activeProfileName;

    public ProfileManager(Func<string>? foregroundProcessProvider = null)
    {
        _getForegroundProcess = foregroundProcessProvider ?? Win32Hid.GetForegroundProcessName;
    }

    public void InvalidateCache() => Interlocked.Increment(ref _settingsVersion);

    public NovaSettings ResolveEffectiveSettings(NovaSettings baseSettings, long nowTicks)
    {
        // Always refresh foreground process every 250ms so NovaSense foreground preview works
        // even when per-app auto-profiles are disabled or empty.
        if (nowTicks - _lastPollTicks >= 250)
        {
            _lastPollTicks = nowTicks;
            _currentProcess = (_getForegroundProcess() ?? string.Empty).Trim().ToLowerInvariant();
        }

        bool autoEnabled = baseSettings.EnableAutoProfiles && baseSettings.Profiles.Count > 0;
        string proc = _currentProcess;
        long ver = Interlocked.Read(ref _settingsVersion);

        lock (_cacheLock)
        {
            if (_cachedEffective != null
                && _cachedVersion == ver
                && _cachedAutoEnabled == autoEnabled
                && string.Equals(_cachedProcess, proc, StringComparison.Ordinal))
            {
                return _cachedEffective;
            }

            if (!autoEnabled || string.IsNullOrEmpty(proc))
            {
                _activeProfileName = "Default";
                _cachedEffective = baseSettings;
                _cachedVersion = ver;
                _cachedAutoEnabled = autoEnabled;
                _cachedProcess = proc;
                return baseSettings;
            }

            AppProfile? matched = null;
            foreach (var p in baseSettings.Profiles)
            {
                if (!p.Enabled) continue;
                var target = p.NormalizedProcessName;
                if (!string.IsNullOrEmpty(target) && string.Equals(target, proc, StringComparison.OrdinalIgnoreCase))
                {
                    matched = p;
                    break;
                }
            }

            if (matched == null)
            {
                _activeProfileName = "Default";
                _cachedEffective = baseSettings;
                _cachedVersion = ver;
                _cachedAutoEnabled = autoEnabled;
                _cachedProcess = proc;
                return baseSettings;
            }

            _activeProfileName = matched.Name;
            var effective = baseSettings.Clone();
            if (matched.TouchpadMouseEnabled.HasValue) effective.TouchpadMouseEnabled = matched.TouchpadMouseEnabled.Value;
            if (matched.GyroMouseEnabled.HasValue) effective.GyroMouseEnabled = matched.GyroMouseEnabled.Value;
            if (matched.GyroOutputMode.HasValue) effective.GyroOutputMode = matched.GyroOutputMode.Value;
            if (matched.GyroActivation.HasValue) effective.GyroActivation = matched.GyroActivation.Value;
            if (matched.GyroSensitivityX.HasValue) effective.GyroSensitivityX = matched.GyroSensitivityX.Value;
            if (matched.GyroSensitivityY.HasValue) effective.GyroSensitivityY = matched.GyroSensitivityY.Value;
            if (matched.LightbarMode.HasValue) effective.LightbarMode = matched.LightbarMode.Value;
            if (matched.LightbarR.HasValue) effective.LightbarR = matched.LightbarR.Value;
            if (matched.LightbarG.HasValue) effective.LightbarG = matched.LightbarG.Value;
            if (matched.LightbarB.HasValue) effective.LightbarB = matched.LightbarB.Value;
            if (matched.YieldToGameLightbar.HasValue) effective.YieldToGameLightbar = matched.YieldToGameLightbar.Value;
            if (matched.YieldToGamePlayerLeds.HasValue) effective.YieldToGamePlayerLeds = matched.YieldToGamePlayerLeds.Value;
            if (matched.LeftTriggerPreset.HasValue) effective.LeftTriggerPreset = matched.LeftTriggerPreset.Value;
            if (matched.RightTriggerPreset.HasValue) effective.RightTriggerPreset = matched.RightTriggerPreset.Value;
            if (matched.YieldToGameTriggers.HasValue) effective.YieldToGameTriggers = matched.YieldToGameTriggers.Value;
            if (matched.AdaptiveTriggerIntensityPercent.HasValue) effective.AdaptiveTriggerIntensityPercent = matched.AdaptiveTriggerIntensityPercent.Value;
            if (matched.LeftStickCurve.HasValue) effective.LeftStickCurve = matched.LeftStickCurve.Value;
            if (matched.RightStickCurve.HasValue) effective.RightStickCurve = matched.RightStickCurve.Value;
            if (matched.HapticsGain.HasValue) effective.HapticsGain = matched.HapticsGain.Value;
            if (matched.AudioToHapticsEnabled.HasValue) effective.AudioToHapticsEnabled = matched.AudioToHapticsEnabled.Value;
            if (matched.EnableXInputFallback.HasValue) effective.EnableXInputFallback = matched.EnableXInputFallback.Value;
            effective.Clamp();

            _cachedEffective = effective;
            _cachedVersion = ver;
            _cachedAutoEnabled = autoEnabled;
            _cachedProcess = proc;
            return effective;
        }
    }
}
