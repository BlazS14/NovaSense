param(
  [string]$DotnetExe = $env:DOTNET_EXE
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($DotnetExe) -or -not (Test-Path $DotnetExe)) {
  $DotnetExe = "dotnet"
}

Write-Host "Running unit tests..."
& $DotnetExe test "$PSScriptRoot\NovaSense.sln" -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Publishing NovaSense (win-x64)..."
& $DotnetExe publish "$PSScriptRoot\src\NovaSense.App\NovaSense.App.csproj" `
  -c Release -r win-x64 --no-self-contained -o "$PSScriptRoot\dist\NovaSense"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (Test-Path "$PSScriptRoot\setup-drivers.ps1") {
  Copy-Item "$PSScriptRoot\setup-drivers.ps1" "$PSScriptRoot\dist\NovaSense\setup-drivers.ps1" -Force
}

Write-Host "Done! Executable ready at: $PSScriptRoot\dist\NovaSense\NovaSense.exe"
