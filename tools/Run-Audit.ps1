param([switch]$Shots,[string]$Image,[ValidateSet('','en','ru','uk')][string]$Language='')
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
$game=$PwcGame
if(Get-Process -Name PEAK -ErrorAction SilentlyContinue){throw 'PEAK is already running'}
$steam=Get-CimInstance Win32_Process -Filter "Name='steam.exe'"
if(-not $steam){throw 'Steam must be running'}
$result=Join-Path $game 'BepInEx\plugins\PeakWebcam\audit\runtime-audit.json'
if(Test-Path -LiteralPath $result){Remove-Item -LiteralPath $result}
$started=Get-Date
Start-Process -FilePath $steam.ExecutablePath -ArgumentList (@('-applaunch','3527290','-windowed','-screen-width','1280','-screen-height','720','-peakWebcamAudit',$(if($Shots){'-peakWebcamShots'}else{'-peakWebcamFull'}))+$(if($Image){@('-peakWebcamImage',('"'+$Image+'"'))}else{@()})+$(if($Language){@('-peakWebcamLang',$Language)}else{@()})+@('-logFile',('"'+(Join-Path $root 'build\audit-player.log')+'"')))
$deadline=(Get-Date).AddMinutes(5)
do{Start-Sleep -Seconds 3;if(Test-Path -LiteralPath $result){break}}while((Get-Date)-lt $deadline)
if(-not(Test-Path -LiteralPath $result)){throw 'Audit did not finish within five minutes; inspect audit-player.log'}
$report=Get-Content -LiteralPath $result -Raw -Encoding UTF8 | ConvertFrom-Json
$report|ConvertTo-Json -Depth 8
if(-not $report.passed){throw 'Runtime audit failed'}
