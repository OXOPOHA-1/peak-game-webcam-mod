param([switch]$ExpectFailure)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
$game=$PwcGame
if(Get-Process -Name PEAK -ErrorAction SilentlyContinue){throw 'Close PEAK before the isolated render audit.'}
$steam=Get-CimInstance Win32_Process -Filter "Name='steam.exe'"
if(-not $steam){throw 'Steam must be running'}
$config=Join-Path $game 'BepInEx\config\black.peak.webcam.cfg'
$saved=[IO.File]::ReadAllBytes($config)
$result=Join-Path $game 'BepInEx\plugins\PeakWebcam\audit\reflection-audit.json'
if(Test-Path -LiteralPath $result){
 $prior=Get-Content -LiteralPath $result -Raw -Encoding UTF8 | ConvertFrom-Json
 if($prior.version -eq '0.4.0' -and -not $prior.passed){Copy-Item -LiteralPath $result -Destination (Join-Path $root 'build\reflection-regression-before-0.4.1.json') -Force}
 Remove-Item -LiteralPath $result
}
try {
 Start-Process -FilePath $steam.ExecutablePath -ArgumentList @('-applaunch','3527290','-peakWebcamRenderAudit','-logFile',('"'+(Join-Path $root 'build\reflection-player.log')+'"'))
 $deadline=(Get-Date).AddMinutes(3)
 do{
  Start-Sleep -Seconds 2
  $running=@(Get-CimInstance Win32_Process -Filter "Name='PEAK.exe'")
  if($running.Count -gt 0 -and -not($running | Where-Object {$_.CommandLine -match '-peakWebcamRenderAudit'})){throw 'Another PEAK launch won the startup race; render audit was not started.'}
  if(Test-Path -LiteralPath $result){break}
 }while((Get-Date)-lt $deadline)
 if(-not(Test-Path -LiteralPath $result)){throw 'Render audit timed out; inspect reflection-player.log'}
 $report=Get-Content -LiteralPath $result -Raw -Encoding UTF8 | ConvertFrom-Json
 $p=Get-Process -Name PEAK -ErrorAction SilentlyContinue
 if($p -and -not $p.WaitForExit(15000)){throw 'Audit game has not exited'}
 $report|ConvertTo-Json -Depth 8
 if($ExpectFailure){
  $regression=@($report.checks|Where-Object {$_.test -eq 'world-upright video with camera roll 180' -and -not $_.passed})
  if($report.passed -or $regression.Count -ne 1){throw 'The expected roll regression did not reproduce; inspect the actual failure.'}
 }elseif(-not $report.passed){throw 'Render audit failed'}
} finally {
 if(-not (Get-Process -Name PEAK -ErrorAction SilentlyContinue)){[IO.File]::WriteAllBytes($config,$saved)}
}
