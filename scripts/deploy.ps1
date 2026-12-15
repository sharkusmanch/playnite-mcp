# Builds the plugin and copies it into the local Playnite Extensions folder.
# Playnite locks the plugin DLL while running; pass -Restart to close Playnite
# gracefully before copying and start it again afterwards.
param(
    [string]$Configuration = 'Debug',
    [switch]$Restart
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\src\PlayniteMcp\PlayniteMcp.csproj'
$target = Join-Path $env:APPDATA 'Playnite\Extensions\PlayniteMcpFork'
$playniteExe = Join-Path $env:LOCALAPPDATA 'Playnite\Playnite.DesktopApp.exe'

dotnet build $project -c $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$running = Get-Process -Name 'Playnite.DesktopApp', 'Playnite.FullscreenApp' -ErrorAction SilentlyContinue
if ($running) {
    if (-not $Restart) {
        throw 'Playnite is running and locks the plugin DLL. Close it or pass -Restart.'
    }

    # --shutdown asks the running instance to exit cleanly (works when minimized to tray).
    Start-Process $playniteExe -ArgumentList '--shutdown'
    $running | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue
    if (Get-Process -Name 'Playnite.DesktopApp', 'Playnite.FullscreenApp' -ErrorAction SilentlyContinue) {
        throw 'Playnite did not exit within 30 seconds.'
    }
}

$output = Join-Path $PSScriptRoot "..\src\PlayniteMcp\bin\$Configuration"
New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item (Join-Path $output '*') $target -Recurse -Force
Write-Host "Deployed to $target"

if ($Restart) {
    Start-Process $playniteExe
    Write-Host 'Playnite started.'
}
