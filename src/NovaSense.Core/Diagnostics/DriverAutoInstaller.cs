using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using NovaSense.Core.Logging;

namespace NovaSense.Core.Diagnostics;

public sealed record GitHubReleaseAsset(string Tag, string Name, string DownloadUrl);

public sealed record DriverInstallProgress(
    string Stage,
    string Detail,
    double Percent,
    bool IsIndeterminate = false,
    bool IsError = false);

public sealed record DriverInstallResult(
    bool Success,
    bool NeedsReboot,
    string Summary,
    DriverHealthReport PostCheck);

/// <summary>
/// Downloads and installs official upstream Windows x64 drivers (vadimgrn/usbip-win2 &amp; nefarius/HidHide)
/// directly from their official GitHub releases. No third-party binaries are bundled.
/// </summary>
public static partial class DriverAutoInstaller
{
    public const string UsbipRepo = "vadimgrn/usbip-win2";
    public const string HidHideRepo = "nefarius/HidHide";

    // Matches x64 Windows installers (.exe or .msi) while excluding arm64 / checksums / archives.
    [GeneratedRegex(@"(^|[_\-\.])x64([_\-\.].*)?\.(exe|msi)$", RegexOptions.IgnoreCase)]
    private static partial Regex X64InstallerRegex();

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NovaSense-DriverSetup/2.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Selects the matching Windows x64 installer (.exe or .msi) from a GitHub release asset list.
    /// </summary>
    public static GitHubReleaseAsset? SelectX64InstallerAsset(
        string tag,
        IEnumerable<(string Name, string DownloadUrl)> assets)
    {
        var list = assets.Where(a => !string.IsNullOrWhiteSpace(a.Name) && !string.IsNullOrWhiteSpace(a.DownloadUrl)).ToList();

        // Prefer .exe first (usbip-win2 >= 0.9.x uses Inno Setup .exe; HidHide uses Advanced Installer .exe),
        // then fall back to .msi if a release ships an MSI package.
        var match = list.FirstOrDefault(a =>
            X64InstallerRegex().IsMatch(a.Name) && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(match.Name))
        {
            match = list.FirstOrDefault(a =>
                X64InstallerRegex().IsMatch(a.Name) && a.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
        }

        return string.IsNullOrEmpty(match.Name)
            ? null
            : new GitHubReleaseAsset(tag, match.Name, match.DownloadUrl);
    }

    public static async Task<GitHubReleaseAsset> FetchLatestInstallerAssetAsync(
        string repo,
        CancellationToken ct = default)
    {
        string url = $"https://api.github.com/repos/{repo}/releases/latest";
        using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        string tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl)
            ? tagEl.GetString() ?? "latest"
            : "latest";

        var assets = new List<(string Name, string Url)>();
        if (doc.RootElement.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsEl.EnumerateArray())
            {
                string? name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                string? dl = item.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(dl))
                    assets.Add((name, dl));
            }
        }

        var selected = SelectX64InstallerAsset(tag, assets);
        if (selected == null)
        {
            string available = assets.Count == 0 ? "(none)" : string.Join(", ", assets.Select(a => a.Name));
            throw new InvalidOperationException(
                $"No Windows x64 installer (.exe/.msi) found in {repo} ({tag}). Available assets: {available}");
        }

        return selected;
    }

    public static async Task<DriverInstallResult> InstallMissingAsync(
        bool forceReinstall = false,
        IProgress<DriverInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var initial = DriverHealthChecker.Check();
        bool installUsbip = forceReinstall || !initial.UsbIpInstalled;
        bool installHidHide = forceReinstall || !initial.HidHideInstalled;

        if (!installUsbip && !installHidHide)
        {
            progress?.Report(new DriverInstallProgress("All Set", "All required drivers are already installed.", 100));
            return new DriverInstallResult(true, initial.NeedsReboot, "All required drivers are already installed.", initial);
        }

        if (!IsAdministrator())
        {
            const string err = "Administrator privileges are required to install Windows kernel drivers.";
            progress?.Report(new DriverInstallProgress("Elevation Required", err, 0, IsError: true));
            return new DriverInstallResult(false, false, err, initial);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "NovaSense-DriverSetup");
        Directory.CreateDirectory(tempDir);

        int totalSteps = (installUsbip ? 1 : 0) + (installHidHide ? 1 : 0);
        int completedSteps = 0;
        bool needsReboot = false;
        var errors = new List<string>();

        if (installUsbip)
        {
            try
            {
                double basePct = (completedSteps * 100.0) / totalSteps;
                double slice = 100.0 / totalSteps;

                progress?.Report(new DriverInstallProgress(
                    "usbip-win2",
                    "Fetching latest official usbip-win2 release from GitHub…",
                    basePct + slice * 0.05,
                    IsIndeterminate: true));

                var asset = await FetchLatestInstallerAssetAsync(UsbipRepo, ct).ConfigureAwait(false);
                string localPath = Path.Combine(tempDir, asset.Name);

                await DownloadFileAsync(asset.DownloadUrl, localPath, (dlPct, mbDone, mbTotal) =>
                {
                    string sizeText = mbTotal > 0 ? $"{mbDone:0.1} / {mbTotal:0.1} MB" : $"{mbDone:0.1} MB";
                    progress?.Report(new DriverInstallProgress(
                        "usbip-win2",
                        $"Downloading {asset.Name} ({asset.Tag}) — {sizeText}",
                        basePct + slice * (0.05 + 0.55 * dlPct)));
                }, ct).ConfigureAwait(false);

                progress?.Report(new DriverInstallProgress(
                    "usbip-win2",
                    "Installing usbip-win2 kernel driver (USB devices may briefly reconnect)…",
                    basePct + slice * 0.70,
                    IsIndeterminate: true));

                int exitCode = await RunUsbipInstallerAsync(localPath, ct).ConfigureAwait(false);
                NovaLog.Info($"usbip-win2 installer ({asset.Name}) exited with code {exitCode}.");

                if (exitCode == 0 || exitCode == 3010)
                {
                    needsReboot = true;
                    progress?.Report(new DriverInstallProgress(
                        "usbip-win2",
                        $"usbip-win2 {asset.Tag} installed successfully.",
                        basePct + slice));
                }
                else
                {
                    errors.Add($"usbip-win2 installer exited with code {exitCode}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                NovaLog.Error($"usbip-win2 auto-install failed: {ex.Message}");
                errors.Add($"usbip-win2: {ex.Message}");
            }
            completedSteps++;
        }

        if (installHidHide)
        {
            try
            {
                double basePct = (completedSteps * 100.0) / totalSteps;
                double slice = 100.0 / totalSteps;

                progress?.Report(new DriverInstallProgress(
                    "Nefarius HidHide",
                    "Fetching latest official Nefarius HidHide release from GitHub…",
                    basePct + slice * 0.05,
                    IsIndeterminate: true));

                var asset = await FetchLatestInstallerAssetAsync(HidHideRepo, ct).ConfigureAwait(false);
                string localPath = Path.Combine(tempDir, asset.Name);

                await DownloadFileAsync(asset.DownloadUrl, localPath, (dlPct, mbDone, mbTotal) =>
                {
                    string sizeText = mbTotal > 0 ? $"{mbDone:0.1} / {mbTotal:0.1} MB" : $"{mbDone:0.1} MB";
                    progress?.Report(new DriverInstallProgress(
                        "Nefarius HidHide",
                        $"Downloading {asset.Name} ({asset.Tag}) — {sizeText}",
                        basePct + slice * (0.05 + 0.55 * dlPct)));
                }, ct).ConfigureAwait(false);

                progress?.Report(new DriverInstallProgress(
                    "Nefarius HidHide",
                    "Installing Nefarius HidHide kernel driver…",
                    basePct + slice * 0.70,
                    IsIndeterminate: true));

                int exitCode = await RunHidHideInstallerAsync(localPath, ct).ConfigureAwait(false);
                NovaLog.Info($"HidHide installer ({asset.Name}) exited with code {exitCode}.");

                if (exitCode == 0 || exitCode == 3010 || exitCode == 1641)
                {
                    needsReboot = true;
                    progress?.Report(new DriverInstallProgress(
                        "Nefarius HidHide",
                        $"Nefarius HidHide {asset.Tag} installed successfully.",
                        basePct + slice));
                }
                else
                {
                    errors.Add($"HidHide installer exited with code {exitCode}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                NovaLog.Error($"HidHide auto-install failed: {ex.Message}");
                errors.Add($"HidHide: {ex.Message}");
            }
            completedSteps++;
        }

        var postCheck = DriverHealthChecker.Check();
        bool allOk = errors.Count == 0 && postCheck.AllInstalled;

        string summary = allOk
            ? "Drivers installed successfully! Please restart Windows once so the kernel drivers finish loading."
            : errors.Count > 0
                ? $"Setup finished with issues: {string.Join(" | ", errors)}"
                : $"Still missing: {postCheck.MissingSummary}. Please run setup again or install manually.";

        progress?.Report(new DriverInstallProgress(
            allOk ? "Setup Complete" : "Setup Incomplete",
            summary,
            100,
            IsError: !allOk));

        return new DriverInstallResult(allOk, needsReboot || postCheck.NeedsReboot, summary, postCheck);
    }

    private static async Task DownloadFileAsync(
        string url,
        string destinationPath,
        Action<double, double, double> onProgress,
        CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? -1;
        double totalMb = totalBytes > 0 ? totalBytes / (1024.0 * 1024.0) : -1;

        string tmpPath = destinationPath + ".download";
        await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            byte[] buffer = new byte[81920];
            long received = 0;
            long lastReportMs = 0;
            var sw = Stopwatch.StartNew();

            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;

                if (sw.ElapsedMilliseconds - lastReportMs >= 100)
                {
                    lastReportMs = sw.ElapsedMilliseconds;
                    double pct = totalBytes > 0 ? Math.Clamp((double)received / totalBytes, 0, 1) : 0.5;
                    onProgress(pct, received / (1024.0 * 1024.0), totalMb);
                }
            }
            onProgress(1.0, received / (1024.0 * 1024.0), totalMb > 0 ? totalMb : received / (1024.0 * 1024.0));
        }

        File.Move(tmpPath, destinationPath, overwrite: true);
    }

    private static async Task<int> RunUsbipInstallerAsync(string installerPath, CancellationToken ct)
    {
        if (installerPath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return await RunProcessAsync("msiexec.exe", $"/i \"{installerPath}\" /passive /norestart", ct).ConfigureAwait(false);
        }

        // usbip-win2 >= 0.9.x uses Inno Setup (.exe)
        int code = await RunProcessAsync(
            installerPath,
            "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
            ct).ConfigureAwait(false);

        if (code != 0 && code != 3010)
        {
            NovaLog.Warn($"usbip-win2 silent install returned {code}; falling back to interactive installer.");
            code = await RunProcessAsync(installerPath, "", ct).ConfigureAwait(false);
        }

        return code;
    }

    private static async Task<int> RunHidHideInstallerAsync(string installerPath, CancellationToken ct)
    {
        if (installerPath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return await RunProcessAsync("msiexec.exe", $"/i \"{installerPath}\" /passive /norestart", ct).ConfigureAwait(false);
        }

        // Nefarius HidHide uses Advanced Installer (.exe)
        int code = await RunProcessAsync(
            installerPath,
            "/exenoui /qn /norestart",
            ct).ConfigureAwait(false);

        if (code != 0 && code != 3010 && code != 1641)
        {
            NovaLog.Warn($"HidHide silent install returned {code}; falling back to interactive installer.");
            code = await RunProcessAsync(installerPath, "", ct).ConfigureAwait(false);
        }

        return code;
    }

    private static async Task<int> RunProcessAsync(string fileName, string arguments, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true
            }
        };
        proc.Start();
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return proc.ExitCode;
    }
}
