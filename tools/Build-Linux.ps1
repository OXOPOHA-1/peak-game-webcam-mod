# Builds the Linux/Proton plugin (LINUX_BRIDGE) and dist\PEAK-Webcam-Linux-<version>.tar.gz.
# -NoBuild packages an already built build\linux-plugin\PeakWebcam.dll. The Windows DLL is only read for its
# build code, which README-LINUX.md lists next to the Linux one.
param([int]$Protocol=3,[string]$Dist,[string]$WindowsDll,[switch]$NoBuild,[switch]$Force)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
Initialize-PwcEnvironment
$version=Get-PwcVersion
if(-not $Dist){$Dist=Join-Path $PwcRoot 'dist'}
if(-not $WindowsDll){$WindowsDll=Join-Path $PwcRoot 'build\plugin\PeakWebcam.dll'}
Assert-PwcWritable (Join-Path $Dist "PEAK-Webcam-Linux-$version.tar.gz") -Force:$Force
$dll=if($NoBuild){Join-Path $PwcRoot 'build\linux-plugin\PeakWebcam.dll'}else{Build-PwcPlugin linux}
$linux=Get-PwcIdentity $dll $version $Protocol 'linux'
$windows=Get-PwcIdentity $WindowsDll $version $Protocol 'windows'
$arguments=@('-B',(Join-Path $PwcRoot 'linux\package_linux.py'),'--protocol',[string]$Protocol,'--dll',$dll,'--windows-dll',$WindowsDll,'--out',$Dist)
if($Force){$arguments+='--force'}
$output=& python @arguments
if($LASTEXITCODE-ne0){throw 'Linux package build failed'}
$result=($output -join "`n") | ConvertFrom-Json
if($result.version -ne $version -or $result.build -ne $linux.build){throw "Linux package identity mismatch: $($result.version) / $($result.build)"}
Write-Output ($output -join "`n")
