# Developer shortcut: install the already built plugin (see Build.ps1 -Install), or -Uninstall it.
# Uninstall removes only PeakWebcam.dll (kept in BepInEx\webcam-backups\dev-*); ffmpeg, logs and settings stay.
param([switch]$Uninstall,[string]$GamePath)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
if(-not $GamePath){$GamePath=$PwcGame}
if(-not $Uninstall){& (Join-Path $PSScriptRoot 'Build.ps1') -Install -NoBuild -GamePath $GamePath;return}
$game=[IO.Path]::GetFullPath($GamePath)
if(-not(Test-Path -LiteralPath (Join-Path $game 'PEAK.exe') -PathType Leaf)){throw "PEAK.exe not found in $game"}
Assert-PwcGameClosed $game
$installed=Join-Path $game 'BepInEx\plugins\PeakWebcam\PeakWebcam.dll'
if(-not(Test-Path -LiteralPath $installed)){Write-Output 'PeakWebcam.dll is not installed';return}
$backup=Join-Path $game ('BepInEx\webcam-backups\dev-'+(Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
[IO.Directory]::CreateDirectory($backup)|Out-Null
Copy-Item -LiteralPath $installed -Destination (Join-Path $backup 'PeakWebcam.dll')
Remove-Item -LiteralPath $installed
Write-Output "Uninstalled; previous DLL saved in $backup"
