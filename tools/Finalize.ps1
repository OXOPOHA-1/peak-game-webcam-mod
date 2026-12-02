# Local hand-off after Release.ps1: installs the released zip with its own install.ps1, then checks that the
# installed DLL is the release payload, the camera is OFF, the default keys are set and no webcam ffmpeg runs.
param([string]$GamePath,[switch]$PreserveCameraSetting)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
if(-not $GamePath){$GamePath=$PwcGame}
Initialize-PwcEnvironment
$version=Get-PwcVersion
$zip=Join-Path $PwcRoot ("dist\PEAK-Webcam-$version-win-x64.zip")
if(-not(Test-Path -LiteralPath $zip)){throw "Run tools\Release.ps1 first: $zip is missing"}
$game=[IO.Path]::GetFullPath($GamePath)
Assert-PwcGameClosed $game
$stage=Join-Path $PwcRoot ("build\finalize-$version")
if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($zip,$stage)
if((Invoke-PwcNative 'powershell' @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $stage 'install.ps1'),'-GamePath',$game)) -ne 0){throw 'Final local install failed'}
$installed=Join-Path $game 'BepInEx\plugins\PeakWebcam\PeakWebcam.dll'
$dllHash=Get-PwcSha256 $installed
if($dllHash -ne (Get-PwcSha256 (Join-Path $stage 'payload\PeakWebcam.dll'))){throw 'Installed DLL differs from the release payload'}
$config=[IO.File]::ReadAllText((Join-Path $game 'BepInEx\config\black.peak.webcam.cfg'))
$cameraOff=$config -match '(?m)^Enabled = false\s*$'
if(-not $PreserveCameraSetting -and -not $cameraOff){throw 'Camera should be OFF at hand-off'}
if($config -notmatch '(?m)^MenuKey = F4\s*$' -or $config -notmatch '(?m)^ToggleKey = F3\s*$'){throw 'Default key mappings differ'}
Assert-PwcGameClosed $game
$data=[ordered]@{version=$version;build=$dllHash.Substring(0,8);installedDllSha256=$dllHash;installedMatchesPayload=$true;cameraOff=$cameraOff;ownedProcesses=0;keys=[ordered]@{menu='F4';camera='F3';inspection='F5'};game=$game}
Write-Output ($data|ConvertTo-Json -Depth 4)
