# Shared helpers for the build and release scripts. Dot-source it: . (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
# The only version source is <Version> in plugin\PeakWebcam.csproj; the build code is the first 8 hex
# characters of the SHA-256 of the plugin DLL (the same value the plugin shows in its F4 menu).
$ErrorActionPreference='Stop'
$PwcRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
# PEAK install folder: PEAK_GAME_DIR, then Local.props, then the default Steam library.
function Get-PwcGame {
 if($env:PEAK_GAME_DIR){return $env:PEAK_GAME_DIR}
 $local=Join-Path $PwcRoot 'Local.props'
 if(Test-Path -LiteralPath $local){
  [xml]$props=[IO.File]::ReadAllText($local)
  $dir=@($props.Project.PropertyGroup | ForEach-Object { $_.PeakGameDir } | Where-Object { $_ })
  if($dir.Count -gt 0){return [string]$dir[0]}
 }
 return 'C:\Program Files (x86)\Steam\steamapps\common\PEAK'
}
$PwcGame=Get-PwcGame

function Initialize-PwcEnvironment {
 $env:TEMP=Join-Path $PwcRoot 'build\temp';$env:TMP=$env:TEMP
 $env:DOTNET_CLI_HOME=$env:TEMP;$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false';$env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:PYTHONDONTWRITEBYTECODE='1'
 [IO.Directory]::CreateDirectory($env:TEMP)|Out-Null
}

function Get-PwcVersion {
 [xml]$project=[IO.File]::ReadAllText((Join-Path $PwcRoot 'plugin\PeakWebcam.csproj'))
 $versions=@($project.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })
 if($versions.Count -ne 1 -or $versions[0] -notmatch '^\d+\.\d+\.\d+$'){throw 'plugin\PeakWebcam.csproj must contain exactly one <Version>x.y.z</Version>.'}
 return [string]$versions[0]
}

function Get-PwcSha256([string]$Path){ return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Get-PwcBuildCode([string]$Path){ return (Get-PwcSha256 $Path).Substring(0,8) }
function Write-PwcSha256([string]$Path){
 $hash=Get-PwcSha256 $Path
 [IO.File]::WriteAllText(($Path+'.sha256'),$hash+'  '+[IO.Path]::GetFileName($Path)+[Environment]::NewLine)
 return $hash
}
function Write-PwcText([string]$Path,[string]$Text){ [IO.File]::WriteAllText($Path,$Text,[Text.UTF8Encoding]::new($false)) }

# Released files are immutable: friends compare hashes, so a silent overwrite would split the group.
function Assert-PwcWritable([string]$Path,[switch]$Force){
 if((Test-Path -LiteralPath $Path) -and -not $Force){throw "$Path already exists. Bump <Version> in plugin\PeakWebcam.csproj, or pass -Force for a local rebuild."}
}

function Get-PwcInput([string]$Name){
 $pins=[IO.File]::ReadAllText((Join-Path $PwcRoot 'tools\release-inputs.json')) | ConvertFrom-Json
 $pin=$pins.$Name
 if(-not $pin){throw "tools\release-inputs.json has no entry for $Name"}
 $path=Join-Path $PwcRoot $pin.path
 if(-not(Test-Path -LiteralPath $path -PathType Leaf)){throw "Release input missing: $path"}
 if((Get-PwcSha256 $path) -ne $pin.sha256){throw "Release input $path does not match its pinned SHA-256 in tools\release-inputs.json"}
 return $path
}

# Runs a console program, shows its stdout and stderr, returns its exit code. Windows PowerShell would otherwise
# turn redirected native stderr into terminating errors under ErrorActionPreference 'Stop'.
function Invoke-PwcNative([string]$Program,[string[]]$Arguments=@()){
 $ErrorActionPreference='Continue'
 & $Program @Arguments 2>&1 | ForEach-Object { "$_" } | Out-Host
 return $LASTEXITCODE
}

function Invoke-PwcDotnetBuild([string]$Project,[string[]]$Extra=@()){
 if((Invoke-PwcNative 'dotnet' (@('build',$Project,'-c','Release','-v','minimal','-nologo')+$Extra)) -ne 0){throw "Build failed: $Project"}
}

# Windows and Linux/Proton variants come from the same source; the Linux one is compiled with LINUX_BRIDGE
# into its own output and intermediate folders so neither build overwrites the other.
function Build-PwcPlugin([ValidateSet('windows','linux')][string]$Variant){
 $project=Join-Path $PwcRoot 'plugin\PeakWebcam.csproj'
 if($Variant -eq 'windows'){
  Invoke-PwcDotnetBuild $project
  return (Join-Path $PwcRoot 'build\plugin\PeakWebcam.dll')
 }
 $output=Join-Path $PwcRoot 'build\linux-plugin\'
 # Forward slashes: a trailing backslash before the closing quote of a path with spaces
 # escapes the quote when the argument reaches dotnet.
 Invoke-PwcDotnetBuild $project @('/p:DefineConstants=LINUX_BRIDGE',('/p:OutputPath='+$output.Replace('\','/')),('/p:IntermediateOutputPath='+(Join-Path $PwcRoot 'build\obj-linux\').Replace('\','/')))
 return (Join-Path $output 'PeakWebcam.dll')
}

$script:PwcCheckBuilt=$false
function Invoke-PwcReleaseCheck([string[]]$Arguments){
 if(-not $script:PwcCheckBuilt){Invoke-PwcDotnetBuild (Join-Path $PwcRoot 'tools\ReleaseCheck\ReleaseCheck.csproj');$script:PwcCheckBuilt=$true}
 # Windows PowerShell turns native stderr into terminating errors under 'Stop'; collect it as text instead.
 $ErrorActionPreference='Continue'
 $lines=& dotnet (Join-Path $PwcRoot 'build\tools\ReleaseCheck\ReleaseCheck.dll') @Arguments 2>&1 | ForEach-Object { "$_" }
 $code=$LASTEXITCODE
 $text=$lines -join [Environment]::NewLine
 if($code -ne 0){throw ("ReleaseCheck "+$Arguments[0]+" failed:"+[Environment]::NewLine+$text)}
 return ($text | ConvertFrom-Json)
}

function Get-PwcIdentity([string]$Dll,[string]$Version,[int]$Protocol,[string]$Variant){
 return Invoke-PwcReleaseCheck @('identity','--dll',$Dll,'--version',$Version,'--protocol',[string]$Protocol,'--variant',$Variant)
}

function Assert-PwcGameClosed([string]$Game){
 $ffmpeg=[IO.Path]::GetFullPath((Join-Path $Game 'BepInEx\plugins\PeakWebcam\ffmpeg.exe'))
 foreach($process in @(Get-CimInstance Win32_Process -Filter "Name='PEAK.exe' OR Name='ffmpeg.exe'")){
  if($process.Name -eq 'PEAK.exe'){throw 'PEAK is running. Close the game first; nothing was changed.'}
  if($process.ExecutablePath -and [string]::Equals($process.ExecutablePath,$ffmpeg,[StringComparison]::OrdinalIgnoreCase)){throw "The webcam's ffmpeg ($($process.ProcessId)) is still running. Close PEAK first; nothing was changed."}
 }
}

function Read-PwcZipManifest([string]$Zip){
 Add-Type -AssemblyName System.IO.Compression.FileSystem
 $archive=[IO.Compression.ZipFile]::OpenRead($Zip)
 try{
  $entry=$archive.GetEntry('manifest.json')
  if(-not $entry){throw "$Zip has no manifest.json"}
  $reader=[IO.StreamReader]::new($entry.Open(),[Text.Encoding]::UTF8)
  try{return ($reader.ReadToEnd() | ConvertFrom-Json)}finally{$reader.Dispose()}
 }finally{$archive.Dispose()}
}
