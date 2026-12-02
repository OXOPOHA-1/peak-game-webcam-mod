# Builds dist\PEAK-Webcam-<version>-win-x64.zip (the payload of PEAK-Webcam-Setup-<version>.exe).
# The version is read from plugin\PeakWebcam.csproj; the manifest records version, protocol and build code.
param([string]$Dll,[string]$LinuxDll,[int]$Protocol=3,[string]$Dist,[switch]$Force)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
Initialize-PwcEnvironment
$version=Get-PwcVersion
if(-not $Dll){$Dll=Join-Path $PwcRoot 'build\plugin\PeakWebcam.dll'}
if(-not $LinuxDll){$LinuxDll=Join-Path $PwcRoot 'build\linux-plugin\PeakWebcam.dll'}
if(-not $Dist){$Dist=Join-Path $PwcRoot 'dist'}
$zip=Join-Path $Dist ("PEAK-Webcam-$version-win-x64.zip")
Assert-PwcWritable $zip -Force:$Force
$windows=Get-PwcIdentity $Dll $version $Protocol 'windows'
$linux=Get-PwcIdentity $LinuxDll $version $Protocol 'linux'
$ffmpeg=Get-PwcInput 'ffmpeg.exe';$license=Get-PwcInput 'ffmpeg.LICENSE';$loader=Get-PwcInput 'BepInExPack_PEAK.zip'

$source=Join-Path $PwcRoot 'package'
$stage=Join-Path $PwcRoot ('build\release-stage-'+$version)
if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force}
[IO.Directory]::CreateDirectory((Join-Path $stage 'payload'))|Out-Null
[IO.Directory]::CreateDirectory($Dist)|Out-Null
foreach($name in @('install.ps1','uninstall.ps1','Install.cmd','THIRD-PARTY.md','VALIDATION.md')){
 Copy-Item -LiteralPath (Join-Path $source $name) -Destination (Join-Path $stage $name)
}
$readme=[IO.File]::ReadAllText((Join-Path $source 'README.md')).Replace('@VERSION@',$version).Replace('@BUILD@',$windows.build).Replace('@LINUX_BUILD@',$linux.build)
if($readme -match '@[A-Z_]+@'){throw "package\README.md has an unknown placeholder: $($Matches[0])"}
Write-PwcText (Join-Path $stage 'README.md') $readme
Copy-Item -LiteralPath $Dll -Destination (Join-Path $stage 'payload\PeakWebcam.dll')
Copy-Item -LiteralPath $ffmpeg -Destination (Join-Path $stage 'payload\ffmpeg.exe')
Copy-Item -LiteralPath $license -Destination (Join-Path $stage 'payload\ffmpeg.LICENSE')
Copy-Item -LiteralPath (Join-Path $source 'default.cfg') -Destination (Join-Path $stage 'payload\black.peak.webcam.cfg')
Copy-Item -LiteralPath $loader -Destination (Join-Path $stage 'BepInExPack_PEAK.zip')
$files=@(Get-ChildItem -LiteralPath $stage -File -Recurse | Sort-Object FullName | ForEach-Object {
 [ordered]@{path=$_.FullName.Substring($stage.Length+1).Replace('\','/');sha256=(Get-PwcSha256 $_.FullName);bytes=$_.Length}
})
Write-PwcText (Join-Path $stage 'manifest.json') ([ordered]@{version=$version;protocol=$Protocol;build=$windows.build;files=$files}|ConvertTo-Json -Depth 5)
if(Test-Path -LiteralPath $zip){Remove-Item -LiteralPath $zip}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage,$zip,[IO.Compression.CompressionLevel]::Optimal,$false)
$hash=Write-PwcSha256 $zip
Write-Output ([ordered]@{path=$zip;bytes=(Get-Item -LiteralPath $zip).Length;sha256=$hash;version=$version;protocol=$Protocol;build=$windows.build;linuxBuild=$linux.build}|ConvertTo-Json)
