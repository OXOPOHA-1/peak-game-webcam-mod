$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$env:TEMP=Join-Path $root 'build\temp';$env:TMP=$env:TEMP
$env:DOTNET_CLI_HOME=$env:TEMP;$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false';$env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:PYTHONDONTWRITEBYTECODE='1'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
$ffmpeg=Join-Path $PwcGame 'BepInEx\plugins\PeakWebcam\ffmpeg.exe'
$session=Join-Path $root 'build\linux-test.session.json'
if(Test-Path -LiteralPath $session){Remove-Item -LiteralPath $session}
$python=(Get-Command python.exe).Source
$server=Start-Process -FilePath $python -ArgumentList @('-B',('"'+(Join-Path $root 'linux\bridge.py')+'"'),'--test-windows','--ffmpeg',('"'+$ffmpeg+'"'),'--session',('"'+$session+'"')) -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $root 'build\linux-bridge-stdout.log') -RedirectStandardError (Join-Path $root 'build\linux-bridge-stderr.log')
try {
 $deadline=(Get-Date).AddSeconds(10)
 while(-not(Test-Path -LiteralPath $session)-and(Get-Date)-lt$deadline){Start-Sleep -Milliseconds 100}
 if(-not(Test-Path -LiteralPath $session)){throw 'Bridge did not start'}
 & dotnet run --project (Join-Path $root 'tests\LinuxBridgeTests.csproj') -c Release -- $session
 if($LASTEXITCODE-ne0){throw 'Cross-process Linux bridge protocol test failed'}
} finally {
 Start-Sleep -Seconds 2
 $children=@(Get-CimInstance Win32_Process -Filter "Name='ffmpeg.exe'" | Where-Object {$_.ParentProcessId -eq $server.Id -and $_.ExecutablePath -eq $ffmpeg})
 foreach($child in $children){Stop-Process -Id $child.ProcessId -ErrorAction SilentlyContinue}
 if(-not $server.HasExited){Stop-Process -Id $server.Id}
 $server.Dispose()
 if(Test-Path -LiteralPath $session){Remove-Item -LiteralPath $session}
}
