# Tests the compiled PEAK-Webcam-Setup-<version>.exe: engine, rollback, uninstall, real WinForms flow and the
# layout at 100-200 % DPI. Fixtures are inert folders; screenshots land in build\installer-tests\run-*.
param([string]$Exe)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
$version=Get-PwcVersion
if(-not $Exe){$Exe=Join-Path $PwcRoot ("dist\PEAK-Webcam-Setup-$version.exe")}
if(-not(Test-Path -LiteralPath $Exe)){throw "Installer not built: $Exe"}
$build=Join-Path $PwcRoot 'build\installer-tests'
[IO.Directory]::CreateDirectory((Join-Path $build 'temp'))|Out-Null
[IO.Directory]::CreateDirectory((Join-Path $build 'old'))|Out-Null
$env:TEMP=Join-Path $build 'temp';$env:TMP=$env:TEMP
$framework=[Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()
$csc=Join-Path $framework 'csc.exe'
$exeCopy=Join-Path $build ([IO.Path]::GetFileName($Exe))
Copy-Item -LiteralPath $Exe -Destination $exeCopy -Force
$old=Join-Path $build 'old\PeakWebcam.dll'
if((Invoke-PwcNative $csc @('/nologo','/langversion:5','/target:library','/platform:x64',('/out:'+$old),(Join-Path $PwcRoot 'installer\tests\OldPlugin.cs'))) -ne 0){throw 'Old-version fixture compilation failed'}
$test=Join-Path $build 'PeakWebcamSetup.Tests.exe'
if((Invoke-PwcNative $csc @('/nologo','/langversion:5','/codepage:65001','/target:exe','/platform:x64','/warnaserror+',('/out:'+$test),('/win32manifest:'+(Join-Path $PwcRoot 'installer\app.manifest')),('/r:'+$exeCopy),'/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll',(Join-Path $PwcRoot 'installer\tests\Tests.cs'))) -ne 0){throw 'Installer test compilation failed'}
$report=Join-Path $build ('run-'+(Get-Date -Format 'yyyyMMdd-HHmmss'))
if((Invoke-PwcNative $test @($report,$exeCopy,$old,$version)) -ne 0){throw "Installer tests failed. See $report"}
[IO.File]::WriteAllText((Join-Path $PwcRoot 'build\installer-exe-report-path.txt'),$report)
$summary=[IO.File]::ReadAllLines((Join-Path $report 'PASS.txt'))[0]
Write-Output ([ordered]@{passed=$true;installer=$Exe;summary=$summary;report=$report}|ConvertTo-Json)
