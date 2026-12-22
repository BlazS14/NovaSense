using Microsoft.Win32;
using NovaSense.Core.Logging;

namespace NovaSense.App.Helpers;

public static class StartupRegistry
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "NovaSense";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);

            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    key.SetValue(ValueName, $"\"{exe}\" --minimized");
                    NovaLog.Info("Autostart enabled in HKCU Run key.");
                }
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                NovaLog.Info("Autostart removed from HKCU Run key.");
            }
        }
        catch (Exception ex)
        {
            NovaLog.Warn($"Could not update autostart registry: {ex.Message}");
        }
    }
}
