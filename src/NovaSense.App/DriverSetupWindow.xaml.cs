using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using NovaSense.Core.Config;
using NovaSense.Core.Diagnostics;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;

namespace NovaSense.App;

public partial class DriverSetupWindow : Window
{
    private readonly bool _autoStartInstall;
    private readonly bool _forceReinstall;
    private readonly NovaSettings? _settings;
    private readonly StringBuilder _log = new();
    private CancellationTokenSource? _cts;
    private bool _isInstalling;
    private bool _completedNeedsReboot;

    public bool InstallSucceeded { get; private set; }
    public Process? LaunchedElevatedProcess { get; private set; }

    public DriverSetupWindow(bool autoStartInstall, bool forceReinstall, NovaSettings? settings)
    {
        _autoStartInstall = autoStartInstall;
        _forceReinstall = forceReinstall;
        _settings = settings;

        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Hid.EnableDarkTitleBar(hwnd);
        };

        if (_settings == null || _autoStartInstall)
            DontAskAgainCheck.Visibility = Visibility.Collapsed;

        RefreshStatusBadges();

        Loaded += async (_, _) =>
        {
            if (_autoStartInstall)
            {
                await RunInstallAsync();
            }
        };
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_isInstalling)
        {
            e.Cancel = true;
            return;
        }
        SavePromptPreference();
        _cts?.Cancel();
        base.OnClosing(e);
    }

    private void SavePromptPreference()
    {
        if (_settings != null && DontAskAgainCheck.Visibility == Visibility.Visible)
        {
            bool skip = DontAskAgainCheck.IsChecked == true;
            if (_settings.SkipDriverSetupPrompt != skip)
            {
                _settings.SkipDriverSetupPrompt = skip;
                _settings.Save();
            }
        }
    }

    private DriverHealthReport RefreshStatusBadges()
    {
        var report = DriverHealthChecker.Check();

        SetBadge(UsbIpBadge, UsbIpBadgeText,
            report.UsbIpInstalled ? "INSTALLED" : "MISSING",
            report.UsbIpInstalled ? BadgeTone.Green : BadgeTone.Red);

        if (report.HidHideInstalled && !report.NeedsReboot)
            SetBadge(HidHideBadge, HidHideBadgeText, "ACTIVE", BadgeTone.Green);
        else if (report.HidHideInstalled && report.NeedsReboot)
            SetBadge(HidHideBadge, HidHideBadgeText, "REBOOT NEEDED", BadgeTone.Amber);
        else
            SetBadge(HidHideBadge, HidHideBadgeText, "MISSING", BadgeTone.Red);

        if (report.AllInstalled && !_forceReinstall)
        {
            TitleText.Text = report.NeedsReboot ? "Restart Windows to Finish Setup" : "All Required Drivers Installed";
            SubtitleText.Text = report.NeedsReboot
                ? "Both usbip-win2 and Nefarius HidHide are installed. Restart Windows once so the kernel drivers load cleanly."
                : "Your PC has both usbip-win2 and Nefarius HidHide ready for wireless USB DualSense haptics and adaptive triggers.";
            if (!_isInstalling && !_completedNeedsReboot)
            {
                ActionBtn.Content = report.NeedsReboot ? "Restart Windows Now" : "Reinstall / Repair Drivers";
                _completedNeedsReboot = report.NeedsReboot;
                SkipOrCloseBtn.Content = "Close";
            }
        }
        else if (!_isInstalling)
        {
            TitleText.Text = "Required Drivers Missing";
            SubtitleText.Text = $"Missing {report.MissingSummary}. NovaSense can download and install the official signed drivers automatically.";
            ActionBtn.Content = DriverAutoInstaller.IsAdministrator()
                ? "Install Missing Drivers"
                : "Install Missing Drivers (Admin)";
        }

        return report;
    }

    private enum BadgeTone { Green, Amber, Red }

    private static void SetBadge(System.Windows.Controls.Border border, System.Windows.Controls.TextBlock text, string label, BadgeTone tone)
    {
        text.Text = label;
        (Color bg, Color bd, Color fg) = tone switch
        {
            BadgeTone.Green => (Color.FromRgb(18, 46, 38), Color.FromRgb(40, 112, 88), Color.FromRgb(94, 234, 180)),
            BadgeTone.Amber => (Color.FromRgb(51, 39, 17), Color.FromRgb(133, 97, 30), Color.FromRgb(251, 191, 36)),
            _ => (Color.FromRgb(46, 24, 34), Color.FromRgb(99, 41, 62), Color.FromRgb(255, 154, 168))
        };
        border.Background = new SolidColorBrush(bg);
        border.BorderBrush = new SolidColorBrush(bd);
        text.Foreground = new SolidColorBrush(fg);
    }

    private void AppendInstallLog(string line)
    {
        _log.AppendLine($"[{DateTime.Now:HH:mm:ss}] {line}");
        InstallLogBox.Text = _log.ToString();
        InstallLogBox.ScrollToEnd();
    }

    private async void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (_isInstalling)
            return;

        if (_completedNeedsReboot)
        {
            var confirm = System.Windows.MessageBox.Show(
                this,
                "Restart Windows now so the newly installed kernel drivers finish loading?",
                "Restart Windows",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm == MessageBoxResult.Yes)
            {
                try
                {
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0")
                    {
                        UseShellExecute = true,
                        CreateNoWindow = true
                    });
                }
                catch (Exception ex)
                {
                    NovaLog.Warn($"Windows restart request failed: {ex.Message}");
                }
            }
            return;
        }

        var health = DriverHealthChecker.Check();
        bool force = _forceReinstall || health.AllInstalled;

        // If we are not running elevated, launch an elevated copy of NovaSense.exe --install-drivers
        // and close this prompt cleanly so only one sleek setup window appears on screen.
        if (!DriverAutoInstaller.IsAdministrator())
        {
            try
            {
                string exePath = ResolveSelfExecutablePath();
                string args = force ? "--install-drivers --force" : "--install-drivers";
                var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = args,
                    UseShellExecute = true,
                    Verb = "runas"
                });
                LaunchedElevatedProcess = proc;
                SavePromptPreference();
                Close();
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // User cancelled UAC prompt
                NovaLog.Info("Driver setup UAC elevation cancelled by user.");
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(
                    this,
                    $"Could not start elevated driver setup: {ex.Message}",
                    "NovaSense Driver Setup",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            return;
        }

        await RunInstallAsync(forceOverride: force);
    }

    private async Task RunInstallAsync(bool? forceOverride = null)
    {
        bool force = forceOverride ?? _forceReinstall;

        if (!DriverAutoInstaller.IsAdministrator())
        {
            ProgressCard.Visibility = Visibility.Visible;
            ProgressStageText.Text = "Administrator Privileges Required";
            ProgressDetailText.Text = "Please click Install to approve the Windows Administrator prompt.";
            return;
        }

        _isInstalling = true;
        _cts = new CancellationTokenSource();

        DontAskAgainCheck.Visibility = Visibility.Collapsed;
        ProgressCard.Visibility = Visibility.Visible;
        ActionBtn.IsEnabled = false;
        ActionBtn.Content = "Installing…";
        SkipOrCloseBtn.IsEnabled = false;
        TitleText.Text = "Installing Required Drivers…";
        SubtitleText.Text = "Downloading and installing official signed drivers from GitHub. Please wait.";

        AppendInstallLog("Starting automated driver setup…");

        var progress = new Progress<DriverInstallProgress>(p =>
        {
            ProgressStageText.Text = p.Stage;
            ProgressDetailText.Text = p.Detail;
            InstallProgressBar.IsIndeterminate = p.IsIndeterminate;
            InstallProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ProgressPctText.Text = p.IsIndeterminate ? "" : $"{(int)Math.Round(p.Percent)}%";
            AppendInstallLog($"{p.Stage}: {p.Detail}");
        });

        try
        {
            var result = await DriverAutoInstaller.InstallMissingAsync(force, progress, _cts.Token);
            InstallSucceeded = result.Success;
            _completedNeedsReboot = result.Success && result.NeedsReboot;

            _isInstalling = false;
            RefreshStatusBadges();

            if (result.Success)
            {
                TitleText.Text = "Driver Setup Complete!";
                SubtitleText.Text = result.Summary;
                NoticeBanner.Background = new SolidColorBrush(Color.FromRgb(18, 44, 36));
                NoticeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(42, 118, 92));
                NoticeText.Foreground = new SolidColorBrush(Color.FromRgb(167, 243, 208));
                NoticeText.Text = "Please restart Windows once so the usbip-win2 and HidHide kernel drivers finish loading, then launch NovaSense and press the PS button!";

                ActionBtn.IsEnabled = true;
                ActionBtn.Content = "Restart Windows Now";
                SkipOrCloseBtn.IsEnabled = true;
                SkipOrCloseBtn.Content = "Restart Later";
            }
            else
            {
                TitleText.Text = "Driver Setup Incomplete";
                SubtitleText.Text = result.Summary;
                NoticeBanner.Background = new SolidColorBrush(Color.FromRgb(50, 22, 30));
                NoticeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(126, 46, 65));
                NoticeText.Foreground = new SolidColorBrush(Color.FromRgb(255, 185, 196));
                NoticeText.Text = "You can retry below, or check your internet connection and run setup-drivers.ps1 manually.";

                ActionBtn.IsEnabled = true;
                ActionBtn.Content = "Retry Install";
                SkipOrCloseBtn.IsEnabled = true;
                SkipOrCloseBtn.Content = "Close";
            }
        }
        catch (Exception ex)
        {
            _isInstalling = false;
            AppendInstallLog($"ERROR: {ex.Message}");
            TitleText.Text = "Driver Setup Failed";
            SubtitleText.Text = ex.Message;
            ActionBtn.IsEnabled = true;
            ActionBtn.Content = "Retry Install";
            SkipOrCloseBtn.IsEnabled = true;
            SkipOrCloseBtn.Content = "Close";
        }
    }

    private void OnSkipOrCloseClick(object sender, RoutedEventArgs e)
    {
        SavePromptPreference();
        Close();
    }

    public static string ResolveSelfExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath)
            && !processPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(processPath))
        {
            return processPath;
        }

        string candidate = Path.Combine(AppContext.BaseDirectory, "NovaSense.exe");
        if (File.Exists(candidate))
            return candidate;

        return processPath ?? "NovaSense.exe";
    }
}
