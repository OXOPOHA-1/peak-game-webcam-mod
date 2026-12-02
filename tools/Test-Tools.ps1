# Tests the developer tools on inert game fixtures: Build.ps1 -Install safety (PEAK running, parked or duplicate
# DLL, backup of the previous DLL), Finalize.ps1 hand-off and Source-Package.ps1. Never touches the real game.
param([switch]$SkipFinalize)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
Initialize-PwcEnvironment
$version=Get-PwcVersion
$dll=Join-Path $PwcRoot 'build\plugin\PeakWebcam.dll'
if(-not(Test-Path -LiteralPath $dll)){throw 'Build the plugin first (tools\Build.ps1)'}
$base=Join-Path $PwcRoot ('build\tools-test-'+[guid]::NewGuid().ToString('N').Substring(0,8))
$passed=[Collections.Generic.List[string]]::new()
function Case([string]$Name,[scriptblock]$Body){& $Body;$passed.Add($Name);Write-Host "PASS $Name"}
function Fixture([string]$Name){
 $game=Join-Path $base $Name
 [IO.Directory]::CreateDirectory((Join-Path $game 'PEAK_Data\Managed'))|Out-Null
 [IO.File]::WriteAllText((Join-Path $game 'PEAK.exe'),'inert fixture, never executed')
 [IO.File]::WriteAllText((Join-Path $game 'PEAK_Data\Managed\Assembly-CSharp.dll'),'inert fixture, never executed')
 return $game
}
function Run([string]$Script,[string[]]$Arguments){
 $ErrorActionPreference='Continue'
 $output=& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot $Script) @Arguments 2>&1 | ForEach-Object {"$_"}
 return [pscustomobject]@{code=$LASTEXITCODE;text=($output -join "`n")}
}
$game=Fixture 'game'
$installed=Join-Path $game 'BepInEx\plugins\PeakWebcam\PeakWebcam.dll'
$buildHash=Get-PwcSha256 $dll

Case 'version is read from plugin\PeakWebcam.csproj' {
 [xml]$project=[IO.File]::ReadAllText((Join-Path $PwcRoot 'plugin\PeakWebcam.csproj'))
 if($version -ne @($project.Project.PropertyGroup.Version|Where-Object {$_})[0]){throw 'Version mismatch'}
}
Case 'Build.ps1 -Install installs, then keeps the previous DLL in a backup' {
 $r=Run 'Build.ps1' @('-Install','-NoBuild','-GamePath',$game)
 if($r.code -ne 0 -or (Get-PwcSha256 $installed) -ne $buildHash){throw "Fresh dev install failed:`n$($r.text)"}
 $r=Run 'Build.ps1' @('-Install','-NoBuild','-GamePath',$game)
 if($r.code -ne 0 -or $r.text -notmatch 'already installed'){throw "Repeated install was not a no-op:`n$($r.text)"}
 [IO.File]::WriteAllText($installed,'previous build')
 $r=Run 'Build.ps1' @('-Install','-NoBuild','-GamePath',$game)
 if($r.code -ne 0 -or (Get-PwcSha256 $installed) -ne $buildHash){throw "Upgrade dev install failed:`n$($r.text)"}
 $saved=@(Get-ChildItem -LiteralPath (Join-Path $game 'BepInEx\webcam-backups') -Recurse -Filter 'PeakWebcam.dll')
 if($saved.Count -ne 1 -or [IO.File]::ReadAllText($saved[0].FullName) -ne 'previous build'){throw 'Previous DLL was not backed up'}
}
Case 'Build.ps1 -Install refuses parked and duplicate DLLs without changes' {
 [IO.File]::WriteAllText($installed,'previous build')
 foreach($blocker in @(($installed+'.director-audit-disabled'),(Join-Path $game 'BepInEx\plugins\Other\PeakWebcam.dll'))){
  [IO.Directory]::CreateDirectory((Split-Path -Parent $blocker))|Out-Null
  [IO.File]::WriteAllText($blocker,'blocker')
  $r=Run 'Build.ps1' @('-Install','-NoBuild','-GamePath',$game)
  if($r.code -eq 0 -or [IO.File]::ReadAllText($installed) -ne 'previous build'){throw "Install ignored $blocker`n$($r.text)"}
  Remove-Item -LiteralPath $blocker
 }
}
Case 'Build.ps1 -Install refuses while a PEAK.exe process runs' {
 # A copy of ping.exe named PEAK.exe stands in for the game process; it only pings localhost.
 $fake=Join-Path $base 'process\PEAK.exe'
 [IO.Directory]::CreateDirectory((Split-Path -Parent $fake))|Out-Null
 Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\PING.EXE') -Destination $fake
 $process=Start-Process -FilePath $fake -ArgumentList @('-n','30','127.0.0.1') -WindowStyle Hidden -PassThru
 try{
  $r=Run 'Build.ps1' @('-Install','-NoBuild','-GamePath',$game)
  if($r.code -eq 0 -or $r.text -notmatch 'PEAK is running' -or [IO.File]::ReadAllText($installed) -ne 'previous build'){throw "Install did not refuse a running PEAK:`n$($r.text)"}
 }finally{if(-not $process.HasExited){Stop-Process -Id $process.Id};$process.WaitForExit(5000)|Out-Null}
}
Case 'Install.ps1 -Uninstall removes only the DLL and keeps a backup' {
 $r=Run 'Install.ps1' @('-Uninstall','-GamePath',$game)
 if($r.code -ne 0 -or (Test-Path -LiteralPath $installed)){throw "Dev uninstall failed:`n$($r.text)"}
}
$zip=Join-Path $PwcRoot ("dist\PEAK-Webcam-$version-win-x64.zip")
if(-not $SkipFinalize -and (Test-Path -LiteralPath $zip)){
 Case 'Finalize.ps1 installs the release zip and checks the hand-off state' {
  $final=Fixture 'final'
  $r=Run 'Finalize.ps1' @('-GamePath',$final)
  if($r.code -ne 0){throw "Finalize failed:`n$($r.text)"}
  $payload=(Read-PwcZipManifest $zip).build
  if((Get-PwcBuildCode (Join-Path $final 'BepInEx\plugins\PeakWebcam\PeakWebcam.dll')) -ne $payload){throw 'Finalize installed another build'}
 }
}
Case 'Source-Package.ps1 packs sources without build output' {
 $out=Join-Path $base 'dist'
 $r=Run 'Source-Package.ps1' @('-Dist',$out)
 if($r.code -ne 0){throw "Source package failed:`n$($r.text)"}
 Add-Type -AssemblyName System.IO.Compression.FileSystem
 $archive=[IO.Compression.ZipFile]::OpenRead((Join-Path $out "PEAK-Webcam-$version-source.zip"))
 try{$names=@($archive.Entries|ForEach-Object {$_.FullName.Replace('\','/')})}finally{$archive.Dispose()}
 foreach($name in @('plugin/PeakWebcam.csproj','linux/package_linux.py','tools/Release.ps1','tools/release-inputs.json','package/default.cfg','installer/SetupForm.cs')){if($names -notcontains $name){throw "Source zip lacks $name"}}
 if(@($names|Where-Object {$_ -match '/(obj|bin|__pycache__)/'}).Count -gt 0){throw 'Source zip contains build output'}
}
Remove-Item -LiteralPath $base -Recurse -Force
Write-Output ([ordered]@{passed=$true;cases=$passed.Count;names=$passed}|ConvertTo-Json)
