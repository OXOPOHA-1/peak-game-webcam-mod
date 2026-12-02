# Builds the Windows plugin. -Install copies it into the game for a local test: refused while PEAK or the
# webcam's ffmpeg runs, and the previously installed DLL is kept in BepInEx\webcam-backups\dev-*.
param([switch]$Install,[string]$GamePath,[switch]$NoBuild)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
if(-not $GamePath){$GamePath=$PwcGame}
Initialize-PwcEnvironment
$dll=Join-Path $PwcRoot 'build\plugin\PeakWebcam.dll'
if(-not $NoBuild){
 try{$dll=Build-PwcPlugin windows}catch{throw 'Build failed; installed files were not touched.'}
}
if(-not(Test-Path -LiteralPath $dll -PathType Leaf)){throw "Plugin not built: $dll"}
$build=Get-PwcBuildCode $dll
if(-not $Install){Write-Output ("Built {0} (build {1})" -f $dll,$build);return}

$game=[IO.Path]::GetFullPath($GamePath)
if(-not(Test-Path -LiteralPath (Join-Path $game 'PEAK.exe') -PathType Leaf)){throw "PEAK.exe not found in $game"}
Assert-PwcGameClosed $game
$plugins=Join-Path $game 'BepInEx\plugins'
$target=Join-Path $plugins 'PeakWebcam'
$installed=Join-Path $target 'PeakWebcam.dll'
foreach($parked in @(($installed+'.director-audit-disabled'),($installed+'.disabled'))){
 if(Test-Path -LiteralPath $parked){throw "PeakDirector has parked the webcam as $parked. Restore it with PeakDirector's tools first; nothing was changed."}
}
if(Test-Path -LiteralPath $plugins){
 $duplicates=@(Get-ChildItem -LiteralPath $plugins -Filter 'PeakWebcam.dll' -Recurse -File | Where-Object {$_.FullName -ne $installed})
 if($duplicates.Count -gt 0){throw ('Another PeakWebcam.dll would load twice: '+($duplicates.FullName -join ', ')+'. Remove it with the installer first; nothing was changed.')}
}
$backup=$null
if(Test-Path -LiteralPath $installed){
 if((Get-PwcSha256 $installed) -eq (Get-PwcSha256 $dll)){Write-Output "Build $build is already installed in $target";return}
 $backup=Join-Path $game ('BepInEx\webcam-backups\dev-'+(Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
 [IO.Directory]::CreateDirectory($backup)|Out-Null
 Copy-Item -LiteralPath $installed -Destination (Join-Path $backup 'PeakWebcam.dll')
}
[IO.Directory]::CreateDirectory($target)|Out-Null
$temp=$installed+'.pwc-dev.tmp'
Copy-Item -LiteralPath $dll -Destination $temp -Force
Move-Item -LiteralPath $temp -Destination $installed -Force
if((Get-PwcSha256 $installed) -ne (Get-PwcSha256 $dll)){throw "Installed DLL does not match the build; previous DLL is in $backup"}
Write-Output ("Installed build {0} into {1}{2}" -f $build,$target,$(if($backup){"; previous DLL saved in $backup"}else{''}))
