# Tests the released win-x64 zip through its fallback scripts (install.ps1 / uninstall.ps1) on an inert game fixture.
param([string]$Zip,[int]$Protocol=3)
$ErrorActionPreference='Stop'
# install.ps1 prints in the system language; the assertions below expect Russian.
$env:PEAK_WEBCAM_LANG='ru'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
Initialize-PwcEnvironment
$version=Get-PwcVersion
if(-not $Zip){$Zip=Join-Path $PwcRoot ("dist\PEAK-Webcam-$version-win-x64.zip")}
$dir=Join-Path $PwcRoot ('build\installer-test-'+[guid]::NewGuid().ToString('N'))
$extract=Join-Path $dir 'unpacked'
$fake=Join-Path $dir 'Steam library\PEAK'
[IO.Directory]::CreateDirectory($extract)|Out-Null
[IO.Directory]::CreateDirectory((Join-Path $fake 'PEAK_Data\Managed'))|Out-Null
[IO.File]::WriteAllText((Join-Path $fake 'PEAK.exe'),'inert fixture, never executed')
[IO.File]::WriteAllText((Join-Path $fake 'PEAK_Data\Managed\Assembly-CSharp.dll'),'inert fixture, never executed')
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($Zip,$extract)
function Invoke-Script([string]$Name){
 $ErrorActionPreference='Continue'
 $output=& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $extract $Name) -GamePath $fake 2>&1 | ForEach-Object {"$_"}
 return [pscustomobject]@{code=$LASTEXITCODE;text=($output -join "`n")}
}
$manifest=Get-Content -LiteralPath (Join-Path $extract 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$build=Get-PwcBuildCode (Join-Path $extract 'payload\PeakWebcam.dll')
if($manifest.version -ne $version -or [int]$manifest.protocol -ne $Protocol -or $manifest.build -ne $build){throw "Manifest identity mismatch: $($manifest.version)/$($manifest.protocol)/$($manifest.build), DLL build $build"}
$readme=[IO.File]::ReadAllText((Join-Path $extract 'README.md'))
if($readme -match '@[A-Z_]+@' -or -not $readme.Contains($build)){throw 'README.md is not stamped with the version and build code'}

$run=Invoke-Script 'install.ps1'
if($run.code-ne0){throw "Fresh install failed:`n$($run.text)"}
if(-not $run.text.Contains("Код сборки: $build")){throw "Install output does not show the build code:`n$($run.text)"}
foreach($name in @('BepInEx\core\BepInEx.dll','winhttp.dll','doorstop_config.ini','BepInEx\plugins\PeakWebcam\PeakWebcam.dll','BepInEx\plugins\PeakWebcam\ffmpeg.exe')) {
 if(-not(Test-Path -LiteralPath (Join-Path $fake $name))){throw "Fresh install missing $name"}
}
$cfg=Join-Path $fake 'BepInEx\config\black.peak.webcam.cfg'
if([IO.File]::ReadAllText($cfg) -notmatch '(?m)^Schema = 7\s*$' -or [IO.File]::ReadAllText($cfg) -notmatch '(?m)^Enabled = false\s*$'){throw 'Fresh install did not write the Schema 7 product default with the camera OFF'}
[IO.File]::AppendAllText($cfg,"`r`n## user preference marker`r`n")
$before=Get-PwcSha256 $cfg
[IO.Directory]::CreateDirectory((Join-Path $fake 'BepInEx\plugins\OldWebcam'))|Out-Null
Copy-Item -LiteralPath (Join-Path $fake 'BepInEx\plugins\PeakWebcam\PeakWebcam.dll') -Destination (Join-Path $fake 'BepInEx\plugins\OldWebcam\PeakWebcam.dll')
$run=Invoke-Script 'install.ps1'
if($run.code-ne0){throw "Upgrade failed:`n$($run.text)"}
if(-not $run.text.Contains("Сейчас установлено: сборка $build")){throw "Upgrade does not show the replaced build:`n$($run.text)"}
if((Get-PwcSha256 $cfg)-ne$before){throw 'Upgrade overwrote settings'}
if((@(Get-ChildItem -LiteralPath (Join-Path $fake 'BepInEx\plugins') -Filter PeakWebcam.dll -Recurse)).Count-ne1){throw 'Duplicate DLL remains'}
$payloadCfg=Join-Path $extract 'payload\black.peak.webcam.cfg'
$original=[IO.File]::ReadAllBytes($payloadCfg)
[IO.File]::AppendAllText($payloadCfg,'corrupt')
$run=Invoke-Script 'install.ps1'
if($run.code-eq0){throw 'Corrupted package was accepted'}
[IO.File]::WriteAllBytes($payloadCfg,$original)
$logs=Join-Path $fake 'BepInEx\plugins\PeakWebcam\logs\session-1.log'
[IO.Directory]::CreateDirectory((Split-Path -Parent $logs))|Out-Null;[IO.File]::WriteAllText($logs,'session')
$run=Invoke-Script 'uninstall.ps1'
if($run.code-ne0 -or (Test-Path -LiteralPath (Join-Path $fake 'BepInEx\plugins\PeakWebcam\PeakWebcam.dll')) -or (Test-Path -LiteralPath (Join-Path $fake 'BepInEx\plugins\PeakWebcam\ffmpeg.exe'))){throw "Uninstall failed:`n$($run.text)"}
if(-not(Test-Path -LiteralPath $cfg)-or-not(Test-Path -LiteralPath (Join-Path $fake 'BepInEx\core\BepInEx.dll'))-or-not(Test-Path -LiteralPath $logs)){throw 'Uninstall damaged loader, settings or logs'}
if(@(Get-ChildItem -LiteralPath (Join-Path $fake 'BepInEx\webcam-backups') -Directory -Filter 'uninstall-*').Count -ne 1){throw 'Uninstall kept no backup'}
$run=Invoke-Script 'uninstall.ps1'
if($run.code-ne0 -or -not $run.text.Contains('удалять нечего')){throw "Second uninstall misbehaved:`n$($run.text)"}
$result=[ordered]@{passed=$true;version=$version;build=$build;freshInstall=$true;productDefault=$true;nestedLoaderArchive=$true;spacesInPath=$true;upgradePreservesConfig=$true;duplicateRetired=$true;corruptionRejected=$true;uninstallPreservesLoaderSettingsLogs=$true;fixture=$dir;boundary='Extracted release archive, inert game fixture; real laptop not exercised.'}
$json=$result|ConvertTo-Json
[IO.File]::WriteAllText((Join-Path $PwcRoot 'build\installer-tests.json'),$json)
Write-Output $json
