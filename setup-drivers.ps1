<#
.SYNOPSIS
    Installs the official upstream drivers and runtime required by NovaSense:
    - usbip-win2 (https://github.com/vadimgrn/usbip-win2)
    - Nefarius HidHide (https://github.com/nefarius/HidHide)
    - Microsoft .NET 8 Desktop Runtime (x64) — automatically skipped for standalone builds

.DESCRIPTION
    Downloads official signed installers directly from their upstream GitHub / Microsoft
    releases — no third-party binaries are bundled in the NovaSense repository.
    Run once on a new Windows 10/11 (x64) PC, then reboot.
#>
[CmdletBinding()]
param(
    [switch]$CheckOnly,
    [switch]$Force,
    [switch]$SkipDotNet
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p = New-Object Security.Principal.WindowsPrincipal($id)
    return $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-UsbipInstalled {
    return (Test-Path 'C:\Program Files\USBip\usbip.exe') -or
           (Test-Path 'C:\Windows\System32\drivers\usbip2_ude.sys')
}

function Test-HidHideInstalled {
    return (Test-Path 'C:\Program Files\Nefarius Software Solutions\HidHide\x64\HidHideCLI.exe') -or
           (Test-Path 'C:\Windows\System32\drivers\HidHide.sys')
}

function Test-IsStandaloneBuild {
    if (-not $PSScriptRoot) { return $false }
    return (Test-Path (Join-Path $PSScriptRoot 'coreclr.dll'))
}

function Test-DotNet8DesktopInstalled {
    if (Test-Path 'C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App\8.*') {
        return $true
    }
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) { return $false }
    try {
        $runtimes = & dotnet --list-runtimes 2>$null
        return ($runtimes | Select-String -Pattern 'Microsoft\.WindowsDesktop\.App 8\.').Length -gt 0
    } catch {
        return $false
    }
}

Write-Host ""
Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "   NovaSense Driver & Runtime Setup (Windows x64) " -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan

$hasUsbip     = Test-UsbipInstalled
$hasHidHide   = Test-HidHideInstalled
$isStandalone = Test-IsStandaloneBuild
$hasDotNet    = Test-DotNet8DesktopInstalled
$needDotNet   = (-not $SkipDotNet) -and (-not $isStandalone) -and (-not $hasDotNet)

$dotNetStatus = if ($hasDotNet) { "INSTALLED" }
                elseif ($isStandalone) { "BUNDLED (Standalone)" }
                elseif ($SkipDotNet) { "SKIPPED" }
                else { "MISSING" }
$dotNetColor  = if ($hasDotNet -or $isStandalone -or $SkipDotNet) { "Green" } else { "Yellow" }

Write-Host ("  [1] usbip-win2 driver     : " + $(if ($hasUsbip)   { "INSTALLED" } else { "MISSING" })) -ForegroundColor $(if ($hasUsbip)   { "Green" } else { "Yellow" })
Write-Host ("  [2] Nefarius HidHide      : " + $(if ($hasHidHide) { "INSTALLED" } else { "MISSING" })) -ForegroundColor $(if ($hasHidHide) { "Green" } else { "Yellow" })
Write-Host ("  [3] .NET 8 Desktop Runtime: " + $dotNetStatus) -ForegroundColor $dotNetColor
Write-Host ""

if ($CheckOnly) {
    exit 0
}

if (-not $Force -and $hasUsbip -and $hasHidHide -and (-not $needDotNet)) {
    Write-Host "All required drivers and runtimes are already installed! You can launch NovaSense.exe now." -ForegroundColor Green
    exit 0
}

if (-not (Test-IsAdmin)) {
    Write-Host "Administrator privileges are required to install Windows kernel drivers. Requesting elevation..." -ForegroundColor Yellow
    $argList = "-NoExit -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    if ($Force) { $argList += " -Force" }
    if ($SkipDotNet) { $argList += " -SkipDotNet" }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argList
    exit 0
}

$tempDir = Join-Path $env:TEMP "NovaSense-DriverSetup"
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

function Get-LatestGitHubAsset {
    param([string]$Repo, [string]$Pattern)
    $headers = @{ "User-Agent" = "NovaSense-Setup/2.0" }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/latest" -Headers $headers
    $asset = $release.assets | Where-Object { $_.name -match $Pattern } | Select-Object -First 1
    if (-not $asset) {
        $available = ($release.assets | ForEach-Object { $_.name }) -join ", "
        throw "Could not find release asset matching '$Pattern' in $Repo ($($release.tag_name)). Available: $available"
    }
    return @{ Tag = $release.tag_name; Name = $asset.name; Url = $asset.browser_download_url }
}

$needsReboot = $false

# 1. Install usbip-win2 (official signed Inno Setup EXE or MSI from vadimgrn/usbip-win2)
if ($Force -or -not $hasUsbip) {
    Write-Host "Fetching latest official usbip-win2 release..." -ForegroundColor Cyan
    $info = Get-LatestGitHubAsset -Repo "vadimgrn/usbip-win2" -Pattern "(^|[_\-\.])x64([_\-\.].*)?\.(exe|msi)$"
    $installerPath = Join-Path $tempDir $info.Name
    Write-Host "  Downloading $($info.Name) ($($info.Tag))..."
    Invoke-WebRequest -Uri $info.Url -OutFile $installerPath -UseBasicParsing
    Write-Host "  Installing usbip-win2 (USB devices may briefly reconnect for 2-3 seconds)..."

    if ($installerPath -match '\.msi$') {
        $proc = Start-Process msiexec.exe -ArgumentList "/i `"$installerPath`" /passive /norestart" -Wait -PassThru
    } else {
        # usbip-win2 >= 0.9.x uses Inno Setup (.exe)
        $proc = Start-Process $installerPath -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-" -Wait -PassThru
        if ($proc.ExitCode -ne 0 -and $proc.ExitCode -ne 3010) {
            Write-Host "  Silent install returned $($proc.ExitCode); launching interactive usbip-win2 installer..." -ForegroundColor Yellow
            $proc = Start-Process $installerPath -Wait -PassThru
        }
    }

    if ($proc.ExitCode -eq 3010) {
        $needsReboot = $true
        Write-Host "  usbip-win2 installed (reboot required)." -ForegroundColor Green
    } elseif ($proc.ExitCode -ne 0) {
        Write-Warning "usbip-win2 installer returned exit code $($proc.ExitCode)."
    } else {
        Write-Host "  usbip-win2 installed successfully." -ForegroundColor Green
    }
    $needsReboot = $true
}

# 2. Install Nefarius HidHide (official signed setup EXE from nefarius/HidHide)
if ($Force -or -not $hasHidHide) {
    Write-Host "Fetching latest official Nefarius HidHide release..." -ForegroundColor Cyan
    $info = Get-LatestGitHubAsset -Repo "nefarius/HidHide" -Pattern "(^|[_\-\.])x64([_\-\.].*)?\.(exe|msi)$"
    $exePath = Join-Path $tempDir $info.Name
    Write-Host "  Downloading $($info.Name) ($($info.Tag))..."
    Invoke-WebRequest -Uri $info.Url -OutFile $exePath -UseBasicParsing
    Write-Host "  Installing HidHide..."
    $proc = Start-Process $exePath -ArgumentList "/exenoui /qn /norestart" -Wait -PassThru
    if ($proc.ExitCode -eq 3010 -or $proc.ExitCode -eq 1641) {
        $needsReboot = $true
        Write-Host "  HidHide installed (reboot required)." -ForegroundColor Green
    } elseif ($proc.ExitCode -ne 0) {
        Write-Host "  Silent install returned $($proc.ExitCode); launching interactive HidHide installer..." -ForegroundColor Yellow
        $proc = Start-Process $exePath -Wait -PassThru
    } else {
        Write-Host "  HidHide installed successfully." -ForegroundColor Green
    }
    $needsReboot = $true
}

# 3. Install Microsoft .NET 8 Desktop Runtime (x64) — only needed for non-standalone portable builds
if (($Force -and -not $SkipDotNet) -or $needDotNet) {
    Write-Host "Installing Microsoft .NET 8 Desktop Runtime (x64)..." -ForegroundColor Cyan
    $winget = Get-Command winget -ErrorAction SilentlyContinue
    if ($winget) {
        & winget install --id Microsoft.DotNet.DesktopRuntime.8 --accept-package-agreements --accept-source-agreements --silent
    } else {
        $dlUrl = "https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe"
        $rtPath = Join-Path $tempDir "windowsdesktop-runtime-8-win-x64.exe"
        Invoke-WebRequest -Uri $dlUrl -OutFile $rtPath -UseBasicParsing
        Start-Process $rtPath -ArgumentList "/install /quiet /norestart" -Wait
    }
    Write-Host "  .NET 8 Desktop Runtime ready." -ForegroundColor Green
}

Write-Host ""
if ($needsReboot) {
    Write-Host "Setup complete! Please RESTART Windows once so the usbip-win2 and HidHide kernel drivers finish loading." -ForegroundColor Yellow
} else {
    Write-Host "Setup complete! Launch NovaSense.exe and press the PS button on your DualSense." -ForegroundColor Green
}
