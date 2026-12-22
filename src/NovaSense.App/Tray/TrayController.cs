using System.Drawing;
using System.Windows.Forms;
using NovaSense.App.Helpers;
using NovaSense.Core.Bridge;
using NovaSense.Core.Config;

namespace NovaSense.App.Tray;

public sealed class TrayController : IDisposable
{
    private readonly NovaBridgeController _bridge;
    private readonly BatteryTrayIconRenderer _renderer = new();
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _batteryItem;
    private readonly ToolStripMenuItem _touchpadItem;
    private readonly ToolStripMenuItem _gyroItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private string _lastIconKey = string.Empty;
    private string _lastTooltip = string.Empty;
    private string _lastStatusText = string.Empty;
    private string _lastBatteryText = string.Empty;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? QuitRequested;
    public event Action? SettingsUpdatedFromTray;
    public event Action? UpdateCheckRequested;

    public TrayController(NovaBridgeController bridge)
    {
        _bridge = bridge;

        var menu = new ContextMenuStrip
        {
            BackColor = Color.FromArgb(18, 22, 32),
            ForeColor = Color.FromArgb(235, 240, 250),
            ShowImageMargin = false
        };

        _statusItem = new ToolStripMenuItem("NovaSense — Searching…") { Enabled = false };
        _batteryItem = new ToolStripMenuItem("Battery: --") { Enabled = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(_batteryItem);
        menu.Items.Add(new ToolStripSeparator());

        _touchpadItem = new ToolStripMenuItem("Touchpad Mouse Mode")
        {
            CheckOnClick = false,
            Checked = _bridge.Settings.TouchpadMouseEnabled
        };
        _touchpadItem.Click += (_, _) =>
        {
            _bridge.Settings.TouchpadMouseEnabled = !_bridge.Settings.TouchpadMouseEnabled;
            _bridge.Settings.Save();
            _bridge.NotifySettingsChanged();
            _touchpadItem.Checked = _bridge.Settings.TouchpadMouseEnabled;
            SettingsUpdatedFromTray?.Invoke();
        };
        menu.Items.Add(_touchpadItem);

        _gyroItem = new ToolStripMenuItem("6-Axis Gyro Aiming")
        {
            CheckOnClick = false,
            Checked = _bridge.Settings.GyroMouseEnabled
        };
        _gyroItem.Click += (_, _) =>
        {
            _bridge.Settings.GyroMouseEnabled = !_bridge.Settings.GyroMouseEnabled;
            _bridge.Settings.Save();
            _bridge.NotifySettingsChanged();
            _gyroItem.Checked = _bridge.Settings.GyroMouseEnabled;
            SettingsUpdatedFromTray?.Invoke();
        };
        menu.Items.Add(_gyroItem);

        var lightMenu = new ToolStripMenuItem("Lightbar Mode");
        AddLightPreset(lightMenu, "Battery Gradient", () => _bridge.Settings.LightbarMode = LightbarMode.BatteryGradient);
        AddLightPreset(lightMenu, "Audio / Haptics Reactive", () => _bridge.Settings.LightbarMode = LightbarMode.AudioReactive);
        AddLightPreset(lightMenu, "Player Slot Colors (P1–P5)", () => _bridge.Settings.LightbarMode = LightbarMode.PlayerSlotColor);
        AddLightPreset(lightMenu, "PS5 Blue", () => { _bridge.Settings.LightbarMode = LightbarMode.Solid; _bridge.Settings.LightbarR = 0; _bridge.Settings.LightbarG = 80; _bridge.Settings.LightbarB = 255; });
        AddLightPreset(lightMenu, "Pure Red", () => { _bridge.Settings.LightbarMode = LightbarMode.Solid; _bridge.Settings.LightbarR = 255; _bridge.Settings.LightbarG = 0; _bridge.Settings.LightbarB = 0; });
        AddLightPreset(lightMenu, "Hot Pink", () => { _bridge.Settings.LightbarMode = LightbarMode.Solid; _bridge.Settings.LightbarR = 255; _bridge.Settings.LightbarG = 0; _bridge.Settings.LightbarB = 120; });
        AddLightPreset(lightMenu, "Cyan", () => { _bridge.Settings.LightbarMode = LightbarMode.Solid; _bridge.Settings.LightbarR = 0; _bridge.Settings.LightbarG = 230; _bridge.Settings.LightbarB = 255; });
        AddLightPreset(lightMenu, "Rainbow Wave", () => _bridge.Settings.LightbarMode = LightbarMode.Rainbow);
        AddLightPreset(lightMenu, "Breathing", () => _bridge.Settings.LightbarMode = LightbarMode.Breathing);
        AddLightPreset(lightMenu, "Off", () => _bridge.Settings.LightbarMode = LightbarMode.Off);
        menu.Items.Add(lightMenu);

        var powerOffItem = new ToolStripMenuItem("Power Off Active Controller");
        powerOffItem.Click += (_, _) => _bridge.PowerOffSlot();
        menu.Items.Add(powerOffItem);

        _autoStartItem = new ToolStripMenuItem("Start with Windows")
        {
            Checked = StartupRegistry.IsEnabled()
        };
        _autoStartItem.Click += (_, _) =>
        {
            bool next = !StartupRegistry.IsEnabled();
            StartupRegistry.SetEnabled(next);
            _bridge.Settings.AutoStartWithWindows = next;
            _bridge.Settings.Save();
            _autoStartItem.Checked = next;
            SettingsUpdatedFromTray?.Invoke();
        };
        menu.Items.Add(_autoStartItem);

        menu.Items.Add(new ToolStripSeparator());

        var openItem = new ToolStripMenuItem("Open NovaSense Control Center");
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += (_, _) => OpenRequested?.Invoke();
        menu.Items.Add(openItem);

        var updateItem = new ToolStripMenuItem("Check for Updates");
        updateItem.Click += (_, _) => UpdateCheckRequested?.Invoke();
        menu.Items.Add(updateItem);

        var kofiItem = new ToolStripMenuItem("Support NovaSense on Ko-fi");
        kofiItem.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://ko-fi.com/C0S12CWDPD") { UseShellExecute = true }); } catch { }
        };
        menu.Items.Add(kofiItem);

        var quitItem = new ToolStripMenuItem("Quit");
        quitItem.Click += (_, _) => QuitRequested?.Invoke();
        menu.Items.Add(quitItem);

        menu.Opening += (_, _) =>
        {
            _touchpadItem.Checked = _bridge.Settings.TouchpadMouseEnabled;
            _gyroItem.Checked = _bridge.Settings.GyroMouseEnabled;
            _autoStartItem.Checked = StartupRegistry.IsEnabled();
        };

        _notifyIcon = new NotifyIcon
        {
            Icon = _renderer.Render(false, 0, false, false),
            Text = "NovaSense — Waiting for DualSense",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    private void AddLightPreset(ToolStripMenuItem parent, string title, Action apply)
    {
        var item = new ToolStripMenuItem(title);
        item.Click += (_, _) =>
        {
            apply();
            _bridge.Settings.Save();
            _bridge.NotifySettingsChanged();
            SettingsUpdatedFromTray?.Invoke();
        };
        parent.DropDownItems.Add(item);
    }

    public void Update(BridgeStatusSnapshot snap)
    {
        if (_disposed) return;
        bool pluggedIn = snap.IsCharging || snap.IsFull || snap.IsPluggedInHold;
        string iconKey = $"{snap.IsConnected}|{snap.BatteryPercent}|{snap.IsCharging}|{snap.IsTouchpadMouseEnabled}|{pluggedIn}";
        if (!string.Equals(iconKey, _lastIconKey, StringComparison.Ordinal))
        {
            _lastIconKey = iconKey;
            _notifyIcon.Icon = _renderer.Render(snap.IsConnected, snap.BatteryPercent, snap.IsCharging, snap.IsTouchpadMouseEnabled, pluggedIn);
        }

        if (!snap.IsConnected)
        {
            SetIfChanged(ref _lastStatusText, "DualSense: Disconnected", v => _statusItem.Text = v);
            SetIfChanged(ref _lastBatteryText, "Battery: --", v => _batteryItem.Text = v);
            SetIfChanged(ref _lastTooltip, "NovaSense — Waiting for DualSense", v => _notifyIcon.Text = v);
            return;
        }

        string chg = snap.IsFull ? " (Full)"
            : snap.IsPluggedInHold ? " (Plugged In)"
            : snap.IsCharging ? " (Charging)"
            : "";
        string pads = snap.ConnectedCount > 1 ? $" [{snap.ConnectedCount} pads]" : "";
        SetIfChanged(ref _lastStatusText, $"P{snap.SelectedSlotIndex + 1} {snap.ControllerName} — {snap.PollingRateHz} Hz{pads}", v => _statusItem.Text = v);
        SetIfChanged(ref _lastBatteryText, $"Battery: {snap.BatteryPercent}%{chg} {snap.EstimatedTimeRemaining}", v => _batteryItem.Text = v);

        string tooltip = $"NovaSense{pads}: {snap.BatteryPercent}%{chg} | {snap.PollingRateHz} Hz";
        if (tooltip.Length > 63) tooltip = tooltip[..63];
        SetIfChanged(ref _lastTooltip, tooltip, v => _notifyIcon.Text = v);
    }

    private static void SetIfChanged(ref string field, string next, Action<string> apply)
    {
        if (!string.Equals(field, next, StringComparison.Ordinal))
        {
            field = next;
            apply(next);
        }
    }

    public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        _notifyIcon.ShowBalloonTip(4000, title, text, icon);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _renderer.Dispose();
    }
}
