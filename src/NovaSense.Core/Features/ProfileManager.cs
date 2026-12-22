using NovaSense.Core.Config;
using NovaSense.Core.Native;

namespace NovaSense.Core.Features;

/// <summary>
/// Watches the active Windows foreground executable and produces effective settings
/// by overlaying matching per-app AppProfile rules without mutating the base profile.
/// </summary>
public sealed class ProfileManager
{
    private readonly Func<string> _getForegroundProcess;
    private long _lastPollTicks;
    private string _currentProcess = string.Empty;
    private string _activeProfileName = "Default";

    public string CurrentForegroundProcess => _currentProcess;
    public string ActiveProfileName => _activeProfileName;

    public ProfileManager(Func<string>? foregroundProcessProvider = null)
    {
        _getForegroundProcess = foregroundProcessProvider ?? Win32Hid.GetForegroundProcessName;
    }

    public NovaSettings ResolveEffectiveSettings(NovaSettings baseSettings, long nowTicks)
    {
        // Always refresh foreground process every 250ms so NovaSense foreground preview works
        // even when per-app auto-profiles are disabled or empty.
        if (nowTicks - _lastPollTicks >= 250)
        {
            _lastPollTicks = nowTicks;
            _currentProcess = (_getForegroundProcess() ?? string.Empty).Trim().ToLowerInvariant();
        }

        if (!baseSettings.EnableAutoProfiles || baseSettings.Profiles.Count == 0)
        {
            _activeProfileName = "Default";
            return baseSettings;
        }

        if (string.IsNullOrEmpty(_currentProcess))
        {
            _activeProfileName = "Default";
            return baseSettings;
        }

        AppProfile? matched = null;
        foreach (var p in baseSettings.Profiles)
        {
            if (!p.Enabled) continue;
            var target = p.NormalizedProcessName;
            if (!string.IsNullOrEmpty(target) && string.Equals(target, _currentProcess, StringComparison.OrdinalIgnoreCase))
            {
                matched = p;
                break;
            }
        }

        if (matched == null)
        {
            _activeProfileName = "Default";
            return baseSettings;
        }

        _activeProfileName = matched.Name;
        var effective = baseSettings.Clone();
        if (matched.TouchpadMouseEnabled.HasValue) effective.TouchpadMouseEnabled = matched.TouchpadMouseEnabled.Value;
        if (matched.GyroMouseEnabled.HasValue) effective.GyroMouseEnabled = matched.GyroMouseEnabled.Value;
        if (matched.LightbarMode.HasValue) effective.LightbarMode = matched.LightbarMode.Value;
        if (matched.LightbarR.HasValue) effective.LightbarR = matched.LightbarR.Value;
        if (matched.LightbarG.HasValue) effective.LightbarG = matched.LightbarG.Value;
        if (matched.LightbarB.HasValue) effective.LightbarB = matched.LightbarB.Value;
        if (matched.YieldToGameLightbar.HasValue) effective.YieldToGameLightbar = matched.YieldToGameLightbar.Value;
        if (matched.YieldToGamePlayerLeds.HasValue) effective.YieldToGamePlayerLeds = matched.YieldToGamePlayerLeds.Value;
        if (matched.LeftTriggerPreset.HasValue) effective.LeftTriggerPreset = matched.LeftTriggerPreset.Value;
        if (matched.RightTriggerPreset.HasValue) effective.RightTriggerPreset = matched.RightTriggerPreset.Value;
        if (matched.YieldToGameTriggers.HasValue) effective.YieldToGameTriggers = matched.YieldToGameTriggers.Value;
        return effective;
    }
}
