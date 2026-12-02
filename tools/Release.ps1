# One-command release. The version comes only from <Version> in plugin\PeakWebcam.csproj.
#  1. builds the Windows and Linux/Proton plugins and checks their identity (version, protocol, the reflection contract with PEAK Director, another mod by the same author);
#  2. builds and runs the default media test suite;
#  3. proves package\default.cfg (= linux\default.cfg) is the product default and fully understood by both builds;
#  4. builds and tests PEAK-Webcam-<ver>-win-x64.zip, PEAK-Webcam-Setup-<ver>.exe and PEAK-Webcam-Linux-<ver>.tar.gz;
#  5. writes .sha256 sidecars and dist\release-<ver>.json.
# Refuses to overwrite released files unless -Force. Never touches the game folder.
param([int]$Protocol=3,[switch]$Force)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
Initialize-PwcEnvironment
$version=Get-PwcVersion
$dist=Join-Path $PwcRoot 'dist'
$zipName="PEAK-Webcam-$version-win-x64.zip";$exeName="PEAK-Webcam-Setup-$version.exe";$tarName="PEAK-Webcam-Linux-$version.tar.gz";$jsonName="release-$version.json"
foreach($name in @($zipName,$exeName,$tarName,$jsonName)){Assert-PwcWritable (Join-Path $dist $name) -Force:$Force}
function Step([string]$Name,[scriptblock]$Body){
 Write-Host ('== '+$Name)
 $watch=[Diagnostics.Stopwatch]::StartNew()
 $result=& $Body
 Write-Host ('   ok, {0:N0} s' -f $watch.Elapsed.TotalSeconds)
 return $result
}
function Json([object[]]$Lines){return (($Lines|ForEach-Object {"$_"}) -join "`n") | ConvertFrom-Json}

$windowsDll=Step 'build plugin (Windows)' {Build-PwcPlugin windows}
$linuxDll=Step 'build plugin (Linux/Proton)' {Build-PwcPlugin linux}
$windows=Step 'identity (Windows)' {Get-PwcIdentity $windowsDll $version $Protocol 'windows'}
$linux=Step 'identity (Linux/Proton)' {Get-PwcIdentity $linuxDll $version $Protocol 'linux'}
$media=Step 'media tests' {
 Invoke-PwcDotnetBuild (Join-Path $PwcRoot 'tests\MediaTests.csproj')
 $report=Join-Path $PwcRoot 'build\media-tests.json'
 if(Test-Path -LiteralPath $report){Remove-Item -LiteralPath $report}
 if((Invoke-PwcNative (Join-Path $PwcRoot 'build\tests\MediaTests.exe')) -ne 0){throw 'Media tests failed'}
 $parsed=[IO.File]::ReadAllText($report) | ConvertFrom-Json
 if(-not $parsed.passed){throw "$report does not report a pass"}
 $parsed
}
$defaults=Step 'product default (package\default.cfg = linux\default.cfg, bound by both builds)' {
 $cfg=Join-Path $PwcRoot 'package\default.cfg'
 if((Get-PwcSha256 $cfg) -ne (Get-PwcSha256 (Join-Path $PwcRoot 'linux\default.cfg'))){throw 'package\default.cfg and linux\default.cfg differ'}
 $null=Invoke-PwcReleaseCheck @('config','--dll',$linuxDll,'--cfg',(Join-Path $PwcRoot 'linux\default.cfg'))
 Invoke-PwcReleaseCheck @('config','--dll',$windowsDll,'--cfg',$cfg)
}
$zip=Step 'Windows zip' {Json (& (Join-Path $PSScriptRoot 'Package.ps1') -Dll $windowsDll -LinuxDll $linuxDll -Protocol $Protocol -Dist $dist -Force)}
$zipTest=Step 'Windows zip install/upgrade/uninstall test' {Json (& (Join-Path $PSScriptRoot 'Test-Package.ps1') -Zip $zip.path -Protocol $Protocol)}
$exe=Step 'Setup exe' {Json (& (Join-Path $PSScriptRoot 'Build-Installer.ps1') -Dist $dist -Force)}
$exeTest=Step 'Setup exe tests (engine, UI, DPI)' {Json (& (Join-Path $PSScriptRoot 'Test-InstallerExe.ps1') -Exe $exe.installer)}
$tar=Step 'Linux archive' {Json (& (Join-Path $PSScriptRoot 'Build-Linux.ps1') -NoBuild -WindowsDll $windowsDll -Protocol $Protocol -Dist $dist -Force)}
Step 'Linux tests' {
 $env:PWC_LINUX_ARCHIVE=$tar.archive
 try{
  foreach($test in @('test_install.py','test_bridge.py')){
   if((Invoke-PwcNative 'python' @('-B',(Join-Path $PwcRoot ('linux\'+$test)))) -ne 0){throw "linux\$test failed"}
  }
 }finally{Remove-Item Env:\PWC_LINUX_ARCHIVE -ErrorAction SilentlyContinue}
}

$artifacts=@(foreach($name in @($zipName,$exeName,$tarName)){
 $path=Join-Path $dist $name
 $hash=Get-PwcSha256 $path
 $sidecar=[IO.File]::ReadAllText($path+'.sha256').Split(@(' ',"`r","`n"),[StringSplitOptions]::RemoveEmptyEntries)[0]
 if($sidecar -ne $hash){throw "$name does not match its .sha256 sidecar"}
 [ordered]@{name=$name;bytes=(Get-Item -LiteralPath $path).Length;sha256=$hash}
})
$pins=[IO.File]::ReadAllText((Join-Path $PwcRoot 'tools\release-inputs.json')) | ConvertFrom-Json
$release=[ordered]@{
 version=$version;protocol=$Protocol;createdUtc=(Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
 windows=[ordered]@{build=$windows.build;dllSha256=$windows.sha256;bytes=$windows.bytes}
 linux=[ordered]@{build=$linux.build;dllSha256=$linux.sha256;bytes=$linux.bytes}
 artifacts=$artifacts
 inputs=[ordered]@{'ffmpeg.exe'=$pins.'ffmpeg.exe'.sha256;'ffmpeg.LICENSE'=$pins.'ffmpeg.LICENSE'.sha256;'BepInExPack_PEAK.zip'=$pins.'BepInExPack_PEAK.zip'.sha256;'default.cfg'=$defaults.sha256}
 tests=[ordered]@{
  media=[ordered]@{passed=$true;cases=@($media.results).Count;checks=$media.checks}
  zip=[ordered]@{passed=[bool]$zipTest.passed}
  setupExe=[ordered]@{passed=[bool]$exeTest.passed;summary=$exeTest.summary}
  linux=[ordered]@{passed=$true;suites=@('test_install.py','test_bridge.py')}
 }
 verifiedLive=$false
 boundary='Automated checks only: tests without the game, package and installer tests. Not a record of live play.'
}
$json=$release|ConvertTo-Json -Depth 6
Write-PwcText (Join-Path $dist $jsonName) $json
Write-Host ''
Write-Host ("PEAK Webcam $version (protocol $Protocol): Windows build $($windows.build), Linux build $($linux.build)")
foreach($artifact in $artifacts){Write-Host ("  {0}  {1}" -f $artifact.sha256,$artifact.name)}
Write-Output $json
