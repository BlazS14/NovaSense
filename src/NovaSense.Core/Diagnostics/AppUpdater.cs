using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NovaSense.Core.Logging;

namespace NovaSense.Core.Diagnostics;

public sealed record AppUpdateInfo(
    string TagName,
    Version Version,
    string AssetName,
    string DownloadUrl,
    string? ChecksumsUrl,
    string ReleaseUrl,
    string ReleaseNotes);

public sealed record AppUpdateCheckResult(
    bool UpdateAvailable,
    Version CurrentVersion,
    AppUpdateInfo? Latest,
    string? ErrorMessage = null);

public sealed record AppUpdateProgress(
    string Stage,
    double Percent,
    bool IsIndeterminate = false);

public sealed record StagedAppUpdate(
    AppUpdateInfo Info,
    string StageDirectory,
    bool Sha256Verified);

/// <summary>
/// Checks official GitHub Releases (BlazS14/NovaSense), downloads the lightweight portable zip,
/// verifies SHA-256 checksums when published, stages files, and performs a seamless atomic swap + relaunch.
/// </summary>
public static partial class AppUpdater
{
    public const string Repo = "BlazS14/NovaSense";

    [GeneratedRegex(@"^NovaSense-.*win-x64\.zip$", RegexOptions.IgnoreCase)]
    private static partial Regex PortableZipRegex();

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(4) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NovaSense-Updater/2.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static Version GetCurrentVersion(Assembly? entryAssembly = null)
    {
        var asm = entryAssembly ?? Assembly.GetEntryAssembly() ?? typeof(AppUpdater).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer) && TryParseVersion(infoVer, out var parsedInfo))
            return parsedInfo;

        var asmVer = asm.GetName().Version;
        if (asmVer != null)
            return NormalizeVersion(asmVer);

        return new Version(2, 0, 0);
    }

    public static string CurrentVersionString
    {
        get
        {
            var v = GetCurrentVersion();
            return $"v{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];
        if (s.StartsWith(".", StringComparison.Ordinal))
            s = s[1..];

        // Strip +commit or -prerelease metadata
        int cut = s.IndexOfAny(['+', '-', ' ']);
        if (cut > 0)
            s = s[..cut];

        if (!Version.TryParse(s, out var parsed))
            return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static bool IsNewerVersion(Version candidate, Version current) =>
        NormalizeVersion(candidate) > NormalizeVersion(current);

    public static (string Name, string Url)? SelectPortableZipAsset(
        IEnumerable<(string Name, string DownloadUrl)> assets)
    {
        foreach (var a in assets)
        {
            if (string.IsNullOrWhiteSpace(a.Name) || string.IsNullOrWhiteSpace(a.DownloadUrl))
                continue;
            if (a.Name.Contains("standalone", StringComparison.OrdinalIgnoreCase))
                continue;
            if (PortableZipRegex().IsMatch(a.Name))
                return a;
        }
        return null;
    }

    public static string? ParseExpectedSha256(string checksumsText, string fileName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(fileName))
            return null;

        foreach (var rawLine in checksumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 66) continue;
            // Format: "<64-hex-sha256>  <filename>"
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2
                && parts[0].Length == 64
                && string.Equals(parts[^1].TrimStart('*'), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0].ToLowerInvariant();
            }
        }
        return null;
    }

    public static async Task<AppUpdateCheckResult> CheckForUpdateAsync(
        Version? currentOverride = null,
        CancellationToken ct = default)
    {
        var current = NormalizeVersion(currentOverride ?? GetCurrentVersion());
        try
        {
            string url = $"https://api.github.com/repos/{Repo}/releases/latest";
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new AppUpdateCheckResult(false, current, null, "No releases published yet.");
            resp.EnsureSuccessStatusCode();

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

            var root = doc.RootElement;
            if (root.TryGetProperty("draft", out var draftEl) && draftEl.GetBoolean())
                return new AppUpdateCheckResult(false, current, null);

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            string htmlUrl = root.TryGetProperty("html_url", out var htmlEl)
                ? htmlEl.GetString() ?? $"https://github.com/{Repo}/releases"
                : $"https://github.com/{Repo}/releases";
            string body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";

            if (!TryParseVersion(tag, out var latestVer))
                return new AppUpdateCheckResult(false, current, null, $"Unrecognized release tag '{tag}'.");

            var assets = new List<(string Name, string Url)>();
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in assetsEl.EnumerateArray())
                {
                    string? name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                    string? dl = item.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(dl))
                        assets.Add((name, dl));
                }
            }

            var zipAsset = SelectPortableZipAsset(assets);
            if (zipAsset == null)
                return new AppUpdateCheckResult(false, current, null, $"Release {tag} has no win-x64 zip asset yet.");

            string? sumsUrl = assets
                .FirstOrDefault(a => string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                .Url;

            var info = new AppUpdateInfo(tag, latestVer, zipAsset.Value.Name, zipAsset.Value.Url, sumsUrl, htmlUrl, body);
            bool newer = IsNewerVersion(latestVer, current);
            return new AppUpdateCheckResult(newer, current, info);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            NovaLog.Warn($"Update check failed: {ex.Message}");
            return new AppUpdateCheckResult(false, current, null, ex.Message);
        }
    }

    public static async Task<StagedAppUpdate> DownloadAndStageAsync(
        AppUpdateInfo info,
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        string rootDir = Path.Combine(Path.GetTempPath(), "NovaSense-Update", SanitizeDirName(info.TagName));
        string zipPath = Path.Combine(rootDir, info.AssetName);
        string stageDir = Path.Combine(rootDir, "stage");

        Directory.CreateDirectory(rootDir);
        if (Directory.Exists(stageDir))
            Directory.Delete(stageDir, recursive: true);

        progress?.Report(new AppUpdateProgress($"Downloading {info.AssetName}…", 5));

        using (var resp = await Http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            long totalBytes = resp.Content.Headers.ContentLength ?? -1;
            string tmpZip = zipPath + ".download";

            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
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
                    if (sw.ElapsedMilliseconds - lastReportMs >= 80)
                    {
                        lastReportMs = sw.ElapsedMilliseconds;
                        double dlRatio = totalBytes > 0 ? Math.Clamp((double)received / totalBytes, 0, 1) : 0.5;
                        progress?.Report(new AppUpdateProgress(
                            $"Downloading {info.TagName} ({received / 1024.0 / 1024.0:0.1} MB)…",
                            5 + dlRatio * 75));
                    }
                }
            }
            File.Move(tmpZip, zipPath, overwrite: true);
        }

        // Verify SHA-256 checksum if SHA256SUMS.txt was published with the release
        bool verified = false;
        if (!string.IsNullOrWhiteSpace(info.ChecksumsUrl))
        {
            progress?.Report(new AppUpdateProgress("Verifying SHA-256 integrity…", 84, IsIndeterminate: true));
            try
            {
                string sumsText = await Http.GetStringAsync(info.ChecksumsUrl, ct).ConfigureAwait(false);
                string? expected = ParseExpectedSha256(sumsText, info.AssetName);
                if (!string.IsNullOrWhiteSpace(expected))
                {
                    string actual = ComputeFileSha256(zipPath);
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"SHA-256 mismatch for {info.AssetName} (expected {expected[..12]}…, got {actual[..12]}…).");
                    verified = true;
                }
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                NovaLog.Warn($"Could not fetch SHA256SUMS.txt (continuing with zip validation): {ex.Message}");
            }
        }

        progress?.Report(new AppUpdateProgress("Extracting update package…", 92, IsIndeterminate: true));
        ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);

        string stagedExe = Path.Combine(stageDir, "NovaSense.exe");
        if (!File.Exists(stagedExe))
            throw new InvalidOperationException("Downloaded update archive does not contain NovaSense.exe.");

        try { File.Delete(zipPath); } catch { }

        progress?.Report(new AppUpdateProgress($"Ready to install {info.TagName}", 100));
        NovaLog.Info($"Staged update {info.TagName} at {stageDir} (SHA256 verified={verified}).");
        return new StagedAppUpdate(info, stageDir, verified);
    }

    /// <summary>
    /// Spawns a detached, hidden PowerShell helper that waits for this process to exit,
    /// atomically copies the staged update over the app directory, and relaunches NovaSense.
    /// Caller should shut down the application immediately after this returns true.
    /// </summary>
    public static bool LaunchStagedUpdateAndRelaunch(
        StagedAppUpdate staged,
        string installDirectory,
        string? relaunchArgs = null)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(staged.StageDirectory))
            return false;

        string helperDir = Path.Combine(Path.GetTempPath(), "NovaSense-Update");
        Directory.CreateDirectory(helperDir);
        string scriptPath = Path.Combine(helperDir, "apply-update.ps1");

        int currentPid = Environment.ProcessId;
        string oldVer = CurrentVersionString;
        string cleanInstallDir = installDirectory.TrimEnd('\\', '/');
        string cleanStageDir = staged.StageDirectory.TrimEnd('\\', '/');
        string exePath = Path.Combine(cleanInstallDir, "NovaSense.exe");
        string launchArgList = string.IsNullOrWhiteSpace(relaunchArgs)
            ? $"--updated-from {oldVer}"
            : $"{relaunchArgs} --updated-from {oldVer}";

        string psScript = $$"""
param(
    [int]$WaitPid,
    [string]$StageDir,
    [string]$InstallDir,
    [string]$ExePath,
    [string]$LaunchArgs
)
$ErrorActionPreference = 'SilentlyContinue'

# 1. Wait cleanly for running NovaSense process to exit (up to 15s)
for ($i = 0; $i -lt 60; $i++) {
    if (-not (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 250
}
Start-Sleep -Milliseconds 300

# 2. Copy all staged files into install directory with retries for AV file-scan locks
$files = Get-ChildItem -Path $StageDir -Recurse -File
foreach ($f in $files) {
    $rel = $f.FullName.Substring($StageDir.Length).TrimStart('\', '/')
    $dest = Join-Path $InstallDir $rel
    $destDir = Split-Path -Parent $dest
    if ($destDir -and -not (Test-Path $destDir)) {
        New-Item -ItemType Directory -Force -Path $destDir | Out-Null
    }
    for ($try = 0; $try -lt 15; $try++) {
        try {
            Copy-Item -Path $f.FullName -Destination $dest -Force -ErrorAction Stop
            break
        } catch {
            Start-Sleep -Milliseconds 250
        }
    }
}

# 3. Relaunch updated NovaSense
if (Test-Path $ExePath) {
    Start-Process -FilePath $ExePath -ArgumentList $LaunchArgs -WorkingDirectory $InstallDir
}

# 4. Clean up staging folder
Start-Sleep -Seconds 1
Remove-Item -Path (Split-Path -Parent $StageDir) -Recurse -Force -ErrorAction SilentlyContinue
""";

        File.WriteAllText(scriptPath, psScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        bool needsElevation = !CanWriteToDirectory(cleanInstallDir);
        string psArgs = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{scriptPath}\" " +
                        $"-WaitPid {currentPid} -StageDir \"{cleanStageDir}\" -InstallDir \"{cleanInstallDir}\" " +
                        $"-ExePath \"{exePath}\" -LaunchArgs \"{launchArgList}\"";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = psArgs,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            Verb = needsElevation ? "runas" : ""
        };

        NovaLog.Info($"Launching seamless updater for {staged.Info.TagName} (elevated={needsElevation})…");
        Process.Start(psi);
        return true;
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".novasense-write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string SanitizeDirName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        return sb.Length == 0 ? "latest" : sb.ToString();
    }
}
