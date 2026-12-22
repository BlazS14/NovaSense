<#
.SYNOPSIS
    Installs the official upstream drivers and runtime required by NovaSense:
    - usbip-win2 (https://github.com/vadimgrn/usbip-win2)
    - Nefarius HidHide (https://github.com/nefarius/HidHide)
    - Microsoft .NET 8 Desktop Runtime (x64)

.DESCRIPTION
    Downloads official signed installers directly from their upstream GitHub / Microsoft
    releases — no third-party binaries are bundled in the NovaSense repository.
    Run once on a new Windows 10/11 (x64) PC, then reboot.
#>
[CmdletBinding()]
param(
    [switch]$CheckOnly,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p = New-Object Security.Principal.WindowsPrincipal($id)
    return $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-UsbipInstalled {
    return (Test-Path 'C:\Program Files\USBip\usbip.exe')
}

function Test-HidHideInstalled {
    return (Test-Path 'C:\Program Files\Nefarius Software Solutions\HidHide\x64\HidHideCLI.exe') -or
           (Test-Path 'C:\Windows\System32\drivers\HidHide.sys')
}

function Test-DotNet8DesktopInstalled {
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

$hasUsbip   = Test-UsbipInstalled
$hasHidHide = Test-HidHideInstalled
$hasDotNet  = Test-DotNet8DesktopInstalled

Write-Host ("  [1] usbip-win2 driver     : " + $(if ($hasUsbip)   { "INSTALLED" } else { "MISSING" })) -ForegroundColor $(if ($hasUsbip)   { "Green" } else { "Yellow" })
Write-Host ("  [2] Nefarius HidHide      : " + $(if ($hasHidHide) { "INSTALLED" } else { "MISSING" })) -ForegroundColor $(if ($hasHidHide) { "Green" } else { "Yellow" })
Write-Host ("  [3] .NET 8 Desktop Runtime: " + $(if ($hasDotNet)  { "INSTALLED" } else { "MISSING" })) -ForegroundColor $(if ($hasDotNet)  { "Green" } else { "Yellow" })
Write-Host ""

if ($CheckOnly) {
    exit 0
}

if (-not $Force -and $hasUsbip -and $hasHidHide -and $hasDotNet) {
    Write-Host "All required drivers and runtimes are already installed! You can launch NovaSense.exe now." -ForegroundColor Green
    exit 0
}

if (-not (Test-IsAdmin)) {
    Write-Host "Administrator privileges are required to install Windows kernel drivers. Requesting elevation..." -ForegroundColor Yellow
    $argList = "-NoExit -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    if ($Force) { $argList += " -Force" }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argList
    exit 0
}

$tempDir = Join-Path $env:TEMP "NovaSense-DriverSetup"
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

function Get-LatestGitHubAsset {
    param([string]$Repo, [string]$Pattern)
    $headers = @{ "User-Agent" = "NovaSense-Setup" }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/latest" -Headers $headers
    $asset = $release.assets | Where-Object { $_.name -match $Pattern } | Select-Object -First 1
    if (-not $asset) {
        throw "Could not find release asset matching '$Pattern' in $Repo ($($release.tag_name))."
    }
    return @{ Tag = $release.tag_name; Name = $asset.name; Url = $asset.browser_download_url }
}

$needsReboot = $false

# 1. Install usbip-win2 (official signed MSI from vadimgrn/usbip-win2)
if ($Force -or -not $hasUsbip) {
    Write-Host "Fetching latest official usbip-win2 release..." -ForegroundColor Cyan
    $info = Get-LatestGitHubAsset -Repo "vadimgrn/usbip-win2" -Pattern "x64\.msi$"
    $msiPath = Join-Path $tempDir $info.Name
    Write-Host "  Downloading $($info.Name) ($($info.Tag))..."
    Invoke-WebRequest -Uri $info.Url -OutFile $msiPath -UseBasicParsing
    Write-Host "  Installing usbip-win2 (follow any driver prompt if shown)..."
    $proc = Start-Process msiexec.exe -ArgumentList "/i `"$msiPath`" /passive /norestart" -Wait -PassThru
    if ($proc.ExitCode -eq 3010) { $needsReboot = $true }
    elseif ($proc.ExitCode -ne 0) { Write-Warning "usbip-win2 installer returned exit code $($proc.ExitCode)." }
    else { Write-Host "  usbip-win2 installed successfully." -ForegroundColor Green }
    $needsReboot = $true
}

# 2. Install Nefarius HidHide (official signed setup EXE from nefarius/HidHide)
if ($Force -or -not $hasHidHide) {
    Write-Host "Fetching latest official Nefarius HidHide release..." -ForegroundColor Cyan
    $info = Get-LatestGitHubAsset -Repo "nefarius/HidHide" -Pattern "x64.*\.exe$"
    $exePath = Join-Path $tempDir $info.Name
    Write-Host "  Downloading $($info.Name) ($($info.Tag))..."
    Invoke-WebRequest -Uri $info.Url -OutFile $exePath -UseBasicParsing
    Write-Host "  Installing HidHide..."
    $proc = Start-Process $exePath -ArgumentList "/exenoui /qn /norestart" -Wait -PassThru
    if ($proc.ExitCode -eq 3010) { $needsReboot = $true }
    elseif ($proc.ExitCode -ne 0) {
        Write-Host "  Silent install returned $($proc.ExitCode); launching interactive HidHide installer..." -ForegroundColor Yellow
        Start-Process $exePath -Wait
    } else {
        Write-Host "  HidHide installed successfully." -ForegroundColor Green
    }
    $needsReboot = $true
}

# 3. Install Microsoft .NET 8 Desktop Runtime (x64)
if ($Force -or -not $hasDotNet) {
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
