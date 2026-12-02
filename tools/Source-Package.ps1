# Builds dist\PEAK-Webcam-<version>-source.zip: plugin, tests, tools, installer, Linux scripts and package docs.
param([string]$Dist,[switch]$Force)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
Initialize-PwcEnvironment
$version=Get-PwcVersion
if(-not $Dist){$Dist=Join-Path $PwcRoot 'dist'}
$zip=Join-Path $Dist ("PEAK-Webcam-$version-source.zip")
Assert-PwcWritable $zip -Force:$Force
$stage=Join-Path $PwcRoot ("build\source-stage-$version")
if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force}
foreach($folder in @('plugin','tests','tools','installer','linux')){
 foreach($file in Get-ChildItem -LiteralPath (Join-Path $PwcRoot $folder) -Recurse -File){
  if($file.FullName -match '\\(obj|bin|__pycache__)\\' -or $file.Extension -notin @('.cs','.csproj','.ps1','.cmd','.manifest','.md','.py','.cfg','.json')){continue}
  $target=Join-Path $stage $file.FullName.Substring($PwcRoot.Length+1)
  [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))|Out-Null
  Copy-Item -LiteralPath $file.FullName -Destination $target
 }
}
Copy-Item -LiteralPath (Join-Path $PwcRoot 'CHANGELOG.md') -Destination $stage
[IO.Directory]::CreateDirectory((Join-Path $stage 'package'))|Out-Null
foreach($name in @('README.md','VALIDATION.md','THIRD-PARTY.md','default.cfg','install.ps1','uninstall.ps1','Install.cmd')){Copy-Item -LiteralPath (Join-Path $PwcRoot ('package\'+$name)) -Destination (Join-Path $stage ('package\'+$name))}
[IO.Directory]::CreateDirectory($Dist)|Out-Null
if(Test-Path -LiteralPath $zip){Remove-Item -LiteralPath $zip}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage,$zip,[IO.Compression.CompressionLevel]::Optimal,$false)
$hash=Write-PwcSha256 $zip
Write-Output ([ordered]@{path=$zip;bytes=(Get-Item -LiteralPath $zip).Length;sha256=$hash}|ConvertTo-Json)
