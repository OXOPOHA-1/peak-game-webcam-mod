# Removes PEAK Webcam. Settings, logs, BepInEx and other mods stay.
param([string]$GamePath)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'install.ps1') -GamePath $GamePath -Uninstall
exit $LASTEXITCODE
