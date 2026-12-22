using System.Windows;
using NovaSense.App.Tray;
using NovaSense.Core.Bridge;
using NovaSense.Core.Config;
using NovaSense.Core.Logging;

namespace NovaSense.App;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\NovaSense_SingleInstance";
    private const string QuitEventName = @"Local\NovaSense_QuitEvent";
    private const string QuitKeepCloakEventName = @"Local\NovaSense_QuitKeepCloakEvent";
    private const string ShowEventName = @"Local\NovaSense_ShowEvent";

    private Mutex? _mutex;
    private EventWaitHandle? _quitEvent;
    private EventWaitHandle? _quitKeepCloakEvent;
    private EventWaitHandle? _showEvent;
    private NovaBridgeController? _bridge;
    private TrayController? _tray;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        NovaLog.Initialize();

        if (e.Args.Any(a => string.Equals(a, "--quit", StringComparison.OrdinalIgnoreCase)))
        {
            bool keepCloak = e.Args.Any(a => string.Equals(a, "--keep-cloak", StringComparison.OrdinalIgnoreCase));
            string evName = keepCloak ? QuitKeepCloakEventName : QuitEventName;
            if (EventWaitHandle.TryOpenExisting(evName, out var existingQuit))
                existingQuit.Set();
            else if (keepCloak && EventWaitHandle.TryOpenExisting(QuitEventName, out var fallbackQuit))
                fallbackQuit.Set();
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--install-drivers", StringComparison.OrdinalIgnoreCase)))
        {
            bool force = e.Args.Any(a => string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase));
            var setupWin = new DriverSetupWindow(autoStartInstall: true, forceReinstall: force, settings: null);
            setupWin.Closed += (_, _) => Shutdown(setupWin.InstallSucceeded ? 0 : 1);
            setupWin.Show();
            return;
        }

        _mutex = new Mutex(true, MutexName, out bool isFirst);
        if (!isFirst)
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existingShow))
                existingShow.Set();
            Shutdown(0);
            return;
        }

        _quitEvent = new EventWaitHandle(false, EventResetMode.ManualReset, QuitEventName);
        _ = Task.Run(() =>
        {
            _quitEvent.WaitOne();
            Dispatcher.BeginInvoke(() => ShutdownGracefully(keepHidHideCloaks: false));
        });

        _quitKeepCloakEvent = new EventWaitHandle(false, EventResetMode.ManualReset, QuitKeepCloakEventName);
        _ = Task.Run(() =>
        {
            _quitKeepCloakEvent.WaitOne();
            Dispatcher.BeginInvoke(() => ShutdownGracefully(keepHidHideCloaks: true));
        });

        // Uncloak HidHide cleanly if Windows shuts down or restarts while NovaSense is in the tray
        SessionEnding += (_, _) => ShutdownGracefully(keepHidHideCloaks: false);

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _ = Task.Run(() =>
        {
            try
            {
                while (_showEvent.WaitOne())
                {
                    Dispatcher.BeginInvoke(ShowMainWindow);
                }
            }
            catch (ObjectDisposedException) { }
        });

        var settings = NovaSettings.Load();
        _bridge = new NovaBridgeController(settings);
        _tray = new TrayController(_bridge);
        _window = new MainWindow(_bridge);

        _tray.OpenRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _tray.QuitRequested += () => Dispatcher.BeginInvoke(() => ShutdownGracefully(keepHidHideCloaks: false));
        _tray.SettingsUpdatedFromTray += () => Dispatcher.BeginInvoke(() => _window?.SyncFromSettings());
        _tray.UpdateCheckRequested += () => Dispatcher.BeginInvoke(() =>
        {
            ShowMainWindow();
            _window?.TriggerManualUpdateCheck();
        });

        _bridge.StatusChanged += snap => Dispatcher.BeginInvoke(() =>
        {
            _tray?.Update(snap);
            _window?.ApplyStatus(snap);
        });
        _bridge.LowBatteryAlert += pct => Dispatcher.BeginInvoke(() =>
        {
            _tray?.ShowBalloon("DualSense Battery Low", $"Controller battery is at {pct}%. Plug in a USB-C cable soon.", System.Windows.Forms.ToolTipIcon.Warning);
        });
        _bridge.TouchpadMouseToggled += enabled => Dispatcher.BeginInvoke(() =>
        {
            _window?.SyncFromSettings();
            _tray?.ShowBalloon("Touchpad Mouse", enabled ? "Laptop trackpad mode enabled." : "Laptop trackpad mode disabled.", System.Windows.Forms.ToolTipIcon.Info);
        });
        _bridge.GyroMouseToggled += enabled => Dispatcher.BeginInvoke(() =>
        {
            _window?.SyncFromSettings();
            _tray?.ShowBalloon("Gyro-to-Mouse", enabled ? "Gyro mouse aiming enabled." : "Gyro mouse aiming disabled.", System.Windows.Forms.ToolTipIcon.Info);
        });
        _bridge.NotificationRequested += msg => Dispatcher.BeginInvoke(() =>
        {
            _tray?.ShowBalloon("NovaSense", msg, System.Windows.Forms.ToolTipIcon.Info);
        });

        _bridge.Start();
        _window.StartStartupUpdateCheck();

        bool minimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase))
                         || settings.StartMinimizedToTray;
        if (!minimized)
            ShowMainWindow();

        // If we just restarted from a seamless auto-update, celebrate with a brief confirmation toast
        int updatedIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--updated-from", StringComparison.OrdinalIgnoreCase));
        if (updatedIdx >= 0)
        {
            string prevVer = updatedIdx + 1 < e.Args.Length ? e.Args[updatedIdx + 1] : "";
            string nowVer = NovaSense.Core.Diagnostics.AppUpdater.CurrentVersionString;
            string msg = string.IsNullOrWhiteSpace(prevVer)
                ? $"NovaSense updated to {nowVer}!"
                : $"NovaSense seamlessly updated from {prevVer} to {nowVer}!";
            NovaLog.Info(msg);
            _tray?.ShowBalloon("NovaSense Updated", msg, System.Windows.Forms.ToolTipIcon.Info);
        }
    }

    public void ShowTrayNotification(string title, string message)
    {
        _tray?.ShowBalloon(title, message, System.Windows.Forms.ToolTipIcon.Info);
    }

    public void ApplyStagedUpdateAndRestart(NovaSense.Core.Diagnostics.StagedAppUpdate staged)
    {
        bool startMin = _bridge?.Settings.StartMinimizedToTray == true && (_window == null || !_window.IsVisible);
        string relaunchArgs = startMin ? "--minimized" : "";
        if (NovaSense.Core.Diagnostics.AppUpdater.LaunchStagedUpdateAndRelaunch(staged, AppContext.BaseDirectory, relaunchArgs))
        {
            // Keep HidHide cloaks active during the seamless 2-second exe swap so running games can't hijack the raw BT pad!
            ShutdownGracefully(keepHidHideCloaks: true);
        }
    }

    private void ShowMainWindow()
    {
        if (_window == null)
            return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ShutdownGracefully(bool keepHidHideCloaks = false)
    {
        NovaLog.Info(keepHidHideCloaks
            ? "NovaSense restarting cleanly (preserving HidHide cloaks across handoff)."
            : "NovaSense shutting down cleanly.");
        if (_bridge != null)
            _bridge.PreserveHidHideOnDispose = keepHidHideCloaks;
        _window?.AllowClose();
        _window?.Close();
        _bridge?.Dispose();
        _tray?.Dispose();
        _showEvent?.Dispose();
        _quitEvent?.Dispose();
        _quitKeepCloakEvent?.Dispose();
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        Shutdown(0);
    }
}
